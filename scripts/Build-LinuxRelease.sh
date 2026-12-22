#!/usr/bin/env bash
set -euo pipefail

VERSION=""
RUNTIME=""
OUTPUT_DIR=""
ALLOW_DIRTY=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version|-Version)
      VERSION="${2:-}"
      shift 2
      ;;
    --runtime|-Runtime)
      RUNTIME="${2:-}"
      shift 2
      ;;
    --output|-OutputDirectory)
      OUTPUT_DIR="${2:-}"
      shift 2
      ;;
    --allow-dirty|-AllowDirty)
      ALLOW_DIRTY=1
      shift
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 1
      ;;
  esac
done

if [[ ! "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  echo "Supply --version MAJOR.MINOR.PATCH." >&2
  exit 1
fi

if [[ -z "$RUNTIME" ]]; then
  case "$(uname -m)" in
    aarch64|arm64) RUNTIME="linux-arm64" ;;
    x86_64) RUNTIME="linux-x64" ;;
    *)
      echo "Unsupported host architecture; specify --runtime linux-x64 or linux-arm64." >&2
      exit 1
      ;;
  esac
fi

case "$RUNTIME" in
  linux-x64) DEB_ARCH="amd64" ;;
  linux-arm64) DEB_ARCH="arm64" ;;
  *)
    echo "Runtime must be linux-x64 or linux-arm64." >&2
    exit 1
    ;;
esac

if [[ "$(uname -s)" != "Linux" ]]; then
  echo "Build Linux release packages on a Linux host." >&2
  exit 1
fi

if ! command -v dpkg-deb >/dev/null 2>&1; then
  echo "dpkg-deb is required to build the Debian package." >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$REPO_ROOT"

DIRTY_STATUS="$(git status --porcelain)"
IS_DIRTY=false
if [[ -n "$DIRTY_STATUS" ]]; then
  IS_DIRTY=true
  if [[ "$ALLOW_DIRTY" -ne 1 ]]; then
    echo "Release builds require a clean checkout." >&2
    exit 1
  fi
fi

COMMIT="$(git rev-parse HEAD)"
SDK="$(dotnet --version | tr -d '\r')"

if [[ -z "$OUTPUT_DIR" ]]; then
  OUTPUT_DIR="$REPO_ROOT/artifacts/release-$VERSION-$RUNTIME"
fi
OUTPUT_ABS="$(python3 -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$OUTPUT_DIR")"
if [[ -e "$OUTPUT_ABS" ]]; then
  echo "Choose a new release output directory: $OUTPUT_ABS" >&2
  exit 1
fi

mkdir -p "$OUTPUT_ABS/payload" "$OUTPUT_ABS/deb" "$OUTPUT_ABS/dist"
PAYLOAD_DIR="$OUTPUT_ABS/payload"
DEB_ROOT="$OUTPUT_ABS/deb"
RELEASE_DIR="$OUTPUT_ABS/dist"

dotnet restore DriveMover.sln --locked-mode

dotnet publish src/DriveMover.Desktop/DriveMover.Desktop.csproj \
  --configuration Release \
  --runtime "$RUNTIME" \
  --self-contained true \
  --no-restore \
  -o "$PAYLOAD_DIR/desktop" \
  "-p:Version=$VERSION" \
  -p:ContinuousIntegrationBuild=true \
  -p:DebugType=None \
  -p:DebugSymbols=false

dotnet publish src/DriveMover.Cli/DriveMover.Cli.csproj \
  --configuration Release \
  --runtime "$RUNTIME" \
  --self-contained true \
  --no-restore \
  -o "$PAYLOAD_DIR/cli" \
  "-p:Version=$VERSION" \
  -p:ContinuousIntegrationBuild=true \
  -p:DebugType=None \
  -p:DebugSymbols=false

chmod 0755 "$PAYLOAD_DIR/desktop/DriveMover.Desktop" "$PAYLOAD_DIR/cli/DriveMover.Cli"

cp README.md docs/direct-cloud.md docs/worker-queue.md docs/release.md docs/mcp.md "$PAYLOAD_DIR/"
cp packaging/linux/drivemover.desktop "$PAYLOAD_DIR/"
cp packaging/linux/drivemover.svg "$PAYLOAD_DIR/"

