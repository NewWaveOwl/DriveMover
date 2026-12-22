using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;
using System.Text;

namespace DriveMover.Tests;

public sealed class LiveSandboxFactAttribute : FactAttribute
{
    public LiveSandboxFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("DRIVEMOVER_RUN_LIVE_SANDBOX") != "1")
            Skip = "Requires explicitly authorized disposable provider accounts.";
    }
}

public sealed class LiveSandboxTests
{
    [LiveSandboxFact]
    public async Task SyntheticArtifactsTransferInBothDirectionsAndRetrySkipsVerifiedFiles()
    {
        var config = Environment.GetEnvironmentVariable("DRIVEMOVER_SANDBOX_CONFIG") ??
            throw new InvalidOperationException("Specify a dedicated sandbox Rclone config.");
        var google = Environment.GetEnvironmentVariable("DRIVEMOVER_SANDBOX_GOOGLE") ?? "";
        var yandex = Environment.GetEnvironmentVariable("DRIVEMOVER_SANDBOX_YANDEX") ?? "";
        if (!RemoteLocation.ValidName(google) || !RemoteLocation.ValidName(yandex) || google == yandex)
            throw new InvalidOperationException("Specify two distinct disposable sandbox remotes.");
        var directions = Environment.GetEnvironmentVariable("DRIVEMOVER_SANDBOX_DIRECTION") switch
        {
            "yandex-to-google" => new[] { (yandex, google) },
            "google-to-yandex" => new[] { (google, yandex) },
            null or "both" => new[] { (yandex, google), (google, yandex) },
            _ => throw new InvalidOperationException("Choose both, yandex-to-google or google-to-yandex.")
        };

        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.SandboxTests", Guid.NewGuid().ToString("N"))).FullName;
        var prefix = "DriveMover-Sandbox-" + Guid.NewGuid().ToString("N");
        var cleanup = Environment.GetEnvironmentVariable("DRIVEMOVER_SANDBOX_CLEANUP") == "1";
        var emptyOnly = Environment.GetEnvironmentVariable("DRIVEMOVER_SANDBOX_EMPTY_ONLY") == "1";
        var createdRoots = new List<RemoteLocation>();
        RcloneProcess? fixtureRunner = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            var runtime = new AppRuntime(Path.Combine(root, "state"));
            await runtime.Provisioner.InstallAsync(token: timeout.Token);
            await runtime.Connections.ImportAsync(config, timeout.Token);
            var connections = await runtime.Connections.ListAsync(timeout.Token);
            Assert.Equal(2, connections.Count);
            Assert.Contains(connections, remote => remote.Name == google && remote.Provider == "drive");
            Assert.Contains(connections, remote => remote.Name == yandex && remote.Provider == "yandex");
            // Fixture operations are confined to an isolated, imported config. They cannot refresh
            // or modify the original migration configuration.
            fixtureRunner = new RcloneProcess(runtime.Provisioner, Path.Combine(runtime.Root, "rclone.conf"),
                credentials: OperatingSystem.IsWindows() ? new RcloneCredentialStore(runtime.Root) : null);
            foreach (var remote in new[] { google, yandex })
            {
                var sandbox = new RemoteLocation(remote, prefix);
                var existing = await fixtureRunner.RunAsync(["lsjson", sandbox.Argument], timeout.Token);
                if (existing.Failure != RcloneFailure.Missing)
                    throw new IOException("The unique synthetic fixture folder could not be established as absent.");
                (await fixtureRunner.RunAsync(["mkdir", sandbox.Argument], timeout.Token)).RequireSuccess();
                createdRoots.Add(sandbox);
            }
            foreach (var (source, target) in directions)
            {
                var folder = $"{prefix}/source-{source}";
                var targetFolder = $"{prefix}/destination-{source}";
                if (emptyOnly)
                {
                    (await fixtureRunner.RunAsync(["mkdir", $"{source}:{folder}"], timeout.Token)).RequireSuccess();
                    var emptyPlan = await runtime.Router.PlanAsync(new($"rclone://{source}/{folder}",
                        $"rclone://{target}/{targetFolder}", 1, true, EnginePreference.Rclone), timeout.Token);
                    Assert.True(emptyPlan.CanStart, string.Join("; ", emptyPlan.Issues.Where(issue => issue.IsBlocking).Select(issue => issue.Message)));
                    Assert.Empty(emptyPlan.Files);
                    var emptyResult = await runtime.Router.ExecutePlanAsync(emptyPlan, cancellationToken: timeout.Token);
                    Assert.Empty(emptyResult.VerificationIssues!);
                    Assert.True(emptyResult.ProviderVerified);
                    var targetRoot = new RemoteLocation(target, targetFolder);
                    (await fixtureRunner.RunAsync(["purge", targetRoot.Argument], timeout.Token)).RequireSuccess();
                    var invalid = await runtime.Router.VerifyPlanAsync(emptyPlan, cancellationToken: timeout.Token);
                    Assert.NotEmpty(invalid.VerificationIssues!);
                    continue;
                }
                var smallCanary = "DM_LIVE_SANDBOX_SMALL_CANARY_" + Guid.NewGuid().ToString("N");
                var largeCanary = "DM_LIVE_SANDBOX_LARGE_CANARY_" + Guid.NewGuid().ToString("N");
                var small = "DriveMover synthetic integration fixture " + smallCanary;
                var large = largeCanary + new string('x', 2 * 1024 * 1024 + 23) + largeCanary;
                var canaryBytes = new[] { Encoding.UTF8.GetBytes(smallCanary), Encoding.UTF8.GetBytes(largeCanary) };
                (await fixtureRunner.RunAsync(["rcat", $"{source}:{folder}/a-fixture.txt"], timeout.Token, input: small)).RequireSuccess();
                (await fixtureRunner.RunAsync(["rcat", $"{source}:{folder}/b-fixture.txt"], timeout.Token, input: large)).RequireSuccess();
                for (var idx = 0; idx < 3; idx++)
                    (await fixtureRunner.RunAsync(["rcat", $"{source}:{folder}/batch/s-{idx:D2}.txt"], timeout.Token,
                        input: $"{smallCanary}-batch-{idx:D2}")).RequireSuccess();
                var plan = await runtime.Router.PlanAsync(new($"rclone://{source}/{folder}", $"rclone://{target}/{targetFolder}",
                    1, true, EnginePreference.Rclone, ParallelTransfers: 2, MemoryBudgetMiB: 64, BandwidthLimitMiB: 1, ApiRequestsPerSecond: 10), timeout.Token);
                Assert.True(plan.CanStart, string.Join("; ", plan.Issues.Where(issue => issue.IsBlocking).Select(issue => issue.Message)));
                Assert.Equal(5, plan.Files.Count);
                var expectedBytes = plan.Files.Sum(file => file.Length);
                Assert.Equal(expectedBytes, plan.TotalBytes);
                using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var progress = new InlineProgress(sample =>
                {
                    AssertNoCanariesInDirectory(runtime.Root, canaryBytes);
                    if (sample.Phase == MigrationPhase.Copying && sample.SentBytes is > 0) interrupted.Cancel();
                });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    runtime.Router.ExecutePlanAsync(plan, progress, interrupted.Token));
                AssertNoCanariesInDirectory(runtime.Root, canaryBytes);
                var samples = new List<MigrationProgress>();
                var tuning = new TransferTuning(plan.Request);
                tuning.Configure(new TransferSettings(Parallel: 2, ApiRate: 10, Automatic: true));
                MigrationResult result;
                using (tuning.Attach())
                {
                    result = await runtime.Router.ExecutePlanAsync(plan, new InlineProgress(sample =>
                    {
                        samples.Add(sample);
                        AssertNoCanariesInDirectory(runtime.Root, canaryBytes);
                    }), timeout.Token);
                }
                Assert.Equal(5, result.FilesVerified);
                Assert.Equal(expectedBytes, result.BytesVerified);
                Assert.True(result.ProviderVerified);
                Assert.Empty(result.VerificationIssues!);
                Assert.Contains(samples, sample => sample.ThrottleWaits > 0);
                AssertNoCanariesInDirectory(runtime.Root, canaryBytes);
                var verifiedAgain = await runtime.Router.VerifyPlanAsync(plan, cancellationToken: timeout.Token);
                Assert.Equal(5, verifiedAgain.FilesVerified);
                Assert.Empty(verifiedAgain.VerificationIssues!);
                var retry = await runtime.Router.ExecutePlanAsync(plan, cancellationToken: timeout.Token);
                Assert.Equal(5, retry.FilesVerified);
                Assert.Equal(0, retry.BytesCopied);
            }
            Assert.DoesNotContain(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories),
                path => Path.GetFileName(path) is "a-fixture.txt" or "b-fixture.txt");
        }
        finally
        {
            try
            {
                if (cleanup && fixtureRunner is not null)
                {
                    using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    foreach (var sandbox in createdRoots)
                    {
                        // Only the new, uniquely named directories established as absent
                        // by this test can be removed.
                        var response = await fixtureRunner.RunAsync(["purge", sandbox.Argument], cleanupTimeout.Token);
                        if (response.Failure != RcloneFailure.Missing) response.RequireSuccess();
                    }
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static void AssertNoCanariesInDirectory(string directory, IReadOnlyList<byte[]> canaries)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(path);
            Assert.False(name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase), $"Unexpected local partial staging file: {name}");
            if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) || name is "rclone.exe" or "rclone") continue;
            byte[] bytes;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bytes = new byte[stream.Length];
                var offset = 0;
                while (offset < bytes.Length)
                {
                    var read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read == 0) break;
                    offset += read;
                }
            }
            catch (IOException) { continue; }
            foreach (var canary in canaries)
                Assert.False(bytes.AsSpan().IndexOf(canary) >= 0, $"Payload canary bytes leaked into local state file: {name}");
        }
    }

    private sealed class InlineProgress(Action<MigrationProgress> report) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => report(value);
    }
}
