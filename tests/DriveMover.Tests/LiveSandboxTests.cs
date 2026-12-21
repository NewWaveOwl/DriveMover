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
                var small = "DriveMover synthetic integration fixture " + Guid.NewGuid().ToString("N");
                var large = new string('x', 2 * 1024 * 1024 + 23);
                (await fixtureRunner.RunAsync(["rcat", $"{source}:{folder}/a-fixture.txt"], timeout.Token, input: small)).RequireSuccess();
                (await fixtureRunner.RunAsync(["rcat", $"{source}:{folder}/b-fixture.txt"], timeout.Token, input: large)).RequireSuccess();
                var plan = await runtime.Router.PlanAsync(new($"rclone://{source}/{folder}", $"rclone://{target}/{targetFolder}",
                    1, true, EnginePreference.Rclone, BandwidthLimitMiB: 1, ApiRequestsPerSecond: 10), timeout.Token);
                Assert.True(plan.CanStart, string.Join("; ", plan.Issues.Where(issue => issue.IsBlocking).Select(issue => issue.Message)));
                Assert.Equal(2, plan.Files.Count);
                var expectedBytes = Encoding.UTF8.GetByteCount(small) + Encoding.UTF8.GetByteCount(large);
                Assert.Equal(expectedBytes, plan.TotalBytes);
                using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var progress = new InlineProgress(sample =>
                {
                    if (sample.Phase == MigrationPhase.Copying && sample.SentBytes is > 0) interrupted.Cancel();
                });
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    runtime.Router.ExecutePlanAsync(plan, progress, interrupted.Token));
                var samples = new List<MigrationProgress>();
                var result = await runtime.Router.ExecutePlanAsync(plan, new InlineProgress(samples.Add), timeout.Token);
                Assert.Equal(2, result.FilesVerified);
                Assert.Equal(expectedBytes, result.BytesVerified);
                Assert.True(result.ProviderVerified);
                Assert.Empty(result.VerificationIssues!);
                Assert.Contains(samples, sample => sample.ThrottleWaits > 0);
                var verifiedAgain = await runtime.Router.VerifyPlanAsync(plan, cancellationToken: timeout.Token);
                Assert.Equal(2, verifiedAgain.FilesVerified);
                Assert.Empty(verifiedAgain.VerificationIssues!);
                var retry = await runtime.Router.ExecutePlanAsync(plan, cancellationToken: timeout.Token);
                Assert.Equal(2, retry.FilesVerified);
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

    private sealed class InlineProgress(Action<MigrationProgress> report) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => report(value);
    }
}
