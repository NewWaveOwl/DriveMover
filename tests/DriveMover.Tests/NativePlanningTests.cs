using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class NativePlanningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"));
    private readonly NativeTransferEngine _engine = new();

    private (string Source, string Destination) Folders() =>
        (Directory.CreateDirectory(Path.Combine(_root, "source")).FullName,
         Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName);

    [Fact]
    public async Task DryRunFiltersSelectionAndDoesNotWriteDestination()
    {
        var (source, destination) = Folders();
        var selected = Directory.CreateDirectory(Path.Combine(source, "selected")).FullName;
        Directory.CreateDirectory(Path.Combine(selected, "empty"));
        await File.WriteAllTextAsync(Path.Combine(selected, "keep.txt"), "four");
        await File.WriteAllTextAsync(Path.Combine(selected, "skip.txt"), "five");
        await File.WriteAllTextAsync(Path.Combine(selected, "image.jpg"), "image");
        await File.WriteAllTextAsync(Path.Combine(source, "outside.txt"), "outside");
        var request = new MigrationRequest(source, destination, 1,
            Filter: new MigrationFilter("*.txt", "skip*", "txt", 4, 8),
            SelectedRelativePaths: ["selected"]);

        var plan = await _engine.PlanAsync(request);
        Assert.True(plan.CanStart);
        Assert.Single(plan.Files);
        Assert.Equal(4, plan.TotalBytes);
        Assert.Equal(3, plan.SkippedEntries);
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        var result = await _engine.ExecutePlanAsync(plan);
        Assert.Single(result.VerifiedItems!);
        Assert.True(File.Exists(Path.Combine(destination, "selected", "keep.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "selected", "skip.txt")));
        Assert.True(Directory.Exists(Path.Combine(destination, "selected", "empty")));
    }

    [Fact]
    public async Task SelectionCannotEscapeSourceOrCopyIntoAncestor()
    {
        var (source, destination) = Folders();
        await File.WriteAllTextAsync(Path.Combine(source, "one.txt"), "one");
        await Assert.ThrowsAsync<ArgumentException>(() => _engine.PlanAsync(new MigrationRequest(source,
            destination, 1, SelectedRelativePaths: ["../destination"])));
        await Assert.ThrowsAsync<IOException>(() => _engine.PlanAsync(new MigrationRequest(source, _root, 1)));
        await Assert.ThrowsAsync<IOException>(() =>
            _engine.PlanAsync(new MigrationRequest(Path.Combine(source, "one.txt"), source, 1)));
    }

    [Fact]
    public async Task KeepBothPreservesExistingFileAndRetryUsesSameName()
    {
        var (source, destination) = Folders();
        await File.WriteAllTextAsync(Path.Combine(source, "report.txt"), "new");
        await File.WriteAllTextAsync(Path.Combine(destination, "report.txt"), "old");
        var request = new MigrationRequest(source, destination, 1, ConflictPolicy: ConflictPolicy.KeepBoth);
        var plan = await _engine.PlanAsync(request);
        Assert.Equal(FileDisposition.Rename, Assert.Single(plan.Files).Disposition);
        var result = await _engine.ExecutePlanAsync(plan);
        Assert.Equal("old", await File.ReadAllTextAsync(Path.Combine(destination, "report.txt")));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(destination, "report (1).txt")));
        var second = await _engine.ExecutePlanAsync(plan);
        Assert.Equal(result.VerifiedItems![0].DestinationPath, second.VerifiedItems![0].DestinationPath);
        Assert.Equal(2, Directory.GetFiles(destination).Length);
    }

    [Fact]
    public async Task ReplacementRequiresReviewedPlanAndRejectsChangedDestination()
    {
        var (source, destination) = Folders();
        await File.WriteAllTextAsync(Path.Combine(source, "report.txt"), "new");
        var target = Path.Combine(destination, "report.txt");
        await File.WriteAllTextAsync(target, "old");
        var request = new MigrationRequest(source, destination, 1, ConflictPolicy: ConflictPolicy.ReplaceApproved);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.CopyAsync(request));
        var plan = await _engine.PlanAsync(request);
        await File.WriteAllTextAsync(target, "changed since plan");
        await Assert.ThrowsAsync<IOException>(() => _engine.ExecutePlanAsync(plan));
        Assert.Equal("changed since plan", await File.ReadAllTextAsync(target));

        var reviewed = await _engine.PlanAsync(request);
        var result = await _engine.ExecutePlanAsync(reviewed);
        Assert.Equal(1, result.FilesVerified);
        Assert.Equal("new", await File.ReadAllTextAsync(target));
        Assert.Equal("new", await File.ReadAllTextAsync(Path.Combine(source, "report.txt")));
        Assert.Empty(Directory.GetFiles(destination, ".drivemover-*"));
    }

    [Fact]
    public async Task ParallelWorkersRespectBudgetAndPreserveLastWriteTimestamp()
    {
        var (source, destination) = Folders();
        var modified = new DateTime(2022, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        for (var i = 0; i < 8; i++)
        {
            var path = Path.Combine(source, $"file{i}.txt");
            await File.WriteAllTextAsync(path, $"synthetic-{i}");
            File.SetLastWriteTimeUtc(path, modified);
        }
        var request = new MigrationRequest(source, destination, 16, ParallelTransfers: 8, MemoryBudgetMiB: 32);
        var plan = await _engine.PlanAsync(request);
        Assert.Equal(2, plan.EffectiveParallelTransfers);
        var result = await _engine.ExecutePlanAsync(plan);
        Assert.Equal(8, result.FilesVerified);
        foreach (var receipt in result.VerifiedItems!)
        {
            Assert.Equal(await File.ReadAllTextAsync(receipt.SourcePath), await File.ReadAllTextAsync(receipt.DestinationPath));
            Assert.Equal(modified, File.GetLastWriteTimeUtc(receipt.DestinationPath));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => MigrationRouter.ValidateResources(request with { MemoryBudgetMiB = 8 }));
    }

    [Fact]
    public async Task CleanupRequiresMoveIntentAndConfirmationAndRechecksHashes()
    {
        var (source, destination) = Folders();
        var one = Path.Combine(source, "one.txt");
        var two = Path.Combine(source, "two.txt");
        await File.WriteAllTextAsync(one, "one");
        await File.WriteAllTextAsync(two, "two");
        var copied = await _engine.CopyAsync(new MigrationRequest(source, destination, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.CleanupAsync(copied, "DELETE", true));
        var result = await _engine.CopyAsync(new MigrationRequest(source, destination, 1, Action: MigrationAction.MoveAfterVerification));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.CleanupAsync(result, "DELETE", false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.CleanupAsync(result, "delete", true));
        await File.WriteAllTextAsync(Path.Combine(destination, "two.txt"), "changed");
        var cleanup = await _engine.CleanupAsync(result, "DELETE", true);
        Assert.Equal(1, cleanup.DeletedFiles);
        Assert.Single(cleanup.Issues);
        Assert.False(File.Exists(one));
        Assert.True(File.Exists(two));
        Assert.Equal("one", await File.ReadAllTextAsync(Path.Combine(destination, "one.txt")));
        Assert.Empty(Directory.GetFiles(source, ".drivemover-*"));
    }

    [Fact]
    public async Task LongUnicodePathsArePreservedAndUnsupportedLinksBlockCopy()
    {
        var (source, destination) = Folders();
        var nested = source;
        for (var i = 0; i < 5; i++)
            nested = Directory.CreateDirectory(Path.Combine(nested, $"long-directory-{i:D2}-abcdefghijklmnop")).FullName;
        var path = Path.Combine(nested, "日本語-źółć.txt");
        await File.WriteAllTextAsync(path, "synthetic");
        var result = await _engine.CopyAsync(new MigrationRequest(source, destination, 1));
        Assert.Equal(1, result.FilesVerified);
        Assert.True(File.Exists(Path.Combine(destination, Path.GetRelativePath(source, path))));

        var link = Path.Combine(source, "link");
        try { File.CreateSymbolicLink(link, path); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        { return; } // Windows requires the developer-mode or symlink privilege.
        try
        {
            var plan = await _engine.PlanAsync(new MigrationRequest(source, destination, 1));
            Assert.False(plan.CanStart);
            Assert.Contains(plan.Issues, issue => issue.IsBlocking && issue.Path == "link");
        }
        finally { File.Delete(link); }
    }

    [Fact]
    public async Task BrowserAndDiscoveryUseVisibleSyntheticFolders()
    {
        var (source, destination) = Folders();
        var yandex = Directory.CreateDirectory(Path.Combine(_root, "YandexDisk")).FullName;
        var google = Directory.CreateDirectory(Path.Combine(destination, "My Drive")).FullName;
        var onedrive = Directory.CreateDirectory(Path.Combine(_root, "custom-one")).FullName;
        var dropbox = Directory.CreateDirectory(Path.Combine(_root, "custom-drop")).FullName;
        var drives = LocalStorageDiscovery.DiscoverLocations(_root, name => name == "OneDrive" ? onedrive : null,
            [new MountedFilesystem(destination, "Google Drive", DriveType.Fixed)], [dropbox]);
        Assert.Contains(drives, item => item.Provider == "Yandex" && item.Path == yandex);
        Assert.Contains(drives, item => item.Provider == "Google" && item.Path == google);
        Assert.Contains(drives, item => item.Provider == "Microsoft" && item.Path == onedrive);
        Assert.Contains(drives, item => item.Provider == "Dropbox" && item.Path == dropbox);
        var browser = new LocalFileBrowser();
        var folder = browser.CreateFolder(source, "example");
        await File.WriteAllTextAsync(Path.Combine(folder, "file.txt"), "test");
        Assert.Equal("example", Assert.Single(browser.List(source)).Name);
        var estimate = await browser.EstimateAsync([folder]);
        Assert.Equal(4, estimate.Bytes);
        Assert.Equal(1, estimate.Files);
        Assert.Throws<ArgumentException>(() => browser.CreateFolder(source, "../outside"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
