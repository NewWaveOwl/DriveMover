# Direct cloud migrations and background worker

DriveMover runs locally. You only need the accounts of the cloud providers you want to access. Install the pinned Rclone release in Connections, authorize each account in the browser, then use its named connection in a migration. The desktop and CLI share the same per-user configuration and worker.

## Installation

DriveMover pins Rclone v1.76.1 for Windows, Linux and macOS on x64 and ARM64. It downloads the official matching ZIP, checks the entire archive against the SHA-256 values published for the release, and extracts the original executable into its private application directory. An existing matching official ZIP can be supplied instead of downloading it. The installed executable is checked against its installation receipt before each launch. DriveMover does not patch Rclone or search the system PATH for other binaries.

- [Rclone downloads and license](https://rclone.org/downloads/)
- [Pinned release checksums](https://downloads.rclone.org/v1.76.1/SHA256SUMS)
- [Rclone MIT license](https://github.com/rclone/rclone/blob/v1.76.1/COPYING)

## Connections and consent

In Desktop, open Connections, choose Connect cloud, assign a connection name, select the provider and authorize in the browser. Use Manage to test, reconnect or disconnect the local authorization. Connection tests list the root with the provider API. Disconnect removes the local remote configuration. Provider account security settings can revoke app access. Single-letter ASCII names are rejected on every OS because Rclone can interpret them as Windows drive letters. Use portable names such as yd or google. A legacy config containing a single-letter remote must be renamed in the dedicated Rclone configuration before import or use.

For Google Drive, choose the appropriate scope.

| Scope | Access |
| --- | --- |
| drive.readonly | Read existing files. Suitable for a migration source. |
| drive.file | Access files created or explicitly opened by the app. Suitable for a new app-owned destination. |
| drive | Read and write existing Drive files. Necessary for some existing destination folders and shared-drive workflows. |

Use the narrowest scope that can access the intended source or destination. Rclone handles OAuth consent and the loopback callback. Its default client is shared across Rclone users and subject to provider approval and API limits. For your own OAuth client, create a Google Cloud project, enable Google Drive API, configure consent and a desktop OAuth client, and authorize a dedicated Rclone configuration with that client. Import that selected configuration in DriveMover. Client secrets should be entered using Rclone's own interactive configuration, outside command arguments and logs. Public distribution with a separate DriveMover OAuth client would require registration and any Google verification applicable to the chosen scopes.

Yandex Disk uses the provider's browser consent and Rclone's loopback callback. The API can access the account's cloud-visible files independently of selective sync on a mounted drive. The authorized application may be restricted to its app folder. Check that root listing can access the required source. Source and destination authorization also require Disk information access (`cloud_api:disk.info`) to establish the account UID. Tokens can expire and be revoked. Reconnect when authorization fails. Yandex storage capacity, rate limits, file support and request behavior are enforced by Yandex.

- [Rclone Google Drive configuration and scopes](https://rclone.org/drive/)
- [Rclone Yandex Disk configuration](https://rclone.org/yandex/)
- [Rclone config create](https://rclone.org/commands/rclone_config_create/)

### Credential storage and import

DriveMover uses its own config file in the current user's local application-data directory. The directory is restricted to the current user using Windows ACLs or Unix permission mode 0700. The dedicated Rclone configuration is encrypted with a randomly generated password protected by Windows DPAPI on Windows, the user's login Keychain (`/usr/bin/security`) on macOS, or the Freedesktop Secret Service keyring (`secret-tool` from `libsecret-tools`) on Linux. On headless macOS or Linux hosts without an unlocked desktop keyring, set `DRIVEMOVER_CREDENTIAL_PASSPHRASE` to protect the generated key in a `0600` PBKDF2-SHA256 + AES-256-GCM key file (`rclone-password.enc`). Existing plaintext dedicated configurations are encrypted on their next use. No configuration is imported automatically from the machine or another Rclone installation.

To import, select a dedicated configuration containing supported Google Drive / Yandex Disk remotes. The importer validates names, provider types and allowed backend options before publishing the configuration. Yandex app_folder accepts the exact Boolean forms understood by pinned Rclone (1, t, T, true, True, TRUE for true and 0, f, F, false, False, FALSE for false). Other representations and ambiguous option names are rejected. Other backend types and custom endpoints are rejected. Disconnect existing connections before importing. The GUI lists connection names and provider information only. Tokens are excluded from worker messages, job SQLite records and diagnostics. [Go Boolean parsing reference](https://pkg.go.dev/strconv#ParseBool).

For an already-encrypted configuration import, supply its existing password through the RCLONE_CONFIG_PASS environment variable. Imports re-encrypt the configuration under the active platform credential store (or `DRIVEMOVER_CREDENTIAL_PASSPHRASE` envelope). To create a portable encrypted export on any platform, supply the new password through DRIVEMOVER_EXPORT_PASSWORD. Passwords are passed to child processes through their environment and are excluded from job metadata and command arguments. Clear the temporary variables after import/export and keep the export password securely. Exports refuse to overwrite existing files. Disconnect removes the local authorization, while revocation of the OAuth grant is performed in the respective cloud account security settings.

- [Rclone configuration encryption](https://rclone.org/commands/rclone_config_encryption_set/)

## CLI example

    dotnet run --project src/DriveMover.Cli -- rclone install
    dotnet run --project src/DriveMover.Cli -- connections connect yd yandex
    dotnet run --project src/DriveMover.Cli -- connections connect gd drive drive.file
    dotnet run --project src/DriveMover.Cli -- connections list
    dotnet run --project src/DriveMover.Cli -- plan rclone://yd/ rclone://gd/YANDEX --zero-local-copies
    dotnet run --project src/DriveMover.Cli -- copy rclone://yd/ rclone://gd/YANDEX --zero-local-copies --detach
    dotnet run --project src/DriveMover.Cli -- jobs

Use the migration ID from the copy command with pause, resume or stop <id> --yes. Use jobs detail <id> for verification details and jobs plan <id> to retrieve one reviewed plan. An attached copy displays the worker's status and verification counts. Ctrl+C detaches its CLI session. The worker continues independently until paused, stopped, finished or blocked. Closing Desktop also detaches it. Use worker stop when no transfer is running. Stop an idle previous-version worker before launching a new build. See [worker queue and automation](worker-queue.md) for JSON commands, reports and recovery.

Desktop accepts the same rclone://connection/folder locations in the source and destination fields. Select Automatic or Rclone and enable Zero Local File Copies where required. Remote folders can be created by the copy after plan review.

## Direct engine and zero local file copies

The initial direct adapter supports Google Drive to Yandex Disk and Yandex Disk to Google Drive. Two explicit named remote endpoints are required. Native/mounted paths, mixed routes, same-provider remote pairs, remote move intent, replacement and automatic renaming are rejected by the direct adapter. They require additional route and provider semantics. The native engine continues supporting its existing filesystem options.

For nonempty files up to 8 MiB, the worker streams Yandex signed downloads or Google media downloads directly into the bounded upload path. Google reads require an object ID from the fresh, account-bound listing. If Yandex reports storage use above capacity during identity validation, DriveMover skips the download-link request and indicates the storage restriction. If Yandex instead denies a link with a permission or overdraft response, the worker uses the pinned Rclone pipe with the same verified token and namespace for the rest of the attempt. Quota and rate-limit responses retain their normal handling. Other reads use the pinned Rclone streaming pipe. Signed URLs receive no account token. Google creates files up to 4 MiB in a single multipart request when the file fits in one configured chunk. Larger files use resumable uploads.

Each copy attempt has its own caches. A verified account snapshot is reusable for up to 30 seconds while the configuration digest, reviewed binding and token lifetime allow it. Retries recheck identity. Google parent IDs are reused for up to 15 seconds following a lookup or folder preparation. External moves during this interval can be detected only on revalidation or final verification. A changed parent on retry stops publication. The worker reserves Google IDs in batches of 32 and keeps each assigned ID across retries.

### Live tuning

In Pro mode, open **Active transfers → Details** for a running direct cloud copy. Set parallel operations and API requests per second, choose automatic or fixed concurrency, and select **Apply live**. The CLI exposes the same controls.

    DriveMover.Cli tune <job-id>
    DriveMover.Cli tune <job-id> 8 8 auto

The first command reports the current settings and limits. The second requests up to eight concurrent operations and eight API requests per second. The API setting accepts 0–100. Zero disables the configured rate cap. Automatic mode halves concurrency on rate limiting and restores one slot per eight successful files up to the chosen limit. Fixed mode keeps the chosen concurrency while respecting API pacing.

Settings apply to the current attempt without repeating the scan. In-flight operations finish normally. Existing Rclone children retain their launch settings. The API cap applies to the shared HTTP publisher and separately to each newly launched Rclone process. Buffer size, memory budget, account bindings and reviewed file selection never change. Resuming begins a new attempt with the saved settings. Older workers require an upgrade before live controls are available.

The worker groups nearby files in windows of 128. For batches of small files, independent download and upload workers share the current concurrency limit and exchange payloads through a bounded RAM queue. Eligible files fit in one quarter of a chunk, up to 1 MiB. Before upload the worker checks the exact length and any available MD5 or SHA-256 digest. At most four such payloads per lane cover downloads, the queue, consumers and upload copies. Larger streams run separately under their own memory ceiling. For example, a 512 MiB budget with double-buffered 64 MiB chunks permits four large streams and a separate small-file ceiling of 16. No SSD cache is used.

For a synthetic local benchmark, run `python scripts/benchmark-readers.py PATH_TO_RCLONE`. It checks 64 synthetic 680-byte files with four workers, reports the median of three runs and compares individual cat processes with a temporary authenticated loopback reader. This isolates local overhead. It does not measure provider throughput or enable a persistent server for migrations.

### Telemetry

The API setting remains a ceiling. A rate-limit response slows all HTTP publication workers in the job. Successful requests gradually restore the configured pace. API wait time sums worker delays and can exceed elapsed time. The speed and published files per second use up to one minute of samples. The ETA starts after 30 seconds and uses up to five minutes of useful copy progress, excluding retransmitted bytes. Published files still require checksum verification.

DriveMover sends bounded chunks through the destination provider's create-only HTTP API. When the reviewed memory budget covers two buffers for every effective parallel file, DriveMover reads the next chunk while uploading the current chunk. Files fitting in one buffer allocate only their necessary length; an insufficient budget uses one buffer per file. Google resumable chunks are acknowledged in order and Yandex publication still verifies the cloud staging object before the create-only move. Source reads disable Rclone read-ahead and multi-thread transfers; the app never uses a local target, a mount or a local payload manifest. DriveMover stores only software, configuration and metadata locally in this mode. The selected memory budget bounds per-file upload chunks and effective parallelism; provider and runtime overhead varies. Payload sent telemetry is updated in slices as HTTP writes finish. An OS may page memory to disk and providers can perform their own processing. DriveMover cannot control OS paging or third-party storage systems.

The dry-run plan lists source and destination objects, checks cloud quota when supported, applies selection and name filters, and flags ambiguous duplicate paths, conflicts, provider-native documents and unknown sizes before numerical size filtering. Provider-specific escaped filenames that cannot be mapped safely to direct API requests also block review. Provider API listing semantics determine which objects are visible. Provider-native formats unavailable through Rclone listings cannot be automatically inventoried; exported Google documents and provider-specific metadata need a separate migration workflow. Use source scope that exposes all desired folders and compare provider inventories for full-account migrations.

Publication is create-only even if another cloud client writes after review. Google Drive uses a generated object ID and the files.create endpoint, never an update of an existing file ID. Retries reuse that ID and verify its contents if an earlier create succeeded. Google Drive permits multiple objects with the same name, so a concurrent same-name create can leave two objects. Visible duplicates block verification/review while both objects remain intact. Scope restrictions can affect visibility of external objects.

Each reviewed direct migration records separate digests of the authenticated source and destination accounts and their selected root namespaces. Google supplies the account's Drive permission ID and Yandex supplies its Disk user UID. Each digest covers provider, remote name, access scope, root/shared-drive settings and OAuth client identity. When Yandex app_folder is enabled, the provider's actual application-root resource ID is also required because a different OAuth application can have its own root for the same user. The digests contain no access token or raw account ID. Changing credentials to a different account or root requires a new review, including if the config was edited outside DriveMover and its revision marker remained unchanged. A normal token refresh for the same account and namespace continues to work. Existing direct plans created before both account bindings were introduced require a new review. Native filesystem plans are unaffected.

The worker verifies the exact access tokens used for each source read and destination write. Rclone listing, quota, and pipe-based file reads use an immutable, process-memory-only configuration with a single bound remote, passed through the child environment and launched with the pinned Rclone's empty config path. The snapshot has the reviewed namespace settings and verified access token, without a real refresh token. The pinned Yandex backend requires a nonempty refresh field even for valid access tokens, so Yandex snapshots contain a noncredential sentinel; expiry still requires a fresh, account-bound token. It cannot consult the live config file or refresh into a different account during a read. A failed authorization can be retried with fresh credentials only after the same account/root identity is re-established. Folder creation and file publication use the verified destination token. No private account identity or token is shown in logs or job summaries. If the provider cannot establish either identity, publication fails before transmitting file data. No credential snapshot or file payload is staged on local disk. [Rclone environment configuration](https://rclone.org/docs/#config-file).

Yandex Disk requests an upload URL for a unique cloud-side staging file with overwrite=false. After upload is confirmed, the provider move operation publishes it to the final path with overwrite=false. A concurrent destination conflict stops publication and retains the staging file in the destination cloud for inspection. No file payload is stored on the PC. An interrupted upload can retain a cloud-side .drivemover-*.partial file, and its path is reported when known.

The destination is independently listed afterwards and files are checked by size and a common provider hash (SHA-256, SHA-1 or MD5 where available). A missing or mismatching common hash is reported as unverified. Direct copies retain originals and unrelated destination objects, and verify empty directory creation. Cloud metadata visibility or scope can delay verification. Existing files with no matching common hash block a new plan.

Rclone child control uses authenticated loopback RC with an ephemeral password, isolated arguments and sanitized errors. Publication progress counts streamed bytes. Transient provider failures and rate limits retry with exponential backoff or an available Retry-After duration. Daily upload/download or storage quota issues block the job, including errors returned while a resumable Google upload is in progress. A premature source EOF is classified from the Rclone child's exit status and sanitized diagnostics when available. Retry verifies existing files and uses create-only publication. Rclone also applies its source-specific low-level pacing. Authorization, changed sources, changed connection configuration and ambiguous targets require review. Reconnecting invalidates previously reviewed remote plans because the authorized account might have changed. The publisher uses access tokens from the dedicated configuration in memory against fixed provider API endpoints; signed upload and download URLs are validated, redirects are disabled, and tokens are excluded from diagnostics.

- [Google Drive create-only uploads and generated IDs](https://developers.google.com/workspace/drive/api/guides/manage-uploads)
- [Google Drive account information](https://developers.google.com/workspace/drive/api/guides/user-info)
- [Google Drive files.create](https://developers.google.com/workspace/drive/api/reference/rest/v3/files/create)
- [Yandex Disk REST API](https://yandex.com/dev/disk/rest/)
- [Pinned Yandex backend upload and conditional move operations](https://github.com/rclone/rclone/blob/v1.76.1/backend/yandex/yandex.go)
- [Rclone cat](https://rclone.org/commands/rclone_cat/)
- [Rclone remote control](https://rclone.org/rc/)
- [Rclone lsjson](https://rclone.org/commands/rclone_lsjson/)

## Worker and recovery

The per-user worker starts on demand from either frontend. A private exclusive lock elects one worker, and the operating system restricts named-pipe IPC to the current user. The worker currently executes one reviewed migration at a time. Desktop and CLI can query the same jobs, pause and resume; queue scheduling and more advanced controls are later milestones.

SQLite schema version 2 stores reviewed plans, named connection references, attempts, periodic progress checkpoints, verification outcomes and separate lightweight job summaries. Existing version 1 databases migrate transactionally. Status lists are paginated and never include full reviewed plans or verification receipts. Desktop polls the recent summary page and active job; older migrations load on demand. The CLI iterates pages and retrieves individual plans or paged verification details when requested. Metadata includes sensitive paths and file hashes and remains in the private app directory, separate from OAuth credentials.

On restart, interrupted queued/running jobs become paused. Worker-owned Rclone children have a pre-launch marker and an atomically published process ID, start time and executable path record. A damaged record can use its encoded identity for recovery. Older or unidentified corrupt records are quarantined when the app-owned executable is no longer active; if a matching child may still be running, the worker remains available for status queries and blocks new or resumed jobs until safe. Resume revalidates source and destination and preserves completed verified files.

The worker survives frontend shutdown. Automatic startup after OS reboot, durable scheduled queues, persistent cleanup audit, and cross-version IPC compatibility are later milestones. The 64 MiB message limit still applies to an individual reviewed plan; a very large selection may need to be divided into separate folders. Accumulated history uses paginated summaries and verification details.

## Verification for this milestone

Automated tests use synthetic listings, mocked provider HTTP requests and isolated filesystem fixtures (`CloudPublicationTests`, `PipelineTests`, and `SandboxValidationTests`). They cover RAM-only payload canary audits across small-file prefetch queues, multi-chunk streams and pinned Rclone memory-only pipes, create-only Google publication, generated-ID retry and bounded chunks, Yandex conditional staging and publication with a competing writer, mid-transfer OAuth 401/clock expiry refresh (including prefetch-to-publication refresh handoff and post-refresh config-fingerprint caching), mismatched-account refresh rejection, HTTP 429/503 `Retry-After` concurrency backoff and recovery under `TransferTuning`, pre-publish and post-publish hash mismatch handling, mid-batch interruption recovery without duplicate objects, unsupported documents with size filters, strict routing, unsafe config rejection, paginated SQLite history exceeding the protocol limit, legacy database migration, and corrupted or uncertain process recovery.

Live validation established authenticated Yandex-to-Google folder creation and verification, including the detection of a subsequently removed synthetic destination folder, while the reverse route blocked insufficient reported destination capacity. Use `./scripts/Invoke-LiveSandboxValidation.ps1` (see [the opt-in sandbox procedure](worker-queue.md#testing)) to run deterministic validation and, when disposable writable accounts are supplied via environment variables, full bidirectional synthetic canary transfers with sanitized report generation. Live provider execution remains opt-in outside CI so no real OAuth tokens or personal accounts are stored in automation.
