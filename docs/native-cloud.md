# Native Direct Cloud Transport and Provider Adapters

DriveMover includes a pure .NET direct cloud-to-cloud engine (`DriveMover.Engines.Cloud`, `EnginePreference.DirectCloud`) alongside the pinned Rclone engine (`DriveMover.Engines.Rclone`). It transfers synthetic or user-selected cloud trees directly between Google Drive (REST API v3) and Yandex Disk (REST API v1) over HTTPS in bounded memory buffers without staging payloads on local disk or spawning child processes during transfer.

## Transport Evaluation (#44)

Issue #44 evaluated whether pure C# provider adapters over `SocketsHttpHandler` / `HttpClient` can satisfy DriveMover's zero-local-copy, memory-budget, rate-limit, and fail-closed verification rules without third-party provider SDK dependencies:

| Dimension | Finding & Design Choice |
| --- | --- |
| **HTTP stack vs. provider SDKs** | Raw `HttpClient` over `SocketsHttpHandler` (`AllowAutoRedirect = false`, `AutomaticDecompression = None`, `HttpCompletionOption.ResponseHeadersRead`) gives deterministic control over chunk sizes, `Range` / `Content-Range` headers, HTTP `308 Resume Incomplete` status codes, signed URL host allowlists, and `256 KiB` slice-level bandwidth pacing. Official provider SDKs buffer or abstract away resumable range state and add transitive package surface. |
| **Routing & endpoint schemes** | `cloud://connection/folder` selects `EnginePreference.DirectCloud` automatically (`MigrationRouter`). Existing `rclone://connection/folder` endpoints remain compatible with `EnginePreference.Rclone` by default and can opt into the native engine with `--engine DirectCloud` (CLI) or `DirectCloud` engine selection (Desktop). |
| **Credential bridging** | `CloudConnectionsAuthBridge` reads dedicated unencrypted `rclone.conf` configurations directly in C# (or loads DPAPI-encrypted configurations once per configuration fingerprint into `NativeCloudAuthSource`) and refreshes OAuth2 tokens directly against `https://oauth2.googleapis.com/token` and `https://oauth.yandex.com/token`, eliminating per-file Rclone child processes during transfer. |
| **Account & namespace binding** | `CloudAccountBinding` computes the exact same SHA-256 JSON digest over `(Provider, Name, Scope, Account, RootId, RootFolderId, TeamDriveId, AppFolder, ClientId, ApplicationRoot)` as `CloudPublisher`, ensuring identical account-swap protection and MCP scope binding across both direct cloud engines. |

## Memory Bounds and Streaming Pipeline

All payload buffers are rented through `BoundedBufferPool` (an `ArrayPool<byte>` wrapper with atomic active/peak byte accounting and a hard byte ceiling tied to `MigrationRequest.MemoryBudgetMiB`):

1. **Zero local payload staging**: `NativeCloudTransferEngine.SupportsZeroLocalFileCopies` is `true`. No temporary local files, mounts, or disk caches are created. As with all user-space processes, OS virtual-memory paging and provider-side storage processing remain outside application control and are noted in the preflight plan.
2. **Large/chunked stream lanes**:
   - Chunk size defaults to `BufferMiB * 1 MiB` (1–256 MiB), which is always an exact multiple of Google Drive's `256 KiB` (`262,144`-byte) resumable upload quantum.
   - When `2 * BufferMiB * EffectiveParallelTransfers <= MemoryBudgetMiB`, double buffering is enabled: a per-stream `SemaphoreSlim(2, 2)` and 1-slot bounded channel allow the source reader to prefetch and hash chunk `N + 1` while the uploader transmits chunk `N`, strictly bounding each lane to at most `2 * BufferMiB`.
   - When the memory budget only covers one buffer per worker (or a file fits in a single chunk), single buffering rents at most `min(file.Length, chunkBytes)` at a time.
3. **Small-file RAM prefetch pipeline**:
   - Nearby files in windows of 128 are grouped so batches of small files (`0 < Length <= min(1 MiB, chunkBytes / 4)`, further capped by `HardLimitBytes / (4 * MaximumParallel)`) stream concurrently through a bounded producer/consumer channel using pooled buffers.
   - Each prefetched payload is verified for exact byte length, EOF, and reviewed source MD5/SHA-256 digests before entering the upload queue.
   - All `PooledPayload` instances are disposed in `finally` blocks (including channel drain on error or cancellation), returning active rented bytes to `0`.

## Resumable Upload & Create-Only Publication State Machines (#45)

Both adapters enforce **create-only** publication so existing destination objects are never silently overwritten:

```mermaid
stateDiagram-v2
    [*] --> BindAccounts: Revalidate source & destination bindings
    BindAccounts --> ReserveTarget: Google generateIds(32) / Yandex .drivemover-*.partial
    ReserveTarget --> EmptyCreate: Length == 0
    ReserveTarget --> MultipartSingleShot: Google Length <= 256 KiB
    ReserveTarget --> ResumableOrStaged: Multi-chunk / Yandex stream

    EmptyCreate --> VerifyCommit: POST metadata / PUT 0-byte stage + move
    MultipartSingleShot --> VerifyCommit: POST uploadType=multipart

    state ResumableOrStaged {
        [*] --> StreamChunk: Read source + IncrementalHash (SHA-256, MD5, SHA-1)
        StreamChunk --> AbortUncommitted: Source hash/size mismatch
        StreamChunk --> PutChunk: PUT Content-Range (Google) / Signed PUT (Yandex)
        PutChunk --> Query308: 429 / 5xx / 401 / partial 308 Range
        Query308 --> PutChunk: Google PUT bytes */total -> resume from Range + 1
        PutChunk --> StreamChunk: HTTP 308 Range acknowledged
        PutChunk --> MoveStage: Final chunk committed (Yandex POST move overwrite=false)
    }

    AbortUncommitted --> [*]: DELETE session / DELETE .partial (fail closed)
    MoveStage --> VerifyCommit
    VerifyCommit --> PostCopyListing: VerifyCommitted(Size + SHA-256/SHA-1/MD5)
    PostCopyListing --> [*]
```

### Google Drive v3 (`GoogleDriveNativeAdapter`)
- **Account & quota**: Queries `GET /drive/v3/about?fields=user(permissionId),storageQuota(limit,usage)` to bind `permissionId` and compute free destination capacity.
- **Listing & duplicate detection**: Walks folders breadth-first (`pageSize=1000`, `supportsAllDrives=true`, `includeItemsFromAllDrives=true`), rejects `incompleteSearch: true` as transient, flags `application/vnd.google-apps.*` native documents as blocking preflight issues before size filtering, and throws `DuplicateCloudPathException` whenever a folder contains duplicate sibling names.
- **Create-only IDs**: Reserves IDs in batches of 32 from `GET /drive/v3/files/generateIds` and binds each destination path to its reserved ID across retries (`TryGetExistingCommittedObjectAsync` prevents duplicates if a prior response dropped after server commit).
- **Resumable `308` recovery**: Initiates `POST /upload/drive/v3/files?uploadType=resumable`, validates the returned `Location` header against `www.googleapis.com` / `upload.googleapis.com` over HTTPS, and uploads `256 KiB`-aligned chunks. On `429`, `5xx`, `401`, or partial `308` `Range: bytes=0-N` acknowledgements, queries `PUT` with `Content-Range: bytes */total` and resumes from `serverCommittedOffset` without re-uploading acknowledged bytes. If source stream integrity fails before final commit, issues `DELETE` against the session URI so tampered bytes are never published.

### Yandex Disk v1 (`YandexDiskNativeAdapter`)
- **Account, `app_folder`, & overdrive detection**: Queries `GET /v1/disk?fields=user.uid,total_space,used_space` (and `GET /v1/disk/resources?path=app:/&fields=type,resource_id` when `app_folder` is enabled). Flags `used_space > total_space` via `TransferLimits.SourceStorageRestricted`.
- **Signed URL isolation**: Validates download and upload `href` targets against HTTPS `.yandex.net`, `.yandex.ru`, and `.yandex.com` suffixes and never attaches `Authorization: OAuth` headers to signed storage URLs.
- **Staged create-only publication**: Requests `GET /v1/disk/resources/upload?path=.../.drivemover-<guid>.partial&overwrite=false`, streams payload slices through `TransferLimits`, polls async operation status when `operation_id` is returned, verifies the staged cloud resource's `sha256`/`md5` against the in-flight `StreamedDigests` (deleting the `.partial` resource permanently on integrity mismatch), and publishes via `POST /v1/disk/resources/move?overwrite=false`. Active stage paths are tracked in `TransferLimits.RecordRecovery` so interrupted jobs report any retained `.partial` path.

