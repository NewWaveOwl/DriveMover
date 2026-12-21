# Windows release and installation

Download the ZIP or the per-user installer for your Windows architecture from the project's Releases page. The packages include the .NET runtime, Avalonia dependencies, and Oxygen Mono font. Direct cloud support installs the pinned Rclone release from the official distribution when requested.

- Portable: extract the ZIP into a new folder, start desktop/DriveMover.Desktop.exe, and run cli/DriveMover.Cli.exe from a terminal. No administrator rights are required.
- Installer: run the setup executable. The default application directory is under the current user's LocalAppData Programs directory. The installer creates a Start menu shortcut and an uninstaller.
- The desktop, CLI, and installed or portable application share the current-user state by default. Set DRIVEMOVER_STATE_DIR to a dedicated directory if separate state is desired. Moving the portable binaries does not move cloud authorization or job history.
- The bundled CLI hosts the local MCP server. Set up a profile from either desktop mode using Settings → Manage agent integration, or follow the [MCP agent guide](mcp.md).
- Complete or pause transfers, stop the idle worker, and exit the desktop before replacing binaries or uninstalling. Uninstall removes program files while retaining the local state directory and credentials; use Connections to disconnect authorization. Reinstalling can reuse the saved jobs and connections.

## Build from a clean checkout

Requires Windows and .NET 10 SDK. Run PowerShell 7 from the repository:

    ./scripts/Build-WindowsRelease.ps1 -Version 0.1.0 -Runtime win-x64 -InstallCompiler

Use win-arm64 for ARM64. The script installs the SHA-256-pinned Inno Setup 6.5.3 compiler into the build output, restores locked NuGet dependencies, publishes self-contained desktop and CLI binaries, collects licenses and notices, and generates the installer, deterministic-order portable ZIP, build metadata, and SHA-256 manifest in artifacts. Builds use the same locked dependency graph; native installers can include tool-generated timestamps, so byte-identical output across hosts is not promised.

Test the x64 artifacts using a clean Windows account:

    ./scripts/Test-WindowsRelease.ps1 -ReleaseDirectory artifacts/release-0.1.0-win-x64/dist

The test checks artifact hashes, exercises the portable and installed CLI with synthetic copied files and a local MCP client handshake, and verifies install/uninstall and preservation of the isolated job history. The ARM64 artifact is built separately and requires an ARM64 Windows host for runtime validation.

## Release automation

Pull requests build and check packages. The versioned tag workflow builds and tests x64 and ARM64 artifacts, generates provenance attestations, verifies the checksum manifests, and creates a draft GitHub Release with the artifacts. Review the draft before publishing it. Release builds use the locked NuGet dependency graph and a pinned SDK and action revisions. No personal deployment keys or cloud credentials are needed.

The build metadata identifies the source commit and SDK. Check the SHA-256 manifest before running downloads. GitHub provenance can be verified with gh attestation verify FILE --repo NewWaveOwl/DriveMover. The first release artifacts are unsigned at the Windows code-signing layer; Windows may display an unknown-publisher warning. See SECURITY.md for security reporting.
