# Downloads the host-arch restic + rclone executables from their
# respective GitHub releases / official download URLs and writes them to
# the given -*OutPath. Invoked by FetchEngines.targets.
#
# Self-contained: no dependencies outside stock Windows PowerShell 5.1.
# Re-runs are idempotent — each binary is skipped if it already exists.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $ResticOutPath,
    [Parameter(Mandatory = $true)] [string] $RcloneOutPath
)

$ErrorActionPreference = 'Stop'

# A build launched by PowerShell 7 can pass its module search path to
# this Windows PowerShell 5.1 child. Restore the child's own modules so
# Get-FileHash and Expand-Archive resolve on a fresh GitHub runner.
$env:PSModulePath = (Join-Path $PSHOME 'Modules') + [IO.Path]::PathSeparator + $env:PSModulePath

# Tls12 is the minimum GitHub / rclone downloads accept.
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$headers = @{ 'User-Agent' = 'Backspace-build' }
# GitHub limits anonymous API requests per address, and hosted runners share
# addresses. In GitHub Actions, send the workflow's token to the API host only;
# asset downloads keep the anonymous headers.
$apiHeaders = $headers.Clone()
if ($env:GITHUB_ACTIONS -eq 'true' -and $env:GITHUB_TOKEN) { $apiHeaders['Authorization'] = "Bearer $env:GITHUB_TOKEN" }
$versions = Get-Content (Join-Path $PSScriptRoot 'engine-versions.json') -Raw -Encoding UTF8 | ConvertFrom-Json

# Detect arch. On Windows we support x86_64 + arm64. Default to x86_64
# if anything else (32-bit hosts can't run the .NET 10 build anyway).
$arch = if ([Environment]::Is64BitOperatingSystem) {
    if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x86_64' }
} else { 'x86_64' }

function Ensure-Dir([string] $path) {
    $dir = Split-Path -Parent $path
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
}

