# Worker queue, activity and automation

## Migration lifecycle

The current-user background worker admits reviewed plans to a persistent FIFO queue. One job owns the transfer slot; each job can have several parallel files within its buffer budget. A queued migration can be paused or stopped before it begins. The desktop and CLI read the same state and controls.

During source and destination scans, the transfer view displays the actual entries listed, recent entries per second and an approximate percentage and remaining time when a previous reviewed listing supplies an estimate. If the current scan reaches or exceeds that estimate, the bar becomes animated and shows the live count until listing completes. File comparison, folder preparation and verification display a determinate bar with processed/total entries and an estimated remaining time based on recent throughput. Estimates reset between attempts and phases and are withheld during stalls. Inspection counters are independent of sent and verified payload bytes. Older workers that send inspection counts also receive desktop-derived scan rates and remaining-time estimates when a total is available.

Folder preparation resolves each ancestor once per attempt and checks sibling Google Drive folders together. Independent parent groups and missing children use the reviewed effective transfer concurrency while sharing the request-rate limit. Existing folders are checked against current provider metadata, and missing Google Drive children require a fresh parent-path check before creation. The optional **Remember cloud folder metadata on this device** preference stores only hashed lookup keys, folder IDs and creation reservations in the private application state directory. Interrupted creates can reuse a reservation after a fresh lookup. File payloads and OAuth tokens are never included in this cache.

Pause interrupts an active operation and records Pausing followed by Paused. Resume queues the reviewed transfer again, revalidates paths, source metadata, account bindings and destination files, and skips existing hash-identical files. Stop requires confirmation, transitions through Stopping to Stopped, and requires explicit Retry (CLI resume) before work restarts. After an incomplete, failed or interrupted read-only verification, Retry copy (CLI resume) restores the original transfer, while Verify again (CLI verify) queues a new read-only check. Original files and already verified destination files are retained by either interruption. Interrupted native partial payload files are removed when graceful cleanup succeeds; a replacement backup may remain for recovery. A Yandex upload may leave a cloud-side staging object; its possible location is recorded when a graceful interruption occurs. Google resumable uploads may remain uncommitted at the provider. After a hard crash, the app cannot determine every abandoned provider artifact.

Closing the desktop or disconnecting the CLI leaves the worker running. A computer restart interrupts active jobs; the next worker startup restores them as paused (stopping jobs become stopped) and continues previously queued jobs. The same job ID and reviewed selection are retained. A changed connection or source requires review again. Direct cloud preflight holds the dedicated config lease, so prepare multiple direct plans before starting them; each saved plan can then be submitted while another job runs. Configuration changes remain exclusive while a direct transfer uses the config.

After pausing a job, a local CLI user can resume the same reviewed selection with `drivemover resume <job-id> --buffer 128`. The 1–256 MiB buffer is validated against the original payload budget, and effective parallelism is recalculated. The resource change and retry are committed together. Agent resume continues to use the stored settings without exposing this local retuning operation.

## Desktop

Choose Easy or Pro on first launch. The title bar selector remains available from every page and saves the preference immediately. Both views use the same local jobs, accounts and worker, so switching views leaves jobs running.

Easy guides a user through choosing detected source and destination paths, connecting accounts if needed, optionally selecting source-relative folders or files, choosing Zero Local File Copies, and reviewing the copy plan. Easy uses Automatic engine selection, 8 MiB per payload buffer, at most two parallel files, a 64 MiB payload budget, copy intent and a verify-or-fail conflict policy. A reviewed plan displays counts, byte estimates, storage information and blocking issues before Start. The Easy progress view shows verification coverage, recovery messages, the destination path and local destination access when available.

Pro retains the Command Center, Connections, File Explorer, Activity and History, and exposes per-migration engine, memory, concurrency, rate caps, filters, copy and move-intent options, conflict policy and preflight. Details include stored telemetry samples and paged verification issues. Both views share Pause/Resume/Retry, confirmed Stop, report exports and read-only verification.

