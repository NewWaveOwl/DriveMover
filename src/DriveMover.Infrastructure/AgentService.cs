using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Rclone;

namespace DriveMover.Infrastructure;

public sealed record AgentScopeInfo(string Path, bool Read, bool Write, string Route);
public sealed record AgentPlanInfo(Guid PlanId, string Digest, string Source, string Destination, int Files, long Bytes,
    int Conflicts, int BlockingIssues, bool ZeroLocalFileCopies, DateTimeOffset ExpiresAt, string Status,
    int BufferMiB = 8, int ParallelTransfers = 2, int MemoryBudgetMiB = 64, int EffectiveParallelTransfers = 2,
    bool DoubleBuffered = false);
public sealed record AgentJobInfo(Guid JobId, string State, string Phase, long TotalBytes, long SentBytes, long VerifiedBytes,
    int TotalFiles, int VerifiedFiles, double BytesPerSecond, double? EtaSeconds, int RetryCount, int VerificationIssues,
    bool? ProviderVerified, string? Error, string? RecoveryWarning = null,
    string? InspectionStage = null, int? InspectedEntries = null, int? InspectionTotal = null,
    int? InspectionEstimatedTotal = null, double? InspectionEntriesPerSecond = null, double? InspectionEtaSeconds = null);
public sealed record AgentJobsPage(IReadOnlyList<AgentJobInfo> Jobs, long? NextCursor, string? RecoveryWarning = null);
public sealed record AgentVerificationReport(Guid JobId, string State, int ReviewedFiles, long ReviewedBytes,
    int VerifiedFiles, long VerifiedBytes, int Issues, bool? ProviderVerified, string? Error, string? RecoveryWarning = null);

// Used exclusively by the local MCP tool registry. Responses are bounded summaries;
// filenames, provider messages, credential records, file content and receipt paths
// are available only through the user's ordinary DriveMover interfaces.
public sealed class AgentService(AppRuntime runtime, Guid profileId)
{
    public IReadOnlyList<AgentScopeInfo> Discover() => runtime.Agents.WithProfile(profileId, "discover", null, profile =>
        profile.Scopes.Select(scope => new AgentScopeInfo(scope.Path, scope.Read, scope.Write,
            RemoteLocation.IsRemote(scope.Path) ? "Direct cloud" : "Filesystem")).ToArray());

    public async Task<AgentPlanInfo> PlanAsync(string source, string destination, bool zeroLocalFileCopies,
        string[]? selectedPaths, int bandwidthLimitMiB, int apiRequestsPerSecond, CancellationToken token,
        int bufferMiB = 8, int parallelTransfers = 2, int memoryBudgetMiB = 64)
    {
        try
        {
            var profile = runtime.Agents.RequireEnabled(profileId);
            var request = EasyMigrationSetup.Create(AgentPermissions.Normalize(source), AgentPermissions.Normalize(destination),
                zeroLocalFileCopies, selectedPaths, bandwidthLimitMiB, apiRequestsPerSecond) with
            {
                BufferMiB = bufferMiB,
                ParallelTransfers = parallelTransfers,
                MemoryBudgetMiB = memoryBudgetMiB
            };
            var sourceScope = AgentPermissions.RequireScope(profile, request.SourcePath, false);
            var targetScope = AgentPermissions.RequireScope(profile, request.DestinationPath, true);
            var engine = runtime.Router.Select(request);
            MigrationPlan plan;
            if (engine.Kind is EnginePreference.Rclone or EnginePreference.DirectCloud)
            {
                var revision = engine.Kind == EnginePreference.DirectCloud
                    ? runtime.CloudAuth.Revision()
                    : runtime.Connections.Revision();
                if (sourceScope.ConnectionRevision != revision || targetScope.ConnectionRevision != revision)
                    throw new AgentAccessException("grant_changed", "Cloud connections changed. Grant the reviewed accounts again.");
                plan = await runtime.PlanAgentBoundAsync(request, sourceScope.AccountBinding!, targetScope.AccountBinding!, token);
            }
            else plan = await runtime.Router.PlanAsync(request, token);
            // Recheck the saved profile after the potentially long scan before any
            // result is released. The store rechecks revision and binding transactionally.
            var header = runtime.Agents.SavePlan(profile, plan);
            return new(header.Id, header.Digest, header.Source, header.Destination, header.Files, header.Bytes,
                header.Conflicts, header.BlockingIssues, header.ZeroLocalFileCopies, header.ExpiresAt,
                plan.CanStart ? "approval_required" : "blocked", plan.Request.BufferMiB, plan.Request.ParallelTransfers,
                plan.Request.MemoryBudgetMiB, plan.EffectiveParallelTransfers, MigrationRouter.UsesDoubleBuffering(plan.Request));
        }
        catch (Exception ex) when (ex is AgentAccessException or ArgumentException or IOException or NotSupportedException or
            HttpRequestException or TimeoutException or UnauthorizedAccessException)
        {
            runtime.Agents.RecordAudit(profileId, null, "plan", ex is AgentAccessException ? "denied" : "failed");
            throw;
        }
    }

