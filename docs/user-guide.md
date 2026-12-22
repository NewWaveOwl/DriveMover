# DriveMover User Guide: Installation, Migration Modes, Limits & Verification

DriveMover is a local-first desktop and CLI tool for copying and migrating files across local drives, OS-mounted cloud folders, and direct cloud storage APIs. No DriveMover account, cloud relay, or telemetry exists: your credentials, migration plans, and SQLite job history stay on your machine.

---

## 1. Installation & Local State

Self-contained release packages bundle the .NET 10 runtime, Avalonia desktop UI, `DriveMover.Cli` (including the local stdio MCP server), license notices, and the Oxygen Mono font. See [Release packages and installation](release.md) for build and checksum verification commands.

| Platform | Package Formats | Default Per-User State Directory | Credential Protection |
| --- | --- | --- | --- |
| **Windows** (`win-x64`, `win-arm64`) | Per-user installer (`*-setup.exe`) or `*-portable.zip` | `%LOCALAPPDATA%\DriveMover` | Windows DPAPI (`CurrentUser`, `rclone-password.dpapi`) |
| **macOS** (`osx-arm64`, `osx-x64`) | `*.dmg` (`DriveMover.app`) or `*.tar.gz` | `~/Library/Application Support/DriveMover` | macOS Keychain (`DriveMover.RcloneConfig`) or `DRIVEMOVER_CREDENTIAL_PASSPHRASE` |
| **Linux** (`linux-x64`, `linux-arm64`) | `*.deb` (`/usr/bin/drivemover`, `/usr/bin/drivemover-desktop`) or `*-portable.tar.gz` | `~/.local/share/DriveMover` | Freedesktop Secret Service (`secret-tool`) or `DRIVEMOVER_CREDENTIAL_PASSPHRASE` |

- **Verify downloads first:** Check every downloaded archive or installer against `*-SHA256SUMS.txt` (and optionally `gh attestation verify <file> --repo NewWaveOwl/DriveMover`).
- **Isolated state:** Desktop and CLI share the same state directory and per-user background worker automatically. Set `DRIVEMOVER_STATE_DIR=/custom/path` when you need a separate profile or clean test environment.
- **Upgrading or uninstalling:** Pause or finish active transfers, run `DriveMover.Cli worker stop`, and close Desktop before replacing binaries. Uninstalling removes application binaries while preserving your SQLite job history and encrypted connections; use **Connections → Manage → Disconnect** first if you want to remove local OAuth tokens.

---

## 2. Choosing a Mode: Easy, Pro, CLI, and MCP

All four entry points talk to the same authenticated per-user background worker and durable SQLite queue, so you can start a migration in **Easy** mode, inspect live telemetry in **Pro** mode, or check status from `DriveMover.Cli`.

| Capability | Easy Mode (Desktop) | Pro Mode (Desktop) | CLI (`DriveMover.Cli`) | MCP Agent (`mcp serve`) |
| --- | --- | --- | --- | --- |
| **Workflow** | Guided 4-step wizard + single progress card | Full Command Center, dual-pane File Explorer, Active Transfers, History & Settings | Scriptable commands, human text or `--json` output | Disabled-by-default agent profiles with scoped root grants |
| **Engine selection** | `Automatic` | `Automatic`, `Native`, `Rclone`, `DirectCloud` | `--engine Automatic\|Native\|Rclone\|DirectCloud` | Follows reviewed plan |
| **RAM buffer & budget** | Fixed safe defaults (`8 MiB` buffer, up to `2` parallel files, `64 MiB` budget) | Configurable `1–256 MiB` buffer, `1–16` parallel, `64–4096 MiB` budget | `--buffer`, `--parallel`, `--budget` (`1–4096 MiB`) | Configurable within granted policy |
| **Conflict policy** | `VerifyOrFail` (never overwrites) | `VerifyOrFail`, `KeepBoth`, `ReplaceApproved` | Default `VerifyOrFail`, `--keep-both`, `--replace-approved` | `VerifyOrFail` (copy-only, never overwrites) |
| **Source cleanup (`Move`)** | Disabled (copy & preserve originals) | Optional separate cleanup after verification + typing `DELETE` | `--move` + interactive post-verify prompt + `DELETE` | Never available to agents |
| **Plan approval** | User clicks **Start verified copy** after review | User clicks **Start verified copy** after dry-run review | `plan` JSON reviewed or `copy` validates before enqueue | Human must click **Approve exact plan** in Desktop |

