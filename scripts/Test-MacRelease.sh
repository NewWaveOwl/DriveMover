#!/usr/bin/env bash
set -euo pipefail

RELEASE_DIR=""
STRUCTURE_ONLY=0
REQUIRE_EXEC=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --release-dir|-ReleaseDirectory)
      RELEASE_DIR="${2:-}"
      shift 2
      ;;
    --structure-only)
      STRUCTURE_ONLY=1
      shift
      ;;
    --require-exec)
      REQUIRE_EXEC=1
      shift
      ;;
    *)
      if [[ -z "$RELEASE_DIR" ]]; then
        RELEASE_DIR="$1"
        shift
      else
        echo "Unknown option: $1" >&2
        exit 1
      fi
      ;;
  esac
done

if [[ -z "$RELEASE_DIR" || ! -d "$RELEASE_DIR" ]]; then
  echo "Supply an existing --release-dir." >&2
  exit 1
fi

RELEASE_ABS="$(cd "$RELEASE_DIR" && pwd)"

python3 - "$RELEASE_ABS" <<'PY'
import hashlib, pathlib, re, sys

release = pathlib.Path(sys.argv[1])
sums = list(release.glob("*-SHA256SUMS.txt"))
tars = list(release.glob("*.tar.gz"))
dmgs = list(release.glob("*.dmg"))
builds = list(release.glob("*-build.json"))

if len(sums) != 1 or len(tars) != 1 or len(dmgs) != 1 or len(builds) != 1:
    raise RuntimeError(f"Expected one macOS release package set in {release}.")

lines = [line.strip() for line in sums[0].read_text(encoding="ascii").splitlines() if line.strip()]
if len(lines) < 3:
    raise RuntimeError("Checksum manifest is incomplete.")

for line in lines:
    m = re.match(r"^([a-f0-9]{64})  ([^\\/]+)$", line)
    if not m:
        raise RuntimeError(f"Invalid checksum line: {line}")
    expected, name = m.group(1), m.group(2)
    target = release / name
    if not target.is_file():
        raise RuntimeError(f"Checksum target missing: {name}")
    actual = hashlib.sha256(target.read_bytes()).hexdigest().lower()
    if actual != expected:
        raise RuntimeError(f"Checksum mismatch for {name}: expected {expected}, got {actual}")
PY

BUILD_JSON="$(ls "$RELEASE_ABS"/*-build.json)"
TAR_ARCHIVE="$(ls "$RELEASE_ABS"/*.tar.gz)"
DMG_IMAGE="$(ls "$RELEASE_ABS"/*.dmg)"

PACKAGE_RUNTIME="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["runtime"])' "$BUILD_JSON")"
IS_SIGNED="$(python3 -c 'import json,sys; print("1" if json.load(open(sys.argv[1])).get("signed") else "0")' "$BUILD_JSON")"

HOST_RUNTIME=""
case "$(uname -m)" in
  arm64|aarch64) HOST_RUNTIME="osx-arm64" ;;
  x86_64) HOST_RUNTIME="osx-x64" ;;
esac

CAN_EXEC=0
if [[ "$STRUCTURE_ONLY" -eq 0 && "$(uname -s)" == "Darwin" ]]; then
  if [[ "$PACKAGE_RUNTIME" == "$HOST_RUNTIME" ]]; then
    CAN_EXEC=1
  elif [[ "$HOST_RUNTIME" == "osx-arm64" && "$PACKAGE_RUNTIME" == "osx-x64" ]] && /usr/bin/pgrep -q oahd 2>/dev/null; then
    CAN_EXEC=1
  fi
fi

if [[ "$REQUIRE_EXEC" -eq 1 && "$CAN_EXEC" -ne 1 ]]; then
  echo "Native execution required for $PACKAGE_RUNTIME on host $(uname -m), but cannot execute." >&2
  exit 1
fi

SANDBOX="$(mktemp -d "${TMPDIR:-/tmp}/DriveMover-release-smoke-XXXXXXXX")"
MOUNT_DIR="$SANDBOX/dmg-mount"
MOUNTED=0

cleanup() {
  if [[ "$MOUNTED" -eq 1 ]]; then
    for _ in 1 2 3; do
      hdiutil detach "$MOUNT_DIR" -quiet && break || sleep 1
    done
  fi
  if [[ -n "$SANDBOX" && -d "$SANDBOX" && "$SANDBOX" == *"/DriveMover-release-smoke-"* ]]; then
    rm -rf "$SANDBOX"
  fi
}
trap cleanup EXIT

