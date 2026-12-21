using DriveMover.Domain;
using DriveMover.Infrastructure;
using DriveMover.Engines.Rclone;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace DriveMover.Tests;

public sealed class WorkerTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public async Task WorkerPersistsAndSharesVerifiedJobsViaCurrentUserPipe()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "sample.txt"), "synthetic worker test");
        var plan = await runtime.Router.PlanAsync(new MigrationRequest(source, destination, 1));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime).RunAsync(cancellation.Token);
        try
        {
            var first = runtime.Worker;
            var id = await first.SubmitAsync(plan, cancellation.Token);
            JobSummary job;
            do
            {
                await Task.Delay(100, cancellation.Token);
                job = Assert.Single((await new WorkerClient(runtime.Root).ListPageAsync(token: cancellation.Token)).Jobs);
            } while (job.State is JobState.Queued or JobState.Running);
            Assert.Equal(id, job.Id);
            Assert.Equal(JobState.Verified, job.State);
            Assert.Equal(1, job.Result!.FilesVerified);
            Assert.Equal("synthetic worker test", await File.ReadAllTextAsync(Path.Combine(destination, "sample.txt")));
            Assert.True(File.Exists(Path.Combine(source, "sample.txt")));
            Assert.Equal(JobState.Verified, new JobStore(runtime.Root).GetSummary(id)!.State);
            var receipts = await first.GetResultAsync(id, includeReceipts: true, cancellation.Token);
            Assert.Single(receipts!.VerifiedItems!);
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task WorkerAcceptsRapidSequentialStatusQueries()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "rapid-status"));
        var store = new JobStore(runtime.Root);
        var plan = new MigrationPlan(new MigrationRequest("source", "destination"), [], [], [], 0, null, 1);
        var id = Guid.NewGuid();
        store.Save(new(id, plan, JobState.Stopped, new(MigrationPhase.Stopped, 0, 0, 0, 0)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime).RunAsync(cancellation.Token);
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var job = await runtime.Worker.GetSummaryAsync(id, cancellation.Token);
                Assert.Equal(JobState.Stopped, job.State);
            }
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void InterruptedJobsAreRecoveredWithReviewedPlanAndAttempt()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var store = new JobStore(runtime.Root);
        var request = new MigrationRequest("rclone://source/", "rclone://target/", 1, true);
        var plan = new MigrationPlan(request, [], [], [], 0, null, 1);
        var id = Guid.NewGuid();
        store.Save(new(id, plan, JobState.Running, new(MigrationPhase.Copying, 30, 10, 2, 1), Attempt: 2));
        store.RecoverInterrupted();
        var recovered = new JobStore(runtime.Root).Get(id)!;
        Assert.Equal(JobState.Paused, recovered.State);
        Assert.Equal(2, recovered.Attempt);
        Assert.Equal(10, recovered.Progress.TransferredBytes);
        Assert.Equal(request.SourcePath, recovered.Plan.Request.SourcePath);
    }

    [Fact]
    public async Task HistoryOverMessageLimitIsPagedAndIndividualPlansAndReceiptsAreRetrieved()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var store = new JobStore(runtime.Root);
        var request = new MigrationRequest("synthetic-source", "synthetic-target", 1);
        var large = new MigrationPlan(request, [], [], [new("synthetic", new string('x', 14 * 1024 * 1024), false)], 0, null, 1);
        var progress = new MigrationProgress(MigrationPhase.Completed, 0, 0, 0, 0);
        var small = large with { Issues = [] };
        for (var i = 0; i < JobStore.PageSize; i++) store.Save(new(Guid.NewGuid(), small, JobState.Verified, progress));
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            store.Save(new(id, large, JobState.Verified, progress));
        }
        var receiptId = ids[^1];
        var receipts = Enumerable.Range(0, JobStore.PageSize + 1).Select(i =>
            new VerifiedFile($"source/{i}", $"destination/{i}", 1, DateTime.UtcNow, "synthetic-hash")).ToArray();
        store.Save(new(receiptId, large, JobState.Verified, progress, new(receipts.Length, receipts.Length, request, receipts)));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var host = new WorkerHost(runtime).RunAsync(cancellation.Token);
        try
        {
            var first = await runtime.Worker.ListPageAsync(token: cancellation.Token);
            Assert.Equal(JobStore.PageSize, first.Jobs.Count);
            Assert.NotNull(first.NextCursor);
            var second = await runtime.Worker.ListPageAsync(first.NextCursor, cancellation.Token);
            Assert.Equal(5, second.Jobs.Count);
            Assert.Null(second.NextCursor);
            Assert.Equal(105, first.Jobs.Concat(second.Jobs).Select(job => job.Id).Distinct().Count());
            var plan = await runtime.Worker.GetPlanAsync(ids[0], cancellation.Token);
            Assert.Equal(large.Issues[0].Message.Length, plan.Issues[0].Message.Length);
            var result = await runtime.Worker.GetResultAsync(receiptId, includeReceipts: true, cancellation.Token);
            Assert.Equal(receipts.Length, result!.VerifiedItems!.Count);
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task CorruptedOwnershipRecordDoesNotPreventWorkerPollingOrNewJobsWhenNoChildExists()
    {
        var runtime = new AppRuntime(Path.Combine(_root, "state"));
        var recordDirectory = Directory.CreateDirectory(Path.Combine(runtime.Root, "worker-processes")).FullName;
        await File.WriteAllTextAsync(Path.Combine(recordDirectory, "truncated.json"), "{\"id\":");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var host = new WorkerHost(runtime).RunAsync(cancellation.Token);
        try
        {
            Assert.Empty((await runtime.Worker.ListPageAsync(token: cancellation.Token)).Jobs);
            Assert.Single(Directory.EnumerateFiles(recordDirectory, "*.invalid"));
            var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(_root, "destination")).FullName;
            var plan = await runtime.Router.PlanAsync(new MigrationRequest(source, destination, 1));
            var id = await runtime.Worker.SubmitAsync(plan, cancellation.Token);
            JobSummary job;
            do
            {
                await Task.Delay(50, cancellation.Token);
                job = await runtime.Worker.GetSummaryAsync(id, cancellation.Token);
            } while (job.State is JobState.Queued or JobState.Running);
            Assert.Equal(JobState.Verified, job.State);
        }
        finally
        {
            await cancellation.CancelAsync();
            try { await host; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public void MalformedOwnershipWithLiveUnidentifiedProcessBlocksTransfersWithoutKillingIt()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, "process-recovery")).FullName;
        var record = Path.Combine(directory, "malformed.json");
        File.WriteAllText(record, "{\"id\":");
        // Use this live test process only to exercise the uncertain-ownership check.
        // Unknown metadata must never authorize terminating a process.
        var current = Environment.ProcessPath!;
        var recovery = new OwnedProcesses(directory, current);
        Assert.Contains("Unidentified Rclone process", recovery.Recover());
        Assert.True(File.Exists(record));
    }

    [Fact]
    public void VersionOneJobDatabaseMigratesWithoutLosingPlanAndReceipts()
    {
        var state = Directory.CreateDirectory(Path.Combine(_root, "legacy")).FullName;
        var request = new MigrationRequest("source", "destination", 1, Action: MigrationAction.MoveAfterVerification,
            SelectedRelativePaths: ["file.txt"]);
        var plan = new MigrationPlan(request, [], [], [], 0, null, 1);
        var receipt = new VerifiedFile("source/file.txt", "destination/file.txt", 3, DateTime.UtcNow, "synthetic-hash");
        var result = new MigrationResult(1, 3, request, [receipt]);
        var id = Guid.NewGuid();
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(state, "jobs.sqlite") }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                CREATE TABLE jobs (id TEXT PRIMARY KEY, plan TEXT NOT NULL, state INTEGER NOT NULL,
                    progress TEXT NOT NULL, result TEXT, error TEXT, attempt INTEGER NOT NULL, updated TEXT NOT NULL);
                CREATE TABLE attempts (job_id TEXT NOT NULL REFERENCES jobs(id), attempt INTEGER NOT NULL,
                    state INTEGER NOT NULL, started TEXT NOT NULL, finished TEXT, error TEXT, PRIMARY KEY(job_id,attempt));
                INSERT INTO jobs VALUES($id,$plan,$state,$progress,$result,NULL,1,$updated);
                PRAGMA user_version=1;
                """;
            command.Parameters.AddWithValue("$id", id.ToString());
            command.Parameters.AddWithValue("$plan", JsonSerializer.Serialize(plan));
            command.Parameters.AddWithValue("$state", (int)JobState.Verified);
            command.Parameters.AddWithValue("$progress", JsonSerializer.Serialize(new MigrationProgress(MigrationPhase.Completed, 3, 3, 1, 1)));
            command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(result));
            command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            command.ExecuteNonQuery();
        }
        var store = new JobStore(state);
        var summary = store.GetSummary(id)!;
        Assert.Equal(MigrationAction.MoveAfterVerification, summary.Request.Action);
        Assert.Null(summary.Request.SelectedRelativePaths);
        Assert.Equal(1, summary.Result!.ReceiptCount);
        Assert.Equal(0, summary.Result.IssueCount);
        Assert.Equal("file.txt", Assert.Single(store.GetPlan(id)!.Request.SelectedRelativePaths!));
        Assert.Equal(receipt, Assert.Single(store.GetVerificationPage(id, 0).Receipts));
    }

    [Fact]
    public void VersionThreeVerificationResultsSeparateHistoricalCopyBytesOnUpgrade()
    {
        var state = Directory.CreateDirectory(Path.Combine(_root, "legacy-verification")).FullName;
        var request = new MigrationRequest("source", "destination", 1);
        var plan = new MigrationPlan(request, [], [], [], 0, null, 1);
        var receipt = new VerifiedFile("source/file.txt", "destination/file.txt", 3, DateTime.UtcNow, "synthetic-hash");
        var previousResult = new MigrationResult(1, 3, request, [receipt], 3);
        var failedId = Guid.NewGuid();
        var verifiedId = Guid.NewGuid();
        var store = new JobStore(state);
        var failedProgress = new MigrationProgress(MigrationPhase.Failed, 3, 0, 1, 0,
            ActualBytesCopied: 0, VerifiedBytes: 0, SentBytes: 0);
        var failedTelemetry = new JobTelemetry(DateTimeOffset.UtcNow, 2, MigrationPhase.Failed, 0, 0, 3,
            0, null, 0, null, 0, 0);
        // Recreate the state written by a v3 worker after a failed recheck and a completed recheck.
        store.Save(new(failedId, plan, JobState.Failed, failedProgress, previousResult, "Synthetic failure",
            2, failedTelemetry, VerifyOnly: true));
        store.Save(new(verifiedId, plan, JobState.Verified,
            new(MigrationPhase.Completed, 3, 3, 1, 1, ActualBytesCopied: 3, VerifiedBytes: 3, SentBytes: 0),
            previousResult, Attempt: 2, VerifyOnly: true));
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(state, "jobs.sqlite") }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                DROP INDEX jobs_agent;
                ALTER TABLE jobs DROP COLUMN agent_profile;
                ALTER TABLE jobs DROP COLUMN agent_revision;
                ALTER TABLE jobs DROP COLUMN agent_name;
                ALTER TABLE jobs DROP COLUMN last_copy_bytes;
                PRAGMA user_version=3;
                """;
            command.ExecuteNonQuery();
        }

        var upgraded = new JobStore(state);
        var failed = upgraded.GetSummary(failedId)!;
        Assert.Equal(JobState.Failed, failed.State);
        Assert.Null(failed.Result);
        Assert.Equal(3L, failed.LastCopyBytes);
        Assert.Equal(1, failed.Telemetry!.ErrorCount);
        Assert.Equal(1, Assert.Single(upgraded.GetTelemetry(failedId)).ErrorCount);
        Assert.Empty(upgraded.GetVerificationPage(failedId, 0).Receipts);
        Assert.Null(upgraded.Get(failedId)!.Result);
        var verified = upgraded.GetSummary(verifiedId)!;
        Assert.Equal(3L, verified.LastCopyBytes);
        Assert.Equal(0L, verified.Result!.BytesCopied);
        Assert.Equal(1, verified.Result.FilesVerified);
        Assert.Equal(0L, verified.Progress.ActualBytesCopied);
        Assert.Equal(receipt, Assert.Single(upgraded.GetVerificationPage(verifiedId, 0).Receipts));
        Assert.Equal(2, upgraded.ListSummaries().Jobs.Count);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
