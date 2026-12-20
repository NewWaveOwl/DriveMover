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
- **Application** defines storage discovery, engine selection, reviewed migration plan contracts and shared resource budget validation.
- **Infrastructure** discovers known mounted drives and local folders using provider folder paths and visible filesystem metadata. The explorer uses cancellable directory enumeration, selection estimates and controlled folder creation.
- **Engines.Native** plans and validates recursive selections, filters and collisions, and executes reviewed plans with bounded workers. Copies verify SHA-256 both before and after publication. Identical content is verified and skipped, and replacement requires approval bound to the destination hash.
- **Desktop** implements the Command Center with the Guided Migration light palette, dual-pane explorer, configurable migration setup, preflight review, session progress, pause/retry and guarded optional cleanup.
- **CLI** exposes discovery, dry-run planning and native copy using the same engine and resource validation.

## Planned worker and direct cloud

The worker will own durable jobs, SQLite metadata, a per-user authenticated local IPC boundary and isolated Rclone control. Desktop and CLI will use the same worker to create and manage jobs. Rclone and future direct C# adapters will provide cloud-native access and verification. Mounted filesystem endpoints are treated as local paths even when provider clients sync them.

Engine preference is Automatic, Native or Rclone. The zero-local-file-copy setting excludes mounted filesystem routes. Direct streaming can avoid application-level file staging; the application cannot promise that OS-managed memory paging will never write to physical disk. Unsupported routes fail explicitly.

Move intent creates a regular verified copy and an in-memory set of receipt paths and SHA-256 hashes. Source cleanup is separate and requires explicit destination availability confirmation and typed approval. It rechecks both paths and hashes, renames each source file to an owned same-directory recovery name, rechecks the moved file and destination, then removes that file. On failed validation it attempts to restore the original name. Only verified files are eligible; no source directory is recursively deleted. Interrupted cleanup recovery names are retained when restoring the original would overwrite existing data.

Preflight uses filesystem-reported capacity where available. Dry runs do not mutate destination data. A real transfer probes write access before copying; nested permissions and races can still cause a reported failure. Source and destination paths are checked for overlap and unsupported filesystem aliases. Provider-side quota, synchronization state, ACLs, extended attributes and hard-link relationships are outside native verification. The native adapter preserves file contents, relative layout, empty folders, and file last-write timestamps. It reports unsupported placeholders, links and inaccessible entries instead of silently copying or hydrating them.

See the [project board](https://github.com/users/NewWaveOwl/projects/6) for the phased implementation backlog.