Transfer Activity shows the most recent 45 stored speed samples for the selected/current job, peak speed, retry information and verification counts. Job details show the reviewed selection and current failure context. Filter and load older queue/history entries. The chart uses measured payload transfer samples; speed is a smoothed estimate with no speed asserted during scanning or verification. The discovered total is the approved plan size. Sent bytes are payload bytes written to the destination stream (including retries); verified bytes require filesystem checksum or provider hash agreement. Sent bytes are not a guarantee that a provider committed an object.

The details window exports JSON or CSV to an explicitly selected new file and can queue read-only verification. Settings persist engine, buffer, memory budget, parallelism, bandwidth cap, provider request pacing, zero-copy preference, optional local notifications, optional native temporary disk staging, and mode. Zero-copy direct routes retain only application metadata and config locally; mounted drive clients may cache payloads and native filesystem operations may create destination-side temporary files. OS paging is outside the app's control.

### Notifications, transfer statistics and optional disk staging

- **Local notifications:** disabled by default and strictly local (no cloud push service, account or telemetry). Enable **Notify locally when a migration completes and verifies** or **Notify locally when a migration fails, blocks or needs review** in **Settings → Notifications, statistics & staging** (or `settings.json`). Up to 100 sanitized records are kept in `notifications.json` (`drivemover notifications list` / `drivemover notifications clear`).
- **Transfer statistics & speed history:** `drivemover stats [--job <id> | --limit <N>] [--json]` and the desktop **Statistics & speed history** dialog aggregate verified/failed counts, total verified and sent bytes, retry and throttle metrics, per-engine summaries (`Native`, `Rclone`, `DirectCloud`), peak/average throughput, and chronological speed samples across stored telemetry.
- **Optional temporary disk staging:** disabled by default and rejected whenever **Zero Local File Copies** or a direct cloud engine is selected. For native filesystem copies (such as reading from a high-latency share onto local storage), users may explicitly choose a non-overlapping local directory and byte budget (`--staging-dir <folder> --staging-budget <MiB>`, `1–1048576 MiB`). Files stage inside a private `.drivemover-staging` subfolder within the configured byte lease, verify SHA-256 before and after destination publication, delete immediately in `finally`, and are swept automatically during worker startup recovery or via `drivemover staging purge`.

Bandwidth pacing is shared across the upload workers for one job and uses a bounded reusable chunk. HTTP requests are paced across the publisher and Rclone processes receive a request-rate target; provider-internal operations, child process bursts and other applications can affect observed provider request rates. A zero setting disables the relevant cap. The recorded throttle wait count measures application pacing delays. Provider throttling responses are still retried according to the provider's retry guidance.

## CLI automation

Examples (replace identifiers with actual job IDs and choose your own paths):

    drivemover drives --json
    drivemover connections list --json
    drivemover plan rclone://yd/ rclone://gd/YANDEX --zero-local-copies --json > reviewed.json
    drivemover start reviewed.json --json
    drivemover jobs --state Queued --json
    drivemover status JOB_ID --json
    drivemover pause JOB_ID --json
    drivemover resume JOB_ID --json
    drivemover stop JOB_ID --yes --json
    drivemover verify JOB_ID --json
    drivemover report JOB_ID report.json --format json
    drivemover report JOB_ID report.csv --format csv
    drivemover diagnostics diagnostics.json
    drivemover settings show
    drivemover settings set settings.json

The CLI executable is DriveMover.Cli on the current build. Replace drivemover with dotnet run --project src/DriveMover.Cli -- if running from source. Plan JSON contains reviewed filenames and account binding digests, so store it privately. Start submits the plan to the worker, which revalidates it before uploading. A verify request queues read-only/hash comparison against the same reviewed plan. Control success means the request has been accepted; poll status for its eventual state. Use copy --detach --json to directly plan and submit and receive a job ID. Use --bwlimit MiB/s and --api-rate N to override saved defaults. JSON mode avoids interactive source-cleanup prompts.

Exit codes:

| Code | Meaning |
| --- | --- |
| 0 | Successful query, accepted control/scheduled job, or completed verified attached copy |
| 1 | Failure, blocking plan, or incomplete verification |
| 2 | Usage or invalid input |
| 3 | Cancellation/detached CLI |
| 4 | Paused or blocked attached JSON copy |
| 5 | Stopped attached JSON copy |

