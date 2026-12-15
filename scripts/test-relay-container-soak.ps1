param(
    [string]$Image = 'relaxdesk-relay',
    [ValidateRange(1, 1800)][int]$Seconds = 120
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = Split-Path -Parent $PSScriptRoot
$name = 'relaxdesk-soak-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
$folder = New-Item -ItemType Directory (Join-Path $repo "build/$name")
$certFolder = New-Item -ItemType Directory (Join-Path $folder.FullName 'certs')
$fixture = Join-Path $folder.FullName 'client'
$cer = Join-Path $certFolder.FullName 'relay.cer'
$pfx = Join-Path $certFolder.FullName 'relay.pfx'
$output = Join-Path $folder.FullName 'client.log'
$errors = Join-Path $folder.FullName 'client.err'
$sampleLog = Join-Path $folder.FullName 'container.log'
$passwordName = 'Kestrel__Certificates__Default__Password'
$priorPassword = [Environment]::GetEnvironmentVariable($passwordName)
$worker = $null
$containerStarted = $false
$volumeCreated = $false
$key = [Security.Cryptography.RSA]::Create(2048)
$certificate = $null

try {
    dotnet build (Join-Path $repo 'src/RelaxDesk.Tests') -c Release -o $fixture
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=127.0.0.1', $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddIpAddress([Net.IPAddress]::Loopback)
    $request.CertificateExtensions.Add($san.Build())
    $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddHours(1))
    $password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    [IO.File]::WriteAllBytes($cer, $certificate.RawData)
    [IO.File]::WriteAllBytes($pfx, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $password))
    [Environment]::SetEnvironmentVariable($passwordName, $password)
    docker volume create $name | Out-Null
    $volumeCreated = $true
    docker run -d --name $name -p '127.0.0.1::8443' --mount "type=volume,src=$name,dst=/data" `
        --mount "type=bind,src=$($certFolder.FullName),dst=/certs,readonly" `
        -e Access__Mode=Public -e Kestrel__Certificates__Default__Path=/certs/relay.pfx -e $passwordName -e Relay__MaxSessions=3 $Image | Out-Null
    $containerStarted = $true
    $binding = (docker port $name 8443/tcp).Trim()
    Start-Sleep -Seconds 2

    $dll = Join-Path $fixture 'RelaxDesk.Tests.dll'
    $argument = '"{0}" --relay-container-soak https://{1} "{2}" {3}' -f $dll, $binding, $cer, $Seconds
    $worker = Start-Process dotnet -ArgumentList $argument -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $output -RedirectStandardError $errors
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!$worker.HasExited) {
        $sample = docker stats --no-stream --format 'cpu={{.CPUPerc}} memory={{.MemUsage}} tasks={{.PIDs}} network={{.NetIO}}' $name
        "Relay container t=$([math]::Round($clock.Elapsed.TotalSeconds, 1))s $sample" | Tee-Object -FilePath $sampleLog -Append
        if ($worker.WaitForExit(10000)) { break }
    }
    $worker.WaitForExit()
    Get-Content -LiteralPath $output
    Get-Content -LiteralPath $errors
    if ($worker.ExitCode -ne 0) { throw "Relay soak failed (exit $($worker.ExitCode)). See $($folder.FullName)" }
    Write-Output "Relay soak logs: $($folder.FullName)"
}
finally {
    if ($worker -and !$worker.HasExited) { $worker.Kill(); $worker.WaitForExit() }
    $PSNativeCommandUseErrorActionPreference = $false
    if ($containerStarted) { docker rm -f $name | Out-Null }
    if ($volumeCreated) { docker volume rm $name | Out-Null }
    if (Test-Path -LiteralPath $pfx) { Remove-Item -LiteralPath $pfx }
    if ($certificate) { $certificate.Dispose() }
    $key.Dispose()
    [Environment]::SetEnvironmentVariable($passwordName, $priorPassword)
}