## Rate Limits, OAuth Refresh, and Verification

- **Rate limiting & live tuning**: Every HTTP request passes through `TransferLimits.ApiAsync`, and payload writes pace in `256 KiB` slices through `TransferLimits.BandwidthAsync`. HTTP `429` (`TooManyRequests`), `503` (`ServiceUnavailable`), and `403` provider rate-limit reasons parse `Retry-After` (delta or HTTP-date, clamped to 5 minutes) and call `TransferLimits.RateLimited(retryAfter)`, which halves `TransferTuning` concurrency in automatic mode and backs off all workers in the job.
- **401 refresh & account-swap rejection**: On HTTP `401` or expiring tokens, `NativeCloudAuthSource` serializes OAuth2 refresh per connection. Before any refreshed token is used for a source read or destination write, `NativeCloudTransport` re-queries `GetAccountAsync` and compares `AccountBinding` against the reviewed plan; a changed account or root fails closed immediately.
- **Three-stage verification**:
  1. **Source read verification**: Exact byte length, trailing EOF probe, and incremental SHA-256 + MD5 + SHA-1 comparison against reviewed `SourceHashes` before committing the final upload chunk.
  2. **Commit verification**: Immediate check of the destination provider's committed object metadata (`Size` and at least one matching cryptographic/provider digest).
  3. **Post-copy remote verification**: Independent recursive listing of both source and destination trees verifying every reviewed file's size, timestamp, and common provider hash (`sha256`, `sha1`, or `md5`) plus every planned destination directory.

## Rclone Parity Validation

`NativeCloudTransportTests` validates side-by-side behavioral parity between `RcloneTransferEngine` and `NativeCloudTransferEngine` against an in-memory Google Drive v3 + Yandex Disk v1 HTTP server in both directions (`Yandex -> Google Drive` and `Google Drive -> Yandex Disk`), confirming identical:
- `AccountBinding` digests, quota reporting, and `MigrationInspectionStage` events
- File dispositions (`Copy`, `Identical`, `Conflict`), directory lists, and skipped filter counts
- Blocking `PlanIssue` diagnostics for conflicts, Google Docs native items (`application/vnd.google-apps.*`), insufficient capacity, and unsafe path encodings
- Interruption retry behavior (revalidating plans and skipping files already committed on prior attempts)
- Post-copy `MigrationResult` counts (`ProviderVerified`, `FilesVerified`, `BytesVerified`, `BytesCopied`, and `VerificationIssues`)

## Remaining Limitations

- **Supported provider pair**: Direct cloud migrations currently require one Google Drive endpoint and one Yandex Disk endpoint with `Copy` action and `VerifyOrFail` conflict policy. Same-provider remote copies, remote `MoveAfterVerification` source deletion, `KeepBoth`, and `ReplaceApproved` remain disabled on direct cloud routes.
- **Yandex single-PUT streaming**: Yandex Disk's public REST API v1 upload URL accepts a single streamed `PUT` per staged resource rather than Google-style `308` byte-range chunk resumption; if a Yandex upload connection drops mid-stream, `NativeCloudTransport` retries the file from byte `0` into a fresh or verified `.partial` stage (while byte-range resumption is supported when Yandex is the download source).
- **Provider-native documents**: Google Docs/Sheets/Slides (`application/vnd.google-apps.*`) have no raw binary stream or provider checksum and continue to block preflight review unless excluded by filters or selection.
- **OAuth onboarding**: Interactive browser OAuth consent (`connections connect` / `reconnect`) and DPAPI-encrypted `rclone.conf` management continue to use `CloudConnections`; `CloudConnectionsAuthBridge` consumes those authorized tokens natively during `DirectCloud` planning, transfer, and verification.
- **Live sandbox verification**: Automated CI tests exercise deterministic synthetic data against an in-memory HTTP server. Live provider sandbox validation remains opt-in (`DRIVEMOVER_LIVE_SANDBOX=1`) and requires dedicated non-personal Google Drive and writable Yandex Disk test accounts.
