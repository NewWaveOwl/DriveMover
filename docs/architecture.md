# Architecture

DriveMover uses a local-first Clean Architecture with an Avalonia MVVM desktop app and C# CLI. The two entry points share migration contracts, engine selection and transfer logic.

```mermaid
flowchart TD
  Desktop[Avalonia desktop] --> App[Application contracts and routing]
  CLI[CLI] --> App
  App --> Domain[Domain models]
  Native[Native filesystem engine] --> App
  Discovery[Platform drive discovery] --> App
  Desktop --> Worker[Per-user worker and named pipe]
  CLI --> Worker
  Worker --> App
  Worker --> SQLite[(SQLite job metadata)]
  Rclone[Direct-cloud Rclone adapter] --> App
  Rclone --> Providers[Google Drive and Yandex Disk API]
  DirectCloud[Native direct-cloud C# engine] --> App
  DirectCloud --> Providers
```

## Present implementation

- **Domain** defines requests, endpoints, transfer state, and verification outcomes.
- **Application** defines storage discovery, engine selection, reviewed migration plan contracts and shared resource budget validation.
- **Infrastructure** discovers known mounted drives and local folders using provider folder paths and visible filesystem metadata. The explorer uses cancellable directory enumeration, selection estimates and controlled folder creation.
- **Engines.Native** plans and validates recursive selections, filters and collisions, and executes reviewed plans with bounded workers. Copies verify SHA-256 both before and after publication. Identical content is verified and skipped, and replacement requires approval bound to the destination hash.
- **Engines.Cloud** implements a pure .NET direct cloud transport (`EnginePreference.DirectCloud`) and native REST adapters for Google Drive v3 and Yandex Disk v1 using `BoundedBufferPool`, `256 KiB`-aligned resumable uploads with HTTP `308` recovery, staged Yandex create-only moves, incremental SHA-256/MD5/SHA-1 stream verification, and OAuth2 token refresh without spawning child processes during transfer. See [native direct cloud transport](native-cloud.md).
- **Engines.Rclone** provisions a pinned release, manages dedicated cloud connections and streams source bytes through Rclone. Reviewed account/namespace digests bind both endpoints to verified provider identities. Rclone reads use immutable memory-only configurations with verified access tokens and no refresh tokens; provider-specific create-only HTTP publication uses the verified destination token. Bounded chunks, retry and provider-hash verification protect transfers. Worker-owned processes use authenticated loopback RC and crash-recovery records.
- **Infrastructure** also hosts the authenticated per-user pipe, worker election and SQLite job/attempt storage with paginated summary and verification queries. It composes native and direct adapters for both entry points.
- **Desktop** implements the Command Center with the Guided Migration light palette, dual-pane explorer, configurable migration setup, preflight review, shared worker progress, pause/resume and guarded optional cleanup.
- **CLI** exposes discovery, cloud connection management, dry-run planning, worker submission, status and control using the same engine and resource validation.

## Worker and direct cloud

The worker owns durable jobs, SQLite metadata, a per-user authenticated local IPC boundary and isolated Rclone control. Desktop and CLI submit reviewed plans and query shared progress. Rclone provides cloud-native access and hash verification. Mounted filesystem endpoints are treated as local paths even when provider clients sync them. See [direct cloud and worker](direct-cloud.md) for operational instructions and limitations.

The CLI also hosts the official SDK local stdio MCP server. A separate private SQLite store holds disabled-by-default agent profiles, root grants, immutable expiring plans and metadata-only audit records. The worker authorizes agent submissions and controls using the profile and grant revision. Both desktop modes display the same durable agent jobs. See [MCP agent integration](mcp.md) for setup and permission details.

Engine preference is Automatic, Native, Rclone or DirectCloud (`cloud://` routes default to DirectCloud; `rclone://` routes default to Rclone and can opt into DirectCloud). The zero-local-file-copy setting excludes mounted filesystem routes. Direct streaming can avoid application-level file staging; the application cannot promise that OS-managed memory paging will never write to physical disk. Unsupported routes fail explicitly.

Native move intent creates a regular verified copy and a persisted set of receipt paths and SHA-256 hashes. Source cleanup is separate and requires explicit destination availability confirmation and typed approval. It rechecks both paths and hashes, renames each source file to an owned same-directory recovery name, rechecks the moved file and destination, then removes that file. On failed validation it attempts to restore the original name. Only verified files are eligible; no source directory is recursively deleted. Interrupted cleanup recovery names are retained when restoring the original would overwrite existing data.

Preflight uses filesystem-reported capacity where available. Dry runs do not mutate destination data. A real transfer probes write access before copying; nested permissions and races can still cause a reported failure. Source and destination paths are checked for overlap and unsupported filesystem aliases. Provider-side quota, synchronization state, ACLs, extended attributes and hard-link relationships are outside native verification. The native adapter preserves file contents, relative layout, empty folders, and file last-write timestamps. It reports unsupported placeholders, links and inaccessible entries instead of silently copying or hydrating them.

See the [project board](https://github.com/users/NewWaveOwl/projects/6) for the phased implementation backlog.
