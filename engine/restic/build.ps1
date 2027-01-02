# Builds Backspace's restic: the official restic release named in
# src/Backspace/engine-versions.json ("restic"), with the patches in
# engine/restic/patches applied, reported as "<version>-backspace.<n>", for
# Windows, Linux and macOS (U338: Linux and macOS need patch 0005).
# Used by .github/workflows/build-restic.yml; also runs locally with Go and Git.
#   -TestOnly  apply the patches and run the tests on this system, build nothing.
param(
    [string] $OutDir = (Join-Path $PSScriptRoot 'out'),
    [switch] $TestOnly
)
$ErrorActionPreference = 'Stop'
if (-not [IO.Path]::IsPathRooted($OutDir)) { $OutDir = Join-Path (Get-Location).Path $OutDir }
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$versions = Get-Content (Join-Path $repo 'src/Backspace/engine-versions.json') -Raw | ConvertFrom-Json
$tag = $versions.restic                      # e.g. v0.19.1
$build = $versions.resticBackspace           # e.g. v0.19.1-backspace.1
if (-not $build -or -not $build.StartsWith($tag + '-backspace.')) { throw "engine-versions.json: resticBackspace ($build) must be $tag-backspace.<n>" }
$version = $build.Substring(1)
# Every system and processor Backspace runs on.
$targets = @(
    @{ Os = 'windows'; Arch = 'amd64' },
    @{ Os = 'linux';   Arch = 'amd64' },
    @{ Os = 'linux';   Arch = 'arm64' },
    @{ Os = 'darwin';  Arch = 'amd64' },
    @{ Os = 'darwin';  Arch = 'arm64' }
)

$work = Join-Path ([IO.Path]::GetTempPath()) ('restic-build-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
try {
    # The official source at the release tag, verified by Git's object ids.
    git -c advice.detachedHead=false -c core.autocrlf=false clone --quiet --config core.autocrlf=false --depth 1 --branch $tag https://github.com/restic/restic.git $work
    if ($LASTEXITCODE -ne 0) { throw "git clone $tag failed" }
    # What restic itself leaves out of a backup, unchanged since the owner last
    # approved it (U468): a build never goes past a change they haven't read.
    & (Join-Path $PSScriptRoot 'check-exclusions.ps1') -Source $work
    Push-Location $work
    try {
        foreach ($patch in Get-ChildItem (Join-Path $PSScriptRoot 'patches') -Filter *.patch | Sort-Object Name) {
            git apply --whitespace=nowarn $patch.FullName
            if ($LASTEXITCODE -ne 0) { throw "patch $($patch.Name) does not apply to $tag" }
        }
        # Mark the build in "restic version" (only its x.y.z part is a version number).
        $global = Join-Path $work 'internal/global/global.go'
        $text = [IO.File]::ReadAllText($global)
        $marked = $text -replace ('const Version = "' + [regex]::Escape($tag.Substring(1)) + '"'), ('const Version = "' + $version + '"')
        if ($marked -eq $text) { throw "could not set the version in $global" }
        [IO.File]::WriteAllText($global, $marked)
        # The packages the patches change (0012: the walker that ls, find, dump
        # and stats use; 0013: the restorer). On Windows the fs and archiver
        # tests make symbolic links and shadow copies: they need an elevated runner.
        go test ./internal/filter/ ./internal/fs/ ./internal/archiver/ ./internal/walker/ ./internal/dump/
        if ($LASTEXITCODE -ne 0) { throw 'restic tests failed' }
        go test ./cmd/restic/ -run 'TestBackupSnapshotMap|TestSystemErrorCode|TestExitErrorAsJSON|TestInitOverARepositoryIsItsOwnError|TestSnapshotCountsSkippedSources|TestRewrite|TestRunLs|TestFind|TestDump'
        if ($LASTEXITCODE -ne 0) { throw 'restic snapshot map test failed' }
        # Patch 0006: the download counts in restore progress; patch 0008: init over a repository; patch 0009: stale locks.
        go test ./internal/repository/ ./internal/ui/restore/ ./internal/restic/
        if ($LASTEXITCODE -ne 0) { throw 'restic repository or restore progress tests failed' }
        go test ./internal/restorer/ -run 'TestRestorerOverwriteBehavior|TestRestorerOverwritePartial|TestRestorerProgressBar|TestRestorer$|TestFileRestorer|TestRestorerLoadsOnlyTheTreesItEnters|TestRestorerRestoresEverythingWithTreesLoadedAhead|TestRestorerStopsWhileTreesLoadAhead|TestLookahead'
        if ($LASTEXITCODE -ne 0) { throw 'restic restorer tests failed' }
        if ($TestOnly) { return }
        New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
        $env:CGO_ENABLED = '0'
        foreach ($t in $targets) {
            $env:GOOS = $t.Os; $env:GOARCH = $t.Arch
            $name = "restic_${version}_$($t.Os)_$($t.Arch)"
            $exe = Join-Path $OutDir ($name + $(if ($t.Os -eq 'windows') { '.exe' } else { '' }))
            go build -trimpath -ldflags '-s -w' -o $exe ./cmd/restic
            if ($LASTEXITCODE -ne 0) { throw "go build failed for $name" }
            $zip = Join-Path $OutDir "$name.zip"
            if (Test-Path $zip) { Remove-Item $zip }
            Compress-Archive -Path $exe -DestinationPath $zip
            $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
            Set-Content -Path "$zip.sha256" -Value "$hash  $name.zip" -Encoding ascii
            Write-Host "Built $zip ($hash)"
        }
        Remove-Item Env:GOOS, Env:GOARCH
    }
    finally { Pop-Location }
    if ($env:OS -eq 'Windows_NT' -and -not $TestOnly) { & (Join-Path $OutDir "restic_${version}_windows_amd64.exe") version }
}
finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }
