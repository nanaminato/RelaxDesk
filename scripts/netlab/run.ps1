param(
    [Parameter(Mandatory)][string]$Peer,
    [Parameter(Mandatory)][string[]]$Command,
    [string]$Lab='D:/RelaxNetLab',
    [int]$Port=48347,
    [ValidateSet(1,2,5,20,100,500)][int]$Rate=20,
    [ValidateRange(0,60)][int]$Delay=10,
    [ValidateRange(0,100)][int]$Loss=1
)
$ErrorActionPreference='Stop'
$config=Import-Clixml (Join-Path $Lab '.gateway.local.xml')
$entry=Join-Path $PSScriptRoot 'runner.py'
$OutputEncoding=[Text.UTF8Encoding]::new($false)
[Net.NetworkCredential]::new('',$config.Secret).Password | python $entry $Lab $config.Hosts[1] $config.User $Peer $Port $Rate $Delay $Loss @Command
if ($LASTEXITCODE) { throw 'NetLab run failed' }
