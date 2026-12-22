# Migration Recovery & Troubleshooting Guide

DriveMover is designed so interruptions — pausing, closing the UI, losing Wi-Fi, hitting cloud rate limits, or losing power — **never delete source files and never overwrite unapproved destination files**. This guide explains what happens during an interruption and how to recover cleanly.

---

## 1. Lifecycle & Automatic Crash Recovery

```mermaid
stateDiagram-v2
    [*] --> Queued: Submit reviewed MigrationPlan
    Queued --> Running: Worker claims slot
    Queued --> Paused: Pause
    Queued --> Stopped: Stop (--yes)
    Running --> Pausing: Pause / Worker shutdown
    Pausing --> Paused: In-flight cancellation complete
    Running --> Stopping: Stop (--yes)
    Stopping --> Stopped: In-flight cancellation complete
    Running --> Verified: Copy + checksum verification pass
    Running --> Unverified: Copy finished with hash/missing issues
    Running --> Blocked: Quota / overdraft / expired OAuth / rate ceiling
    Running --> Failed: I/O, conflict or changed-plan error
    Paused --> Queued: Resume (revalidates & skips Identical files)
    Stopped --> Queued: Retry / Resume
    Failed --> Queued: Retry / Resume
    Blocked --> Queued: Reconnect / free space, then Resume
    Unverified --> Queued: Resume (copy retry) or Verify again (read-only)
```

### Closing Desktop or detaching the CLI
- The per-user background worker runs independently of the Desktop window and CLI session (`Ctrl+C` on an attached `DriveMover.Cli copy` detaches the terminal without cancelling the worker job).
- Reopening Desktop or running `DriveMover.Cli jobs` reconnects to the live worker immediately.

### OS reboot, power loss, or hard crash
On the next worker startup (`WorkerHost.RunAsync`):
1. **Job state recovery:** Any job left in `Running` or `Pausing` is transitioned transactionally in `jobs.sqlite` to `Paused` (`Stopping` becomes `Stopped`). Previously `Queued` jobs remain queued.
2. **Orphan child-process check (`worker-processes`):** Every worker-spawned Rclone process is tracked by PID, start timestamp, and pinned executable path. On startup, DriveMover terminates or quarantines stale records; if an unidentified child process could still be writing, the worker blocks new/resumed transfers with a visible recovery warning while keeping status queries available.
3. **Temporary disk-staging sweep:** Any abandoned `.drivemover-stage-*.tmp` files inside configured `.drivemover-staging` workspaces are purged automatically without touching user files.

---

## 2. Resuming or Retrying After an Interruption

### Standard resume (skips already-verified files)
- **Desktop:** Click **Resume** (or **Retry**) on the job card in Easy or Pro mode.
- **CLI:**
  ```bash
  DriveMover.Cli status <job-id>
  DriveMover.Cli resume <job-id>
  ```
- **What Resume does:** Revalidates source metadata, account bindings, and destination entries against your original reviewed `MigrationPlan`. Destination files that were fully committed before the interruption and match the source checksum are classified as `Identical` and **skipped** (`0` bytes re-copied; no duplicate cloud objects created). Remaining files are copied and verified.

### Retuning buffer size before resuming
If a transfer ran slowly or hit memory contention, pause it (if still running) and resume with a new `1–256 MiB` buffer size within your reviewed RAM budget:
```bash
DriveMover.Cli pause <job-id>
DriveMover.Cli resume <job-id> --buffer 32
```
DriveMover recalculates effective parallelism against the job's payload RAM budget and commits the retuned buffer atomically with the retry.

### Read-only re-verification (`Verify again`)
If a job ended in `Unverified` (for example, due to eventual metadata visibility delay on a cloud provider) or you want to audit a completed migration later without copying any files:
- **Desktop:** Open **Details → Verify again**
- **CLI:** `DriveMover.Cli verify <job-id>`

To copy missing/incomplete files after a read-only check instead of only re-checking hashes, run **Retry copy** (`DriveMover.Cli resume <job-id>`).

---

## 3. Handling Leftover Recovery Artifacts

Because DriveMover writes via temporary/staging names before atomic publication, an abrupt crash or conflict can occasionally leave an identifiable `.drivemover-*` artifact. **Never delete recovery files while a worker job is actively `Running` — confirm the job is `Paused`, `Stopped`, `Failed`, or `Verified` first.**

