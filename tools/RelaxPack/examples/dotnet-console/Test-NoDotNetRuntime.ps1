#Requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory)][switch]$DedicatedVm)

$ErrorActionPreference = 'Stop'
if (!$DedicatedVm) { throw 'Run this acceptance check in a dedicated Windows VM.' }

$roots = @(
    [Environment]::GetFolderPath('ProgramFiles')
    [Environment]::GetFolderPath('ProgramFilesX86')
    $env:ProgramW6432
) | Where-Object { $_ } | Select-Object -Unique
foreach ($root in $roots) {
    if (Test-Path -LiteralPath (Join-Path $root 'dotnet')) {
        throw "A standard .NET install directory exists at $root. Use a clean VM snapshot."
    }
}
if ((Get-Command dotnet.exe -ErrorAction SilentlyContinue) -or
    (Get-ChildItem Env: | Where-Object Name -Match '^DOTNET_ROOT(?:_|\(|$)')) {
    throw 'A .NET executable or root override is present. Use a clean VM snapshot.'
}
foreach ($view in 'Registry32', 'Registry64') {
    $hive = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $view)
    try {
        $key = $hive.OpenSubKey('SOFTWARE\dotnet\Setup\InstalledVersions')
        if ($key) {
            try {
                if ($key.SubKeyCount -gt 0) { throw "Registered .NET installations exist in $view." }
            } finally { $key.Dispose() }
        }
    } finally { $hive.Dispose() }
}

$kit = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'vm-kit.json') -Raw | ConvertFrom-Json
$nativeArchitecture = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
if ($nativeArchitecture -ieq 'AMD64') { $nativeArchitecture = 'x64' }
if ($nativeArchitecture -ine $kit.architecture) {
    throw "The $($kit.architecture) kit requires a matching Windows VM. Found $nativeArchitecture."
}
$windows = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$osEvidence = [ordered]@{
    edition = $windows.EditionID
    installationType = $windows.InstallationType
    build = $windows.CurrentBuildNumber
    updateBuildRevision = $windows.UBR
    architecture = $nativeArchitecture.ToLowerInvariant()
    powershellVersion = $PSVersionTable.PSVersion.ToString()
}
$files = @('FrameworkDependent.exe', 'SelfContained.exe')
foreach ($name in $files) {
    $expected = $kit.sha256.$name
    if ($expected -notmatch '^[0-9a-fA-F]{64}$' -or
        (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $name)).Hash -ine $expected) {
        throw "Missing or mismatched fixture digest for $name."
    }
}

function Invoke-Fixture([string]$File, [string]$Arguments) {
    $start = New-Object Diagnostics.ProcessStartInfo($File, $Arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(60000)) {
            $process.Kill()
            throw "Fixture did not exit within 60 seconds: $File"
        }
        [pscustomobject]@{ code = $process.ExitCode; stdout = $stdout.GetAwaiter().GetResult();
            stderr = $stderr.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}

$work = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot ('vm-evidence-' + [Guid]::NewGuid().ToString('N')))).FullName
$target = Join-Path $work 'installed'
$arguments = '--silent --language en-US --directory "' + $target + '"'
$dependent = Join-Path $PSScriptRoot $files[0]
$standalone = Join-Path $PSScriptRoot $files[1]
$reportPath = Join-Path $work 'results.json'
$report = [ordered]@{ expected = $kit; windows = $osEvidence; status = 'failed' }
try {
    $report.bootstrapper = Invoke-Fixture $standalone '--version'
    if ($report.bootstrapper.code -ne 0 -or $report.bootstrapper.stdout -notmatch 'RelaxPack Bootstrapper') {
        throw 'The Bootstrapper failed to run before installation.'
    }
    $report.frameworkDependent = Invoke-Fixture $dependent $arguments
    if ($report.frameworkDependent.code -ne 4 -or
        !$report.frameworkDependent.stderr.Contains($kit.framework) -or
        !$report.frameworkDependent.stderr.Contains($kit.minimumVersion) -or
        !$report.frameworkDependent.stderr.Contains("($($kit.architecture))") -or
        $report.frameworkDependent.stderr -notmatch 'https://dotnet\.microsoft\.com/download/dotnet' -or
        (Test-Path -LiteralPath $target)) {
        throw 'Framework-dependent Setup did not report the missing prerequisite before installing.'
    }
    $report.selfContained = Invoke-Fixture $standalone $arguments
    if ($report.selfContained.code -ne 0) { throw 'Self-contained installation failed.' }
    $report.application = Invoke-Fixture (Join-Path $target 'Example.Console.exe') ''
    if ($report.application.code -ne 0 -or $report.application.stdout.Trim() -cne 'Hello from a .NET console app.') {
        throw 'The installed self-contained app did not run.'
    }
    $report.uninstall = Invoke-Fixture $standalone "$arguments --uninstall"
    if ($report.uninstall.code -ne 0 -or (Test-Path -LiteralPath $target)) { throw 'Self-contained uninstall failed.' }
    $report.status = 'passed'
} finally {
    $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
    Write-Output "Acceptance evidence: $reportPath"
}