### Keyboard navigation
Desktop supports full keyboard Tab navigation with high-contrast 2 px `:focus-visible` outlines and shortcuts when focus is outside a text box:
- `Ctrl+N`: New migration
- `Ctrl+1` … `Ctrl+9`: Jump to sidebar workspace sections
- `Ctrl+Shift+E` / `Ctrl+Shift+P`: Switch between Easy and Pro modes
- `F5`: Refresh drives and cloud connections
- `Escape`: Close/cancel active modal dialogs

---

## 3. Engines, RAM Budgets & Disk Behavior

DriveMover never silently switches engines or silently stages file contents on local disk.

```mermaid
flowchart LR
  Req["MigrationRequest"] --> Router["MigrationRouter"]
  Router -->|"Local or OS-mounted folders"| Native["Native Engine (Filesystem)"]
  Router -->|"rclone:// endpoints"| Rclone["Rclone Direct Engine"]
  Router -->|"cloud:// or --engine DirectCloud"| Direct["Native DirectCloud Engine (Pure C# HTTPS)"]
```

### Native filesystem engine (`Native`)
- Operates on local disks, external USB/NVMe drives, SMB/NFS shares, and OS-mounted cloud folders (Windows cloud folders, macOS `~/Library/CloudStorage` & `/Volumes`, Linux `/media`, `/mnt`, GVFS & FUSE).
- **Important mounted-drive caveat:** Sync clients (OneDrive, Google Drive for Desktop, Finder File Provider, Dropbox) may cache hydrated files on your local system drive and upload asynchronously in the background. Symlinks, junctions, device nodes, and unhydrated online-only placeholders are **blocked** during preflight rather than silently followed or hydrated.
- **Optional temporary disk staging:** Disabled by default. For native routes only (and strictly forbidden when **Zero Local File Copies** is enabled), you can opt into an explicit staging folder and byte cap (`--staging-dir <folder> --staging-budget <MiB>`). Staged files live in a private `.drivemover-staging` folder, verify SHA-256, and are purged immediately after each file and during worker startup recovery.

### Direct cloud engines (`Rclone` and `DirectCloud`) & Zero Local File Copies
- Use explicit remote URIs (`rclone://connection/folder` or `cloud://connection/folder`).
- Enabling **Zero Local File Copies** rejects local and OS-mounted paths so payloads stream exclusively in RAM between cloud APIs.
- **How the RAM budget works:**
  - `EffectiveParallelTransfers = min(ParallelTransfers, MemoryBudgetMiB / BufferMiB)`.
  - **Large files:** Stream in `BufferMiB` chunks (`1–256 MiB`). When `2 × BufferMiB × EffectiveParallelTransfers <= MemoryBudgetMiB`, double buffering prefetches chunk `N + 1` while uploading chunk `N`; otherwise single buffering is used.
  - **Small-file RAM pipeline:** Files up to `min(1 MiB, BufferMiB / 4)` stream concurrently through a bounded producer/consumer memory queue (at most 4 small buffers per lane) and verify length + MD5/SHA-256 before publication.
  - **Honest OS boundary:** DriveMover writes only configuration and SQLite metadata locally in zero-copy mode, but cannot prevent the operating system kernel from paging virtual memory to a swap file under system memory pressure.

---

## 4. OAuth, Account Binding & Rate/Bandwidth Limits

### Authorizing cloud accounts
1. **Desktop:** Open **Connections → Connect cloud** (installs the SHA-256-pinned Rclone v1.76.1 binary on first use), choose a connection name (2–64 characters; single-letter names are rejected so they can never be confused with Windows drive letters), choose the provider and access scope, and complete consent in your browser.
2. **CLI:**
   ```bash
   DriveMover.Cli rclone install
   DriveMover.Cli connections connect gd drive drive.file
   DriveMover.Cli connections connect yd yandex
   DriveMover.Cli connections list
   ```
3. **Google Drive scopes:** Prefer the narrowest scope that fits your workflow:
   - `drive.readonly`: Source-only migrations.
   - `drive.file`: Recommended when writing into a new DriveMover-created destination folder.
   - `drive`: Full access when writing into pre-existing user or Shared Drive folders.
4. **Custom OAuth client / imported config:** Rclone's default OAuth client ID is shared across Rclone users and can hit global provider rate limits. For large migrations, configure your own Google/Yandex/OneDrive/Dropbox OAuth client in a dedicated Rclone config and import it via **Connections → Import config** (or `DriveMover.Cli connections import <path>`, supplying `RCLONE_CONFIG_PASS` if encrypted). DriveMover immediately re-encrypts the dedicated configuration under your OS keyring/DPAPI key.