python3 - "$REPO_ROOT" "$PAYLOAD_DIR" "$PAYLOAD_DIR/licenses" "$RUNTIME" <<'PY'
import json, os, pathlib, re, shutil, sys, xml.etree.ElementTree as ET

repo = pathlib.Path(sys.argv[1])
publish_dir = pathlib.Path(sys.argv[2])
licenses_dir = pathlib.Path(sys.argv[3])
runtime = sys.argv[4]

licenses_dir.mkdir(parents=True, exist_ok=True)
shutil.copy2(repo / "LICENSE", licenses_dir / "DriveMover-LICENSE.txt")
shutil.copy2(repo / "src/DriveMover.Desktop/Assets/Fonts/OFL.txt", licenses_dir / "OxygenMono-OFL.txt")
shutil.copytree(repo / "packaging/licenses", licenses_dir / "upstream")

notice_re = re.compile(r"^(license|licence|copying|notice|third.party)", re.IGNORECASE)
seen = set()
rows = []

def resolve_case_insensitive(base: pathlib.Path, rel: str):
    parts = [p for p in rel.replace("\\", "/").split("/") if p and p != "."]
    cur = base
    for part in parts:
        exact = cur / part
        if exact.exists():
            cur = exact
            continue
        matches = [child for child in cur.iterdir() if child.name.lower() == part.lower()] if cur.is_dir() else []
        if not matches:
            return None
        cur = matches[0]
    real_base = os.path.realpath(base)
    real_cur = os.path.realpath(cur)
    if not real_cur.startswith(real_base + os.sep):
        raise RuntimeError(f"Invalid license path in package: {rel}")
    return cur if cur.is_file() else None

for entry in ("Desktop", "Cli"):
    assets_path = repo / f"src/DriveMover.{entry}/obj/project.assets.json"
    assets = json.loads(assets_path.read_text(encoding="utf-8"))
    pkg_folders = [pathlib.Path(p) for p in assets.get("packageFolders", {}).keys()]
    for key, val in assets.get("libraries", {}).items():
        if val.get("type") != "package":
            continue
        norm_key = key.lower()
        if norm_key in seen:
            continue
        seen.add(norm_key)
        pkg_dir = None
        for root in pkg_folders:
            cand = root / val["path"]
            if cand.is_dir():
                pkg_dir = cand
                break
        if pkg_dir is None:
            raise RuntimeError(f"Package metadata missing: {key}")
        dest = licenses_dir / key.replace("/", "-")
        dest.mkdir(parents=True, exist_ok=True)
        nuspecs = sorted([f for f in pkg_dir.iterdir() if f.is_file() and f.name.lower().endswith(".nuspec")])
        if not nuspecs:
            raise RuntimeError(f"Package license declaration missing: {key}")
        nuspec = nuspecs[0]
        shutil.copy2(nuspec, dest / nuspec.name)
        tree = ET.parse(nuspec)
        lic_el = tree.find(".//{*}metadata/{*}license")
        url_el = tree.find(".//{*}metadata/{*}licenseUrl")
        lic_text = (lic_el.text or "").strip() if lic_el is not None else ""
        url_text = (url_el.text or "").strip() if url_el is not None else ""
        rows.append(f"{key} | {lic_text} | {url_text}")
        notices = {f.resolve(): f for f in pkg_dir.iterdir() if f.is_file() and notice_re.search(f.name)}
        if lic_el is not None and lic_el.attrib.get("type") == "file" and lic_text:
            lic_file = resolve_case_insensitive(pkg_dir, lic_text)
            if lic_file is None:
                raise RuntimeError(f"Declared license file missing for {key}: {lic_text}")
            notices[lic_file.resolve()] = lic_file
        for _, notice in sorted(notices.items(), key=lambda item: str(item[0])):
            shutil.copy2(notice, dest / notice.name)

for entry in ("desktop", "cli"):
    entry_out = publish_dir / entry
    for item in sorted(entry_out.iterdir()):
        if item.is_file() and notice_re.search(item.name):
            shutil.copy2(item, licenses_dir / f"{entry}-{item.name}")

