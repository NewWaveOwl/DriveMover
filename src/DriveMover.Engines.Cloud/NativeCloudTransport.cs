using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Cloud;

/// <summary>
/// Bounded, zero-local-copy cloud-to-cloud streaming transport with small-file RAM prefetching,
/// single/double-buffered chunked streaming, byte-range download recovery, incremental
/// SHA-256/MD5/SHA-1 digest verification, and verified account-binding enforcement.
/// </summary>
public sealed class NativeCloudTransport
{
    private static readonly TimeSpan VerifiedTokenCacheTtl = TimeSpan.FromSeconds(30);

    private readonly ICloudAuthSource _authSource;
    private readonly Dictionary<string, ICloudProviderAdapter> _adapters;
    private readonly BoundedBufferPool? _sharedBufferPool;
    private readonly int? _chunkSizeBytesOverride;

    public NativeCloudTransport(
        ICloudAuthSource authSource,
        IEnumerable<ICloudProviderAdapter>? adapters = null,
        BoundedBufferPool? bufferPool = null,
        int? chunkSizeBytesOverride = null)
    {
        ArgumentNullException.ThrowIfNull(authSource);
        if (chunkSizeBytesOverride is <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSizeBytesOverride), "Chunk size override must be positive.");

        _authSource = authSource;
        _sharedBufferPool = bufferPool;
        _chunkSizeBytesOverride = chunkSizeBytesOverride;

        var configured = adapters?.ToArray() ??
        [
            new GoogleDriveNativeAdapter(),
            new YandexDiskNativeAdapter()
        ];

