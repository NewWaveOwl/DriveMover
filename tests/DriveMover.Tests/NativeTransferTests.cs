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

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