verify_bundle_structure() {
  local app_dir="$1"
  local plist="$app_dir/Contents/Info.plist"
  local desktop="$app_dir/Contents/MacOS/DriveMover.Desktop"
  local cli="$app_dir/Contents/Helpers/cli/DriveMover.Cli"
  local deps="$app_dir/Contents/Resources/licenses/DEPENDENCIES.txt"
  local lic="$app_dir/Contents/Resources/licenses/DriveMover-LICENSE.txt"

  if [[ ! -f "$plist" || ! -x "$desktop" || ! -x "$cli" || ! -f "$deps" || ! -f "$lic" ]]; then
    echo "DriveMover.app bundle layout invalid in $app_dir." >&2
    exit 1
  fi
  if command -v plutil >/dev/null 2>&1; then
    plutil -lint "$plist" >/dev/null
  fi
  if [[ "$IS_SIGNED" == "1" ]] && command -v codesign >/dev/null 2>&1; then
    codesign --verify --deep --strict "$app_dir"
  fi
}

run_cli_smoke() {
  local app_dir="$1"
  local label="$2"
  local cli="$app_dir/Contents/Helpers/cli/DriveMover.Cli"
  local state_dir="$SANDBOX/$label-state"
  local source_dir="$SANDBOX/$label-source"
  local target_dir="$SANDBOX/$label-target"
  mkdir -p "$source_dir" "$target_dir"
  printf 'DriveMover synthetic release smoke' > "$source_dir/fixture.txt"

  export DRIVEMOVER_STATE_DIR="$state_dir"
  export DRIVEMOVER_CREDENTIAL_PASSPHRASE="synthetic-release-smoke-passphrase"

  stop_worker() {
    "$cli" worker stop >/dev/null
  }

  local copy_json
  copy_json="$("$cli" copy "$source_dir" "$target_dir" --json)"
  python3 - "$copy_json" "$label" <<'PY'
import json, sys
job = json.loads(sys.argv[1])
if job.get("State") != "Verified" or job.get("Result", {}).get("FilesVerified") != 1:
    raise RuntimeError(f"Packaged CLI copy failed ({sys.argv[2]}): {sys.argv[1]}")
PY

  if [[ "$(cat "$target_dir/fixture.txt")" != "DriveMover synthetic release smoke" ]]; then
    echo "Packaged payload verification failed ($label)." >&2
    exit 1
  fi
  if [[ ! -f "$source_dir/fixture.txt" ]]; then
    echo "Original fixture was removed ($label)." >&2
    exit 1
  fi

  local profile_json profile_id smoke_json
  profile_json="$("$cli" mcp create 'Synthetic release client')"
  profile_id="$(python3 -c 'import json,sys; p=json.loads(sys.argv[1]); assert not p["Enabled"]; print(p["Id"])' "$profile_json")"
  "$cli" mcp grant "$profile_id" "$source_dir" read >/dev/null
  "$cli" mcp enable "$profile_id" >/dev/null
  smoke_json="$("$cli" mcp smoke "$profile_id")"
  python3 - "$smoke_json" <<'PY'
import json, sys
s = json.loads(sys.argv[1])
if not s.get("Connected") or s.get("ToolCount") != 9:
    raise RuntimeError(f"Packaged MCP handshake failed: {sys.argv[1]}")
PY
  "$cli" mcp disable "$profile_id" >/dev/null
  stop_worker

  if [[ ! -f "$state_dir/jobs.sqlite" ]]; then
    echo "Isolated job database missing ($label)." >&2
    exit 1
  fi
}

mkdir -p "$SANDBOX/tar-extract"
tar -xzf "$TAR_ARCHIVE" -C "$SANDBOX/tar-extract"
verify_bundle_structure "$SANDBOX/tar-extract/DriveMover.app"

if [[ "$CAN_EXEC" -eq 1 ]]; then
  run_cli_smoke "$SANDBOX/tar-extract/DriveMover.app" "tar"
fi

if [[ "$(uname -s)" == "Darwin" ]]; then
  mkdir -p "$MOUNT_DIR"
  hdiutil attach "$DMG_IMAGE" -nobrowse -readonly -mountpoint "$MOUNT_DIR" >/dev/null
  MOUNTED=1
  if [[ ! -L "$MOUNT_DIR/Applications" ]]; then
    echo "DMG Applications symlink missing." >&2
    exit 1
  fi
  verify_bundle_structure "$MOUNT_DIR/DriveMover.app"
  mkdir -p "$SANDBOX/dmg-installed"
  cp -R "$MOUNT_DIR/DriveMover.app" "$SANDBOX/dmg-installed/DriveMover.app"
  hdiutil detach "$MOUNT_DIR" -quiet
  MOUNTED=0
  verify_bundle_structure "$SANDBOX/dmg-installed/DriveMover.app"
  if [[ "$CAN_EXEC" -eq 1 ]]; then
    run_cli_smoke "$SANDBOX/dmg-installed/DriveMover.app" "dmg"
  fi
fi

echo "macOS checksums, app bundle layout, DMG verification and smoke checks passed ($PACKAGE_RUNTIME, exec=$CAN_EXEC)."
