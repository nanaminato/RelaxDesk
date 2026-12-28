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
    $patch = Join-Path $root 'third_party/libjuice/patches/0001-address-family-preference.patch'
    $digest = (Get-FileHash $patch).Hash
    $toolchain = (Get-FileHash $tools.VcVars).Hash
    $work = Join-Path $root "build/ice-work/x64-$($digest.Substring(0,16))-$($toolchain.Substring(0,12))"
    $patched = Join-Path $work 'src'
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    git -C $source -c core.autocrlf=false archive --output="$work/upstream.zip" $revision
    if ($LASTEXITCODE) { throw 'libjuice archive failed.' }
    Expand-Archive "$work/upstream.zip" $patched -Force
    git -C $patched apply --no-index --check $patch
    if ($LASTEXITCODE) { throw 'libjuice patch mismatch.' }
    git -C $patched apply --no-index $patch
    if ($LASTEXITCODE) { throw 'libjuice patch failed.' }
    $native = Join-Path $work 'bin'
    $log = Join-Path $root 'build/build-ice-native.log'
    $result = Invoke-RelaxDeskNinja $tools $patched $native '-DNO_TESTS=ON'
    Set-Content -LiteralPath $log -Value $result.Output
    if ($result.ExitCode -or !(Test-Path -LiteralPath (Join-Path $native 'juice.dll'))) {
        Get-Content -LiteralPath $log -Tail 30
        throw 'libjuice build failed.'
    }
    $dll = Join-Path $native 'juice.dll'
    $handle = [Runtime.InteropServices.NativeLibrary]::Load($dll)
    try {
        foreach ($symbol in 'juice_set_address_preference','juice_get_selected_candidates') {
            [void][Runtime.InteropServices.NativeLibrary]::GetExport($handle, $symbol)
        }
    } finally { [Runtime.InteropServices.NativeLibrary]::Free($handle) }
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    Copy-Item -LiteralPath $dll -Destination $output -Force
    @{ revision = $revision; patch = $digest; abi = 'win-x64'; toolchain = $toolchain; dll = (Get-FileHash $dll).Hash } |
        ConvertTo-Json | Set-Content "$output/libjuice-build.json"
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $output 'libjuice-LICENSE')
    Write-Output (Join-Path $output 'juice.dll')
}
finally { Pop-Location }
