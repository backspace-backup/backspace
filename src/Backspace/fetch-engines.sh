#!/usr/bin/env bash
# Downloads the host-arch restic + rclone executables from their
# respective GitHub releases / official download URLs to the given
# out-paths. Invoked by FetchEngines.targets on macOS and Linux hosts.
#
# Self-contained: assumes only `bash`, `curl`, `jq`, `tar`, `bunzip2`,
# `unzip` — all standard on macOS (jq via Homebrew or Xcode CLT, the
# rest are baseline) and Linux. Re-runs are idempotent: each binary is
# skipped if it already exists.

set -euo pipefail

RESTIC_OUT="${1:?usage: fetch-engines.sh <restic-out> <rclone-out>}"
RCLONE_OUT="${2:?usage: fetch-engines.sh <restic-out> <rclone-out>}"

# Detect host OS + arch.
case "$(uname -s)" in
  Darwin*)  OS_RESTIC="darwin"; OS_RCLONE="osx" ;;
  Linux*)   OS_RESTIC="linux";  OS_RCLONE="linux" ;;
  *)
    echo "[fetch-engines] Unsupported host: $(uname -s)" >&2
    exit 1
    ;;
esac

# ENGINE_ARCH (amd64 or arm64) builds for another processor than this one,
# e.g. a release for Intel Macs made on an Apple Silicon machine (U245).
case "${ENGINE_ARCH:-$(uname -m)}" in
  x86_64|amd64)
    ARCH_RESTIC="amd64"
    ARCH_RCLONE="amd64"
    ;;
  arm64|aarch64)
    ARCH_RESTIC="arm64"
    ARCH_RCLONE="arm64"
    ;;
  *)
    echo "[fetch-engines] Unrecognised CPU $(uname -m); falling back to amd64" >&2
    ARCH_RESTIC="amd64"
    ARCH_RCLONE="amd64"
    ;;
esac

if ! command -v jq >/dev/null 2>&1; then
  echo "[fetch-engines] 'jq' is required but not on PATH." >&2
  echo "[fetch-engines]   macOS: brew install jq" >&2
  echo "[fetch-engines]   Linux: sudo apt install jq" >&2
  exit 1
fi

versions="$(dirname "$0")/engine-versions.json"
RESTIC_VERSION="$(jq -er '.restic' "$versions")"
RCLONE_VERSION="$(jq -er '.rclone' "$versions")"

fetch_github_asset() {
    # $1=repo_slug $2=asset_pattern $3=out_archive_path $4=release_tag
    local repo="$1"; local pattern="$2"; local out_archive="$3"; local version="$4"

    echo "[fetch-engines] Querying GitHub for $repo $version..."
    # GitHub limits anonymous API requests per address, and hosted runners
    # share addresses. In GitHub Actions, send the workflow's token to the
    # API host only; asset downloads stay anonymous.
    local auth=()
    if [[ "${GITHUB_ACTIONS:-}" == "true" && -n "${GITHUB_TOKEN:-}" ]]; then
        auth=(-H "Authorization: Bearer $GITHUB_TOKEN")
    fi
    local release_json
    release_json="$(curl -fsSL \
        -H 'User-Agent: Backspace-build' \
        -H 'Accept: application/vnd.github+json' \
        ${auth[@]+"${auth[@]}"} \
        --connect-timeout 30 --max-time 60 \
        "https://api.github.com/repos/$repo/releases/tags/$version")"

    local asset_url asset_name asset_size
    asset_url="$(echo "$release_json" | jq -r --arg p "$pattern" '.assets[] | select(.name | test($p)) | .browser_download_url' | head -n1)"
    asset_name="$(echo "$release_json" | jq -r --arg p "$pattern" '.assets[] | select(.name | test($p)) | .name' | head -n1)"
    asset_size="$(echo "$release_json" | jq -r --arg p "$pattern" '.assets[] | select(.name | test($p)) | .size' | head -n1)"

    if [[ -z "${asset_url:-}" || "$asset_url" == "null" ]]; then
        echo "[fetch-engines] No asset matching '$pattern' in $repo $version." >&2
        echo "[fetch-engines] Available assets:" >&2
        echo "$release_json" | jq -r '.assets[].name' >&2
        return 1
    fi

    if [[ -n "${asset_size:-}" && "$asset_size" != "null" ]]; then
        printf "[fetch-engines] Downloading %s (%.1f MB)\n" \
            "$asset_name" "$(awk "BEGIN { printf \"%.1f\", $asset_size / 1024 / 1024 }")"
    fi

    curl -fsSL --connect-timeout 30 --max-time 600 -o "$out_archive" "$asset_url"

    # Supply-chain check: stamp the downloaded archive's SHA-256 and
    # cross-check against fetch-manifest.json (next to this script)
    # when present. Mismatch aborts the build so a tampered or
    # unexpectedly-replaced upstream asset doesn't ship silently.
    local hash
    hash="$(shasum -a 256 "$out_archive" | awk '{print $1}')"
    echo "[fetch-engines]   sha256 = $hash"
    local manifest="$(dirname "$0")/fetch-manifest.json"
    if [[ -f "$manifest" ]]; then
        local key="$repo/$asset_name"
        local expected
        expected="$(jq -r --arg k "$key" '.[$k] // empty' "$manifest")"
        if [[ -n "$expected" ]]; then
            if [[ "$expected" != "$hash" ]]; then
                echo "[fetch-engines]   ERROR: hash mismatch for $key" >&2
                echo "[fetch-engines]     expected: $expected" >&2
                echo "[fetch-engines]     got:      $hash" >&2
                return 1
            fi
            echo "[fetch-engines]   sha256 matches pinned manifest entry"
        else
            echo "[fetch-engines]   WARN: no manifest entry for $key; add the hash above to fetch-manifest.json to pin"
        fi
    else
        echo "[fetch-engines]   note: no fetch-manifest.json present; copy the sha256 above into one to enable pinning"
    fi
}

