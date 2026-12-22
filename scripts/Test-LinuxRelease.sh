#!/usr/bin/env bash
set -euo pipefail

RELEASE_DIR=""
STRUCTURE_ONLY=0
REQUIRE_INSTALL=0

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
    --require-install)
      REQUIRE_INSTALL=1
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
tars = list(release.glob("*-portable.tar.gz"))
debs = list(release.glob("*.deb"))
builds = list(release.glob("*-build.json"))

if len(sums) != 1 or len(tars) != 1 or len(debs) != 1 or len(builds) != 1:
    raise RuntimeError(f"Expected one Linux release package set in {release}.")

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
PORTABLE_TAR="$(ls "$RELEASE_ABS"/*-portable.tar.gz)"
DEB_PACKAGE="$(ls "$RELEASE_ABS"/*.deb)"

PACKAGE_RUNTIME="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["runtime"])' "$BUILD_JSON")"
EXPECTED_DEB_ARCH="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["debArchitecture"])' "$BUILD_JSON")"

DEB_ARCH="$(dpkg-deb --field "$DEB_PACKAGE" Architecture)"
if [[ "$DEB_ARCH" != "$EXPECTED_DEB_ARCH" ]]; then
  echo "Debian package Architecture mismatch: expected $EXPECTED_DEB_ARCH, got $DEB_ARCH." >&2
  exit 1
fi

DEB_CONTENTS="$(dpkg-deb --contents "$DEB_PACKAGE")"
for required in \
  "./opt/drivemover/desktop/DriveMover.Desktop" \
  "./opt/drivemover/cli/DriveMover.Cli" \
  "./usr/bin/drivemover" \
  "./usr/share/applications/drivemover.desktop" \
  "./opt/drivemover/licenses/DEPENDENCIES.txt"; do
  if ! grep -Fq "$required" <<<"$DEB_CONTENTS"; then
    echo "Debian package missing required entry: $required" >&2
    exit 1
  fi
done

if grep -Ev '^[-dlrwxst]+[[:space:]]+root/root[[:space:]]' <<<"$DEB_CONTENTS" | grep -q .; then
  echo "Debian package contains non-root ownership entries." >&2
  exit 1
fi

HOST_RUNTIME=""
case "$(uname -m)" in
  aarch64|arm64) HOST_RUNTIME="linux-arm64" ;;
  x86_64) HOST_RUNTIME="linux-x64" ;;
esac

CAN_EXEC=0
if [[ "$STRUCTURE_ONLY" -eq 0 && "$PACKAGE_RUNTIME" == "$HOST_RUNTIME" ]]; then
  CAN_EXEC=1
fi

SANDBOX="$(mktemp -d "${TMPDIR:-/tmp}/DriveMover-release-smoke-XXXXXXXX")"
INSTALLED_DEB=0
SUDO_CMD=()
if [[ "$(id -u)" -eq 0 ]]; then
  SUDO_CMD=()
elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then
  SUDO_CMD=(sudo -n)
fi

cleanup() {
  if [[ "$INSTALLED_DEB" -eq 1 ]]; then
    "${SUDO_CMD[@]}" dpkg -r drivemover >/dev/null 2>&1 || true
  fi
  if [[ -n "$SANDBOX" && -d "$SANDBOX" && "$SANDBOX" == *"/DriveMover-release-smoke-"* ]]; then
    rm -rf "$SANDBOX"
  fi
}
trap cleanup EXIT

verify_portable_layout() {
  local root="$1"
  if [[ ! -x "$root/desktop/DriveMover.Desktop" || ! -x "$root/cli/DriveMover.Cli" || \
        ! -f "$root/licenses/DEPENDENCIES.txt" || ! -f "$root/licenses/DriveMover-LICENSE.txt" ]]; then
    echo "Linux package layout invalid in $root." >&2
    exit 1
  fi
}

run_cli_smoke() {
  local cli="$1"
  local label="$2"
  local state_dir="$SANDBOX/$label-state"
  local source_dir="$SANDBOX/$label-source"
  local target_dir="$SANDBOX/$label-target"
  mkdir -p "$source_dir" "$target_dir"
  printf 'DriveMover synthetic release smoke' > "$source_dir/fixture.txt"

  export DRIVEMOVER_STATE_DIR="$state_dir"
  export DRIVEMOVER_CREDENTIAL_PASSPHRASE="synthetic-release-smoke-passphrase"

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
  "$cli" worker stop >/dev/null

  if [[ ! -f "$state_dir/jobs.sqlite" ]]; then
    echo "Isolated job database missing ($label)." >&2
    exit 1
  fi
}

mkdir -p "$SANDBOX/portable" "$SANDBOX/deb-extracted"
tar -xzf "$PORTABLE_TAR" -C "$SANDBOX/portable"
verify_portable_layout "$SANDBOX/portable"

dpkg-deb -x "$DEB_PACKAGE" "$SANDBOX/deb-extracted"
verify_portable_layout "$SANDBOX/deb-extracted/opt/drivemover"
if [[ ! -L "$SANDBOX/deb-extracted/usr/bin/drivemover" || ! -f "$SANDBOX/deb-extracted/usr/share/applications/drivemover.desktop" ]]; then
  echo "Extracted Debian package missing launcher symlink or desktop entry." >&2
  exit 1
fi

if [[ "$CAN_EXEC" -eq 1 ]]; then
  run_cli_smoke "$SANDBOX/portable/cli/DriveMover.Cli" "portable"

  CAN_DPKG_INSTALL=0
  if [[ "$(id -u)" -eq 0 ]] || [[ "${#SUDO_CMD[@]}" -gt 0 ]]; then
    CAN_DPKG_INSTALL=1
  fi

  if [[ "$CAN_DPKG_INSTALL" -eq 1 ]]; then
    if dpkg -s drivemover >/dev/null 2>&1; then
      echo "Refusing to overwrite an existing drivemover installation on this host." >&2
      exit 1
    fi
    "${SUDO_CMD[@]}" dpkg -i "$DEB_PACKAGE" >/dev/null
    INSTALLED_DEB=1
    verify_portable_layout "/opt/drivemover"
    run_cli_smoke "/usr/bin/drivemover" "deb"
    "${SUDO_CMD[@]}" dpkg -r drivemover >/dev/null
    INSTALLED_DEB=0
    if [[ -e "/opt/drivemover/desktop/DriveMover.Desktop" ]]; then
      echo "Debian uninstall left application executable behind." >&2
      exit 1
    fi
    if [[ ! -f "$SANDBOX/deb-state/jobs.sqlite" ]]; then
      echo "Debian uninstall removed isolated user job history." >&2
      exit 1
    fi
  else
    if [[ "$REQUIRE_INSTALL" -eq 1 ]]; then
      echo "--require-install was requested, but root/passwordless sudo is unavailable." >&2
      exit 1
    fi
    run_cli_smoke "$SANDBOX/deb-extracted/opt/drivemover/cli/DriveMover.Cli" "deb-extracted"
  fi
fi

echo "Linux checksums, portable archive, Debian package and smoke checks passed ($PACKAGE_RUNTIME, exec=$CAN_EXEC)."
