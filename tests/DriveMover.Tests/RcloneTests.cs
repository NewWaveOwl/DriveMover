using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;

namespace DriveMover.Tests;

public sealed class RcloneTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;
    private static readonly MigrationRequest Request = new("rclone://yandex/source", "rclone://google/target", 1, true);

    private RcloneTransferEngine Engine(FakeRunner runner)
    {
        var config = Path.Combine(_root, "synthetic.conf");
        File.WriteAllText(config, "");
        return new(runner, new CloudConnections(runner, config));
    }

    [Fact]
    public async Task DirectCloudPlanCopiesOnlyMissingFilesAndVerifiesHashesAndFolders()
    {
        var runner = new FakeRunner();
        var engine = Engine(runner);
        var plan = await engine.PlanAsync(Request);
        Assert.True(plan.CanStart);
        Assert.Equal(2, plan.Files.Count);
        Assert.Equal(1, plan.IdenticalFiles);
        Assert.Equal(3, plan.TransferBytes);
        Assert.DoesNotContain(runner.Commands, command => command[0] is "copy" or "mkdir");

        var result = await engine.ExecutePlanAsync(plan);
        Assert.True(result.ProviderVerified);
        Assert.Equal(2, result.FilesVerified);
        Assert.Empty(result.VerificationIssues!);
        Assert.Contains("extra.txt", runner.Destination.Select(entry => entry.Path));
        Assert.Contains("empty", runner.Destination.Select(entry => entry.Path));
        Assert.Equal("new.txt\n", runner.CopyInput);
        var copy = Assert.Single(runner.Commands, command => command[0] == "copy");
        Assert.Contains("--immutable", copy);
        Assert.Contains("--ignore-existing", copy);
        Assert.Equal("yandex:source", copy[1]);
        Assert.Equal("google:target", copy[2]);
        Assert.DoesNotContain(runner.Commands, command => command[0] is "delete" or "move" or "sync");
        var resumed = await engine.ExecutePlanAsync(plan);
        Assert.Equal(0, resumed.BytesCopied);
        Assert.Single(runner.Commands, command => command[0] == "copy");
    }

    [Fact]
    public async Task ReportsHashMismatchAndNeverReplacesExistingFile()
    {
        var runner = new FakeRunner { WrongCopiedHash = true };
        var engine = Engine(runner);
        var result = await engine.CopyAsync(Request);
        Assert.Equal(1, result.FilesVerified);
        Assert.Single(result.VerificationIssues!);
        var later = await engine.PlanAsync(Request);
        Assert.False(later.CanStart);
        Assert.Equal(1, later.Conflicts);
    }

    [Fact]
    public async Task UnsupportedProviderDocumentsBlockPlan()
    {
        var runner = new FakeRunner();
        runner.Source.Add(new FakeEntry("doc.gdoc", -1, false, null, "application/vnd.google-apps.document"));
        var plan = await Engine(runner).PlanAsync(Request);
        Assert.False(plan.CanStart);
        Assert.Contains(plan.Issues, issue => issue.Path == "doc.gdoc" && issue.IsBlocking);
    }

    [Fact]
    public async Task RetryAfterUsesSameImmutableManifestAndQuotaStops()
    {
        var runner = new FakeRunner { Failures = new Queue<RcloneFailure>([RcloneFailure.RateLimited]) };
        var result = await Engine(runner).CopyAsync(Request);
        Assert.Equal(2, result.FilesVerified);
        Assert.Equal(2, runner.Commands.Count(command => command[0] == "copy"));
        var quota = new FakeRunner { Failures = new Queue<RcloneFailure>([RcloneFailure.Quota]) };
        var ex = await Assert.ThrowsAsync<RcloneException>(() => Engine(quota).CopyAsync(Request));
        Assert.Equal(RcloneFailure.Quota, ex.Failure);
        Assert.Single(quota.Commands, command => command[0] == "copy");
    }

    [Fact]
    public void StrictRoutingRefusesMountedMixedAndNativeCloudRoutes()
    {
        var router = new MigrationRouter([new NativeTransferEngine(), Engine(new FakeRunner())]);
        Assert.Equal(EnginePreference.Rclone, router.Select(Request).Kind);
        Assert.Throws<NotSupportedException>(() => router.Select(Request with { SourcePath = "G:/mounted" }));
        Assert.Throws<NotSupportedException>(() => router.Select(Request with { Engine = EnginePreference.Native }));
        Assert.Throws<ArgumentException>(() => RemoteLocation.Parse("rclone://remote/../escape"));
    }

    [Fact]
    public void ConfigInspectionReturnsNamesAndScopesWithoutTokensAndRejectsUnsafeBackends()
    {
        var connections = CloudConnections.ReadConnections("""
            {"google":{"type":"drive","scope":"drive.readonly","token":"synthetic-secret"},"yd":{"type":"yandex","token":"synthetic"}}
            """);
        Assert.Equal(2, connections.Count);
        Assert.DoesNotContain("synthetic", JsonSerializer.Serialize(connections));
        Assert.Throws<IOException>(() => CloudConnections.ReadConnections("""{"bad":{"type":"local"}}"""));
        Assert.Throws<IOException>(() => CloudConnections.ReadConnections("""{"bad":{"type":"drive","token_url":"https://example.invalid"}}"""));
    }

    [Fact]
    public async Task ProvisioningRefusesTamperedReleaseArchive()
    {
        var archive = Path.Combine(_root, "fake.zip");
        await File.WriteAllTextAsync(archive, "synthetic invalid archive");
        var provisioner = new RcloneProvisioner(_root);
        await Assert.ThrowsAsync<IOException>(() => provisioner.InstallAsync(archive));
        Assert.False(provisioner.IsInstalled);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed record FakeEntry(string Path, long Size, bool IsDir, Dictionary<string, string>? Hashes, string? MimeType = null)
    {
        public DateTime ModTime => new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    private sealed class FakeRunner : IRcloneRunner
    {
        private static FakeEntry File(string path, string hash) => new(path, 3, false, new() { ["md5"] = hash });
        public List<FakeEntry> Source { get; } = [File("new.txt", "newhash"), File("same.txt", "samehash"), new("empty", -1, true, null)];
        public List<FakeEntry> Destination { get; } = [File("same.txt", "samehash"), File("extra.txt", "extra")];
        public List<string[]> Commands { get; } = [];
        public string? CopyInput { get; private set; }
        public bool WrongCopiedHash { get; init; }
        public Queue<RcloneFailure> Failures { get; init; } = new();

        public Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token, string? input = null, Action<long>? transferred = null)
        {
            token.ThrowIfCancellationRequested();
            Commands.Add(args.ToArray());
            string output = "";
            switch (args[0])
            {
                case "config":
                    output = """{"yandex":{"type":"yandex"},"google":{"type":"drive","scope":"drive"}}""";
                    break;
                case "lsjson":
                    output = JsonSerializer.Serialize(args[1].StartsWith("yandex:") ? Source : Destination);
                    break;
                case "about":
                    output = """{"free":100000}""";
                    break;
                case "copy":
                    if (Failures.TryDequeue(out var failure))
                        return Task.FromResult(new RcloneResponse(5, "", failure, TimeSpan.Zero));
                    CopyInput = input;
                    foreach (var path in input!.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        Destination.Add(WrongCopiedHash ? File(path, "wrong") : Source.Single(entry => entry.Path == path));
                    transferred?.Invoke(3);
                    break;
                case "mkdir":
                    if (args[1] == "google:target/empty" && !Destination.Any(entry => entry.Path == "empty"))
                        Destination.Add(new("empty", -1, true, null));
                    break;
                default: throw new InvalidOperationException("Unexpected synthetic Rclone command.");
            }
            return Task.FromResult(new RcloneResponse(0, output, RcloneFailure.None));
        }
    }
}
