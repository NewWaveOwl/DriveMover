# Local MCP agent integration

DriveMover includes a local stdio MCP server built using the official C# SDK. A compatible client launches the CLI on the user's computer and communicates with the same durable background worker used by Easy and Pro. No hosted service or DriveMover account is required. Direct cloud connections use the user's existing provider authorization.

## Desktop setup

1. Open **Settings → Manage agent integration** from Easy or Pro.
2. Create a named profile for each client. Profiles start disabled and have no grants.
3. Choose an exact source directory and grant **Read**. Choose an existing local destination directory or a cloud destination root and grant **Write**. A grant covers its descendants. Use the exact directory spelling, including case. Direct cloud grants bind the verified provider account and configuration revision. Review these grants again after changing a cloud connection.
4. Enable the profile. Select Codex or Claude Desktop and copy the generated configuration into the client's local MCP configuration. Restart or reconnect the client. **Test MCP connection** checks a real stdio handshake, tool discovery and the approved-root query.
5. Ask the agent to prepare a copy plan. Refresh the agent settings, select the pending plan and review the files, directories, issues, exact roots and digest. Approve the exact plan to allow submission. Blocked or stale plans require a fresh review.
6. Ask the agent to submit the approved plan. The job appears in both desktop modes with its agent name. Closing or reconnecting the MCP client does not cancel a submitted migration. You can manage these jobs in the desktop or CLI.

## CLI setup

Use `DriveMover.Cli` from the installed `cli` directory or an existing development build. Replace the example IDs with returned values. All operations can use `--state-dir PATH` to select the same private state directory as the desktop.

```sh
DriveMover.Cli mcp create "My agent"
DriveMover.Cli mcp grant PROFILE_ID rclone://yandex/Photos read
DriveMover.Cli mcp grant PROFILE_ID rclone://google/YANDEX write
DriveMover.Cli mcp enable PROFILE_ID
DriveMover.Cli mcp config PROFILE_ID codex
DriveMover.Cli mcp smoke PROFILE_ID
```

Use `claude` instead of `codex` for Claude Desktop JSON. The generated config contains the local executable, profile ID and state directory. Only share it with the intended local client. Every plan requires separate user approval in the desktop or trusted CLI.

```sh
DriveMover.Cli mcp pending PROFILE_ID
DriveMover.Cli mcp review PLAN_ID
DriveMover.Cli mcp approve PLAN_ID REVIEWED_DIGEST --yes
DriveMover.Cli mcp audit PROFILE_ID
DriveMover.Cli mcp revoke PROFILE_ID rclone://google/YANDEX
DriveMover.Cli mcp disable PROFILE_ID
```

The CLI review prints the immutable plan for the local user's inspection; it can include filenames. Run `DriveMover.Cli mcp help` for all administration commands.

## Version 1 tools

All tool names have the prefix `drivemover_v1_`. Responses are typed JSON with `ok`, `errorCode`, `message` and `data` fields. Errors also set the MCP tool error flag.

`path_missing` indicates a missing source, destination or selected filesystem entry. Job listings, status and verification reports include a `recoveryWarning` when worker recovery is blocking an authorized queued migration. Authorized polling retries queue processing when recovery clears.

Job status and listings expose `inspectionStage`, `inspectedEntries`, and `inspectionTotal` during scanning, comparison, folder preparation and verification. The total is null for a listing whose length is still unknown. `inspectionEstimatedTotal` is the prior reviewed count when available; `inspectionEntriesPerSecond` and `inspectionEtaSeconds` report recent inspection throughput and estimated remaining time when computable. Estimates disappear if the listing outgrows the previous count or inspection stalls. Inspection counters measure metadata checks independently of transferred and verified payload bytes.

| Tool | Purpose |
| --- | --- |
| `discover` | List the profile's granted roots and permissions. |
| `plan` | Prepare a copy plan for exact source and destination, optional relative selection, strict zero-local-copy mode and optional bandwidth/API and resource limits. |
| `submit` | Enqueue an approved plan ID. Repeated submissions return the same durable job ID. |
| `jobs` | Page the profile's authorized job summaries using `nextCursor`. |
| `status` | Read job state, progress, throughput and retry information. |
| `report` | Read reviewed and verified totals and verification issue count. |
| `pause` | Pause an authorized job. |
| `resume` | Resume or retry its reviewed copy plan. |
| `cancel` | Stop an authorized job with explicit confirmation. |

For direct cloud routes, `zeroLocalFileCopies` defaults to `true`. The strict route requires two supported direct provider endpoints and uses the existing bounded-memory streaming and verified publication engine. Filesystem copies require explicitly choosing `false` and separate source/destination grants. Cloud-mounted filesystem behavior is controlled by its provider client.

The optional `bufferMiB` (1–256), `parallelTransfers` (1–16) and `memoryBudgetMiB` (up to 4096) parameters default to 8, 2 and 64. Direct cloud transfers use the reviewed buffer as their upload chunk size. Effective parallelism is limited by the RAM budget divided by the buffer size. If the budget covers two buffers for every effective worker, `doubleBuffered` is true and the next source chunk can be downloaded during the current upload. The plan response and review dialog show these settings. Agent operations use the stored reviewed settings; a local user can explicitly retune the buffer on a paused copy retry.

## Data and permissions

The tool registry exposes scoped metadata and transfer controls only. Approval, grant changes and provider authorization are local user-side operations. Agent plans use verified copy and preserve source files and conflicting destination files. Plans expire after 30 minutes and are limited to 32 MiB of metadata, with up to 40 unexpired plans and 50 roots per profile. Jobs and verification reports are bounded summaries. Detailed file paths, payloads, credential records, and provider diagnostics stay in the user's local DriveMover interfaces. Audit records contain timestamps, profile/reference IDs, operations and outcomes, with up to 1,000 recent entries retained locally.

Disabling a profile or editing its grants immediately invalidates its previous review authorizations and makes jobs submitted under previous revisions inaccessible through MCP. Already submitted jobs remain locally owned and can be paused or stopped with DriveMover. This preserves a running migration across client disconnects while allowing the user to withdraw further agent access.

This permission boundary applies to the registered MCP tools. The local operating system user owns the DriveMover state and executable. A client with independent shell or filesystem privileges has those privileges separately. Keep client configuration and private state under the user's control.

## Testing

The automated suite starts the official SDK stdio client against the CLI with synthetic files and an isolated worker. It exercises discovery, denial outside grants, strict-route rejection, approval, repeated submission, pause/resume, reconnect, shared Easy/Pro job display, verification and revocation. The opt-in live provider suite is tracked separately in issue #35. See [direct cloud and worker guide](direct-cloud.md) for the provider-specific transfer workflow.
