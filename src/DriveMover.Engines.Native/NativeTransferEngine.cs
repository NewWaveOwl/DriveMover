using System.Buffers;
using System.Security.Cryptography;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Engines.Native;

public sealed class NativeTransferEngine : ITransferEngine
{
    public EnginePreference Kind => EnginePreference.Native;
    public bool SupportsZeroLocalFileCopies => false;

    public async Task<MigrationResult> CopyAsync(MigrationRequest request,
        IProgress<MigrationProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (request.ZeroLocalFileCopies)
            throw new NotSupportedException("The native filesystem engine cannot guarantee zero local file copies.");
        if (request.BufferMiB is < 1 or > 256)
            throw new ArgumentOutOfRangeException(nameof(request), "Invalid buffer size.");

        var source = Path.GetFullPath(request.SourcePath);
        var destination = Path.GetFullPath(request.DestinationPath);
        if (!File.Exists(source) && !Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        if (!Directory.Exists(destination)) throw new DirectoryNotFoundException(destination);
        RejectLink(source);
        RejectDestinationAliases(destination);

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.TrimEndingDirectorySeparator(source), Path.TrimEndingDirectorySeparator(destination), comparison) ||
            (Directory.Exists(source) && IsWithin(destination, source, comparison)))
            throw new IOException("Destination cannot be the source or one of its descendants.");

        progress?.Report(new MigrationProgress(MigrationPhase.Scanning, 0, 0, 0, 0));
        var plan = await Task.Run(() => BuildPlan(source, destination, cancellationToken), cancellationToken).ConfigureAwait(false);
        var total = plan.Files.Sum(f => f.Length);
        long verifiedBytes = 0;
        var verifiedFiles = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(checked(request.BufferMiB * 1024 * 1024));
        try
        {
            foreach (var directory in plan.Directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(directory);
                RejectDestinationAliases(directory);
            }

            foreach (var entry in plan.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RejectDestinationAliases(Path.GetDirectoryName(entry.Destination)!);
                var currentVerified = verifiedBytes;
                await CopyAndVerifyAsync(entry, buffer, bytes => progress?.Report(
                    new MigrationProgress(MigrationPhase.Copying, total, currentVerified + bytes,
                        plan.Files.Count, verifiedFiles, entry.RelativePath)), cancellationToken).ConfigureAwait(false);

                verifiedBytes += entry.Length;
                verifiedFiles++;
                progress?.Report(new MigrationProgress(MigrationPhase.Verifying, total,
                    verifiedBytes, plan.Files.Count, verifiedFiles, entry.RelativePath));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }

        progress?.Report(new MigrationProgress(MigrationPhase.Completed, total,
            verifiedBytes, plan.Files.Count, verifiedFiles));
        return new MigrationResult(verifiedFiles, verifiedBytes);
    }

    private static bool IsWithin(string candidate, string parent, StringComparison comparison)
    {
        var prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison);
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new NotSupportedException($"Links or cloud placeholders are unsupported by the native engine: {path}");
    }

    private static void RejectDestinationAliases(string path)
    {
        for (var d = new DirectoryInfo(path); d is not null; d = d.Parent)
            if (d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException($"The destination contains a filesystem link: {d.FullName}");
    }

    private static CopyPlan BuildPlan(string source, string destination, CancellationToken token)
    {
        var plan = new CopyPlan();
        if (File.Exists(source))
        {
            AddFile(source, Path.GetFileName(source), destination, plan);
            return plan;
        }

        var pending = new Stack<string>();
        pending.Push(source);
        while (pending.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                RejectLink(item);
                var relative = Path.GetRelativePath(source, item);
                if (Directory.Exists(item))
                {
                    plan.Directories.Add(Path.Combine(destination, relative));
                    pending.Push(item);
                }
                else
                    AddFile(item, relative, destination, plan);
            }
        }

        return plan;
    }

    private static void AddFile(string path, string relative, string destination, CopyPlan plan)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new IOException($"File disappeared during scanning: {path}");
        plan.Files.Add(new CopyEntry(path, Path.Combine(destination, relative), relative, info.Length, info.LastWriteTimeUtc));
    }

    private static void AssertSourceUnchanged(CopyEntry entry)
    {
        var current = new FileInfo(entry.Source);
        if (!current.Exists || current.Length != entry.Length || current.LastWriteTimeUtc != entry.Modified)
            throw new IOException($"Source changed during migration: {entry.RelativePath}");
    }

    private static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<byte[]> HashAsync(string path, CancellationToken token)
    {
        await using var stream = OpenRead(path);
        return await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
    }

    private static async Task CopyAndVerifyAsync(CopyEntry entry, byte[] buffer, Action<long> report,
        CancellationToken token)
    {
        AssertSourceUnchanged(entry);
        if (Directory.Exists(entry.Destination)) throw new IOException($"A destination folder conflicts with {entry.RelativePath}.");
        if (File.Exists(entry.Destination))
        {
            RejectLink(entry.Destination);
            var sourceHash = await HashAsync(entry.Source, token).ConfigureAwait(false);
            var destinationHash = await HashAsync(entry.Destination, token).ConfigureAwait(false);
            AssertSourceUnchanged(entry);
            if (!sourceHash.AsSpan().SequenceEqual(destinationHash))
                throw new IOException($"Different destination file already exists: {entry.RelativePath}");
            return;
        }

        var directory = Path.GetDirectoryName(entry.Destination)!;
        var temporary = Path.Combine(directory, $".drivemover-{Guid.NewGuid():N}.partial");
        var created = false;
        try
        {
            byte[] expected;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                long sent = 0;
                await using var input = OpenRead(entry.Source);
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                created = true;
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, count);
                    sent += count;
                    report(sent);
                }
                await output.FlushAsync(token).ConfigureAwait(false);
                expected = hash.GetHashAndReset();
            }
            AssertSourceUnchanged(entry);
            var actual = await HashAsync(temporary, token).ConfigureAwait(false);
            if (!expected.AsSpan().SequenceEqual(actual)) throw new IOException($"Checksum mismatch: {entry.RelativePath}");
            File.SetLastWriteTimeUtc(temporary, entry.Modified);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, entry.Destination, overwrite: false);
            created = false;
        }
        finally
        {
            if (created && File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private sealed record CopyEntry(string Source, string Destination, string RelativePath, long Length, DateTime Modified);

    private sealed class CopyPlan
    {
        public List<string> Directories { get; } = [];
        public List<CopyEntry> Files { get; } = [];
    }
}
