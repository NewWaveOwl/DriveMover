#!/usr/bin/env bash
set -euo pipefail

VERSION=""
RUNTIME=""
OUTPUT_DIR=""
ALLOW_DIRTY=0
SKIP_DMG=0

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
    --skip-dmg)
      SKIP_DMG=1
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
    arm64|aarch64) RUNTIME="osx-arm64" ;;
    x86_64) RUNTIME="osx-x64" ;;
    *)
      echo "Unsupported host architecture; specify --runtime osx-x64 or osx-arm64." >&2
      exit 1
      ;;
  esac
fi

if [[ "$RUNTIME" != "osx-x64" && "$RUNTIME" != "osx-arm64" ]]; then
  echo "Runtime must be osx-x64 or osx-arm64." >&2
  exit 1
fi

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "Build macOS release artifacts on a macOS host." >&2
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

mkdir -p "$OUTPUT_ABS/publish" "$OUTPUT_ABS/bundle" "$OUTPUT_ABS/dist"
PUBLISH_DIR="$OUTPUT_ABS/publish"
BUNDLE_ROOT="$OUTPUT_ABS/bundle"
RELEASE_DIR="$OUTPUT_ABS/dist"
APP_BUNDLE="$BUNDLE_ROOT/DriveMover.app"
CONTENTS_DIR="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
CLI_HELPER_DIR="$CONTENTS_DIR/Helpers/cli"
RESOURCES_DIR="$CONTENTS_DIR/Resources"

mkdir -p "$MACOS_DIR" "$CLI_HELPER_DIR" "$RESOURCES_DIR"

dotnet restore DriveMover.sln --locked-mode

dotnet publish src/DriveMover.Desktop/DriveMover.Desktop.csproj \
  --configuration Release \
  --runtime "$RUNTIME" \
  --self-contained true \
  --no-restore \
  -o "$PUBLISH_DIR/desktop" \
  "-p:Version=$VERSION" \
  -p:ContinuousIntegrationBuild=true \
  -p:DebugType=None \
  -p:DebugSymbols=false

dotnet publish src/DriveMover.Cli/DriveMover.Cli.csproj \
  --configuration Release \
  --runtime "$RUNTIME" \
  --self-contained true \
  --no-restore \
  -o "$PUBLISH_DIR/cli" \
  "-p:Version=$VERSION" \
  -p:ContinuousIntegrationBuild=true \
  -p:DebugType=None \
  -p:DebugSymbols=false

cp -R "$PUBLISH_DIR/desktop/." "$MACOS_DIR/"
cp -R "$PUBLISH_DIR/cli/." "$CLI_HELPER_DIR/"
chmod 0755 "$MACOS_DIR/DriveMover.Desktop" "$CLI_HELPER_DIR/DriveMover.Cli"

python3 - "$REPO_ROOT/packaging/macos/Info.plist" "$CONTENTS_DIR/Info.plist" "$VERSION" <<'PY'
import pathlib, sys
template = pathlib.Path(sys.argv[1]).read_text(encoding="utf-8")
rendered = template.replace("@APP_VERSION@", sys.argv[3])
pathlib.Path(sys.argv[2]).write_text(rendered, encoding="utf-8", newline="\n")
PY
printf 'APPL????' > "$CONTENTS_DIR/PkgInfo"
plutil -lint "$CONTENTS_DIR/Info.plist" >/dev/null

cp README.md docs/direct-cloud.md docs/worker-queue.md docs/release.md docs/mcp.md "$RESOURCES_DIR/"

python3 - "$REPO_ROOT" "$PUBLISH_DIR" "$RESOURCES_DIR/licenses" "$RUNTIME" <<'PY'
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

SIGNED=false
NOTARIZED=false
SIGN_IDENTITY="${MACOS_SIGN_IDENTITY:-}"
ENTITLEMENTS_PATH="${MACOS_ENTITLEMENTS_PATH:-$REPO_ROOT/packaging/macos/entitlements.plist}"

write_metadata() {
  python3 - "$RESOURCES_DIR/BUILD-INFO.json" "$RELEASE_DIR/DriveMover-$VERSION-$RUNTIME-build.json" \
    "$VERSION" "$RUNTIME" "$COMMIT" "$SDK" "$IS_DIRTY" "$SIGNED" "$NOTARIZED" <<'PY'
import json, pathlib, shutil, sys
bundle_info = pathlib.Path(sys.argv[1])
release_info = pathlib.Path(sys.argv[2])
data = {
    "version": sys.argv[3],
    "runtime": sys.argv[4],
    "sourceCommit": sys.argv[5],
    "sdk": sys.argv[6],
    "rclone": "v1.76.1",
    "selfContained": True,
    "dirtySource": sys.argv[7].lower() == "true",
    "signed": sys.argv[8].lower() == "true",
    "notarized": sys.argv[9].lower() == "true",
}
payload = json.dumps(data, indent=2) + "\n"
bundle_info.write_text(payload, encoding="utf-8", newline="\n")
shutil.copy2(bundle_info, release_info)
PY
}