desktop_assets = json.loads((repo / "src/DriveMover.Desktop/obj/project.assets.json").read_text(encoding="utf-8"))
runtime_pack = f"microsoft.netcore.app.runtime.{runtime}".lower()
downloads = desktop_assets["project"]["frameworks"]["net10.0"].get("downloadDependencies", [])
runtime_ver = None
for dep in downloads:
    if dep.get("name", "").lower() == runtime_pack:
        m = re.match(r"^\[([^,]+),", dep.get("version", ""))
        if m:
            runtime_ver = m.group(1)
            break
if not runtime_ver:
    raise RuntimeError(f"Runtime version missing from restore metadata for {runtime_pack}.")

for folder in desktop_assets.get("packageFolders", {}).keys():
    rt_root = pathlib.Path(folder) / runtime_pack / runtime_ver
    if rt_root.is_dir():
        for item in sorted(rt_root.iterdir()):
            if item.is_file() and notice_re.search(item.name):
                shutil.copy2(item, licenses_dir / f"dotnet-{item.name}")
        break

deps_lines = ["Package | License declaration | License URL"] + sorted(rows)
(licenses_dir / "DEPENDENCIES.txt").write_text("\n".join(deps_lines) + "\n", encoding="utf-8", newline="\n")
(licenses_dir / "Rclone.txt").write_text(
    "Rclone v1.76.1 (MIT) is provisioned separately. https://github.com/rclone/rclone/blob/v1.76.1/COPYING\n",
    encoding="utf-8",
    newline="\n",
)
PY

DPKG_VERSION="$(dpkg-deb --version | head -n 1 | tr -d '\r')"
python3 - "$PAYLOAD_DIR/BUILD-INFO.json" "$RELEASE_DIR/DriveMover-$VERSION-$RUNTIME-build.json" \
  "$VERSION" "$RUNTIME" "$DEB_ARCH" "$COMMIT" "$SDK" "$DPKG_VERSION" "$IS_DIRTY" <<'PY'
import json, pathlib, shutil, sys
payload_info = pathlib.Path(sys.argv[1])
release_info = pathlib.Path(sys.argv[2])
data = {
    "version": sys.argv[3],
    "runtime": sys.argv[4],
    "debArchitecture": sys.argv[5],
    "sourceCommit": sys.argv[6],
    "sdk": sys.argv[7],
    "dpkgDeb": sys.argv[8],
    "rclone": "v1.76.1",
    "selfContained": True,
    "dirtySource": sys.argv[9].lower() == "true",
}
payload = json.dumps(data, indent=2) + "\n"
payload_info.write_text(payload, encoding="utf-8", newline="\n")
shutil.copy2(payload_info, release_info)
PY

PORTABLE_TAR="$RELEASE_DIR/DriveMover-$VERSION-$RUNTIME-portable.tar.gz"
python3 - "$PAYLOAD_DIR" "$PORTABLE_TAR" <<'PY'
import gzip, os, pathlib, stat, sys, tarfile

payload_dir = pathlib.Path(sys.argv[1])
tar_path = pathlib.Path(sys.argv[2])
fixed_mtime = 1577836800  # 2020-01-01T00:00:00Z

files = [p for p in payload_dir.rglob("*") if p.is_file() or p.is_symlink()]
files.sort(key=lambda p: p.relative_to(payload_dir).as_posix())

with open(tar_path, "wb") as raw_out:
    with gzip.GzipFile(filename="", mode="wb", fileobj=raw_out, mtime=0) as gz_out:
        with tarfile.open(mode="w", fileobj=gz_out, format=tarfile.PAX_FORMAT) as tf:
            for item in files:
                rel = item.relative_to(payload_dir).as_posix()
                st = os.lstat(item)
                info = tarfile.TarInfo(name=rel)
                info.mtime = fixed_mtime
                info.uid = 0
                info.gid = 0
                info.uname = ""
                info.gname = ""
                if stat.S_ISLNK(st.st_mode):
                    info.type = tarfile.SYMTYPE
                    info.linkname = os.readlink(item)
                    info.mode = 0o777
                    tf.addfile(info)
                elif stat.S_ISREG(st.st_mode):
                    info.type = tarfile.REGTYPE
                    info.size = st.st_size
                    info.mode = 0o755 if (st.st_mode & 0o111) else 0o644
                    with open(item, "rb") as fh:
                        tf.addfile(info, fh)
