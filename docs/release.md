# Release packages and installation

Download the release package for your operating system and CPU architecture (`x64` or `arm64`) from the project's Releases page. Every package bundles the self-contained .NET 10 runtime, Avalonia desktop dependencies, CLI/MCP server, third-party license notices, and Oxygen Mono font. Direct cloud support installs the checksum-pinned Rclone v1.76.1 binary from the official distribution when requested.

Desktop, CLI, and installed or portable copies share the current user's local state directory by default (`%LOCALAPPDATA%\DriveMover` on Windows, `~/Library/Application Support/DriveMover` or `~/.local/share/DriveMover` via `.NET` `SpecialFolder.LocalApplicationData` on macOS and Linux). Set `DRIVEMOVER_STATE_DIR` to use an isolated state directory. Complete or pause transfers, stop the idle background worker (`DriveMover.Cli worker stop`), and exit Desktop before upgrading or removing binaries. Uninstalling removes application binaries while preserving local job history and connections; use Connections to disconnect cloud accounts first if desired.

The bundled CLI hosts the local MCP server on every platform. Configure a profile from Desktop (**Settings → Manage agent integration**) or follow the [MCP agent guide](mcp.md).

## Windows (`win-x64`, `win-arm64`)

- **Portable ZIP** (`DriveMover-<version>-<runtime>-portable.zip`): extract into a new folder, launch `desktop/DriveMover.Desktop.exe`, and run `cli/DriveMover.Cli.exe` from a terminal. No administrator privileges are required.
- **Per-user installer** (`DriveMover-<version>-<runtime>-setup.exe`): installs under `%LOCALAPPDATA%\Programs\DriveMover`, creates a Start menu shortcut, and registers a per-user uninstaller.
- **Credential protection**: the dedicated `rclone.conf` is encrypted automatically with a random key protected by Windows DPAPI (`CurrentUser`).
- **Build and test locally** (Windows + .NET 10 SDK + PowerShell 7):

```powershell
./scripts/Build-WindowsRelease.ps1 -Version 0.1.0 -Runtime win-x64 -InstallCompiler
./scripts/Test-WindowsRelease.ps1 -ReleaseDirectory artifacts/release-0.1.0-win-x64/dist
```

## macOS (`osx-arm64`, `osx-x64`)

- **Disk image** (`DriveMover-<version>-<runtime>.dmg`) or **tarball** (`DriveMover-<version>-<runtime>.tar.gz`): open the DMG and drag `DriveMover.app` to `/Applications` (or extract the `.tar.gz`). The bundled CLI is located inside the application bundle at `DriveMover.app/Contents/Helpers/cli/DriveMover.Cli`. Requires macOS 12 Monterey or newer.
- **Drive discovery**: discovers Finder-mounted volumes under `/Volumes` (excluding the boot-root `/` alias and hidden system mounts), iCloud Drive (`~/Library/Mobile Documents/com~apple~CloudDocs`), Apple File Provider cloud folders under `~/Library/CloudStorage/*` (Google Drive, OneDrive, Dropbox, Box, Yandex Disk, Nextcloud), and `~/Dropbox` / `~/.dropbox/info.json`.
- **Credential protection**: stores the randomly generated Rclone configuration key in the user's macOS Keychain (`DriveMover.RcloneConfig`) via `/usr/bin/security`. For headless SSH or CI environments without an unlocked login Keychain, set `DRIVEMOVER_CREDENTIAL_PASSPHRASE` to protect the key in a `0600` PBKDF2-SHA256 + AES-256-GCM envelope (`rclone-password.enc`).
- **Signing and notarization**: default CI and community builds are unsigned unless Apple signing credentials are provided. Unsigned downloads blocked by Gatekeeper require right-clicking `DriveMover.app` → **Open** or clearing quarantine after verifying `SHA256SUMS.txt` (`xattr -dr com.apple.quarantine /Applications/DriveMover.app`). To produce a Developer ID signed and notarized release on macOS, supply `MACOS_SIGN_IDENTITY` (and optionally `MACOS_NOTARY_PROFILE` or `MACOS_NOTARY_APPLE_ID` / `MACOS_NOTARY_TEAM_ID` / `MACOS_NOTARY_PASSWORD`) when running `Build-MacRelease.sh`.
- **Build and test locally** (macOS + .NET 10 SDK + Xcode Command Line Tools):

