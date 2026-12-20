param(
    [Parameter(Mandatory)][string]$Peer,
    [string]$Lab='D:/RelaxNetLab',
    [ValidateSet(1,2,5,20,100,500)][int[]]$Rates=@(20,1,2,5,100,500),
    [ValidateSet('Direct','DirectQuic','P2P','Relay')][string[]]$Modes=@('Direct','P2P','Relay','DirectQuic'),
    [int]$Delay=10,
    [int]$Loss=1,
    [int]$Port=48347
)
$ErrorActionPreference='Stop'
$root=Resolve-Path (Join-Path $PSScriptRoot '../..')
$tests=Join-Path $root 'src/RelaxDesk.Tests/bin/Release/net11.0-windows/RelaxDesk.Tests.dll'
$server=Join-Path $root 'src/RelaxDesk.Host/bin/Release/net11.0-windows/RelaxDesk.Host.exe'
$failures=@()
foreach ($rate in $Rates) {
    foreach ($mode in $Modes) {
        "requested=$mode rate=$rate"
        try {
            & (Join-Path $PSScriptRoot 'run.ps1') -Lab $Lab -Peer $Peer -Port $Port -Rate $rate -Delay $Delay -Loss $Loss -Command @(
                'dotnet', $tests, '--netlab-path', $server, $mode)
        }
        catch {
            $failures += "$mode/$rate"
            Write-Warning "$mode at $rate Mbps failed. $_"
        }
    }
}
if ($failures.Count) { throw "Incomplete cases $($failures -join ', ')" }