Reports include reviewed and verified coverage, measured sent bytes, provider verification scope, sanitized failure context and verification issues for the current attempt. The last completed copy attempt's byte count is recorded separately as LastCopyBytes, including when a verification fails before checking any files. Verification requires the reviewed destination root to exist, even when the plan contains no files. Reports may include filenames; diagnostics intentionally omit paths, provider configuration and error text. Neither exports credentials. Existing files are preserved. Store reports in a private location when they contain sensitive filenames.

## Testing

Run the deterministic suite with `dotnet test DriveMover.sln`. It uses isolated temporary synthetic fixtures, mock provider HTTP endpoints and pinned Rclone executable tests. Coverage includes path safety, hashing, conflict handling, authorization/account binding, quota classification, pause/stop/restart, verification, settings and Windows encrypted config storage.

`SandboxValidationTests` validates direct-cloud transfer invariants deterministically through the real `RcloneTransferEngine`, `CloudPublisher`, `SmallFilePipeline`, and `TransferTuning` code paths:

- **RAM-only path audit:** scans state and temporary directories mid-flight and after completion for synthetic payload canary markers during both small-file RAM-pipelined copies, multi-chunk resumable streams, and pinned Rclone memory-only snapshot reads.
- **OAuth expiry and account binding:** simulates mid-batch HTTP 401 responses and expired token timestamps on both source and destination endpoints (including small-file prefetch fallback), confirming token refresh, updated config-fingerprint caching, account-binding re-verification, zero duplicate objects, and immediate abort if a refreshed token resolves to a different account.
- **Provider rate limits:** injects HTTP 429 and 503 responses with `Retry-After`, confirming `TransferTuning` halves concurrency automatically, honors the retry delay, gradually restores concurrency after eight clean transfers, and records `RetryCount`, `ThrottleWaits`, and `ApiWaitSeconds`.
- **Checksum tamper detection:** confirms pre-publish source digest mismatches in `PrefetchAsync` abort before mutating the destination, and post-publish destination provider-hash mismatches transition to `Unverified` with specific `VerificationIssues` while preserving existing files.
- **Interruption recovery:** cancels mid-batch during a multi-chunk stream, then re-executes the same reviewed `MigrationPlan`, verifying already-committed files are skipped as `Identical` with zero redundant uploads.

Live provider testing requires two disposable Google Drive and Yandex Disk accounts with an explicitly selected dedicated configuration. Set `DRIVEMOVER_RUN_LIVE_SANDBOX=1`, `DRIVEMOVER_SANDBOX_CONFIG` (path), `DRIVEMOVER_SANDBOX_GOOGLE` and `DRIVEMOVER_SANDBOX_YANDEX` (remote names). Both remotes must have permission to read and create synthetic fixtures. Run either directly or via the sanitized report runner:

    dotnet test --filter FullyQualifiedName~LiveSandboxTests
    pwsh ./scripts/Invoke-LiveSandboxValidation.ps1
    pwsh ./scripts/Invoke-LiveSandboxValidation.ps1 -IncludeLive -CleanupLiveFixtures

The opt-in test creates unique `DriveMover-Sandbox-*` folders, uploads small-batch and multi-chunk synthetic canary fixtures, audits the isolated state directory mid-flight to verify zero payload bytes hit local disk, interrupts a direct transfer under `TransferTuning` pacing, retries the reviewed plan, verifies provider hashes, and confirms an identical retry copies zero bytes. The imported fixture configuration is isolated from the original configuration. By default it tests both directions and retains the uniquely named objects for inspection. Set `DRIVEMOVER_SANDBOX_DIRECTION=yandex-to-google` or `google-to-yandex` to test one direction. Set `DRIVEMOVER_SANDBOX_CLEANUP=1` to remove only synthetic directories created during the test. Set `DRIVEMOVER_SANDBOX_EMPTY_ONLY=1` for live account binding, empty folder creation, and missing-destination verification without payload seeding. Normal CI skips live tests because disposable third-party OAuth credentials are never stored in CI; OS-level swap/paging remains outside application control.
