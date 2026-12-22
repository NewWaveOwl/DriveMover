using System.Security.AccessControl;
using System.Security.Principal;
using static DriveMover.Engines.Native.NativePathSafety;

namespace DriveMover.Engines.Native;

public sealed record StagingPurgeResult(string WorkspacePath, int RemovedFiles, long ReclaimedBytes);
public sealed record StagingStatus(string WorkspacePath, bool Exists, int ActiveStageFiles, long UsedBytes, long? AvailableVolumeBytes);

public sealed class DiskStagingWorkspace : IDisposable
{
    public const string WorkspaceFolderName = ".drivemover-staging";
    public const string StageFilePrefix = ".drivemover-stage-";
    public const string StageFileSuffix = ".tmp";

    private readonly object _gate = new();
    private readonly Queue<Waiter> _waiters = new();
    private long _leasedBytes;
    private bool _disposed;

    private DiskStagingWorkspace(string baseDirectory, string workspaceDirectory, long budgetBytes)
    {
        BaseDirectory = baseDirectory;
        WorkspaceDirectory = workspaceDirectory;
        BudgetBytes = budgetBytes;
    }

    public string BaseDirectory { get; }
    public string WorkspaceDirectory { get; }
    public long BudgetBytes { get; }

    public long ActiveBytes
    {
        get { lock (_gate) return _leasedBytes; }
    }

    public static string ValidateAndNormalizeRoot(string stagingDirectory, string canonicalSource,
        string canonicalDestination, bool sourceIsDirectory)
    {
        var normalized = Normalize(stagingDirectory);
        CheckAncestors(normalized);
        var attributes = RequireSafeExisting(normalized);
        if (!attributes.HasFlag(FileAttributes.Directory))
            throw new IOException("Temporary disk-staging path must be an existing directory.");

        var canonicalStaging = CanonicalOverlapPath(normalized);
        if (Equal(canonicalStaging, canonicalSource) || Equal(canonicalStaging, canonicalDestination) ||
            IsWithin(canonicalStaging, canonicalDestination) || IsWithin(canonicalDestination, canonicalStaging) ||
            (sourceIsDirectory && (IsWithin(canonicalStaging, canonicalSource) || IsWithin(canonicalSource, canonicalStaging))) ||
            (!sourceIsDirectory && Equal(canonicalSource, Path.Combine(canonicalStaging, Path.GetFileName(canonicalSource)))))
        {
            throw new IOException("Temporary disk-staging directory must not overlap with the source or destination.");
        }

        var workspace = Path.Combine(normalized, WorkspaceFolderName);
        if (TryAttributes(workspace) is { } existing)
        {
            if (IsUnsupported(existing) || !existing.HasFlag(FileAttributes.Directory))
                throw new NotSupportedException("Temporary disk-staging workspace contains an unsupported entry or link.");
        }
        return normalized;
    }

    public static DiskStagingWorkspace Open(string stagingDirectory, int budgetMiB,
        string? canonicalSource = null, string? canonicalDestination = null, bool sourceIsDirectory = true)
    {
        if (budgetMiB is < 1 or > 1048576)
            throw new ArgumentOutOfRangeException(nameof(budgetMiB), "Temporary disk-staging budget must be between 1 and 1048576 MiB.");

        var normalized = canonicalSource is not null && canonicalDestination is not null
            ? ValidateAndNormalizeRoot(stagingDirectory, canonicalSource, canonicalDestination, sourceIsDirectory)
            : ValidateStandaloneRoot(stagingDirectory);

        PurgeOwnedArtifacts(normalized);
        var workspace = EnsurePrivateWorkspace(normalized);
        return new DiskStagingWorkspace(normalized, workspace, budgetMiB * 1048576L);
    }

