# DriveMover

DriveMover is an open-source, local-first cloud and filesystem migration tool with a C# CLI and an Avalonia desktop interface. It is designed to support a native filesystem engine and a direct-cloud Rclone engine, with user-controlled memory usage and safe verification.

## Current foundation

- Light Command Center desktop UI using the Figma palette and Oxygen Mono.
- Local/mounted drive discovery, local folder connection and a basic folder inspector.
- Native verified file and folder copying with a bounded RAM buffer.
- In-session progress, pause/retry and history; CLI for native copy and drive discovery.
- SHA-256 verification, preservation of original files, and refusal to overwrite a different existing destination file.

The Rclone/direct-cloud integration, OAuth authorization, durable background worker, SQLite history, complete Explorer, scheduling and installer are tracked on the roadmap. The current native engine operates on visible filesystem paths. Provider clients may cache data on disk, and online-only placeholder files are reported rather than silently skipped. This foundation does not implement cloud deletion or a cross-session resume service.

## Run locally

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
dotnet run --project src/DriveMover.Cli -- copy ./source ./destination 64
```

Create the destination folder first. The native engine copies directory contents into it, retains source files, checks content, and refuses conflicting destination files.

## Project links

- [GitHub Project board](https://github.com/users/NewWaveOwl/projects/6)
- [Figma design concepts](https://www.figma.com/design/G42vxoBfoe7dYPscjGQJe2/DriveMover?node-id=1-2)
- [Architecture](docs/architecture.md)
- [Contributing](CONTRIBUTING.md)
- [Security](SECURITY.md)

DriveMover uses the MIT license. The bundled Oxygen Mono font has its own SIL Open Font License in the font assets directory.
