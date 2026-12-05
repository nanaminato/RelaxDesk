#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $RelaxPackManifest,
    [Parameter(Mandatory)][string] $InnoManifest
)

$ErrorActionPreference = 'Stop'
$candidatePath = (Resolve-Path -LiteralPath $RelaxPackManifest).Path
$candidates = Get-Content -LiteralPath $candidatePath -Raw | ConvertFrom-Json
$baseline = Get-Content -LiteralPath $InnoManifest -Raw | ConvertFrom-Json
if (@($candidates).Count -ne 2 -or @($baseline).Count -ne 2) {
    throw 'Each manifest must contain exactly two role installers.'
}

function Confirm-Installer([string] $path, [long] $bytes, [string] $sha256) {
    $item = Get-Item -LiteralPath $path
    if ($item.PSIsContainer -or $item.Length -ne $bytes -or
        (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash -ine $sha256) {
        throw "Installer bytes or SHA-256 differ from the manifest: $path"
    }
}

$comparison = foreach ($role in 'host', 'viewer') {
    $candidate = @($candidates | Where-Object role -CEQ $role)
    $inno = @($baseline | Where-Object role -CEQ $role)
    if ($candidate.Count -ne 1 -or $inno.Count -ne 1) { throw "Missing or duplicate role: $role" }
    $candidate = $candidate[0]
    $inno = $inno[0]
    if ($candidate.sourceRevision -notmatch '^[0-9a-f]{40}$' -or
        $candidate.sourceArchiveSha256 -notmatch '^[0-9a-f]{64}$' -or
        $candidate.sourceArchiveSha256 -ine $inno.source_archive_sha256 -or
        $candidate.sourceRevision -ine $inno.application_revision -or
        $candidate.sourceRevision -ine $inno.recipe_revision -or
        $candidate.sourceVersion -cne $inno.package_version -or
        $candidate.signature -cne $inno.signature) {
        throw "Manifests do not describe a matched source payload and output signing policy: $role"
    }

    $candidateExe = [IO.Path]::GetFullPath($candidate.setup, [IO.Path]::GetDirectoryName($candidatePath))
    Confirm-Installer $candidateExe $candidate.bytes $candidate.sha256
    Confirm-Installer $inno.file $inno.bytes $inno.sha256
    [ordered]@{
        role = $role
        sourceRevision = $candidate.sourceRevision
        sourceArchiveSha256 = $candidate.sourceArchiveSha256
        relaxPackBytes = $candidate.bytes
        innoBytes = $inno.bytes
        differenceBytes = $candidate.bytes - $inno.bytes
        relaxPackCompileMilliseconds = $candidate.compileMilliseconds
        innoCompileMilliseconds = $inno.compile_milliseconds
        innoCompiler = $inno.compiler
    }
}
ConvertTo-Json -InputObject @($comparison) -Depth 4
