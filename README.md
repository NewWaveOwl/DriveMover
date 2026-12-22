# DriveMover

DriveMover is an open-source, local-first cloud and filesystem migration tool with a C# CLI and an Avalonia desktop interface. It is designed to support a native filesystem engine and a direct-cloud Rclone engine, with user-controlled memory usage and safe verification.

## Current migration workspace

- Light Command Center desktop UI using the Figma palette and Oxygen Mono.
- Local and mounted drive discovery, manual folder connections, and a dual-pane explorer with breadcrumbs, selection, search and size estimates.
- Dry-run plans with selected folders, include/exclude filters, file-size and extension filters, conflict counts, capacity estimates and route validation.
- Native file and folder copying with bounded parallel payload buffers and an overall configurable memory budget.
- Shared durable background-worker queue, pause/resume/stop controls, transfer telemetry, reports and SQLite-backed migration history from Desktop and CLI.
- Pinned Rclone direct-cloud transfers between Google Drive and Yandex Disk with browser authorization, quota and provider-hash verification.
- SHA-256 verification before and after publication, default source preservation, and explicit Keep Both or reviewed replacement policies.
- Separate source cleanup for verified move-intent jobs. Cleanup requires independent destination availability confirmation, including cloud sync when applicable, and typing `DELETE`.

The native engine operates on visible filesystem paths. Provider clients may cache data on disk, and links, junctions and offline placeholders block the plan. Zero Local File Copies accepts only supported direct cloud endpoints. Native verification establishes filesystem equality; independent provider upload confirmation is still required when using mounted drives. Native source cleanup removes verified files after explicit confirmation. Direct-cloud migrations currently support copy and preserve original files. Scheduling and distribution installers remain on the roadmap.

## Run locally

For self-contained Windows, macOS and Linux packages, see [Release packages and installation](docs/release.md).

Requirements: .NET 10 SDK and a supported desktop operating system.

```bash
dotnet restore DriveMover.sln
dotnet build DriveMover.sln
dotnet run --project src/DriveMover.Desktop
dotnet test DriveMover.sln
```

For the design fixture (sample data, no cloud calls or transfers):

```bash
dotnet run --project src/DriveMover.Desktop -- --preview
```

Native CLI:

```bash
dotnet run --project src/DriveMover.Cli -- drives
dotnet run --project src/DriveMover.Cli -- plan ./source ./destination --include "*.pdf;*.jpg" --parallel 4 --budget 256
dotnet run --project src/DriveMover.Cli -- copy ./source ./destination 64
dotnet run --project src/DriveMover.Cli -- copy ./source ./destination --buffer 32 --parallel 4 --budget 128 --keep-both
```

Create the destination folder first. Dry runs do not write files or create directories. A real copy tests write access, revalidates the reviewed selection and checks filesystem-reported free space where available. Include/exclude patterns use semicolon-separated wildcards against filenames or slash-separated relative paths. Extensions use semicolon-separated values, and size filters use bytes. Identical content is skipped after verification. `--keep-both` uses a deterministic alternate name, and `--replace-approved` explicitly approves replacement of the exact reviewed destination content. The replaced file is kept as a destination-side backup until the final replacement is verified.

`--move` selects move intent, but copying still preserves originals. In an interactive CLI session source cleanup is offered separately after the copy. It requires confirmation of destination availability and the exact phrase `DELETE`. In non-interactive sessions the original files remain. A failed or interrupted replacement may retain an identifiable `.drivemover-*.backup` recovery file at the destination.

The configured memory budget limits reusable payload buffers. Hashing, metadata, UI, and OS or provider caching consume additional resources. Job plans and verification receipts are persisted locally, with provider credentials kept in the separate private Rclone configuration.

## Direct cloud

Install Rclone and authorize Google Drive or Yandex Disk from the Connections screen or CLI. Use named paths such as `rclone://yd/` and `rclone://gd/YANDEX` in a reviewed migration. See the [direct cloud and worker guide](docs/direct-cloud.md) for the authorization workflow, CLI commands, zero-copy scope and current limitations.

See [worker queue, settings and automation](docs/worker-queue.md) for transfer controls, JSON CLI usage, reports, throttling and the opt-in sandbox test workflow.

Connect compatible local agents through [MCP agent integration](docs/mcp.md). Create a disabled-by-default profile, grant exact read/write roots, review immutable copy plans and monitor agent jobs from Easy or Pro mode.

## Project links

- [GitHub Project board](https://github.com/users/NewWaveOwl/projects/6)
- [Figma design concepts](https://www.figma.com/design/G42vxoBfoe7dYPscjGQJe2/DriveMover?node-id=1-2)
- [User guide: installation, modes, OAuth, limits & verification](docs/user-guide.md)
- [Interruption, crash & failure recovery guide](docs/recovery.md)
- [Architecture](docs/architecture.md)
- [Desktop design system](docs/design.md)
- [Contributing](CONTRIBUTING.md)
- [Security](SECURITY.md)

DriveMover uses the MIT license. The bundled Oxygen Mono font has its own SIL Open Font License in the font assets directory.
