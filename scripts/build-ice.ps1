$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$revision = '9924b454794e00237192c799b7d07d9c7b00af2e'
$source = Join-Path $root 'build/ice-libjuice'
$output = Join-Path $root 'build/ice-libjuice-windows'
Push-Location $root
try {
    if (!(Test-Path -LiteralPath $source)) {
        git clone --depth 1 --branch v1.7.6 https://github.com/paullouisageneau/libjuice.git $source
        if ($LASTEXITCODE) { throw 'libjuice fetch failed.' }
    }
    $commit = git -C $source rev-parse HEAD
    $changes = git -C $source status --porcelain
    if ($LASTEXITCODE -or $commit -cne $revision -or $changes) { throw 'Expected an unmodified libjuice v1.7.6 checkout.' }

    . "$PSScriptRoot/Build.Windows.ps1"
    $tools = Get-RelaxDeskToolchain
    $log = Join-Path $root 'build/build-ice-native.log'
    $result = Invoke-RelaxDeskNinja $tools $source $output '-DNO_TESTS=ON'
    Set-Content -LiteralPath $log -Value $result.Output
    if ($result.ExitCode -or !(Test-Path -LiteralPath (Join-Path $output 'juice.dll'))) {
        Get-Content -LiteralPath $log -Tail 30
        throw 'libjuice build failed.'
    }
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $output 'libjuice-LICENSE')
    Write-Output (Join-Path $output 'juice.dll')
}
finally { Pop-Location }