| Artifact Pattern | Where It Appears | Meaning & Safe Recovery Action |
| --- | --- | --- |
| `.drivemover-<guid>.partial` | Local/mounted destination folder (Native) | Incomplete destination write interrupted by power loss or hard kill (graceful Pause/Stop deletes it automatically). Safe to delete once the worker is idle; **Resume** ignores or recreates a new `.partial` file for the unfinished file. |
| `.drivemover-<guid>.backup` | Local/mounted destination folder (Native `ReplaceApproved`) | Retained intentionally when an approved file replacement was interrupted or detected a concurrent destination change. Compare its SHA-256 against the destination file (`certutil -hashfile <file> SHA256` / `shasum -a 256 <file>`): if the new destination file was not completed, rename `.backup` back to the original filename; if the new file verified, delete `.backup`. |
| `.drivemover-<guid>.cleanup` | Source folder (Native `--move` cleanup) | Retained during post-verification source cleanup if cleanup was interrupted and another process created a new file at the original source path (preventing automatic rollback from overwriting new data). Inspect its contents before deleting or moving it. |
| `.drivemover-stage-<guid>.tmp` | `<StagingDir>/.drivemover-staging/` | Temporary local staging file. Automatically purged when a job finishes, when the worker restarts, or manually via `DriveMover.Cli staging purge`. |
| `rclone://<remote>/<folder>/.drivemover-<guid>.partial` | Yandex Disk destination folder | Cloud-side staging upload interrupted before the final `overwrite=false` move (or left intact because a competing client created the final path mid-upload). Its exact path is recorded in the paused/failed job message. Delete the `.partial` file in Yandex Disk (or `rclone deletefile`) before retrying if no longer needed. |
| Duplicate sibling names in Google Drive | Google Drive destination folder | Google Drive allows multiple objects with identical names under one parent folder if an external client uploaded concurrently during a transfer. DriveMover preserves both objects and reports `Duplicate provider paths prevent verification`. Rename or remove the extra duplicate in Google Drive, then run `DriveMover.Cli verify <job-id>` or review a fresh plan. |

---

## 4. Troubleshooting Common Blocked & Failed States

### `Blocked` — OAuth expired, revoked, or changed account
- **Symptom:** Job transitions to `Blocked` (or fails preflight) with authentication or `"Cloud connections changed since review"` / `"account or root changed since review"`.
- **Fix:**
  1. Run `DriveMover.Cli connections test <name>` or **Connections → Manage → Test connection**.
  2. If expired or revoked, run `DriveMover.Cli connections reconnect <name>` (or **Reconnect in browser**).
  3. Note that `reconnect` rotates the connection revision because you might have authorized a different account or scope: review and start a **new** migration plan (already-copied files at the destination will be recognized as `Identical` and skipped automatically!).

### `Blocked` — Provider quota, daily upload cap, or rate limit
- **Symptom:** Google Drive (`750 GB/day` upload limit or full storage) or Yandex Disk (`507 Insufficient Storage` or `DiskAPIDisabledForOverdraftUserError`) blocks the job.
- **Fix:** Free destination cloud space or wait for the provider's daily upload quota window to reset, then click **Resume** (`DriveMover.Cli resume <job-id>`). If hitting burst rate limits (`429`), lower `--api-rate` (e.g. `5` requests/sec) and parallel files, or use live tuning (`DriveMover.Cli tune <job-id> 2 5 auto`).

### `"Migration plan changed"` / `"Source changed since planning"`
- **Symptom:** A file included in your reviewed plan was edited, resized, or deleted at the source (or modified at the destination) between dry-run review and execution.
- **Why:** DriveMover binds execution to the reviewed snapshot so unexpected mutations are never copied or overwritten blindly.
- **Fix:** Create and review a fresh migration plan (`New migration` or `DriveMover.Cli plan` / `copy`). All previously completed files whose hashes already match at the destination will immediately classify as `Identical` and require zero re-transfer.

### Exporting reports and redacted diagnostics
- **Per-job audit report (includes filenames & verification issues — store privately):**
  ```bash
  DriveMover.Cli report <job-id> migration-report.json --format json
  DriveMover.Cli report <job-id> migration-report.csv --format csv
  ```
- **Sanitized support diagnostics (omits all file paths, filenames, error text, and credentials):**
  ```bash
  DriveMover.Cli diagnostics diagnostics.json
  ```