# The reviewed SHA-256 of every archive a build may use is in
# fetch-manifest.json. An archive with another one, or without an entry,
# stops the build: what a release embeds, and checks its engines against
# afterwards, comes from here (U438).
function Assert-PinnedArchive([string] $Key, [string] $ArchivePath) {
    $hash = (Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "[fetch-engines]   sha256 = $hash"
    $manifest = Get-Content (Join-Path $PSScriptRoot 'fetch-manifest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $expected = $manifest.PSObject.Properties[$Key]
    if (-not $expected) { throw "fetch-manifest.json has no SHA-256 for $Key. Compare the one above with the publisher's own list, then add it." }
    if ($expected.Value -ne $hash) { throw "The SHA-256 of $Key is $hash, not the reviewed $($expected.Value) in fetch-manifest.json. Refusing to use it." }
    Write-Host "[fetch-engines]   matches fetch-manifest.json"
}

function Fetch-FromGitHubRelease {
    param(
        [string] $RepoSlug,         # e.g. 'restic/restic'
        [string] $ReleaseTag,
        [string] $AssetPattern,     # regex matching the asset filename
        [string] $InnerBinaryName,  # filename inside the archive to extract
        [string] $OutPath
    )

    Write-Host "[fetch-engines] Querying GitHub for $RepoSlug $ReleaseTag..."
    $release = Invoke-RestMethod `
        -Uri "https://api.github.com/repos/$RepoSlug/releases/tags/$ReleaseTag" `
        -Headers $apiHeaders -TimeoutSec 30

    $asset = $release.assets | Where-Object { $_.name -match $AssetPattern } | Select-Object -First 1
    if (-not $asset) {
        throw "Could not find an asset matching '$AssetPattern' in $RepoSlug $ReleaseTag."
    }

    Write-Host ("[fetch-engines] Downloading {0} ({1:N1} MB)" -f $asset.name, ($asset.size / 1MB))

    Ensure-Dir $OutPath
    $tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("backspace-fetch-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $tmpDir | Out-Null
    try {
        $archivePath = Join-Path $tmpDir $asset.name
        try {
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $archivePath -Headers $headers -TimeoutSec 600 -UseBasicParsing
        } catch {
            # github.com answered 504 to anonymous downloads of this
            # repository's release files on 8 November 2026 while the API
            # served them: fetch the same asset through the API (U163).
            # The check below applies to it too.
            Write-Host "[fetch-engines] Download from github.com failed ($($_.Exception.Message)); trying the GitHub API"
            $assetHeaders = $apiHeaders.Clone()
            $assetHeaders['Accept'] = 'application/octet-stream'
            Invoke-WebRequest -Uri $asset.url -OutFile $archivePath -Headers $assetHeaders -TimeoutSec 600 -UseBasicParsing
        }

        Assert-PinnedArchive -Key "$RepoSlug/$($asset.name)" -ArchivePath $archivePath

        # Extract — handle .zip natively; .tar.gz / .bz2 not expected on Windows hosts.
        if ($asset.name -like '*.zip') {
            Expand-Archive -Path $archivePath -DestinationPath $tmpDir -Force
        } else {
            throw "Unsupported archive format for asset '$($asset.name)' on Windows host."
        }

        $inner = Get-ChildItem -Path $tmpDir -Recurse -Filter $InnerBinaryName | Select-Object -First 1
        if (-not $inner) { throw "Archive '$($asset.name)' did not contain '$InnerBinaryName'." }
        Copy-Item -Path $inner.FullName -Destination $OutPath -Force
        Write-Host ("[fetch-engines] Wrote {0}" -f $OutPath)
    } finally {
        Remove-Item -Path $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Fetch-Rclone {
    param([string] $Arch, [string] $OutPath)

    # Use the reviewed version, never the moving "current" alias.
    $rcloneArch = if ($Arch -eq 'arm64') { 'arm64' } else { 'amd64' }
    $version = $versions.rclone
    $url = "https://downloads.rclone.org/$version/rclone-$version-windows-$rcloneArch.zip"

    Write-Host "[fetch-engines] Downloading rclone from $url"

    Ensure-Dir $OutPath
    $tmpDir = Join-Path ([IO.Path]::GetTempPath()) ("backspace-fetch-rclone-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $tmpDir | Out-Null
    try {
        $archivePath = Join-Path $tmpDir 'rclone.zip'
        Invoke-WebRequest -Uri $url -OutFile $archivePath -Headers $headers -TimeoutSec 600 -UseBasicParsing
        Assert-PinnedArchive -Key "rclone/rclone/rclone-$version-windows-$rcloneArch.zip" -ArchivePath $archivePath
        Expand-Archive -Path $archivePath -DestinationPath $tmpDir -Force

        $inner = Get-ChildItem -Path $tmpDir -Recurse -Filter 'rclone.exe' | Select-Object -First 1
        if (-not $inner) { throw "rclone archive did not contain rclone.exe." }
        Copy-Item -Path $inner.FullName -Destination $OutPath -Force
        Write-Host ("[fetch-engines] Wrote {0}" -f $OutPath)
    } finally {
        Remove-Item -Path $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not (Test-Path $ResticOutPath)) {
    # Backspace's restic build (engine/restic/README.md) on every Windows
    # computer: Windows on ARM runs its x64 build, as the released app does
    # (EngineInstallation.Origin). The official one lacks its patches (U387).
    if ($versions.resticBackspace) {
        $build = $versions.resticBackspace
        Fetch-FromGitHubRelease `
            -RepoSlug 'backspace-backup/backspace' `
            -ReleaseTag "engine-restic-$build" `
            -AssetPattern ("^restic_" + [regex]::Escape($build.Substring(1)) + "_windows_amd64\.zip$") `
            -InnerBinaryName 'restic_*.exe' `
            -OutPath $ResticOutPath
    } else {
        Fetch-FromGitHubRelease `
            -RepoSlug 'restic/restic' `
            -ReleaseTag $versions.restic `
            -AssetPattern "^restic_[0-9.]+_windows_amd64\.zip$" `
            -InnerBinaryName 'restic_*.exe' `
            -OutPath $ResticOutPath
    }
} else {
    Write-Host "[fetch-engines] $ResticOutPath already present, skipping."
}

if (-not (Test-Path $RcloneOutPath)) {
    Fetch-Rclone -Arch $arch -OutPath $RcloneOutPath
} else {
    Write-Host "[fetch-engines] $RcloneOutPath already present, skipping."
}
