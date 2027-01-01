#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RelaxPackSourceDirectory,
    [Parameter(Mandatory)][string]$PreviousViewerDirectory,
    [Parameter(Mandatory)][string]$WpfViewerDirectory,
    [Parameter(Mandatory)][string]$IsolatedPackageDirectory,
    [string]$CandidateViewerDirectory,
    [Parameter(Mandatory)][string]$PreviewPackageDirectory
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$tools = (Resolve-Path -LiteralPath $RelaxPackSourceDirectory).Path
$cli = "$tools/src/RelaxPack.Cli/bin/Release/net11.0/RelaxPack.Cli.dll"
$engine = "$tools/src/RelaxPack.Bootstrapper/bin/Release/net11.0/win-x64/native/RelaxPack.Bootstrapper.exe"
$before = (Resolve-Path -LiteralPath $PreviousViewerDirectory).Path
$wpf = (Resolve-Path -LiteralPath $WpfViewerDirectory).Path
$id = 'RelaxDesk.Viewer.Desktop.Check'
$entry = 'RelaxDesk.Viewer.Desktop.exe'
$work = Join-Path $root ('build/desktop-lifecycle-' + [guid]::NewGuid().ToString('N'))
$target = Join-Path $work 'installed'
$null = New-Item -ItemType Directory -Path $work
Write-Output $work
$report = [ordered]@{status='ERROR'; isolated=$true; cleanAccount=$false; checks=@()}
function Read-Setup([string]$folder, [string]$product) {
    $files = @(Get-ChildItem -LiteralPath "$folder/setup" -File -Filter '*.exe')
    if ($files.Count -ne 1) { throw 'Expected one Setup' }
    $raw = dotnet $cli inspect --package $files[0].FullName
    if ($LASTEXITCODE) { throw 'Setup inspection failed' }
    $result = $raw | ConvertFrom-Json
    $manifest = ($raw | ConvertFrom-Json -AsHashtable).manifest
    if ($manifest.product.id -cne $product -or $manifest['actions'] -or $manifest['drivers'] -or
        $manifest['registry'] -or $manifest['launchAfterInstall'] -or $manifest['scope'] -eq 'machine' -or
        ($product -eq $id -and ($manifest['registerInstalledApp'] -or $manifest['shortcuts']))) {
        throw 'Unexpected installation side effects'
    }
    return $result
}
function Invoke-CheckProcess([string]$name, [string]$exe, [string[]]$options, [int]$expected=0) {
    $log = "$work/$name.log"
    $process = Start-Process -FilePath $exe -ArgumentList $options -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    try {
        if (!$process.WaitForExit(90000)) { $process.Kill($true); throw "Timeout $name" }
        if ($process.ExitCode -ne $expected) { throw "$name exited $($process.ExitCode), expected $expected" }
        $pattern = switch ($name) {
            'rollback' { '^PASS Avalonia HWND' }
            'upgraded' { '^PASS Avalonia HWND' }
            'guest' { '^PASS guest loopback libjuice .* independent attachment and datagram' }
            'wpf' { '^PASS .*real WPF HWND contracts' }
        }
        if ($pattern -and !(Select-String -LiteralPath $log -Pattern $pattern -Quiet)) { throw "Missing $name evidence" }
        if ($name -eq 'interrupted' -and !(Select-String -LiteralPath "$work/interrupted.json" -Pattern 'exitCode=4 exception=InstallFileInUseException' -Quiet)) {
            throw 'Unexpected upgrade failure'
        }
        $report.checks += $name
        Write-Output "PASS $name"
    } finally { $process.Dispose() }
}
function Invoke-SetupCheck([string]$name, $package, [string]$operation='', [int]$expected=0) {
    if ((Get-FileHash -LiteralPath $package.path).Hash -ne $package.sha256) { throw 'Setup changed' }
    $options = @('--silent','--directory',('"' + $target + '"'),'--log',('"' + $work + '/' + $name + '.json"'))
    if ($operation) { $options += $operation }
    Invoke-CheckProcess $name $package.path $options $expected
}
function Assert-InstalledFiles($package) {
    foreach ($member in $package.manifest.files) {
        if ((Get-FileHash -LiteralPath "$target/$($member.path)").Hash -ne $member.sha256) {
            throw "Unexpected installed bytes $($member.path)"
        }
    }
}
function Get-WpfFiles {
    Get-ChildItem -LiteralPath $wpf -File -Recurse | Sort-Object FullName | Get-FileHash | Select-Object Path,Hash
}
try {
    $wpfFiles = @(Get-WpfFiles)
    $preview = Read-Setup $PreviewPackageDirectory 'RelaxDesk.Viewer.Desktop'
    $next = Read-Setup $IsolatedPackageDirectory $id
    if ($CandidateViewerDirectory) {
        Import-Module "$PSScriptRoot/ViewerEvidence.psm1"
        $candidate = (Resolve-Path -LiteralPath "$CandidateViewerDirectory/$entry").Path
        $expected = @($preview.manifest.files | ForEach-Object {
            [pscustomobject]@{relativePath=$_.path.Replace('\','/');Hash=$_.sha256.ToUpperInvariant()}
        })
        Assert-ViewerPackage $expected @(Get-ViewerPackageFiles $candidate) C
        $report.candidate = (Get-FileHash -LiteralPath "$CandidateViewerDirectory/RelaxDesk.Viewer.Desktop.dll").Hash
    }
    $report.preview = $preview.sha256
    $report.isolatedSetup = $next.sha256
    $diff = @(Compare-Object $preview.manifest.files $next.manifest.files -Property path,sha256)
    if (@($diff | Where-Object path -ne 'desktop-manifest.json').Count) { throw 'Different preview payload' }
    if ((Get-FileHash "$before/RelaxDesk.Viewer.Desktop.dll").Hash -eq
        ($next.manifest.files | Where-Object path -eq 'RelaxDesk.Viewer.Desktop.dll').sha256) { throw 'Use a distinct previous build' }
    $old = New-Item -ItemType Directory -Path "$work/previous"
    $source = New-Item -ItemType Directory -Path "$old/app"
    Get-ChildItem -LiteralPath $before -Exclude '*.pdb' | Copy-Item -Recurse -Destination $source
    $recipe = Get-Content "$IsolatedPackageDirectory/desktop.json" -Raw | ConvertFrom-Json
    $recipe.sources = @(@{directory='app'})
    $recipe.product.version = '0.0.1'
    $recipe.icon = 'viewer.ico'
    Copy-Item "$root/src/RelaxDesk.Viewer/Assets/viewer.ico" $old
    $recipe | ConvertTo-Json -Depth 8 | Set-Content "$old/previous.json"
    dotnet $cli compile "$old/previous.json" $engine "$old/setup" > "$old/compile.json"
    if ($LASTEXITCODE) { throw 'Cannot compile previous fixture' }
    $previous = Read-Setup $old $id
    $report.previous = $previous.sha256
    $report.wpf = (Get-FileHash "$wpf/RelaxDesk.Viewer.dll").Hash
    $report.script = (Get-FileHash -LiteralPath $PSCommandPath).Hash
    if (Test-Path -LiteralPath $target) { throw 'Test target already exists' }
    Invoke-SetupCheck install $previous
    Assert-InstalledFiles $previous
    $locked = [IO.File]::Open("$target/RelaxDesk.Viewer.Desktop.dll",'Open','Read','Read')
    try { Invoke-SetupCheck interrupted $next '' 4 }
    finally { $locked.Dispose() }
    Assert-InstalledFiles $previous
    Invoke-CheckProcess rollback "$target/$entry" @('--hwnd-contracts')
    Invoke-SetupCheck upgrade $next
    Assert-InstalledFiles $next
    Invoke-CheckProcess upgraded "$target/$entry" @('--hwnd-contracts')
    Invoke-CheckProcess guest "$target/$entry" @('--guest-direct-contracts')
    # Exercise real repair of a missing (non-executable) payload member.
    $missing = 'ThirdParty/NuGet.json'
    if ($missing -cnotin $next.manifest.files.path) { throw 'Notice not in payload' }
    Move-Item -LiteralPath "$target/$missing" -Destination "$work/before-repair.json"
    Invoke-SetupCheck repair $next '--repair'
    Assert-InstalledFiles $next
    Invoke-SetupCheck uninstall $next '--uninstall'
    if ((Test-Path -LiteralPath $target) -and @(Get-ChildItem -LiteralPath $target -Force).Count) { throw 'Residual installation' }
    Invoke-CheckProcess wpf "$wpf/RelaxDesk.Viewer.exe" @('--hwnd-contracts')
    if (Compare-Object $wpfFiles @(Get-WpfFiles) -Property Path,Hash) { throw 'WPF changed' }
    $report.status = 'PASS'
}
catch { $report.error = $_.Exception.Message; throw }
finally { $report | ConvertTo-Json -Depth 6 | Set-Content "$work/result.json" }
