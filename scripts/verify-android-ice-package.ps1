param(
    [Parameter(Mandatory)][string]$Apk,
    [ValidateSet('arm64-v8a', 'x86_64')][string]$Abi = 'arm64-v8a',
    [string]$ReadElf,
    [bool]$RequireOpus = ($Abi -eq 'arm64-v8a')
)
$ErrorActionPreference = 'Stop'
$path = (Resolve-Path -LiteralPath $Apk).Path
$machine = if ($Abi -eq 'arm64-v8a') { 183 } else { 62 }
$managedBindings = @{
    'libjuice.so' = 'LibjuiceIceVideoPath.cs'
    'librelaxdesk_quic_client.so' = 'MobileQuicDatagrams.cs'
}
$archive = [IO.Compression.ZipFile]::OpenRead($path)
try {
    function Get-RequiredEntry([string]$Name) {
        $entries = @($archive.Entries | Where-Object { $_.FullName -ceq $Name })
        if ($entries.Count -ne 1 -or $entries[0].Length -eq 0) {
            throw "Expected one nonempty APK member: $Name"
        }
        return $entries[0]
    }

    if ($RequireOpus) {
        $managedBindings['libopus.so'] = '../Audio/OpusNative.cs'
        $null = Get-RequiredEntry "assets/ThirdParty/OPUS-COPYING.txt"
    }
    foreach ($library in $managedBindings.Keys) {
        $entry = Get-RequiredEntry "lib/$Abi/$library"
        $stream = $entry.Open()
        $header = [byte[]]::new(64)
        try { $stream.ReadExactly($header, 0, $header.Length) }
        finally { $stream.Dispose() }
        if ($header[0] -ne 0x7f -or $header[1] -ne 0x45 -or $header[2] -ne 0x4c -or $header[3] -ne 0x46 -or
            $header[4] -ne 2 -or $header[5] -ne 1 -or $header[6] -ne 1 -or
            [BitConverter]::ToUInt16($header,16) -ne 3 -or [BitConverter]::ToUInt16($header,18) -ne $machine) {
            throw "$library does not contain a $Abi ELF shared library"
        }
        if ($ReadElf) {
            $bindingPath = Join-Path $PSScriptRoot "../src/RelaxDesk.Core/Transport/$($managedBindings[$library])"
            $requiredExports = [regex]::Matches((Get-Content -LiteralPath $bindingPath -Raw), 'EntryPoint\s*=\s*"(\w+)"')
            if (!$requiredExports.Count) { throw "No managed entry points found in $bindingPath" }
            $temporaryLibrary = [IO.Path]::GetTempFileName()
            try {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $temporaryLibrary, $true)
                $symbols = & $ReadElf --wide --dyn-syms $temporaryLibrary
                if ($LASTEXITCODE -ne 0) { throw "Could not read dynamic symbols from $library" }
                foreach ($match in $requiredExports) {
                    $symbol = $match.Groups[1].Value
                    if (-not ($symbols -cmatch "\bFUNC\s+GLOBAL\s+DEFAULT\s+\d+\s+$symbol(?:@@?\S+)?\s*$")) {
                        throw "$library is missing managed entry point $symbol"
                    }
                }
            }
            finally { Remove-Item -LiteralPath $temporaryLibrary }
        }
    }
    foreach ($notice in @('libjuice-LICENSE', 'MsQuic-LICENSE', 'MsQuic-THIRD-PARTY-NOTICES', 'QuicTLS-LICENSE')) {
        $null = Get-RequiredEntry "assets/ThirdParty/$notice"
    }
    if ($RequireOpus) { Write-Output "PASS APK $Abi Opus payload and notice" }
    Write-Output "PASS APK $Abi ICE and QUIC native payloads and redistribution notices"
    if ($ReadElf) { Write-Output "PASS APK $Abi ICE and QUIC managed entry points" }
}
finally { $archive.Dispose() }