    public async Task<StageLease> LeaseAsync(long fileBytes, CancellationToken cancellationToken)
    {
        if (fileBytes < 0) throw new ArgumentOutOfRangeException(nameof(fileBytes));
        if (fileBytes > BudgetBytes)
            throw new IOException($"File of {fileBytes:N0} bytes exceeds the configured temporary disk-staging budget ({BudgetBytes:N0} bytes).");

        Task? waitTask = null;
        Waiter? waiter = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_waiters.Count == 0 && _leasedBytes + fileBytes <= BudgetBytes)
            {
                _leasedBytes += fileBytes;
            }
            else
            {
                waiter = new Waiter(fileBytes);
                _waiters.Enqueue(waiter);
                waitTask = waiter.Completion.Task;
            }
        }

        if (waitTask is not null)
        {
            try
            {
                await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                CancelWaiter(waiter!);
                throw;
            }
        }

        var path = Path.Combine(WorkspaceDirectory, $"{StageFilePrefix}{Guid.NewGuid():N}{StageFileSuffix}");
        return new StageLease(this, path, fileBytes);
    }

    public static StagingStatus Inspect(string stagingDirectory)
    {
        var normalized = ValidateStandaloneRoot(stagingDirectory);
        var workspace = Path.Combine(normalized, WorkspaceFolderName);
        var available = AvailableVolumeBytes(normalized);
        if (TryAttributes(workspace) is not { } attributes)
            return new StagingStatus(workspace, false, 0, 0, available);
        if (IsUnsupported(attributes) || !attributes.HasFlag(FileAttributes.Directory))
            throw new NotSupportedException("Temporary disk-staging workspace is an unsupported link or non-directory.");

        var count = 0;
        long bytes = 0;
        foreach (var entry in Directory.EnumerateFiles(workspace))
        {
            var name = Path.GetFileName(entry);
            if (!IsOwnedStageFileName(name)) continue;
            var info = new FileInfo(entry);
            if (!info.Exists || IsUnsupported(info.Attributes)) continue;
            count++;
            bytes += info.Length;
        }
        return new StagingStatus(workspace, true, count, bytes, available);
    }

    public static StagingPurgeResult PurgeOwnedArtifacts(string? stagingDirectory)
    {
        if (string.IsNullOrWhiteSpace(stagingDirectory))
            return new StagingPurgeResult("", 0, 0);

        string normalized;
        try { normalized = ValidateStandaloneRoot(stagingDirectory); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new StagingPurgeResult(Path.Combine(Path.GetFullPath(stagingDirectory), WorkspaceFolderName), 0, 0);
        }

        var workspace = Path.Combine(normalized, WorkspaceFolderName);
        if (TryAttributes(workspace) is not { } attributes)
            return new StagingPurgeResult(workspace, 0, 0);
        if (IsUnsupported(attributes) || !attributes.HasFlag(FileAttributes.Directory))
            throw new NotSupportedException("Refusing to clean a staging workspace that is a link or non-directory.");

        var removed = 0;
        long reclaimed = 0;
        foreach (var file in Directory.GetFiles(workspace))
        {
            var name = Path.GetFileName(file);
            if (!IsOwnedStageFileName(name)) continue;
            var fileAttr = TryAttributes(file);
            if (!fileAttr.HasValue || IsUnsupported(fileAttr.Value)) continue;
            try
            {
                var length = new FileInfo(file).Length;
                File.Delete(file);
                removed++;
                reclaimed += length;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(workspace).Any())
                Directory.Delete(workspace, recursive: false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return new StagingPurgeResult(workspace, removed, reclaimed);
    }

    public static long? AvailableVolumeBytes(string directory)
    {
        try
        {
            var normalized = Normalize(directory);
            var drive = DriveInfo.GetDrives()
                .Where(item => Equal(Normalize(item.RootDirectory.FullName), normalized) ||
                               IsWithin(normalized, Normalize(item.RootDirectory.FullName)))
                .OrderByDescending(item => item.RootDirectory.FullName.Length)
                .FirstOrDefault();
            return drive?.IsReady == true ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        List<Waiter> cancelled = [];
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            while (_waiters.TryDequeue(out var waiter)) cancelled.Add(waiter);
        }
        foreach (var waiter in cancelled)
            waiter.Completion.TrySetCanceled();
        try { PurgeOwnedArtifacts(BaseDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private void Release(string path, long bytes)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        List<Waiter> granted = [];
        lock (_gate)
        {
            _leasedBytes = Math.Max(0, _leasedBytes - bytes);
            PumpWaitersLocked(granted);
        }
        foreach (var waiter in granted)
            waiter.Completion.TrySetResult();
    }

    private void CancelWaiter(Waiter target)
    {
        List<Waiter> granted = [];
        lock (_gate)
        {
            if (target.Granted)
            {
                _leasedBytes = Math.Max(0, _leasedBytes - target.Bytes);
            }
            else
            {
                target.Cancelled = true;
            }
            PumpWaitersLocked(granted);
        }
        foreach (var waiter in granted)
            waiter.Completion.TrySetResult();
    }

    private void PumpWaitersLocked(List<Waiter> granted)
    {
        while (_waiters.TryPeek(out var next))
        {
            if (next.Cancelled)
            {
                _waiters.Dequeue();
                continue;
            }
            if (_disposed || _leasedBytes + next.Bytes > BudgetBytes)
                break;
            _waiters.Dequeue();
            _leasedBytes += next.Bytes;
            next.Granted = true;
            granted.Add(next);
        }
    }

    private static bool IsOwnedStageFileName(string name) =>
        name.StartsWith(StageFilePrefix, StringComparison.Ordinal) &&
        name.EndsWith(StageFileSuffix, StringComparison.Ordinal);

    private static string ValidateStandaloneRoot(string stagingDirectory)
    {
        var normalized = Normalize(stagingDirectory);
        CheckAncestors(normalized);
        var attributes = RequireSafeExisting(normalized);
        if (!attributes.HasFlag(FileAttributes.Directory))
            throw new IOException("Temporary disk-staging path must be an existing directory.");
        return normalized;
    }

    private static string EnsurePrivateWorkspace(string normalizedBase)
    {
        var workspace = Path.Combine(normalizedBase, WorkspaceFolderName);
        CheckAncestors(normalizedBase);
        if (TryAttributes(workspace) is { } existing && (IsUnsupported(existing) || !existing.HasFlag(FileAttributes.Directory)))
            throw new NotSupportedException("Temporary disk-staging workspace contains an unsupported link or file.");

        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("Current user is unavailable.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var dir = new DirectoryInfo(workspace);
            if (!dir.Exists) dir.Create(security);
            else dir.SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        CheckAncestors(workspace);
        RequireSafeExisting(workspace);
        return workspace;
    }

    private sealed class Waiter(long bytes)
    {
        public long Bytes { get; } = bytes;
        public bool Granted { get; set; }
        public bool Cancelled { get; set; }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class StageLease : IAsyncDisposable, IDisposable
    {
        private DiskStagingWorkspace? _owner;
        private readonly long _bytes;

        internal StageLease(DiskStagingWorkspace owner, string stageFilePath, long bytes)
        {
            _owner = owner;
            StageFilePath = stageFilePath;
            _bytes = bytes;
        }

        public string StageFilePath { get; }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(StageFilePath, _bytes);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