### Account binding digests
Every reviewed direct-cloud plan records a cryptographic SHA-256 digest of both the source and destination account identities (`permissionId` / `uid`), scopes, and root namespaces (including Yandex `app_folder` resource IDs). Normal OAuth access-token refreshes for the **same** account succeed seamlessly mid-transfer; if an external config edit or reconnect switches to a **different** account or root, execution aborts before reading or writing any payload bytes.

### Bandwidth & API rate limits
- **Configured ceilings:** Set `--bwlimit <MiB/s>` (`0–10240`, `0` = unlimited) and `--api-rate <req/s>` (`0–100`, `0` = off) in Settings, Migration setup, or CLI.
- **Live tuning (without restarting or rescanning):**
  - Desktop: **Pro → Active transfers → Details → Apply live**
  - CLI: `DriveMover.Cli tune <job-id> <parallel> <api-rate> auto|fixed`
- **Automatic backoff:** In `auto` mode, HTTP `429` or `503 Retry-After` responses halve active concurrency, honor the provider's retry window, and restore `+1` worker slot after every 8 consecutive verified uploads up to your configured ceiling.
- **Yandex Disk storage restrictions:** If a source Yandex Disk account is over quota (`used_space > total_space`) and rejects REST download links (`403`), DriveMover surfaces the storage restriction banner and falls back to the account-bound Rclone streaming pipe under the same verified token.

---

## 5. Conflict Policies, Verification & Source Cleanup

### Conflict policies
 Dry-run planning (`PlanAsync`) never creates folders or writes files. Existing destination entries are classified before transfer begins:

| Policy | Same Size & Matching Hash | Different Content at Destination |
| --- | --- | --- |
| **`VerifyOrFail`** *(default; required on direct cloud)* | Marked `Identical` and skipped (`0` bytes copied) | Marked `Conflict` — **blocks** plan start until resolved |
| **`KeepBoth`** *(Native engine)* | Marked `Identical` and skipped | Writes to deterministic unused sibling `name (1).ext`, preserving existing file |
| **`ReplaceApproved`** *(Native engine, reviewed plans only)* | Marked `Identical` and skipped | Requires checking **I approve replacing the listed different destination files** (`--replace-approved`). Binds to the exact reviewed `DestinationHash`; keeps `.drivemover-<guid>.backup` until the new file passes post-write SHA-256 verification |

### Verification guarantees
DriveMover distinguishes **Transferred / Sent bytes** (bytes written over a stream, including retries) from **Verified files / Verified bytes**:
- **Native engine:** Computes SHA-256 while streaming from source, verifies the `.drivemover-*.partial` file on disk, verifies source metadata (`Length` and `ModifiedUtc`) did not change during copy, atomically renames/replaces into final position, and re-hashes the final destination file to issue a `VerifiedFile` SHA-256 receipt.
- **Direct cloud (`Rclone` & `DirectCloud`):** Uses create-only publication (reserved Google Drive file IDs via `files.create` and Yandex `.drivemover-*.partial` upload + `overwrite=false` move), checks source digests before committing, and performs an independent post-copy recursive listing comparing file sizes, timestamps, and provider hashes (`sha256`, `sha1`, `md5`, etc.). Any file lacking hash agreement transitions the job to `Unverified` with itemized `VerificationIssues`.
- **Unsupported cloud items:** Provider-native virtual documents without binary byte streams (such as Google Docs/Sheets/Slides `application/vnd.google-apps.*`), duplicate sibling filenames in Google Drive, and unencodable filenames are flagged explicitly as blocking preflight issues rather than skipped silently.

### Guarded move-intent cleanup
Selecting **Move intent** (`--move`) still performs a standard non-destructive copy first. Source files are **never** deleted automatically when copying finishes. Cleanup is a separate step:
1. The job must be in the `Verified` state with recorded SHA-256 `VerifiedFile` receipts (native routes).
2. You must independently confirm destination availability (especially important for mounted cloud folders whose sync client may still be uploading to the cloud) and type the exact uppercase word `DELETE`.
3. For every receipt, DriveMover re-hashes both source and destination against the receipt SHA-256, renames the source file in-place to `.drivemover-<guid>.cleanup`, re-verifies hashes on both the quarantined source and destination, and only then unlinks the quarantined file. Directories are never recursively force-deleted.

For crash, pause, network drop, and leftover-file recovery procedures, see [Migration Recovery & Troubleshooting](recovery.md).
