# Direct cloud migrations and background worker

DriveMover runs locally. You only need the accounts of the cloud providers you want to access. Install the pinned Rclone release in Connections, authorize each account in the browser, then use its named connection in a migration. The desktop and CLI share the same per-user configuration and worker.

## Installation

DriveMover pins Rclone v1.76.1 for Windows, Linux and macOS on x64 and ARM64. It downloads the official matching ZIP, checks the entire archive against the SHA-256 values published for the release, and extracts the original executable into its private application directory. An existing matching official ZIP can be supplied instead of downloading it. The installed executable is checked against its installation receipt before each launch. DriveMover does not patch Rclone or search the system PATH for other binaries.

- [Rclone downloads and license](https://rclone.org/downloads/)
- [Pinned release checksums](https://downloads.rclone.org/v1.76.1/SHA256SUMS)
- [Rclone MIT license](https://github.com/rclone/rclone/blob/v1.76.1/COPYING)

## Connections and consent

In Desktop, open Connections, choose Connect cloud, assign a connection name, select the provider and authorize in the browser. Use Manage to test, reconnect or disconnect the local authorization. Connection tests list the root with the provider API. Disconnect removes the local remote configuration. Provider account security settings can revoke app access.

For Google Drive, choose the appropriate scope.

| Scope | Access |
| --- | --- |
| drive.readonly | Read existing files. Suitable for a migration source. |
| drive.file | Access files created or explicitly opened by the app. Suitable for a new app-owned destination. |
| drive | Read and write existing Drive files. Necessary for some existing destination folders and shared-drive workflows. |

Use the narrowest scope that can access the intended source or destination. Rclone handles OAuth consent and the loopback callback. Its default client is shared across Rclone users and subject to provider approval and API limits. For your own OAuth client, create a Google Cloud project, enable Google Drive API, configure consent and a desktop OAuth client, and authorize a dedicated Rclone configuration with that client. Import that selected configuration in DriveMover. Client secrets should be entered using Rclone's own interactive configuration, outside command arguments and logs. Public distribution with a separate DriveMover OAuth client would require registration and any Google verification applicable to the chosen scopes.

Yandex Disk uses the provider's browser consent and Rclone's loopback callback. The API can access the account's cloud-visible files independently of selective sync on a mounted drive. The authorized application may be restricted to its app folder. Check that root listing can access the required source. Tokens can expire and be revoked. Reconnect when authorization fails. Yandex storage capacity, rate limits, file support and request behavior are enforced by Yandex.

- [Rclone Google Drive configuration and scopes](https://rclone.org/drive/)
- [Rclone Yandex Disk configuration](https://rclone.org/yandex/)
- [Rclone config create](https://rclone.org/commands/rclone_config_create/)

### Credential storage and import

DriveMover uses its own config file in the current user's local application-data directory. The directory is restricted to the current user using Windows ACLs or Unix permission mode 0700. Rclone retains OAuth credentials in this file. Plaintext Rclone configurations must be treated as sensitive. No configuration is imported automatically from the machine or another Rclone installation.

To import, select a dedicated configuration containing supported Google Drive / Yandex Disk remotes. The importer validates names, provider types and allowed backend options before publishing the configuration. Other backend types and custom endpoints are rejected. Disconnect existing connections before importing. The GUI lists connection names and provider information only. Tokens are excluded from worker messages, job SQLite records and diagnostics.

For encrypted configs, use Rclone's interactive config encryption workflow against the dedicated DriveMover config. Supply the password to DriveMover through RCLONE_CONFIG_PASS in the environment of the desktop or CLI that starts the worker. The password is passed to child Rclone processes and is never recorded in job metadata. Restart an idle worker if its inherited password changes. The CLI only exports encrypted configurations and refuses to overwrite an existing export file. Store the password securely outside DriveMover.

- [Rclone configuration encryption](https://rclone.org/commands/rclone_config_encryption_set/)

## CLI example

    dotnet run --project src/DriveMover.Cli -- rclone install
    dotnet run --project src/DriveMover.Cli -- connections connect yd yandex
    dotnet run --project src/DriveMover.Cli -- connections connect gd drive drive.file
    dotnet run --project src/DriveMover.Cli -- connections list
    dotnet run --project src/DriveMover.Cli -- plan rclone://yd/ rclone://gd/YANDEX --zero-local-copies
    dotnet run --project src/DriveMover.Cli -- copy rclone://yd/ rclone://gd/YANDEX --zero-local-copies --detach
    dotnet run --project src/DriveMover.Cli -- jobs

Use the migration ID from the copy command with pause or resume. An attached copy displays the worker's status and verification counts. Ctrl+C detaches its CLI session. The worker continues independently until paused, finished or blocked. Closing Desktop also detaches it. Use worker stop when no transfer is running.

Desktop accepts the same rclone://connection/folder locations in the source and destination fields. Select Automatic or Rclone and enable Zero Local File Copies where required. Remote folders can be created by the copy after plan review.

## Direct engine and zero local file copies

The initial direct adapter supports Google Drive to Yandex Disk and Yandex Disk to Google Drive. Two explicit named remote endpoints are required. Native/mounted paths, mixed routes, same-provider remote pairs, remote move intent, replacement and automatic renaming are rejected by the direct adapter. They require additional route and provider semantics. The native engine continues supporting its existing filesystem options.

The transfer process receives reviewed paths through stdin, uses the provider APIs and Rclone's memory/chunk configuration, disables multithread staging and never uses a local target, a mount or a local payload manifest. DriveMover stores only software, configuration and metadata locally in this mode. The selected memory budget bounds configured transfer buffers; provider and runtime overhead varies. An OS may page memory to disk and providers can perform their own processing. DriveMover cannot control OS paging or third-party storage systems.

The dry-run plan lists source and destination objects, checks cloud quota when supported, applies selection and filters, and flags ambiguous duplicate paths, conflicts, provider-native documents and unknown sizes. Provider API listing semantics determine which objects are visible. Provider-native formats unavailable through Rclone listings cannot be automatically inventoried; exported Google documents and provider-specific metadata need a separate migration workflow. Use source scope that exposes all desired folders and compare provider inventories for full-account migrations.

Copies use immutable, ignore-existing semantics. The destination is independently listed afterwards and files are checked by size and a common provider hash (SHA-256, SHA-1 or MD5 where available). A missing or mismatching common hash is reported as unverified, even when file sizes match. Direct copies retain original files and unrelated destination objects, including empty directory creation and verification. Cloud providers may take time to expose newly uploaded metadata, so an unverified result requires examination. Existing files with no matching common hash block a new plan instead of being overwritten.

Rclone child control uses authenticated loopback RC statistics with an ephemeral password, isolated arguments and sanitized errors. Transient failures and provider rate limits retry with exponential backoff or an available Retry-After duration. Daily upload/download or storage quota issues block the job. Retry skips existing files and verifies hashes again. Rclone also applies its provider-specific low-level pacing. Authorization, changed sources, changed connection configuration and ambiguous targets require review. Reconnecting invalidates previously reviewed remote plans because the authorized account might have changed.

- [Rclone copy commands and immutable option](https://rclone.org/commands/rclone_copy/)
- [Rclone remote control](https://rclone.org/rc/)
- [Rclone lsjson](https://rclone.org/commands/rclone_lsjson/)

## Worker and recovery

The per-user worker starts on demand from either frontend. A private exclusive lock elects one worker, and the operating system restricts named-pipe IPC to the current user. The worker currently executes one reviewed migration at a time. Desktop and CLI can query the same jobs, pause and resume; queue scheduling and more advanced controls are later milestones.

SQLite schema version 1 stores reviewed plans, named connection references, attempts, periodic progress checkpoints and verification outcomes. Metadata includes sensitive paths and file hashes. The database is inside the private app directory, separate from OAuth credentials. On restart, interrupted queued/running jobs become paused. Worker-owned Rclone children are identified by process ID, start time and executable path so a recovered worker can stop a surviving child before accepting a resumed job. An interruption exactly between child launch and recording ownership is a remaining recovery gap. Resuming a reviewed plan revalidates source and destination, and preserves completed verified files. Partial remote uploads are governed by the provider/Rclone backend.

The worker survives frontend shutdown. Automatic startup after OS reboot, durable scheduled queues, persistent cleanup audit, and cross-version IPC compatibility are later milestones. The current protocol limits each metadata message to 64 MiB and a large migration may need to be divided into separate folders.

## Verification for this milestone

Automated tests use synthetic listings, fake provider metadata and isolated filesystem fixtures. They cover original-preserving copy and verification, mismatch, unsupported documents, strict routing, retry, immutable manifests, unsafe config rejection, invalid archive rejection, user-only pipe IPC, SQLite history and interrupted-job recovery. Windows smoke tests verified official Rclone installation and version, explicit synthetic configuration import/list/disconnect, and CLI detach/status/worker stop with a synthetic file. Live Google and Yandex OAuth and remote payload transfer still require dedicated safe test accounts.
