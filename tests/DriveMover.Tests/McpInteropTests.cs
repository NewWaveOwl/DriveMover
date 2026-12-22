using System.Text.Json;
using DriveMover.Cli;
using DriveMover.Application;
using DriveMover.Desktop;
using DriveMover.Domain;
using DriveMover.Infrastructure;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;

namespace DriveMover.Tests;

public sealed class McpInteropTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RealStdioClientUsesScopedApprovedDurableJobsAcrossReconnectAndModeSwitch()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "source-private")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "synthetic.bin"), new byte[8 * 1024 * 1024]);
        await File.WriteAllTextAsync(Path.Combine(outside, "private.txt"), "synthetic outside grants");
        var profile = runtime.Agents.CreateProfile("Test agent");
        Assert.False(profile.Enabled);
        Assert.Equal("agent_disabled", Assert.Throws<AgentAccessException>(() => new AgentService(runtime, profile.Id).Discover()).Code);
        await runtime.GrantAgentScopeAsync(profile.Id, source, true, false, default);
        await runtime.GrantAgentScopeAsync(profile.Id, destination, false, true, default);
        runtime.Agents.SetEnabled(profile.Id, true);
        var other = runtime.Agents.CreateProfile("Other agent");
        runtime.Agents.SetEnabled(other.Id, true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        var token = cancel.Token;
        var worker = new WorkerHost(runtime).RunAsync(token);
        try
        {
            Guid jobId;
            await using (var client = await ConnectAsync(runtime, profile.Id, token))
            {
                var tools = await client.ListToolsAsync(cancellationToken: token);
                Assert.Equal(9, tools.Count);
                Assert.All(tools, tool => Assert.StartsWith(AgentMcpServer.ToolPrefix, tool.Name));
                Assert.DoesNotContain(tools, tool => tool.Name.Contains("approve", StringComparison.Ordinal));
                var discovery = await CallAsync<AgentScopeInfo[]>(client, "discover", token);
                Assert.True(discovery.Ok);
                Assert.Equal(2, discovery.Data!.Length);
                Assert.DoesNotContain(discovery.Data, scope => scope.Path == outside);
                Assert.Equal("scope_denied", (await CallAsync<AgentPlanInfo>(client, "plan", token,
                    ("source", outside), ("destination", destination), ("zeroLocalFileCopies", false))).ErrorCode);
                Assert.Equal("unsupported_route", (await CallAsync<AgentPlanInfo>(client, "plan", token,
                    ("source", source), ("destination", destination))).ErrorCode);
                var result = await CallAsync<AgentPlanInfo>(client, "plan", token,
                    ("source", source), ("destination", destination), ("zeroLocalFileCopies", false), ("bandwidthLimitMiB", 1));
                Assert.True(result.Ok, result.Message);
                var plan = result.Data!;
                Assert.Equal(1, plan.Files);
                Assert.Equal("approval_required", (await CallAsync<AgentJobReference>(client, "submit", token, ("planId", plan.PlanId))).ErrorCode);
                Assert.Empty(Directory.GetFileSystemEntries(destination));
                Assert.Equal("plan_changed", Assert.Throws<AgentAccessException>(() => runtime.Agents.Approve(plan.PlanId, "bad-digest")).Code);
                Assert.Equal("synthetic.bin", Assert.Single(runtime.Agents.GetPlan(plan.PlanId).Plan.Files).RelativePath);
                runtime.Agents.Approve(plan.PlanId, plan.Digest);
                var submitted = await CallAsync<AgentJobReference>(client, "submit", token, ("planId", plan.PlanId));
                Assert.True(submitted.Ok, submitted.Message);
                jobId = submitted.Data!.JobId;
                Assert.Equal(plan.PlanId, jobId);
                var running = await AwaitStateAsync(client, jobId, "Running", token);
                Assert.Equal(8 * 1024 * 1024, running.TotalBytes);
                var viewModel = new MainViewModel(preview: true);
                viewModel.ApplySummary(await runtime.Worker.GetSummaryAsync(jobId, token));
                viewModel.SelectMode(true);
                var displayed = Assert.Single(viewModel.DisplayJobs, job => job.Id == jobId);
                Assert.Contains("Test agent", displayed.MigrationName);
                viewModel.SelectMode(false);
                Assert.Same(displayed, Assert.Single(viewModel.DisplayJobs, job => job.Id == jobId));
                Assert.Equal("confirmation_required", (await CallAsync<AgentJobReference>(client, "cancel", token, ("jobId", jobId), ("confirmed", false))).ErrorCode);
                Assert.True((await CallAsync<AgentJobReference>(client, "pause", token, ("jobId", jobId))).Ok);
                await AwaitStateAsync(client, jobId, "Paused", token);
                Assert.True((await CallAsync<AgentJobReference>(client, "resume", token, ("jobId", jobId))).Ok);
                await AwaitStateAsync(client, jobId, "Running", token);
                Assert.True((await CallAsync<AgentJobReference>(client, "cancel", token, ("jobId", jobId), ("confirmed", true))).Ok);
                await AwaitStateAsync(client, jobId, "Stopped", token);
                Assert.True((await CallAsync<AgentJobReference>(client, "resume", token, ("jobId", jobId))).Ok);
            }
            await using (var unauthorized = await ConnectAsync(runtime, other.Id, token))
            {
                Assert.Equal("job_denied", (await CallAsync<AgentJobInfo>(unauthorized, "status", token, ("jobId", jobId))).ErrorCode);
                Assert.Empty((await CallAsync<AgentJobsPage>(unauthorized, "jobs", token)).Data!.Jobs);
            }
            await using (var reconnected = await ConnectAsync(runtime, profile.Id, token))
            {
                Assert.Equal(jobId, (await CallAsync<AgentJobReference>(reconnected, "submit", token, ("planId", jobId))).Data!.JobId);
                Assert.Single((await CallAsync<AgentJobsPage>(reconnected, "jobs", token)).Data!.Jobs);
                await AwaitStateAsync(reconnected, jobId, "Verified", token);
                var report = await CallAsync<AgentVerificationReport>(reconnected, "report", token, ("jobId", jobId));
                Assert.Equal(1, report.Data!.VerifiedFiles);
                Assert.Equal(8 * 1024 * 1024, report.Data.VerifiedBytes);
                Assert.True(File.Exists(Path.Combine(source, "synthetic.bin")));
                Assert.True(File.Exists(Path.Combine(destination, "synthetic.bin")));
                runtime.Agents.Revoke(profile.Id, destination);
                Assert.Equal("job_denied", (await CallAsync<AgentJobInfo>(reconnected, "status", token, ("jobId", jobId))).ErrorCode);
                Assert.Empty((await CallAsync<AgentJobsPage>(reconnected, "jobs", token)).Data!.Jobs);
                runtime.Agents.SetEnabled(profile.Id, false);
                Assert.Equal("agent_disabled", (await CallAsync<AgentScopeInfo[]>(reconnected, "discover", token)).ErrorCode);
            }
            Assert.Equal(JobState.Verified, (await runtime.Worker.GetSummaryAsync(jobId, token)).State);
            Assert.Contains(runtime.Agents.ListAudit(profile.Id), entry => entry.Outcome == "denied");
            Assert.DoesNotContain(source, JsonSerializer.Serialize(runtime.Agents.ListAudit(profile.Id)));
        }
        finally { await cancel.CancelAsync(); try { await worker; } catch (OperationCanceledException) { } }
    }

    [Fact]
    public void ScopeContainmentRequiresExactDirectoryComponents()
    {
        var root = Path.Combine(_root, "Reports");
        Assert.True(AgentPermissions.Contains(root, Path.Combine(root, "Child")));
        Assert.False(AgentPermissions.Contains(root, Path.Combine(_root, "Reports-private")));
        Assert.False(AgentPermissions.Contains(root, Path.Combine(_root, "reports")));
        Assert.False(AgentPermissions.Contains(root, Path.Combine(root, "..", "outside")));
        Assert.False(AgentPermissions.Contains("rclone://google/Reports", "rclone://google/Reports-private"));
        Assert.True(AgentPermissions.Contains("rclone://google/Reports", "rclone://google/Reports/Child"));
    }

    [Fact]
    public async Task McpPlanReviewsCustomBufferParallelismAndMemoryBudget()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "sample.txt"), "synthetic configuration test");
        var profile = runtime.Agents.CreateProfile("Resource review");
        await runtime.GrantAgentScopeAsync(profile.Id, source, true, false);
        await runtime.GrantAgentScopeAsync(profile.Id, target, false, true);
        runtime.Agents.SetEnabled(profile.Id, true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var client = await ConnectAsync(runtime, profile.Id, timeout.Token);
        var invalid = await CallAsync<AgentPlanInfo>(client, "plan", timeout.Token,
            ("source", source), ("destination", target), ("zeroLocalFileCopies", false),
            ("bufferMiB", 64), ("parallelTransfers", 4), ("memoryBudgetMiB", 32));
        Assert.Equal("invalid_request", invalid.ErrorCode);
        var result = await CallAsync<AgentPlanInfo>(client, "plan", timeout.Token,
            ("source", source), ("destination", target), ("zeroLocalFileCopies", false),
            ("bufferMiB", 64), ("parallelTransfers", 4), ("memoryBudgetMiB", 512));
        Assert.True(result.Ok, result.Message);
        var plan = result.Data!;
        Assert.Equal(64, plan.BufferMiB);
        Assert.Equal(4, plan.ParallelTransfers);
        Assert.Equal(4, plan.EffectiveParallelTransfers);
        Assert.Equal(512, plan.MemoryBudgetMiB);
        var reviewed = runtime.Agents.GetPlan(plan.PlanId);
        Assert.Equal(64, reviewed.Plan.Request.BufferMiB);
        Assert.Equal(4, reviewed.Plan.EffectiveParallelTransfers);
        Assert.Equal(512, reviewed.Plan.Request.MemoryBudgetMiB);
        Assert.Equal("approval_required", plan.Status);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public async Task EasyAndProReviewedPlansUseSameWorkerAndVerification()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var easyTarget = Directory.CreateDirectory(Path.Combine(_root, "easy-target")).FullName;
        var proTarget = Directory.CreateDirectory(Path.Combine(_root, "pro-target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "fixture.txt"), "synthetic mode interoperability");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = cancellation.Token;
        var worker = new WorkerHost(runtime).RunAsync(token);
        try
        {
            var viewModel = new MainViewModel(preview: true);
            viewModel.SelectMode(true);
            var easy = await runtime.Router.PlanAsync(EasyMigrationSetup.Create(source, easyTarget, false), token);
            var easyId = await runtime.Worker.SubmitAsync(easy, token);
            viewModel.SelectMode(false);
            var proRequest = viewModel.SetupDefaults() with { SourcePath = source, DestinationPath = proTarget, ZeroLocalFileCopies = false,
                Engine = EnginePreference.Native, BandwidthLimitMiB = 0, ApiRequestsPerSecond = 0 };
            var pro = await runtime.Router.PlanAsync(proRequest, token);
            var proId = await runtime.Worker.SubmitAsync(pro, token);
            JobPage page;
            do
            {
                await Task.Delay(100, token);
                page = await runtime.Worker.ListPageAsync(token: token);
            } while (page.Jobs.Any(job => job.State is JobState.Queued or JobState.Running));
            Assert.Equal(2, page.Jobs.Count);
            foreach (var job in page.Jobs)
            {
                Assert.Equal(JobState.Verified, job.State);
                Assert.Equal(1, job.Result!.FilesVerified);
                viewModel.ApplySummary(job);
            }
            viewModel.SelectMode(true);
            Assert.Contains(viewModel.DisplayJobs, job => job.Id == easyId);
            Assert.Contains(viewModel.DisplayJobs, job => job.Id == proId);
            viewModel.SelectMode(false);
            Assert.Contains(viewModel.DisplayJobs, job => job.Id == easyId);
            Assert.Contains(viewModel.DisplayJobs, job => job.Id == proId);
            Assert.Equal(await File.ReadAllTextAsync(Path.Combine(source, "fixture.txt"), token), await File.ReadAllTextAsync(Path.Combine(easyTarget, "fixture.txt"), token));
            Assert.Equal(await File.ReadAllTextAsync(Path.Combine(source, "fixture.txt"), token), await File.ReadAllTextAsync(Path.Combine(proTarget, "fixture.txt"), token));
        }
        finally { await cancellation.CancelAsync(); try { await worker; } catch (OperationCanceledException) { } }
    }

    [Fact]
    public async Task StaleOrAlteredPlansCannotBeApproved()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "sample.txt"), "data");
        var profile = runtime.Agents.CreateProfile("Review test");
        await runtime.GrantAgentScopeAsync(profile.Id, source, true, false, default);
        await runtime.GrantAgentScopeAsync(profile.Id, target, false, true, default);
        runtime.Agents.SetEnabled(profile.Id, true);
        var agent = new AgentService(runtime, profile.Id);
        var stale = await agent.PlanAsync(source, target, false, null, 0, 0, default);
        runtime.Agents.Grant(profile.Id, new(target, false, true));
        Assert.Equal("plan_stale", Assert.Throws<AgentAccessException>(() => runtime.Agents.Approve(stale.PlanId, stale.Digest)).Code);
        var altered = await agent.PlanAsync(source, target, false, null, 0, 0, default);
        using var db = new SqliteConnection($"Data Source={Path.Combine(runtime.Root, "agents.sqlite")}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE plans SET plan = plan || ' ' WHERE id=$id";
        command.Parameters.AddWithValue("$id", altered.PlanId.ToString());
        command.ExecuteNonQuery();
        Assert.Equal("plan_changed", Assert.Throws<AgentAccessException>(() => runtime.Agents.Approve(altered.PlanId, altered.Digest)).Code);
    }

    [Theory]
    [InlineData("jobs")]
    [InlineData("status")]
    [InlineData("report")]
    [InlineData("submit")]
    public async Task AgentPollingRestartsQueueAfterTemporaryRecoveryFailure(string trigger)
    {
        if (!OperatingSystem.IsWindows()) return; // This fixture relies on Windows file sharing.
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "fixture.txt"), "synthetic");
        var id = runtime.Agents.CreateProfile("Queue recovery").Id;
        await runtime.GrantAgentScopeAsync(id, source, true, false);
        await runtime.GrantAgentScopeAsync(id, target, false, true);
        runtime.Agents.SetEnabled(id, true);
        var agent = new AgentService(runtime, id);
        var otherId = runtime.Agents.CreateProfile("Unrelated agent").Id;
        runtime.Agents.SetEnabled(otherId, true);
        var other = new AgentService(runtime, otherId);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = cancel.Token;
        var plan = await agent.PlanAsync(source, target, false, null, 0, 0, token);
        runtime.Agents.Approve(plan.PlanId, plan.Digest);
        var worker = new WorkerHost(runtime).RunAsync(token);
        try
        {
            // A synthetic stale record can't be removed while another reader holds it.
            var records = Directory.CreateDirectory(Path.Combine(runtime.Root, "worker-processes"));
            var record = Path.Combine(records.FullName, "2147483647-1-fixture.json");
            await File.WriteAllTextAsync(record, "{}");
            Guid job;
            await using var client = await ConnectAsync(runtime, id, token);
            using (File.Open(record, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                job = await agent.SubmitAsync(plan.PlanId, token);
                var queued = (await CallAsync<AgentJobInfo>(client, "status", token, ("jobId", job))).Data!;
                Assert.Equal("Queued", queued.State);
                Assert.NotNull(queued.RecoveryWarning);
                Assert.DoesNotContain(runtime.Root, queued.RecoveryWarning);
                Assert.DoesNotContain("fixture.json", queued.RecoveryWarning);
                var page = (await CallAsync<AgentJobsPage>(client, "jobs", token)).Data!;
                Assert.Equal(queued.RecoveryWarning, page.RecoveryWarning);
                Assert.Equal(queued.RecoveryWarning, Assert.Single(page.Jobs).RecoveryWarning);
                Assert.Equal(queued.RecoveryWarning, (await CallAsync<AgentVerificationReport>(client, "report", token, ("jobId", job))).Data!.RecoveryWarning);
                var unrelatedPage = await other.JobsAsync(null, token);
                Assert.Empty(unrelatedPage.Jobs);
                Assert.Null(unrelatedPage.RecoveryWarning);
            }
            Assert.Equal("job_denied", (await Assert.ThrowsAsync<AgentAccessException>(() => other.StatusAsync(job, token))).Code);
            Assert.Equal("job_denied", (await Assert.ThrowsAsync<AgentAccessException>(() => other.SubmitAsync(plan.PlanId, token))).Code);
            Assert.Empty((await other.JobsAsync(null, token)).Jobs);
            var store = new JobStore(runtime.Root);
            Assert.Equal(JobState.Queued, store.GetSummary(job)!.State);
            switch (trigger)
            {
                case "jobs":
                    Assert.Null((await CallAsync<AgentJobsPage>(client, "jobs", token)).Data!.RecoveryWarning);
                    break;
                case "status":
                    Assert.Null((await CallAsync<AgentJobInfo>(client, "status", token, ("jobId", job))).Data!.RecoveryWarning);
                    break;
                case "report":
                    Assert.Null((await CallAsync<AgentVerificationReport>(client, "report", token, ("jobId", job))).Data!.RecoveryWarning);
                    break;
                case "submit":
                    Assert.Equal(job, (await CallAsync<AgentJobReference>(client, "submit", token, ("planId", plan.PlanId))).Data!.JobId);
                    break;
            }
            // Read persistence directly to ensure the selected MCP action restarted the queue.
            Assert.NotEqual(JobState.Queued, store.GetSummary(job)!.State);
            await AwaitStateAsync(client, job, "Verified", token);
            Assert.Equal(job, await agent.SubmitAsync(plan.PlanId, token));
            Assert.Single((await agent.JobsAsync(null, token)).Jobs);
            Assert.Equal("synthetic", await File.ReadAllTextAsync(Path.Combine(target, "fixture.txt"), token));
            Assert.True(File.Exists(Path.Combine(source, "fixture.txt")));
        }
        finally { await cancel.CancelAsync(); try { await worker; } catch (OperationCanceledException) { } }
    }

    [Fact]
    public async Task MissingGrantedSubfolderReturnsSpecificPlanningError()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var id = runtime.Agents.CreateProfile("Plan errors").Id;
        await runtime.GrantAgentScopeAsync(id, source, true, false);
        await runtime.GrantAgentScopeAsync(id, target, false, true);
        runtime.Agents.SetEnabled(id, true);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var client = await ConnectAsync(runtime, id, cancel.Token);
        foreach (var (from, to, selection) in new[]
        {
            (Path.Combine(source, "missing"), target, (string[]?)null),
            (source, Path.Combine(target, "missing"), null),
            (source, target, new[] { "missing.txt" })
        })
        {
            var reply = await CallAsync<AgentPlanInfo>(client, "plan", cancel.Token,
                ("source", from), ("destination", to), ("zeroLocalFileCopies", false), ("selectedPaths", selection));
            Assert.False(reply.Ok);
            Assert.Equal("path_missing", reply.ErrorCode);
            Assert.DoesNotContain(_root, reply.Message ?? "");
            Assert.DoesNotContain("missing.txt", reply.Message ?? "");
        }
        var denied = await CallAsync<AgentPlanInfo>(client, "plan", cancel.Token,
            ("source", Path.Combine(_root, "outside")), ("destination", target), ("zeroLocalFileCopies", false));
        Assert.Equal("scope_denied", denied.ErrorCode);
    }

    [Fact]
    public void CodexConfigurationUsesUnicodeScalarsForSupplementaryCharacters()
    {
        const string folder = "\U0001F4C1";
        var id = Guid.NewGuid();
        var command = $@"C:\Synthetic\{folder}\DriveMover.Cli.exe";
        var prefix = "quoted\"\\\t\r\n\u007F";
        var state = "/synthetic/" + folder;
        var launch = new AgentClientLaunch(command, [prefix]);
        var config = launch.Render(id, state, true);
        Assert.Contains("command = \"C:\\\\Synthetic\\\\\\U0001F4C1\\\\DriveMover.Cli.exe\"", config, StringComparison.Ordinal);
        Assert.Contains($"args = [\"quoted\\\"\\\\\\u0009\\u000D\\u000A\\u007F\", \"mcp\", \"serve\", \"{id}\", \"--state-dir\", \"/synthetic/\\U0001F4C1\"]", config, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\uD83D", config, StringComparison.OrdinalIgnoreCase);
        var claude = JsonDocument.Parse(launch.Render(id, state, false));
        var server = claude.RootElement.GetProperty("mcpServers").GetProperty("drivemover");
        Assert.Equal(command, server.GetProperty("command").GetString());
        Assert.Equal(launch.ServerArguments(id, state), server.GetProperty("args").EnumerateArray().Select(arg => arg.GetString()));
    }

    private static async Task<McpClient> ConnectAsync(AppRuntime runtime, Guid profile, CancellationToken token)
    {
        var launch = AgentClientLaunch.LocateCli() ?? throw new InvalidOperationException("CLI build unavailable.");
        var env = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        foreach (var variable in new[] { "DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64", "DOTNET_MULTILEVEL_LOOKUP", "TMPDIR", "TMP", "TEMP", "XDG_RUNTIME_DIR" })
        {
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value)
                env[variable] = value;
        }
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = launch.Command, Arguments = launch.ServerArguments(profile, runtime.Root), Name = "DriveMover MCP test",
            InheritEnvironmentVariables = false, EnvironmentVariables = env,
            ShutdownTimeout = TimeSpan.FromSeconds(3)
        });
        return await McpClient.CreateAsync(transport, cancellationToken: token);
    }

    private static async Task<AgentReply<T>> CallAsync<T>(McpClient client, string name, CancellationToken token, params (string Key, object? Value)[] args)
    {
        var result = await client.CallToolAsync(AgentMcpServer.ToolPrefix + name, args.ToDictionary(arg => arg.Key, arg => arg.Value), cancellationToken: token);
        Assert.NotNull(result.StructuredContent);
        var reply = result.StructuredContent.Value.Deserialize<AgentReply<T>>(Json)!;
        Assert.Equal(!reply.Ok, result.IsError == true);
        return reply;
    }

    private static async Task<AgentJobInfo> AwaitStateAsync(McpClient client, Guid job, string state, CancellationToken token)
    {
        while (true)
        {
            var reply = await CallAsync<AgentJobInfo>(client, "status", token, ("jobId", job));
            Assert.True(reply.Ok, reply.Message);
            if (reply.Data!.State == state) return reply.Data;
            Assert.DoesNotContain(reply.Data.State, new[] { "Failed", "Blocked", "Unverified", "Stopped" });
            await Task.Delay(100, token);
        }
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_root, true); }
}
