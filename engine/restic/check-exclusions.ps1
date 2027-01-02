# Stops a restic upgrade when restic's own code deciding what a backup leaves
# out changed, until the owner has read and approved the difference (U468,
# owner 1 January 2027: "I'd want a human to have to validate if the exclusion
# list copied from restic changed. So if restic screws up by becoming too broad
# we can catch that").
#
# exclusions-approved.json holds the restic release last checked and a
# fingerprint of each piece of that code. build.ps1 runs this on the official
# source before Backspace's patches; without -Source it fetches the release
# named in src/Backspace/engine-versions.json.
#   -Record            code unchanged: record this release as checked.
#   -ApprovedBy text   code changed and the OWNER approved the difference
#                      shown: their own words and the date. Never an agent's.
param([string] $Source, [switch] $Record, [string] $ApprovedBy)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$tag = (Get-Content (Join-Path $repo 'src/Backspace/engine-versions.json') -Raw | ConvertFrom-Json).restic
$file = Join-Path $PSScriptRoot 'exclusions-approved.json'
$approved = Get-Content $file -Raw | ConvertFrom-Json

# The marked-cache option and the other reasons to leave an item out; which of
# them a backup uses; restic's own cache; the exclude file and its patterns.
$pieces = [ordered]@{
    'internal/archiver/exclude.go' = @()
    'cmd/restic/cmd_backup.go'     = @('collectRejectByNameFuncs', 'collectRejectFuncs')
    'cmd/restic/exclude.go'        = @()
    'internal/filter/exclude.go'   = @()
    'internal/filter/filter.go'    = @()
}
function Read-Piece([string] $root, [string] $path, [string[]] $functions) {
    $full = Join-Path $root $path
    if (-not (Test-Path $full)) { return "(missing)`n" }
    $text = [IO.File]::ReadAllText($full).Replace("`r`n", "`n")
    if ($functions.Count -eq 0) { return $text }
    return (($functions | ForEach-Object {
        $m = [regex]::Match($text, "(?ms)^func $_\(.*?^\}\n")
        if ($m.Success) { $m.Value } else { "(missing $_)`n" }
    }) -join "`n")
}
function Get-Fingerprint([string] $text) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Get-Restic([string] $release) {
    $folder = Join-Path ([IO.Path]::GetTempPath()) ('restic-exclusions-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    git -c advice.detachedHead=false clone --quiet --config core.autocrlf=false --depth 1 --branch $release https://github.com/restic/restic.git $folder
    if ($LASTEXITCODE -ne 0) { throw "git clone $release failed" }
    return $folder
}

$made = @()
try {
    if (-not $Source) { $Source = Get-Restic $tag; $made += $Source }
    $now = [ordered]@{}
    foreach ($path in $pieces.Keys) { $now[$path] = Get-Fingerprint (Read-Piece $Source $path $pieces[$path]) }
    $changed = @($pieces.Keys | Where-Object { $now[$_] -ne $approved.fingerprints.$_ })
    if ($changed.Count -gt 0 -and -not $ApprovedBy) {
        $before = Get-Restic $approved.restic; $made += $before
        $show = Join-Path ([IO.Path]::GetTempPath()) ('restic-difference-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)); $made += $show
        foreach ($path in $changed) {
            foreach ($side in @(@('before', $before), @('after', $Source))) {
                $to = Join-Path (Join-Path $show $side[0]) $path
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $to) | Out-Null
                [IO.File]::WriteAllText($to, (Read-Piece $side[1] $path $pieces[$path]))
            }
        }
        Push-Location $show
        try { git --no-pager diff --no-index before after | Out-Host } finally { Pop-Location }
        throw "restic $tag decides differently what a backup leaves out than $($approved.restic), the release last checked: $($changed -join ', '). " +
            'Show the difference above to the owner and explain what it leaves out or brings back. Only once they approve it: check-exclusions.ps1 -ApprovedBy "<their words, date>".'
    }
    if ($Record -or $ApprovedBy) {
        $by = if ($changed.Count -gt 0) { $ApprovedBy } else { $approved.approvedBy }
        $json = [ordered]@{ restic = $tag; approvedBy = $by; fingerprints = $now } | ConvertTo-Json
        [IO.File]::WriteAllText($file, $json.Replace("`r`n", "`n") + "`n")
        Write-Host "Recorded restic $tag in exclusions-approved.json"
    }
    elseif ($approved.restic -ne $tag) { throw "What restic $tag leaves out is unchanged since $($approved.restic). Record it: check-exclusions.ps1 -Record" }
    else { Write-Host "What restic $tag leaves out is as approved." }
}
finally { foreach ($folder in $made) { Remove-Item -Recurse -Force $folder -ErrorAction SilentlyContinue } }
# git diff answers 1 when files differ; nothing above it is this script's result.
$global:LASTEXITCODE = 0