        _adapters = new Dictionary<string, ICloudProviderAdapter>(StringComparer.Ordinal);
        foreach (var adapter in configured)
        {
            ArgumentNullException.ThrowIfNull(adapter);
            _adapters[adapter.ProviderId] = adapter;
        }
    }

    public ICloudAuthSource AuthSource => _authSource;
    public BoundedBufferPool? SharedBufferPool => _sharedBufferPool;

    public ICloudProviderAdapter GetAdapter(string providerId) =>
        _adapters.TryGetValue(providerId, out var adapter)
            ? adapter
            : throw new NotSupportedException($"Unsupported cloud provider '{providerId}'.");

    public async Task<string> GetAccountBindingAsync(string connectionName, CancellationToken cancellationToken = default) =>
        (await BindAccountAsync(connectionName, expectedAccountBinding: null, cancellationToken)).Account.AccountBinding;

    public Task<(CloudAccessToken Token, CloudAccountInfo Account)> BindAccountAsync(
        string connectionName,
        string? expectedAccountBinding,
        CancellationToken cancellationToken = default) =>
        BindAccountCoreAsync(connectionName, expectedAccountBinding, initialForceRefresh: false, cancellationToken);

    private async Task<(CloudAccessToken Token, CloudAccountInfo Account)> BindAccountCoreAsync(
        string connectionName,
        string? expectedAccountBinding,
        bool initialForceRefresh,
        CancellationToken cancellationToken)
    {
        var forceRefresh = initialForceRefresh;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var token = await _authSource.GetAccessTokenAsync(connectionName, forceRefresh, cancellationToken);
                var adapter = GetAdapter(token.Config.Provider);
                var account = await adapter.GetAccountAsync(token, cancellationToken);
                if (expectedAccountBinding is not null &&
                    !account.AccountBinding.Equals(expectedAccountBinding, StringComparison.Ordinal))
                    throw new IOException($"Connection '{connectionName}' account or root changed since review. Review a new migration plan.");

                return (token, account);
            }
            catch (CloudTransportException ex) when (attempt < 3 && ex.IsRetryable)
            {
                forceRefresh = ex.Failure == CloudFailureKind.Authentication;
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(4000, 200 * Math.Pow(2, attempt)));
                TransferLimits.RetryAt = DateTimeOffset.UtcNow + delay;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
            }
        }
    }

    public async Task<Dictionary<string, CloudRemoteEntry>> ListRecursiveAsync(
        string connectionName,
        string expectedAccountBinding,
        string rootFolder,
        bool allowMissingRoot,
        Action<int>? onDiscovered = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedAccountBinding);
        var forceRefresh = false;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var (token, account) = await BindAccountCoreAsync(connectionName, expectedAccountBinding, forceRefresh, cancellationToken);
                if (account.StorageRestricted)
                    TransferLimits.SourceStorageRestricted = true;

                var adapter = GetAdapter(token.Config.Provider);
                return await adapter.ListRecursiveAsync(token, rootFolder, allowMissingRoot, onDiscovered, cancellationToken);
            }
            catch (CloudTransportException ex) when (attempt < 3 && ex.IsRetryable)
            {
                forceRefresh = ex.Failure == CloudFailureKind.Authentication;
                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(4000, 200 * Math.Pow(2, attempt)));
                TransferLimits.RetryAt = DateTimeOffset.UtcNow + delay;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
            }
        }
    }

    internal async Task ExecuteBatchAsync(
        MigrationRequest request,
        string sourceConnectionName,
        string sourceAccountBinding,
        string destinationConnectionName,
        string destinationAccountBinding,
        IReadOnlyList<string> destinationRelativeFolders,
        PlannedFile[] pendingFiles,
        int effectiveParallelism,
        bool doubleBuffered,
        Action onFolderPrepared,
        Action<PlannedFile, long> onFileProgress,
        Action onRetry,
        Action<PlannedFile> onFilePublished,
        CancellationToken cancellationToken)
    {
        var sourceEndpoint = await _authSource.GetEndpointAsync(sourceConnectionName, cancellationToken);
        var destinationEndpoint = await _authSource.GetEndpointAsync(destinationConnectionName, cancellationToken);
        var sourceAdapter = GetAdapter(sourceEndpoint.Provider);
        var destinationAdapter = GetAdapter(destinationEndpoint.Provider);

        var budgetBytes = request.MemoryBudgetMiB * 1048576L;
        var pool = _sharedBufferPool ?? new BoundedBufferPool(budgetBytes);
        var chunkSizeBytes = ResolveAlignedChunkSize(request.BufferMiB, destinationAdapter.Capabilities, pool.HardLimitBytes);

        using var tokenCache = new AttemptTokenCache(this);
        using var uploadSession = destinationAdapter.CreateUploadSession(destinationAccountBinding);

        await destinationAdapter.EnsureDirectoriesAsync(
            uploadSession,
            (forceRefresh, ct) => tokenCache.GetVerifiedTokenAsync(
                destinationConnectionName,
                destinationAccountBinding,
                isSource: false,
                forceRefresh,
                isRetry: forceRefresh,
                ct),
            destinationRelativeFolders,
            effectiveParallelism,
            onFolderPrepared,
            cancellationToken);

        if (pendingFiles.Length == 0)
            return;

        var tuning = TransferTuning.Current ?? new TransferTuning(request);
        using var tuningScope = tuning.Attach();

        await RunSmallAndLargeFilePipelineAsync(
            pendingFiles,
            chunkSizeBytes,
            doubleBuffered,
            tuning,
            pool,
            (file, ct) => TryPrefetchSmallFileAsync(
                file,
                sourceConnectionName,
                sourceAccountBinding,
                sourceAdapter,
                tokenCache,
                pool,
                ct),
            async (file, prefetched, ct) =>
            {
                try
                {
                    await TransferSingleFileAsync(
                        file,
                        sourceConnectionName,
                        sourceAccountBinding,
                        sourceAdapter,
                        destinationConnectionName,
                        destinationAccountBinding,
                        destinationAdapter,
                        uploadSession,
                        tokenCache,
                        pool,
                        chunkSizeBytes,
                        doubleBuffered,
                        prefetched,
                        bytes => onFileProgress(file, bytes),
                        onRetry,
                        ct);
                    onFilePublished(file);
                }
                finally
                {
                    prefetched?.Dispose();
                }
            },
            cancellationToken);
    }

    private int ResolveAlignedChunkSize(int bufferMiB, CloudProviderCapabilities destinationCapabilities, long hardLimitBytes)
    {
        var requested = _chunkSizeBytesOverride ?? checked(bufferMiB * 1024 * 1024);
        var alignment = Math.Max(1, destinationCapabilities.ResumableChunkAlignmentBytes);
        if (hardLimitBytes < long.MaxValue && requested > hardLimitBytes)
            requested = (int)Math.Min(int.MaxValue, hardLimitBytes);

        if (alignment > 1 && requested >= alignment)
            requested -= requested % alignment;

        return Math.Max(alignment, requested);
    }

    private static async Task RunSmallAndLargeFilePipelineAsync(
        PlannedFile[] files,
        int chunkSizeBytes,
        bool doubleBuffered,
        TransferTuning tuning,
        BoundedBufferPool pool,
        Func<PlannedFile, CancellationToken, Task<PrefetchedPayload?>> prefetchAsync,
        Func<PlannedFile, PrefetchedPayload?, CancellationToken, Task> publishAsync,
        CancellationToken cancellationToken)
    {
        var maximum = Math.Max(1, tuning.Status.MaximumParallel);
        var baseSmallThreshold = Math.Min(1048576L, chunkSizeBytes / 4);
        var poolSmallCap = pool.HardLimitBytes == long.MaxValue
            ? baseSmallThreshold
            : pool.HardLimitBytes / Math.Max(1L, 4L * maximum);
        var smallThreshold = Math.Min(baseSmallThreshold, poolSmallCap);

        bool IsSmall(PlannedFile file) => smallThreshold > 0 && file.Length > 0 && file.Length <= smallThreshold;

        async Task ExecuteUploadAsync(PlannedFile file, PrefetchedPayload? prefetched, CancellationToken ct)
        {
            await tuning.RunAsync(() => publishAsync(file, prefetched, ct), ct);
            tuning.Feedback(throttled: false);
        }

        const int reorderWindow = 128;
        for (var offset = 0; offset < files.Length; offset += reorderWindow)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = new ArraySegment<PlannedFile>(files, offset, Math.Min(reorderWindow, files.Length - offset));
            batch.OrderByDescending(IsSmall).ToArray().CopyTo(files, offset);
        }

        var effectiveDoubleBuffered = doubleBuffered &&
            (pool.HardLimitBytes == long.MaxValue || pool.HardLimitBytes >= 2L * chunkSizeBytes);
        var buffersPerStream = effectiveDoubleBuffered ? 2 : 1;
        var maxStreamsFromPool = pool.HardLimitBytes == long.MaxValue
            ? tuning.Status.StreamLimit
            : (int)Math.Clamp(pool.HardLimitBytes / Math.Max(1L, (long)buffersPerStream * chunkSizeBytes), 1, Math.Max(1, tuning.Status.StreamLimit));
        var streamParallelism = Math.Max(1, Math.Min(tuning.Status.StreamLimit, maxStreamsFromPool));

        for (var start = 0; start < files.Length;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var smallGroup = IsSmall(files[start]);
            var end = start + 1;
            while (end < files.Length && IsSmall(files[end]) == smallGroup)
                end++;

            var group = new ArraySegment<PlannedFile>(files, start, end - start);
            start = end;

            if (!smallGroup || group.Count < 2)
            {
                await Parallel.ForEachAsync(
                    group,
                    new ParallelOptions { MaxDegreeOfParallelism = streamParallelism, CancellationToken = cancellationToken },
                    async (file, ct) => await ExecuteUploadAsync(file, prefetched: null, ct));
                continue;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var options = new ParallelOptions { MaxDegreeOfParallelism = maximum, CancellationToken = stop.Token };
            var ready = Channel.CreateBounded<(PlannedFile File, PrefetchedPayload? Prefetched)>(maximum);

            async Task ProduceSmallAsync()
            {
                try
                {
                    await Parallel.ForEachAsync(group, options, async (file, ct) =>
                    {
                        PrefetchedPayload? data = null;
                        await tuning.RunAsync(async () =>
                        {
                            data = await prefetchAsync(file, ct);
                        }, ct);

                        try
                        {
                            await ready.Writer.WriteAsync((file, data), ct);
                            data = null;
                        }
                        finally
                        {
                            data?.Dispose();
                        }
                    });
                }
                catch
                {
                    await stop.CancelAsync();
                    throw;
                }
                finally
                {
                    ready.Writer.TryComplete();
                }
            }

            async Task ConsumeSmallAsync()
            {
                try
                {
                    await Parallel.ForEachAsync(ready.Reader.ReadAllAsync(stop.Token), options, async (item, ct) =>
                    {
                        await ExecuteUploadAsync(item.File, item.Prefetched, ct);
                    });
                }
                catch
                {
                    await stop.CancelAsync();
                    throw;
                }
                finally
                {
                    while (ready.Reader.TryRead(out var leftover))
                        leftover.Prefetched?.Dispose();
                }
            }

            var produceTask = ProduceSmallAsync();
            var consumeTask = ConsumeSmallAsync();
            try
            {
                await Task.WhenAll(produceTask, consumeTask);
            }
            catch
            {
                while (ready.Reader.TryRead(out var leftover))
                    leftover.Prefetched?.Dispose();
                RethrowPrimaryFailure(produceTask, consumeTask, cancellationToken);
                throw;
            }
        }
    }

    private static async Task<PrefetchedPayload?> TryPrefetchSmallFileAsync(
        PlannedFile file,
        string sourceConnectionName,
        string sourceAccountBinding,
        ICloudProviderAdapter sourceAdapter,
        AttemptTokenCache tokenCache,
        BoundedBufferPool pool,
        CancellationToken cancellationToken)
    {
        var sourceLocation = RemoteLocation.Parse(file.SourcePath);
        if (sourceLocation.Name != sourceConnectionName)
            throw new IOException("Unexpected source connection.");
        if (!CloudPathSafety.CanPublishPath(sourceLocation.Folder))
            return null;

        var exactLength = checked((int)file.Length);
        PooledPayload? payload = null;
        try
        {
            var sourceToken = await tokenCache.GetVerifiedTokenAsync(
                sourceConnectionName,
                sourceAccountBinding,
                isSource: true,
                forceRefresh: false,
                isRetry: false,
                cancellationToken);

            payload = pool.Rent(exactLength);
            await using (var stream = await sourceAdapter.OpenReadAsync(sourceToken, file, sourceLocation.Folder, 0, cancellationToken))
            {
                var filled = 0;
                while (filled < exactLength)
                {
                    var read = await stream.ReadAsync(payload.Memory[filled..], cancellationToken);
                    if (read == 0)
                        throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Source object ended before reviewed size.");
                    filled += read;
                }
                await CloudHttpHelpers.RequireEofAsync(stream, cancellationToken);
            }

            var digests = StreamedDigests.FromSpan(payload.Slice(exactLength));
            digests.VerifyMatches(file.SourceHashes, "Source checksum changed before publication.");
            var completed = new PrefetchedPayload(payload, digests);
            payload = null;
            return completed;
        }
        catch (CloudTransportException ex) when (ex.IsRetryable)
        {
            // Fall back to the main transfer path so full retry/backoff and token re-binding run cleanly.
            return null;
        }
        finally
        {
            payload?.Dispose();
        }
    }

    private static async Task TransferSingleFileAsync(
        PlannedFile file,
        string sourceConnectionName,
        string sourceAccountBinding,
        ICloudProviderAdapter sourceAdapter,
        string destinationConnectionName,
        string destinationAccountBinding,
        ICloudProviderAdapter destinationAdapter,
        ICloudUploadSession uploadSession,
        AttemptTokenCache tokenCache,
        BoundedBufferPool pool,
        int chunkSizeBytes,
        bool doubleBuffered,
        PrefetchedPayload? prefetched,
        Action<long> onProgress,
        Action onRetry,
        CancellationToken cancellationToken)
    {
        var sourceLocation = RemoteLocation.Parse(file.SourcePath);
        var destinationLocation = RemoteLocation.Parse(file.DestinationPath);
        if (sourceLocation.Name != sourceConnectionName)
            throw new IOException("Unexpected source connection.");
        if (destinationLocation.Name != destinationConnectionName || !CloudPathSafety.CanPublishPath(destinationLocation.Folder))
            throw new IOException("The reviewed destination path cannot be published safely.");

        var effectiveDoubleBuffered = doubleBuffered &&
            file.Length > chunkSizeBytes &&
            (pool.HardLimitBytes == long.MaxValue || pool.HardLimitBytes >= 2L * chunkSizeBytes);

        var forceSourceRefresh = false;
        var forceDestinationRefresh = false;
        StreamedDigests? lastStreamedDigests = prefetched?.Digests;

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Verify both source and destination account bindings before writing any destination metadata or bytes.
                _ = await tokenCache.GetVerifiedTokenAsync(
                    destinationConnectionName,
                    destinationAccountBinding,
                    isSource: false,
                    forceDestinationRefresh,
                    isRetry: attempt > 0,
                    cancellationToken);
                forceDestinationRefresh = false;

                _ = await tokenCache.GetVerifiedTokenAsync(
                    sourceConnectionName,
                    sourceAccountBinding,
                    isSource: true,
                    forceSourceRefresh,
                    isRetry: attempt > 0,
                    cancellationToken);
                forceSourceRefresh = false;

                Task<CloudAccessToken> DestinationTokenProvider(bool refresh, CancellationToken ct) =>
                    tokenCache.GetVerifiedTokenAsync(
                        destinationConnectionName,
                        destinationAccountBinding,
                        isSource: false,
                        forceRefresh: refresh,
                        isRetry: refresh || attempt > 0,
                        ct);

                Task<CloudAccessToken> SourceTokenProvider(bool refresh, bool retryRead, CancellationToken ct) =>
                    tokenCache.GetVerifiedTokenAsync(
                        sourceConnectionName,
                        sourceAccountBinding,
                        isSource: true,
                        forceRefresh: refresh,
                        isRetry: refresh || retryRead || attempt > 0,
                        ct);

                StreamedDigests? attemptDigests = null;
                var uploadContext = new CloudUploadContext(
                    Session: uploadSession,
                    TokenProvider: DestinationTokenProvider,
                    File: file,
                    DestinationRemoteFolder: destinationLocation.Folder,
                    ChunkSizeBytes: chunkSizeBytes,
                    OnProgress: onProgress,
                    OnRetry: onRetry,
                    PrefetchedPayload: prefetched?.Payload.ReadOnlyMemory,
                    PrefetchedDigests: prefetched?.Digests,
                    StreamChunksAsync: async (sendChunk, ct) =>
                    {
                        StreamedDigests digests;
                        if (prefetched is not null)
                        {
                            if (file.Length > 0)
                                await sendChunk(prefetched.Payload.ReadOnlyMemory, 0, isFinalChunk: true, ct);
                            digests = prefetched.Digests;
                        }
                        else if (file.Length == 0)
                        {
                            var sourceToken = await SourceTokenProvider(refresh: false, retryRead: false, ct);
                            await using var emptyStream = await sourceAdapter.OpenReadAsync(sourceToken, file, sourceLocation.Folder, 0, ct);
                            await CloudHttpHelpers.RequireEofAsync(emptyStream, ct);
                            digests = StreamedDigests.FromSpan([]);
                            digests.VerifyMatches(file.SourceHashes, "Streamed source payload did not match reviewed source checksum.");
                        }
                        else if (effectiveDoubleBuffered)
                        {
                            digests = await StreamDoubleBufferedAsync(
                                file,
                                sourceLocation.Folder,
                                sourceAdapter,
                                SourceTokenProvider,
                                pool,
                                chunkSizeBytes,
                                onRetry,
                                sendChunk,
                                ct);
                        }
                        else
                        {
                            digests = await StreamSingleBufferedAsync(
                                file,
                                sourceLocation.Folder,
                                sourceAdapter,
                                SourceTokenProvider,
                                pool,
                                chunkSizeBytes,
                                onRetry,
                                sendChunk,
                                ct);
                        }

                        attemptDigests = digests;
                        lastStreamedDigests = digests;
                        return digests;
                    });

                var committed = await destinationAdapter.UploadAsync(uploadContext, cancellationToken);
                var digestsToVerify = attemptDigests ?? lastStreamedDigests;
                if (digestsToVerify is not null)
                {
                    digestsToVerify.VerifyCommitted(committed, file.Length);
                }
                else
                {
                    VerifyRecoveredCommit(committed, file);
                }

                return;
            }
            catch (CloudTransportException ex) when (attempt < 4 && ex.IsRetryable)
            {
                if (ex.Failure == CloudFailureKind.Authentication)
                {
                    forceSourceRefresh = true;
                    forceDestinationRefresh = true;
                }

                var delay = ex.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(8000, 250 * Math.Pow(2, attempt)));
                TransferLimits.RetryAt = DateTimeOffset.UtcNow + delay;
                onRetry();
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private static void VerifyRecoveredCommit(CloudCommittedObject committed, PlannedFile file)
    {
        if (committed.Size != file.Length)
            throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Committed destination size did not match reviewed length.");
        if (committed.Hashes.Count == 0)
            throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Destination provider returned no verifiable hash.");
        if (file.SourceHashes is { Count: > 0 } && CloudPathSafety.CommonHash(file.SourceHashes, committed.Hashes) == "")
            throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Committed destination hash did not match reviewed source digest.");
    }

    private static async Task<StreamedDigests> StreamSingleBufferedAsync(
        PlannedFile file,
        string sourceFolder,
        ICloudProviderAdapter sourceAdapter,
        Func<bool, bool, CancellationToken, Task<CloudAccessToken>> sourceTokenProvider,
        BoundedBufferPool pool,
        int chunkSizeBytes,
        Action onRetry,
        SendUploadChunkAsync sendChunk,
        CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);

        Stream? sourceStream = null;
        try
        {
            long offset = 0;
            while (offset < file.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chunkLen = (int)Math.Min(chunkSizeBytes, file.Length - offset);
                var isFinal = offset + chunkLen == file.Length;

                using var payload = pool.Rent(chunkLen);
                sourceStream = await ReadExactChunkWithRangeRecoveryAsync(
                    sourceStream,
                    file,
                    sourceFolder,
                    sourceAdapter,
                    sourceTokenProvider,
                    offset,
                    payload.Memory,
                    isFinal,
                    onRetry,
                    cancellationToken);

                var span = payload.Slice(chunkLen);
                sha256.AppendData(span);
                md5.AppendData(span);
                sha1.AppendData(span);

                StreamedDigests? finalDigests = null;
                if (isFinal)
                {
                    finalDigests = FinalizeAndVerifySourceDigests(sha256, md5, sha1, file.SourceHashes);
                }

                await sendChunk(payload.ReadOnlyMemory, offset, isFinal, cancellationToken);
                if (isFinal)
                    return finalDigests!;

                offset += chunkLen;
            }

            return StreamedDigests.FromSpan([]);
        }
        finally
        {
            if (sourceStream is not null)
                await sourceStream.DisposeAsync();
        }
    }

    private static async Task<StreamedDigests> StreamDoubleBufferedAsync(
        PlannedFile file,
        string sourceFolder,
        ICloudProviderAdapter sourceAdapter,
        Func<bool, bool, CancellationToken, Task<CloudAccessToken>> sourceTokenProvider,
        BoundedBufferPool pool,
        int chunkSizeBytes,
        Action onRetry,
        SendUploadChunkAsync sendChunk,
        CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var bufferPermits = new SemaphoreSlim(2, 2);
        var channel = Channel.CreateBounded<(PooledPayload Payload, long Offset, bool IsFinal, StreamedDigests? FinalDigests)>(1);
        StreamedDigests? completedDigests = null;

        async Task ProduceChunksAsync()
        {
            Stream? sourceStream = null;
            try
            {
                long offset = 0;
                while (offset < file.Length)
                {
                    await bufferPermits.WaitAsync(linked.Token);
                    var transferredToConsumer = false;
                    var chunkLen = (int)Math.Min(chunkSizeBytes, file.Length - offset);
                    var isFinal = offset + chunkLen == file.Length;
                    PooledPayload? payload = null;
                    try
                    {
                        payload = pool.Rent(chunkLen);
                        sourceStream = await ReadExactChunkWithRangeRecoveryAsync(
                            sourceStream,
                            file,
                            sourceFolder,
                            sourceAdapter,
                            sourceTokenProvider,
                            offset,
                            payload.Memory,
                            isFinal,
                            onRetry,
                            linked.Token);

                        var span = payload.Slice(chunkLen);
                        sha256.AppendData(span);
                        md5.AppendData(span);
                        sha1.AppendData(span);

                        StreamedDigests? finalDigests = null;
                        if (isFinal)
                        {
                            finalDigests = FinalizeAndVerifySourceDigests(sha256, md5, sha1, file.SourceHashes);
                        }

                        await channel.Writer.WriteAsync((payload, offset, isFinal, finalDigests), linked.Token);
                        transferredToConsumer = true;
                        offset += chunkLen;
                    }
                    finally
                    {
                        if (!transferredToConsumer)
                        {
                            payload?.Dispose();
                            bufferPermits.Release();
                        }
                    }
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
                await linked.CancelAsync();
                throw;
            }
            finally
            {
                if (sourceStream is not null)
                    await sourceStream.DisposeAsync();
            }
        }

        async Task ConsumeChunksAsync()
        {
            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(linked.Token))
                {
                    try
                    {
                        await sendChunk(item.Payload.ReadOnlyMemory, item.Offset, item.IsFinal, linked.Token);
                        if (item.IsFinal)
                            completedDigests = item.FinalDigests;
                    }
                    finally
                    {
                        item.Payload.Dispose();
                        bufferPermits.Release();
                    }
                }
            }
            catch
            {
                await linked.CancelAsync();
                throw;
            }
            finally
            {
                while (channel.Reader.TryRead(out var leftover))
                {
                    leftover.Payload.Dispose();
                    bufferPermits.Release();
                }
            }
        }

        var produceTask = ProduceChunksAsync();
        var consumeTask = ConsumeChunksAsync();
        try
        {
            await Task.WhenAll(produceTask, consumeTask);
        }
        catch
        {
            while (channel.Reader.TryRead(out var leftover))
            {
                leftover.Payload.Dispose();
                bufferPermits.Release();
            }
            RethrowPrimaryFailure(produceTask, consumeTask, cancellationToken);
            throw;
        }

        return completedDigests ?? throw new CloudTransportException(CloudFailureKind.Transient);
    }

    private static StreamedDigests FinalizeAndVerifySourceDigests(
        IncrementalHash sha256,
        IncrementalHash md5,
        IncrementalHash sha1,
        IReadOnlyDictionary<string, string>? expectedSourceHashes)
    {
        var digests = new StreamedDigests(
            Convert.ToHexStringLower(sha256.GetHashAndReset()),
            Convert.ToHexStringLower(md5.GetHashAndReset()),
            Convert.ToHexStringLower(sha1.GetHashAndReset()));
        digests.VerifyMatches(expectedSourceHashes, "Streamed source payload did not match reviewed source checksum.");
        return digests;
    }

    private static async Task<Stream> ReadExactChunkWithRangeRecoveryAsync(
        Stream? sourceStream,
        PlannedFile file,
        string sourceFolder,
        ICloudProviderAdapter sourceAdapter,
        Func<bool, bool, CancellationToken, Task<CloudAccessToken>> sourceTokenProvider,
        long chunkStartOffset,
        Memory<byte> destination,
        bool isFinalChunk,
        Action onRetry,
        CancellationToken cancellationToken)
    {
        var filled = 0;
        var forceRefresh = false;

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resumeByteOffset = chunkStartOffset + filled;
            try
            {
                if (sourceStream is null)
                {
                    var token = await sourceTokenProvider(forceRefresh, attempt > 0, cancellationToken);
                    forceRefresh = false;
                    sourceStream = await sourceAdapter.OpenReadAsync(token, file, sourceFolder, resumeByteOffset, cancellationToken);
                }

                while (filled < destination.Length)
                {
                    var read = await sourceStream.ReadAsync(destination[filled..], cancellationToken);
                    if (read == 0)
                        throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Source object ended before reviewed size.");
                    filled += read;
                }

                if (isFinalChunk)
                    await CloudHttpHelpers.RequireEofAsync(sourceStream, cancellationToken);

                return sourceStream;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                var currentOffset = chunkStartOffset + filled;
                var canResume = currentOffset == 0 || sourceAdapter.Capabilities.SupportsByteRangeDownload;
                if (attempt < 3 && canResume && IsRetryableReadException(ex, out var transportEx))
                {
                    if (sourceStream is not null)
                    {
                        await sourceStream.DisposeAsync();
                        sourceStream = null;
                    }

                    forceRefresh = transportEx?.Failure == CloudFailureKind.Authentication;
                    var delay = transportEx?.RetryAfter ?? TimeSpan.FromMilliseconds(Math.Min(4000, 200 * Math.Pow(2, attempt)));
                    TransferLimits.RetryAt = DateTimeOffset.UtcNow + delay;
                    onRetry();
                    if (delay > TimeSpan.Zero)
                        await Task.Delay(delay, cancellationToken);
                    continue;
                }

                if (ex is HttpRequestException httpEx)
                    throw new CloudTransportException(CloudFailureKind.Transient, innerException: httpEx);

                throw;
            }
        }
    }

    private static bool IsRetryableReadException(Exception ex, out CloudTransportException? transportException)
    {
        if (ex is CloudTransportException cte)
        {
            transportException = cte;
            return cte.IsRetryable;
        }

        if (ex is DuplicateCloudPathException)
        {
            transportException = null;
            return false;
        }

        if (ex is HttpRequestException or IOException)
        {
            transportException = null;
            return true;
        }

        transportException = null;
        return false;
    }

    private static void RethrowPrimaryFailure(Task first, Task second, CancellationToken outerCancellation)
    {
        if (outerCancellation.IsCancellationRequested)
            return;

        if (second.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) is { } secondEx)
            ExceptionDispatchInfo.Capture(secondEx).Throw();

        if (first.Exception?.Flatten().InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) is { } firstEx)
            ExceptionDispatchInfo.Capture(firstEx).Throw();
    }

    private sealed class PrefetchedPayload(PooledPayload payload, StreamedDigests digests) : IDisposable
    {
        public PooledPayload Payload { get; } = payload;
        public StreamedDigests Digests { get; } = digests;
        public void Dispose() => Payload.Dispose();
    }

    private sealed class AttemptTokenCache(NativeCloudTransport transport) : IDisposable
    {
        private sealed record CachedEntry(CloudAccessToken Token, CloudAccountInfo Account, string Revision, long VerifiedTimestamp);

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CachedEntry> _entries = new(StringComparer.Ordinal);

        public async Task<CloudAccessToken> GetVerifiedTokenAsync(
            string connectionName,
            string expectedAccountBinding,
            bool isSource,
            bool forceRefresh,
            bool isRetry,
            CancellationToken cancellationToken)
        {
            var gate = _gates.GetOrAdd(connectionName, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                var currentRevision = transport.AuthSource.Revision();
                if (!forceRefresh &&
                    !isRetry &&
                    _entries.TryGetValue(connectionName, out var cached) &&
                    cached.Revision == currentRevision &&
                    cached.Account.AccountBinding == expectedAccountBinding &&
                    !cached.Token.IsExpiringSoon &&
                    Stopwatch.GetElapsedTime(cached.VerifiedTimestamp) < VerifiedTokenCacheTtl)
                {
                    return cached.Token;
                }

                _entries.TryRemove(connectionName, out _);
                var (token, account) = await transport.BindAccountCoreAsync(
                    connectionName,
                    expectedAccountBinding,
                    initialForceRefresh: forceRefresh,
                    cancellationToken);

                if (isSource && account.StorageRestricted)
                    TransferLimits.SourceStorageRestricted = true;

                var afterRevision = transport.AuthSource.Revision();
                if (afterRevision == currentRevision)
                    _entries[connectionName] = new CachedEntry(token, account, afterRevision, Stopwatch.GetTimestamp());

                return token;
            }
            finally
            {
                gate.Release();
            }
        }

        public void Dispose()
        {
            foreach (var gate in _gates.Values)
                gate.Dispose();
        }
    }
}
