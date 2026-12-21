using DriveMover.Domain;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;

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

        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.SandboxTests", Guid.NewGuid().ToString("N"))).FullName;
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
            var fixtureRunner = new RcloneProcess(runtime.Provisioner, config);
            var prefix = "DriveMover-Sandbox-" + Guid.NewGuid().ToString("N");
            foreach (var (source, target) in new[] { (google, yandex), (yandex, google) })
            {
                var folder = $"{prefix}/source-{source}";
                var targetFolder = $"{prefix}/destination-{source}";
                var seed = await fixtureRunner.RunAsync(["rcat", $"{source}:{folder}/fixture.txt"], timeout.Token,
                    input: "DriveMover synthetic integration fixture " + Guid.NewGuid().ToString("N"));
                seed.RequireSuccess();
                var plan = await runtime.Router.PlanAsync(new($"rclone://{source}/{folder}", $"rclone://{target}/{targetFolder}",
                    1, true, EnginePreference.Rclone), timeout.Token);
                Assert.True(plan.CanStart);
                Assert.Single(plan.Files);
                var result = await runtime.Router.ExecutePlanAsync(plan, cancellationToken: timeout.Token);
                Assert.Equal(1, result.FilesVerified);
                Assert.True(result.ProviderVerified);
                Assert.Empty(result.VerificationIssues!);
                var retry = await runtime.Router.ExecutePlanAsync(plan, cancellationToken: timeout.Token);
                Assert.Equal(1, retry.FilesVerified);
                Assert.Equal(0, retry.BytesCopied);
            }
            // Fixtures are deliberately retained in the disposable account under the unique prefix.
        }
        finally { Directory.Delete(root, true); }
    }
}