PY

mkdir -p "$DEB_ROOT/DEBIAN" \
         "$DEB_ROOT/opt/drivemover" \
         "$DEB_ROOT/usr/bin" \
         "$DEB_ROOT/usr/share/applications" \
         "$DEB_ROOT/usr/share/icons/hicolor/scalable/apps" \
         "$DEB_ROOT/usr/share/doc/drivemover"

cp -R "$PAYLOAD_DIR/." "$DEB_ROOT/opt/drivemover/"
cp "$REPO_ROOT/packaging/linux/drivemover.desktop" "$DEB_ROOT/usr/share/applications/drivemover.desktop"
cp "$REPO_ROOT/packaging/linux/drivemover.svg" "$DEB_ROOT/usr/share/icons/hicolor/scalable/apps/drivemover.svg"
cp "$REPO_ROOT/LICENSE" "$DEB_ROOT/usr/share/doc/drivemover/copyright"
ln -s /opt/drivemover/cli/DriveMover.Cli "$DEB_ROOT/usr/bin/drivemover"
ln -s /opt/drivemover/desktop/DriveMover.Desktop "$DEB_ROOT/usr/bin/drivemover-desktop"

find "$DEB_ROOT" -type d -exec chmod 0755 {} +
find "$DEB_ROOT" -type f -exec chmod 0644 {} +
chmod 0755 "$DEB_ROOT/opt/drivemover/desktop/DriveMover.Desktop" "$DEB_ROOT/opt/drivemover/cli/DriveMover.Cli"
if [[ -f "$DEB_ROOT/opt/drivemover/desktop/createdump" ]]; then
  chmod 0755 "$DEB_ROOT/opt/drivemover/desktop/createdump"
fi
if [[ -f "$DEB_ROOT/opt/drivemover/cli/createdump" ]]; then
  chmod 0755 "$DEB_ROOT/opt/drivemover/cli/createdump"
fi

INSTALLED_KB="$(du -sk "$DEB_ROOT/opt" "$DEB_ROOT/usr" | awk '{sum += $1} END {print sum}')"
cat > "$DEB_ROOT/DEBIAN/control" <<EOF
Package: drivemover
Version: $VERSION
Section: utils
Priority: optional
Architecture: $DEB_ARCH
Installed-Size: $INSTALLED_KB
Maintainer: DriveMover contributors <https://github.com/NewWaveOwl/DriveMover>
Homepage: https://github.com/NewWaveOwl/DriveMover
Depends: libc6, libgcc-s1, libstdc++6, zlib1g
Recommends: libfontconfig1, libx11-6, libice6, libsm6, libsecret-tools, xdg-utils
Description: Local-first cloud and filesystem migration tool
 DriveMover copies and verifies files across local drives, mounted cloud
 folders, and direct cloud connections with user-controlled memory limits,
 durable background worker history, and scoped local MCP agent integration.
EOF
chmod 0644 "$DEB_ROOT/DEBIAN/control"

DEB_PATH="$RELEASE_DIR/DriveMover-$VERSION-$RUNTIME.deb"
dpkg-deb --root-owner-group -Zxz --build "$DEB_ROOT" "$DEB_PATH" >/dev/null

python3 - "$RELEASE_DIR" "DriveMover-$VERSION-$RUNTIME-SHA256SUMS.txt" <<'PY'
import hashlib, pathlib, sys
release_dir = pathlib.Path(sys.argv[1])
sums_name = sys.argv[2]
lines = []
for item in sorted(release_dir.iterdir(), key=lambda p: p.name):
    if not item.is_file() or item.name == sums_name:
        continue
    digest = hashlib.sha256(item.read_bytes()).hexdigest().lower()
    lines.append(f"{digest}  {item.name}")
(release_dir / sums_name).write_text("\n".join(lines) + "\n", encoding="ascii", newline="\n")
PY

echo "Release artifacts: $RELEASE_DIR"