# Restic: bz2-compressed single binary on Unix (one file inside).
if [[ ! -f "$RESTIC_OUT" ]]; then
    mkdir -p "$(dirname "$RESTIC_OUT")"
    tmpdir="$(mktemp -d)"
    trap 'rm -rf "$tmpdir"' EXIT

    # Backspace's own restic build (engine/restic/README.md; U338: patch 0005
    # reads open files from a filesystem snapshot), else the official one.
    RESTIC_BACKSPACE="$(jq -r '.resticBackspace // empty' "$versions")"
    if [[ -n "$RESTIC_BACKSPACE" ]]; then
        name="restic_${RESTIC_BACKSPACE#v}_${OS_RESTIC}_${ARCH_RESTIC}"
        archive="$tmpdir/restic.zip"
        fetch_github_asset "backspace-backup/backspace" \
            "^${name//./\\.}\\.zip\$" \
            "$archive" "engine-restic-$RESTIC_BACKSPACE"
        unzip -p "$archive" "$name" > "$RESTIC_OUT"
    else
        archive="$tmpdir/restic.bz2"
        fetch_github_asset "restic/restic" \
            "^restic_[0-9.]+_${OS_RESTIC}_${ARCH_RESTIC}\\.bz2\$" \
            "$archive" "$RESTIC_VERSION"
        bunzip2 -c "$archive" > "$RESTIC_OUT"
    fi
    chmod 0755 "$RESTIC_OUT"
    echo "[fetch-engines] Wrote $RESTIC_OUT"
    rm -rf "$tmpdir"; trap - EXIT
else
    echo "[fetch-engines] $RESTIC_OUT already present, skipping."
fi

# Rclone: the reviewed version, not the moving "current" alias.
if [[ ! -f "$RCLONE_OUT" ]]; then
    mkdir -p "$(dirname "$RCLONE_OUT")"
    tmpdir="$(mktemp -d)"
    trap 'rm -rf "$tmpdir"' EXIT

    url="https://downloads.rclone.org/${RCLONE_VERSION}/rclone-${RCLONE_VERSION}-${OS_RCLONE}-${ARCH_RCLONE}.zip"
    archive="$tmpdir/rclone.zip"
    echo "[fetch-engines] Downloading rclone from $url"
    curl -fsSL --connect-timeout 30 --max-time 600 -o "$archive" "$url"
    unzip -q "$archive" -d "$tmpdir"
    inner="$(find "$tmpdir" -name rclone -type f -perm -u+x | head -n1)"
    if [[ -z "$inner" ]]; then
        echo "[fetch-engines] rclone archive did not contain a rclone binary." >&2
        exit 1
    fi
    install -m 0755 "$inner" "$RCLONE_OUT"
    echo "[fetch-engines] Wrote $RCLONE_OUT"
    rm -rf "$tmpdir"; trap - EXIT
else
    echo "[fetch-engines] $RCLONE_OUT already present, skipping."
fi
