$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot/Build.Windows.ps1"
$tools = Get-RelaxDeskToolchain
$upstream = Join-Path $root 'build/ice-libjuice'
$sha = '9924b454794e00237192c799b7d07d9c7b00af2e'
foreach ($variant in 'baseline','patched') {
    $source = Join-Path $root "build/ice-test-$variant"
    $binary = "$source-bin"
    git -C $upstream -c core.autocrlf=false archive --output="$source.zip" $sha
    if ($LASTEXITCODE) { throw 'libjuice archive failed' }
    Expand-Archive "$source.zip" $source -Force
    if ($variant -eq 'patched') {
        git -C $source apply --no-index "$root/third_party/libjuice/patches/0001-address-family-preference.patch"
        if ($LASTEXITCODE) { throw 'Patch failed' }
    }
    $agent = "$source/src/agent.c"
    $hook = 'extern void trace_check(juice_agent_t *, int); trace_check(agent, entry->record.addr.ss_family);'
    $receive = 'extern void trace_inbound(juice_agent_t *, const addr_record_t *); trace_inbound(agent, src);'
    $code = [IO.File]::ReadAllText($agent)
    $incoming = 'if (msg->msg_method == STUN_METHOD_BINDING && msg->has_integrity) {'
    if (!$code.Contains($incoming) -or !$code.Contains('msg.priority =')) { throw 'Expected ICE instrumentation sites missing.' }
    [IO.File]::WriteAllText($agent, $code.Replace('msg.priority =', "$hook msg.priority =").Replace($incoming, "$incoming $receive"))
    Copy-Item "$root/third_party/libjuice/experiment.c" $source
    Add-Content "$source/CMakeLists.txt" @"

add_executable(experiment experiment.c)
target_include_directories(experiment PRIVATE src include/juice)
target_link_libraries(experiment juice-static)
"@
    if ($variant -eq 'patched') { Add-Content "$source/CMakeLists.txt" 'target_compile_definitions(experiment PRIVATE PATCHED)' }
    $result = Invoke-RelaxDeskNinja $tools $source $binary '-DNO_TESTS=ON' '--target experiment'
    if ($result.ExitCode) { throw $result.Output }
    & "$binary/experiment.exe" | Tee-Object "$binary/results.txt"
    if ($LASTEXITCODE) { throw "Failed $variant" }
}
