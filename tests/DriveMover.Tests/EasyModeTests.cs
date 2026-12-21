using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class EasyModeTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.EasyTests",
        Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task EasyAndProUseSameReviewedPlanAndPreserveOriginals()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "included"));
        Directory.CreateDirectory(Path.Combine(source, "excluded"));
        await File.WriteAllTextAsync(Path.Combine(source, "included", "fixture.txt"), "synthetic");
        await File.WriteAllTextAsync(Path.Combine(source, "excluded", "fixture.txt"), "excluded");
        var request = EasyMigrationSetup.Create(source, target, false, ["included"], 5, 2);
        Assert.Equal(MigrationAction.Copy, request.Action);
        Assert.Equal(ConflictPolicy.VerifyOrFail, request.ConflictPolicy);
        Assert.Equal(EnginePreference.Automatic, request.Engine);
        Assert.Equal(8, request.BufferMiB);
        Assert.Equal(64, request.MemoryBudgetMiB);
        var router = new MigrationRouter([new NativeTransferEngine()]);
        var reviewed = await router.PlanAsync(request);
        Assert.True(reviewed.CanStart);
        Assert.Single(reviewed.Files);
        var result = await router.ExecutePlanAsync(reviewed);
        Assert.Equal(1, result.FilesVerified);
        Assert.True(File.Exists(Path.Combine(source, "included", "fixture.txt")));
        Assert.True(File.Exists(Path.Combine(target, "included", "fixture.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, "excluded")));
    }

    [Fact]
    public void EasyRejectsUnsupportedZeroCopyRoutesAndOutOfScopeSelection()
    {
        Assert.Throws<NotSupportedException>(() => EasyMigrationSetup.Create("source", "target", true));
        Assert.Throws<NotSupportedException>(() => EasyMigrationSetup.Create("rclone://google/source", "target", false));
        Assert.Throws<ArgumentException>(() => EasyMigrationSetup.Create("source", "target", false, ["../outside"]));
        Assert.Throws<ArgumentException>(() => EasyMigrationSetup.Create("rclone://google/source", "rclone://yandex/target", true, []));
        var direct = EasyMigrationSetup.Create("rclone://google/source", "rclone://yandex/target", true, ["selected/nested"]);
        Assert.True(direct.ZeroLocalFileCopies);
        Assert.Equal(["selected/nested"], direct.SelectedRelativePaths);
    }

    [Fact]
    public async Task EasyCopiesTheExactSelectedFolderWhenNamesDifferByLeadingSpace()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var selected = Directory.CreateDirectory(Path.Combine(source, " Reports")).FullName;
        var unselected = Directory.CreateDirectory(Path.Combine(source, "Reports")).FullName;
        await File.WriteAllTextAsync(Path.Combine(selected, "fixture.txt"), "selected");
        await File.WriteAllTextAsync(Path.Combine(unselected, "fixture.txt"), "unselected");

        var request = EasyMigrationSetup.Create(source, target, false, [" Reports"]);
        var router = new MigrationRouter([new NativeTransferEngine()]);
        var plan = await router.PlanAsync(request);
        Assert.True(plan.CanStart);
        Assert.Equal(Path.Combine(" Reports", "fixture.txt"), Assert.Single(plan.Files).RelativePath);
        var result = await router.ExecutePlanAsync(plan);
        Assert.Equal(1, result.FilesVerified);
        Assert.Equal("selected", await File.ReadAllTextAsync(Path.Combine(target, " Reports", "fixture.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, "Reports")));
    }

    [Fact]
    public void EasyKeepsSpacesInDirectCloudRootsAndRelativeNames()
    {
        var paths = new[] { " Reports", "Reports ", "Reports", "Parent / Child " };
        var request = EasyMigrationSetup.Create("rclone://google/Source ", "rclone://yandex/ Destination ",
            true, paths);
        Assert.Equal("rclone://google/Source ", request.SourcePath);
        Assert.Equal("rclone://yandex/ Destination ", request.DestinationPath);
        Assert.Equal(paths, request.SelectedRelativePaths);
    }

    [Fact]
    public void EasyRefusesWindowsPathAliasesInsteadOfSelectingASibling()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Throws<ArgumentException>(() => EasyMigrationSetup.Create(@"C:\source", @"C:\target", false, ["Reports "]));
        Assert.Throws<ArgumentException>(() => EasyMigrationSetup.Create(@"C:\source", @"C:\target", false, ["Reports."]));
        Assert.Throws<ArgumentException>(() => EasyMigrationSetup.Create(@"C:\source ", @"C:\target", false));
        Assert.Throws<ArgumentException>(() => EasyMigrationSetup.Create(@"C:\source", @"C:\target ", false));
    }

    [Fact]
    public void FirstLaunchDefaultsToEasyAndModeSwitchPreservesTransferPreferences()
    {
        var store = new SettingsStore(_root);
        Assert.True(store.Load().EasyMode);
        Assert.False(store.Load().ModeSelected);
        var preferences = new AppSettings(EnginePreference.Rclone, 8, 2, 128, true, 20, 5);
        store.Save(preferences);
        store.SelectMode(false);
        Assert.Equal(preferences with { EasyMode = false, ModeSelected = true }, store.Load());
        store.SelectMode(true);
        Assert.Equal(preferences with { EasyMode = true, ModeSelected = true }, store.Load());
    }

    [Fact]
    public void ExistingSettingsRetainPreviouslySelectedMode()
    {
        File.WriteAllText(Path.Combine(_root, "settings.json"), """{"EasyMode":false,"BufferMiB":64,"MemoryBudgetMiB":256,"ParallelTransfers":1}""");
        var settings = new SettingsStore(_root).Load();
        Assert.False(settings.EasyMode);
        Assert.True(settings.ModeSelected);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
