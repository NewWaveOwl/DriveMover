# Architecture

DriveMover uses a local-first Clean Architecture with an Avalonia MVVM desktop app and C# CLI. The two entry points share migration contracts, engine selection and transfer logic.

```mermaid
flowchart TD
  Desktop[Avalonia desktop] --> App[Application contracts and routing]
  CLI[CLI] --> App
  App --> Domain[Domain models]
  Native[Native filesystem engine] --> App
  Discovery[Platform drive discovery] --> App
  Rclone[Planned Rclone adapter] -.-> App
  Worker[Planned local worker and SQLite] -.-> App
```

## Present implementation

- **Domain** defines requests, endpoints, transfer state, and verification outcomes.
- **Application** defines storage discovery and engine contracts, and selects a compatible engine.
- **Infrastructure** discovers known mounted drives and local folders without reading cloud credentials.
- **Engines.Native** copies visible filesystem entries, preserves source data, and verifies SHA-256 content before publishing the destination file.
- **Desktop** implements the Command Center with the Guided Migration light palette, connection discovery, migration dialog, session progress, and a simple folder inspector.
- **CLI** exposes discovery and native copy.

## Planned worker and direct cloud

The worker will own durable jobs, SQLite metadata, a per-user authenticated local IPC boundary and isolated Rclone control. Desktop and CLI will use the same worker to create and manage jobs. Rclone and future direct C# adapters will provide cloud-native access and verification. Mounted filesystem endpoints are treated as local paths even when provider clients sync them.

Engine preference is Automatic, Native or Rclone. The zero-local-file-copy setting excludes mounted filesystem routes. Direct streaming can avoid application-level file staging; the application cannot promise that OS-managed memory paging will never write to physical disk. Unsupported routes fail explicitly.

A move operation will be a separate cleanup workflow following successful destination verification and explicit source-removal approval. Native mounted-path verification establishes local file equality, not provider-side upload completion.

See the [project board](https://github.com/users/NewWaveOwl/projects/6) for the phased implementation backlog.