```bash
./scripts/Build-MacRelease.sh --version 0.1.0 --runtime osx-arm64
./scripts/Test-MacRelease.sh --release-dir artifacts/release-0.1.0-osx-arm64/dist
```

## Linux (`linux-x64`, `linux-arm64`)

- **Portable archive** (`DriveMover-<version>-<runtime>-portable.tar.gz`): extract into a new folder, run `desktop/DriveMover.Desktop` in an X11/Wayland session, and run `cli/DriveMover.Cli` from a terminal.
- **Debian/Ubuntu package** (`DriveMover-<version>-<runtime>.deb`): install with `sudo apt install ./DriveMover-<version>-<runtime>.deb` (or `sudo dpkg -i`). Installs self-contained binaries under `/opt/drivemover`, symlinks `/usr/bin/drivemover` (CLI) and `/usr/bin/drivemover-desktop`, and registers `/usr/share/applications/drivemover.desktop`. Recommends `libfontconfig1`, `libx11-6`, `libsecret-tools`, and `xdg-utils`.
- **Drive discovery**: inspects `/proc/self/mountinfo` (including octal-escaped mount paths) for removable and user media under `/media`, `/run/media`, and `/mnt`, GVFS mounts under `/run/user/<uid>/gvfs` (including GNOME Online Accounts `google-drive:` and `onedrive:` shares), `rclone`/FUSE/CIFS/NFS mounts, XDG `XDG_DOCUMENTS_DIR` (`~/.config/user-dirs.dirs`), and `~/.dropbox/info.json`, while excluding pseudo filesystems, `/snap`, `/boot`, and system roots.
- **Credential protection**: stores the Rclone configuration key in the Freedesktop Secret Service keyring (GNOME Keyring / KWallet) via `secret-tool` (`libsecret-tools`). On headless servers, containers, or sessions without an unlocked Secret Service daemon, set `DRIVEMOVER_CREDENTIAL_PASSPHRASE` to use the local `0600` AES-256-GCM key envelope (`rclone-password.enc`).
- **Build and test locally** (Linux with `dpkg-deb` + `python3` + .NET 10 SDK):

```bash
./scripts/Build-LinuxRelease.sh --version 0.1.0 --runtime linux-x64
./scripts/Test-LinuxRelease.sh --release-dir artifacts/release-0.1.0-linux-x64/dist
```

## Release automation and limitations

Pull requests build, package, and smoke-test Windows, Linux, and macOS artifacts. Pushing a `vMAJOR.MINOR.PATCH` tag builds `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, and `osx-arm64` packages from the locked NuGet dependency graph, verifies every `*-SHA256SUMS.txt` manifest, generates GitHub build provenance attestations (`gh attestation verify FILE --repo NewWaveOwl/DriveMover`), and creates a draft GitHub Release for human review.

Current limitations:

- Default release artifacts are unsigned at the Authenticode (Windows) and Apple Developer ID / notarization (macOS) layers until organization signing certificates are configured in release secrets; Windows SmartScreen and macOS Gatekeeper may display unknown-publisher warnings.
- Cross-compiled `win-arm64`, `linux-arm64`, and `osx-x64` packages are structurally verified in CI, while full native binary execution smoke tests run on the runner's native architecture (`win-x64`, `linux-x64`, `osx-arm64`). Validate cross-architecture binaries on matching target hardware before publishing a release.
- Native engine copies over OS-mounted cloud folders (Finder File Provider, GVFS, FUSE, or desktop sync clients) verify filesystem bytes locally; independent cloud upload completion and provider quota remain subject to the provider client, whereas direct `rclone://` routes verify provider hashes directly.