    public async Task<Guid> SubmitAsync(Guid plan, CancellationToken token) =>
        await runtime.Worker.SubmitAgentPlanAsync(profileId, plan, token);

    public async Task<AgentJobsPage> JobsAsync(long? before, CancellationToken token)
    {
        var page = await runtime.Worker.ListAgentJobsAsync(profileId, before, token);
        return new(page.Jobs.Select(Summarize).ToArray(), page.NextCursor, page.RecoveryWarning);
    }

    public async Task<AgentJobInfo> StatusAsync(Guid job, CancellationToken token) =>
        Summarize(await runtime.Worker.GetAgentJobAsync(profileId, job, token));

    public Task<AgentVerificationReport> ReportAsync(Guid job, CancellationToken token) =>
        runtime.Worker.GetAgentReportAsync(profileId, job, token);

    internal static AgentVerificationReport BuildReport(JobSummary summary, MigrationPlan plan)
    {
        var result = summary.Result;
        return new(summary.Id, summary.State.ToString(), plan.Files.Count, plan.TotalBytes,
            result?.FilesVerified ?? summary.Progress.VerifiedFiles, result?.BytesVerified ?? summary.Progress.VerifiedBytes ?? 0,
            result?.IssueCount ?? 0, result?.ProviderVerified, SafeError(summary), summary.RecoveryWarning);
    }

    public Task PauseAsync(Guid job, CancellationToken token) => runtime.Worker.PauseAgentJobAsync(profileId, job, token);
    public Task ResumeAsync(Guid job, CancellationToken token) => runtime.Worker.ResumeAgentJobAsync(profileId, job, token);
    public Task StopAsync(Guid job, bool confirmed, CancellationToken token) => runtime.Worker.StopAgentJobAsync(profileId, job, confirmed, token);

    private static AgentJobInfo Summarize(JobSummary job) => new(job.Id, job.State.ToString(), job.Progress.Phase.ToString(),
        job.Progress.TotalBytes, job.Telemetry?.SentBytes ?? job.Progress.SentBytes ?? job.Progress.ActualBytesCopied ?? 0,
        job.Progress.VerifiedBytes ?? job.Result?.BytesVerified ?? 0, job.Progress.TotalFiles, job.Progress.VerifiedFiles,
        job.Telemetry?.BytesPerSecond ?? 0, job.Telemetry?.EtaSeconds, job.Telemetry?.RetryCount ?? 0,
        job.Result?.IssueCount ?? 0, job.Result?.ProviderVerified, SafeError(job), job.RecoveryWarning,
        job.Progress.Inspection?.Stage.ToString(), job.Progress.Inspection?.Processed, job.Progress.Inspection?.Total,
        job.Progress.Inspection?.EstimatedTotal, job.Telemetry?.InspectionEntriesPerSecond, job.Telemetry?.InspectionEtaSeconds);

    private static string? SafeError(JobSummary job) => job.Error is null ? null : job.State switch
    {
        JobState.Blocked => "Migration blocked. Check connection authorization, provider limits or available capacity in DriveMover.",
        JobState.Paused or JobState.Stopped => "Migration interrupted; completed files and originals are retained.",
        _ => "Migration needs attention. View the local job details in DriveMover."
    };
}
