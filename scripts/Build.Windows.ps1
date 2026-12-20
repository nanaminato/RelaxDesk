# Shared by the desktop, role, ICE and Opus builds. Keep compatible with Windows PowerShell.
function Get-RelaxDeskToolchain {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'Install Visual Studio Build Tools with Desktop development with C++.' }
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 Microsoft.VisualStudio.Component.VC.CMake.Project -property installationPath
    if ($LASTEXITCODE -or !$vs) { throw 'Install MSVC x64/x86 and C++ CMake tools for Windows in the same Visual Studio installation.' }
    $tools = @{
        CMake = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/CMake/bin/cmake.exe'
        Ninja = Join-Path $vs 'Common7/IDE/CommonExtensions/Microsoft/CMake/Ninja/ninja.exe'
        VcVars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
    }
    foreach ($path in $tools.Values) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing C++ build tool: $path" }
    }
    return $tools
}

# Drain both pipes while the process runs, including on a failed CMake configure.
function Invoke-RelaxDeskProcess([string]$FilePath, [string[]]$Arguments, [int]$Seconds = 900, [hashtable]$Variables = @{}) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $FilePath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    if ($null -ne $start.ArgumentList) {
        foreach ($value in $Arguments) { $start.ArgumentList.Add($value) }
    } else {
        $start.Arguments = ($Arguments | ForEach-Object {
            if ($_ -ne '' -and $_ -notmatch '[\s"]') { $_ }
            else { '"' + (($_ -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"' }
        }) -join ' '
    }
    foreach ($entry in $Variables.GetEnumerator()) { $start.EnvironmentVariables[$entry.Key] = $entry.Value }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(1000 * $Seconds)) {
            try { $process.Kill($true) } catch { & "$env:SystemRoot/System32/taskkill.exe" /PID $process.Id /T /F | Out-Null }
            throw "Timed out after $Seconds seconds: $FilePath"
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}

# Pass paths through the child environment so non-ASCII checkout paths survive cmd.exe.
function Invoke-RelaxDeskNinja($Tools, [string]$Source, [string]$Output, [string]$ConfigureOptions, [string]$BuildOptions) {
    $variables = @{
        RD_SOURCE = $Source; RD_OUTPUT = $Output; RD_VCVARS = $Tools.VcVars
        RD_CMAKE = $Tools.CMake; RD_NINJA = $Tools.Ninja
    }
    $batch = Join-Path ([IO.Path]::GetTempPath()) ('relaxdesk-' + [guid]::NewGuid().ToString('N') + '.cmd')
    try {
        @(
            '@echo off'
            'call "%RD_VCVARS%" >nul || exit /b 1'
            ('"%RD_CMAKE%" -S "%RD_SOURCE%" -B "%RD_OUTPUT%" -G Ninja -DCMAKE_BUILD_TYPE=Release "-DCMAKE_MAKE_PROGRAM=%RD_NINJA%" ' + $ConfigureOptions + ' || exit /b 1')
            ('"%RD_CMAKE%" --build "%RD_OUTPUT%" --config Release --parallel ' + $BuildOptions + ' || exit /b 1')
        ) | Set-Content -LiteralPath $batch -Encoding ascii
        Invoke-RelaxDeskProcess $env:ComSpec @('/d', '/c', $batch) -Variables $variables
    } finally {
        Remove-Item -LiteralPath $batch -Force -ErrorAction SilentlyContinue
    }
}