notarize_target() {
  local target_path="$1"
  if [[ -n "${MACOS_NOTARY_PROFILE:-}" ]]; then
    xcrun notarytool submit "$target_path" --keychain-profile "$MACOS_NOTARY_PROFILE" --wait
    return 0
  elif [[ -n "${MACOS_NOTARY_APPLE_ID:-}" && -n "${MACOS_NOTARY_TEAM_ID:-}" && -n "${MACOS_NOTARY_PASSWORD:-}" ]]; then
    xcrun notarytool submit "$target_path" \
      --apple-id "$MACOS_NOTARY_APPLE_ID" \
      --team-id "$MACOS_NOTARY_TEAM_ID" \
      --password "$MACOS_NOTARY_PASSWORD" \
      --wait
    return 0
  fi
  return 1
}

if [[ -n "$SIGN_IDENTITY" ]]; then
  SIGNED=true
  if [[ -n "${MACOS_NOTARY_PROFILE:-}" || ( -n "${MACOS_NOTARY_APPLE_ID:-}" && -n "${MACOS_NOTARY_TEAM_ID:-}" && -n "${MACOS_NOTARY_PASSWORD:-}" ) ]]; then
    NOTARIZED=true
  fi
fi

write_metadata

if [[ -n "$SIGN_IDENTITY" ]]; then
  while IFS= read -r -d '' candidate; do
    if [[ "$candidate" == "$MACOS_DIR/DriveMover.Desktop" || "$candidate" == "$CLI_HELPER_DIR/DriveMover.Cli" ]]; then
      continue
    fi
    if file -b "$candidate" | grep -q "Mach-O"; then
      codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$candidate"
    fi
  done < <(find "$CONTENTS_DIR" -type f -print0 | sort -z)

  codesign --force --options runtime --timestamp --entitlements "$ENTITLEMENTS_PATH" \
    --sign "$SIGN_IDENTITY" "$CLI_HELPER_DIR/DriveMover.Cli"
  codesign --force --options runtime --timestamp --entitlements "$ENTITLEMENTS_PATH" \
    --sign "$SIGN_IDENTITY" "$MACOS_DIR/DriveMover.Desktop"
  codesign --force --options runtime --timestamp --entitlements "$ENTITLEMENTS_PATH" \
    --sign "$SIGN_IDENTITY" "$APP_BUNDLE"
  codesign --verify --deep --strict --verbose=2 "$APP_BUNDLE"

  if [[ "$NOTARIZED" == "true" ]]; then
    NOTARY_ZIP="$OUTPUT_ABS/DriveMover-notary.zip"
    ditto -c -k --sequesterRsrc --keepParent "$APP_BUNDLE" "$NOTARY_ZIP"
    notarize_target "$NOTARY_ZIP"
    xcrun stapler staple "$APP_BUNDLE"
    xcrun stapler validate "$APP_BUNDLE"
    rm -f "$NOTARY_ZIP"
  fi
fi

TAR_PATH="$RELEASE_DIR/DriveMover-$VERSION-$RUNTIME.tar.gz"
python3 - "$BUNDLE_ROOT" "$TAR_PATH" <<'PY'
import gzip, os, pathlib, stat, sys, tarfile

bundle_root = pathlib.Path(sys.argv[1])
tar_path = pathlib.Path(sys.argv[2])
fixed_mtime = 1577836800  # 2020-01-01T00:00:00Z

entries = []
for root, dirs, files in os.walk(bundle_root, followlinks=False):
    dirs.sort()
    files.sort()
    root_path = pathlib.Path(root)
    for d in dirs:
        p = root_path / d
        if p.is_symlink():
            entries.append(p)
    for f in files:
        entries.append(root_path / f)

entries.sort(key=lambda p: p.relative_to(bundle_root).as_posix())

with open(tar_path, "wb") as raw_out:
    with gzip.GzipFile(filename="", mode="wb", fileobj=raw_out, mtime=0) as gz_out:
        with tarfile.open(mode="w", fileobj=gz_out, format=tarfile.PAX_FORMAT) as tf:
            for item in entries:
                rel = item.relative_to(bundle_root).as_posix()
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

if [[ "$SKIP_DMG" -eq 0 ]]; then
  DMG_STAGE="$OUTPUT_ABS/dmg-stage"
  mkdir -p "$DMG_STAGE"
  cp -R "$APP_BUNDLE" "$DMG_STAGE/DriveMover.app"
  ln -s /Applications "$DMG_STAGE/Applications"
  DMG_PATH="$RELEASE_DIR/DriveMover-$VERSION-$RUNTIME.dmg"

  DMG_CREATED=0
  for attempt in 1 2 3; do
    if hdiutil create -volname "DriveMover $VERSION" -srcfolder "$DMG_STAGE" -fs HFS+ -ov -format UDZO "$DMG_PATH"; then
      DMG_CREATED=1
      break
    fi
    sleep 2
  done
  if [[ "$DMG_CREATED" -ne 1 ]]; then
    echo "Failed to create macOS DMG image." >&2
    exit 1
  fi

  if [[ -n "$SIGN_IDENTITY" ]]; then
    codesign --force --timestamp --sign "$SIGN_IDENTITY" "$DMG_PATH"
    if [[ "$NOTARIZED" == "true" ]]; then
      notarize_target "$DMG_PATH"
      xcrun stapler staple "$DMG_PATH"
      xcrun stapler validate "$DMG_PATH"
    fi
  fi
fi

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
