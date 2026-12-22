using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;

namespace DriveMover.Tests;

public sealed class NativeTransferTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"));
    private readonly NativeTransferEngine _engine = new();

    private (string Source, string Destination) Folders()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        return (source, destination);
    }

    [Fact]
    public async Task CopiesNestedFilesAndEmptyFoldersWithoutRemovingSource()
    {
        var (source, destination) = Folders();
        Directory.CreateDirectory(Path.Combine(source, "nested", "empty"));
        await File.WriteAllTextAsync(Path.Combine(source, "nested", "źółć.txt"), "synthetic content");

        var result = await _engine.CopyAsync(new MigrationRequest(source, destination, 1));

        Assert.Equal(1, result.FilesVerified);
        Assert.Equal("synthetic content", await File.ReadAllTextAsync(Path.Combine(destination, "nested", "źółć.txt")));
        Assert.True(Directory.Exists(Path.Combine(destination, "nested", "empty")));
        Assert.True(File.Exists(Path.Combine(source, "nested", "źółć.txt")));
        Assert.Empty(Directory.EnumerateFiles(destination, "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task VerifiedIdenticalDestinationCanBeResumed()
    {
        var (source, destination) = Folders();
        await File.WriteAllTextAsync(Path.Combine(source, "original.txt"), "same");
        await File.WriteAllTextAsync(Path.Combine(destination, "original.txt"), "same");

        var result = await _engine.CopyAsync(new MigrationRequest(source, destination, 1));
        Assert.Equal(1, result.FilesVerified);
        Assert.Equal(0, result.BytesCopied);
        Assert.Equal("same", await File.ReadAllTextAsync(Path.Combine(destination, "original.txt")));
    }

    [Fact]
    public async Task DifferentDestinationIsNeverOverwritten()
    {
        var (source, destination) = Folders();
        await File.WriteAllTextAsync(Path.Combine(source, "conflict.txt"), "one");
        await File.WriteAllTextAsync(Path.Combine(destination, "conflict.txt"), "two");

        await Assert.ThrowsAsync<IOException>(() => _engine.CopyAsync(new MigrationRequest(source, destination, 1)));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(source, "conflict.txt")));
        Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(destination, "conflict.txt")));
        Assert.Empty(Directory.EnumerateFiles(destination, "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RejectsDestinationInsideSource()
    {
        var (source, _) = Folders();
        var nested = Directory.CreateDirectory(Path.Combine(source, "child")).FullName;
        await Assert.ThrowsAsync<IOException>(() => _engine.CopyAsync(new MigrationRequest(source, nested, 1)));
    }

    [Fact]
    public void StrictZeroLocalCopiesCannotRouteToNative()
    {
        var router = new MigrationRouter([_engine]);
        Assert.Throws<NotSupportedException>(() => router.Select(new MigrationRequest("a", "b", 1, true, EnginePreference.Native)));
        Assert.Throws<NotSupportedException>(() => router.Select(new MigrationRequest("a", "b", 1, true)));
    }

    [Fact]
    public async Task CancelledRequestDoesNotCreateFiles()
    {
        var (source, destination) = Folders();
        await File.WriteAllTextAsync(Path.Combine(source, "data.txt"), "test");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _engine.CopyAsync(new MigrationRequest(source, destination, 1), cancellationToken: cancellation.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public async Task VerificationProgressEnumeratesReviewedFilesOnlyForTotalsAndVerification()
    {
        var (source, destination) = Folders();
        for (var i = 0; i < 32; i++)
            await File.WriteAllTextAsync(Path.Combine(source, $"{i}.txt"), "synthetic");
        var plan = await _engine.PlanAsync(new MigrationRequest(source, destination, 1));
        await _engine.ExecutePlanAsync(plan);
        var files = new CountingFiles(plan.Files);
        var samples = new List<MigrationProgress>();
        var verified = await _engine.VerifyPlanAsync(plan with { Files = files }, new InlineProgress(samples.Add));
        Assert.Equal(32, verified.FilesVerified);
        Assert.Equal(33, samples.Count);
        Assert.Equal(Enumerable.Range(0, 33), samples.Select(sample => sample.Inspection!.Processed));
        Assert.All(samples, sample => Assert.Equal(MigrationInspectionStage.VerifyingFiles, sample.Inspection!.Stage));
        Assert.All(samples, sample => Assert.Equal(plan.TotalBytes, sample.TotalBytes));
        Assert.Equal(2, files.Enumerations);
    }

    private sealed class CountingFiles(IReadOnlyList<PlannedFile> items) : IReadOnlyList<PlannedFile>
    {
        public int Enumerations { get; private set; }
        public int Count => items.Count;
        public PlannedFile this[int index] => items[index];
        public IEnumerator<PlannedFile> GetEnumerator()
        {
            Enumerations++;
            return items.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class InlineProgress(Action<MigrationProgress> report) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => report(value);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
