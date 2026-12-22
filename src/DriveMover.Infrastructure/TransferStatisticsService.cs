using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed record EngineStatisticsSummary(
    string Engine,
    int Jobs,
    int VerifiedJobs,
    long VerifiedBytes,
    long SentBytes,
    double PeakBytesPerSecond);

public sealed record SpeedHistoryPoint(
    DateTimeOffset At,
    Guid JobId,
    int Attempt,
    MigrationPhase Phase,
    double BytesPerSecond,
    double FilesPerSecond,
    long SentBytes,
    long VerifiedBytes);

public sealed record TransferStatisticsReport(
    int TotalJobs,
    int VerifiedJobs,
    int FailedOrBlockedJobs,
    int ActiveOrQueuedJobs,
    int TotalFilesVerified,
    long TotalBytesVerified,
    long TotalBytesSent,
    int TotalRetries,
    long TotalThrottleWaits,
    double TotalApiWaitSeconds,
    double PeakBytesPerSecond,
    double AverageActiveBytesPerSecond,
    double PeakFilesPerSecond,
    IReadOnlyList<EngineStatisticsSummary> ByEngine,
    IReadOnlyList<SpeedHistoryPoint> SpeedHistory);

public static class TransferStatisticsService
{
    public static async Task<TransferStatisticsReport> BuildAsync(
        WorkerClient worker,
        Guid? filterJobId = null,
        int historyLimit = 90,
        CancellationToken cancellationToken = default)
    {
        if (historyLimit is < 1 or > 600)
            throw new ArgumentOutOfRangeException(nameof(historyLimit), "History limit must be between 1 and 600 samples.");

        var jobs = new List<JobSummary>();
        if (filterJobId is Guid targetId)
        {
            jobs.Add(await worker.GetSummaryAsync(targetId, cancellationToken));
        }
        else
        {
            long? cursor = null;
            do
            {
                var page = await worker.ListPageAsync(cursor, cancellationToken);
                jobs.AddRange(page.Jobs);
                cursor = page.NextCursor;
            } while (cursor.HasValue && jobs.Count < 1000);
        }

        var telemetryByJob = new Dictionary<Guid, IReadOnlyList<JobTelemetry>>();
        foreach (var job in jobs.Take(25))
        {
            cancellationToken.ThrowIfCancellationRequested();
            telemetryByJob[job.Id] = await worker.GetTelemetryAsync(job.Id, cancellationToken);
        }

        return Aggregate(jobs, telemetryByJob, historyLimit);
    }

    public static TransferStatisticsReport BuildFromStore(
        JobStore store,
        Guid? filterJobId = null,
        int historyLimit = 90)
    {
        if (historyLimit is < 1 or > 600)
            throw new ArgumentOutOfRangeException(nameof(historyLimit), "History limit must be between 1 and 600 samples.");

        var jobs = new List<JobSummary>();
        if (filterJobId is Guid targetId)
        {
            if (store.GetSummary(targetId) is { } single) jobs.Add(single);
        }
        else
        {
            long? cursor = null;
            do
            {
                var page = store.ListSummaries(cursor);
                jobs.AddRange(page.Jobs);
                cursor = page.NextCursor;
            } while (cursor.HasValue && jobs.Count < 1000);
        }

        var telemetryByJob = new Dictionary<Guid, IReadOnlyList<JobTelemetry>>();
        foreach (var job in jobs.Take(25))
            telemetryByJob[job.Id] = store.GetTelemetry(job.Id);

        return Aggregate(jobs, telemetryByJob, historyLimit);
    }

    public static TransferStatisticsReport Aggregate(
        IReadOnlyList<JobSummary> jobs,
        IReadOnlyDictionary<Guid, IReadOnlyList<JobTelemetry>> telemetryByJob,
        int historyLimit = 90)
    {
        var verifiedJobs = 0;
        var failedOrBlocked = 0;
        var activeOrQueued = 0;
        var totalFilesVerified = 0;
        long totalBytesVerified = 0;
        long totalBytesSent = 0;
        var totalRetries = 0;
        long totalThrottleWaits = 0;
        double totalApiWaitSeconds = 0;
        double peakSpeed = 0;
        double peakFilesPerSec = 0;

        var activeSpeedSamples = new List<double>();
        var history = new List<SpeedHistoryPoint>();
        var engineBuckets = new Dictionary<string, (int Jobs, int Verified, long VerifiedBytes, long SentBytes, double PeakSpeed)>(StringComparer.Ordinal);

        foreach (var job in jobs)
        {
            if (job.State == JobState.Verified) verifiedJobs++;
            else if (job.State is JobState.Failed or JobState.Blocked or JobState.Unverified) failedOrBlocked++;
            else if (job.State is JobState.Queued or JobState.Running or JobState.Pausing) activeOrQueued++;

            var filesVerified = job.Result?.FilesVerified ?? job.Progress.VerifiedFiles;
            var bytesVerified = job.Result?.BytesVerified ?? job.Progress.VerifiedBytes ?? 0;
            var bytesSent = Math.Max(job.LastCopyBytes ?? 0,
                job.Telemetry?.SentBytes ?? job.Progress.SentBytes ?? job.Progress.ActualBytesCopied ?? 0);

            totalFilesVerified += filesVerified;
            totalBytesVerified += bytesVerified;
            totalBytesSent += bytesSent;
            totalRetries += job.Telemetry?.RetryCount ?? job.Progress.RetryCount;
            totalThrottleWaits += job.Telemetry?.ThrottleWaits ?? job.Progress.ThrottleWaits;
            totalApiWaitSeconds += job.Telemetry?.ApiWaitSeconds ?? job.Progress.ApiWaitSeconds;

            var jobPeak = job.Telemetry?.BytesPerSecond ?? 0;
            if (telemetryByJob.TryGetValue(job.Id, out var samples))
            {
                foreach (var sample in samples)
                {
                    if (sample.BytesPerSecond > jobPeak) jobPeak = sample.BytesPerSecond;
                    if (sample.BytesPerSecond > peakSpeed) peakSpeed = sample.BytesPerSecond;
                    if (sample.FilesPerSecond > peakFilesPerSec) peakFilesPerSec = sample.FilesPerSecond;
                    if (sample.BytesPerSecond > 0)
                        activeSpeedSamples.Add(sample.BytesPerSecond);

                    if (sample.Phase is MigrationPhase.Copying or MigrationPhase.Retrying || sample.BytesPerSecond > 0)
                    {
                        history.Add(new SpeedHistoryPoint(
                            sample.At,
                            job.Id,
                            sample.Attempt,
                            sample.Phase,
                            sample.BytesPerSecond,
                            sample.FilesPerSecond,
                            sample.SentBytes,
                            sample.VerifiedBytes));
                    }
                }
            }
            if (jobPeak > peakSpeed) peakSpeed = jobPeak;

            var engineName = ResolveEngineName(job.Request);
            var current = engineBuckets.GetValueOrDefault(engineName);
            engineBuckets[engineName] = (
                current.Jobs + 1,
                current.Verified + (job.State == JobState.Verified ? 1 : 0),
                current.VerifiedBytes + bytesVerified,
                current.SentBytes + bytesSent,
                Math.Max(current.PeakSpeed, jobPeak));
        }

        var avgSpeed = activeSpeedSamples.Count > 0 ? activeSpeedSamples.Average() : 0;
        var orderedHistory = history
            .OrderBy(point => point.At)
            .TakeLast(historyLimit)
            .ToArray();

        var byEngine = engineBuckets
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new EngineStatisticsSummary(
                kv.Key, kv.Value.Jobs, kv.Value.Verified, kv.Value.VerifiedBytes, kv.Value.SentBytes, kv.Value.PeakSpeed))
            .ToArray();

        return new TransferStatisticsReport(
            jobs.Count,
            verifiedJobs,
            failedOrBlocked,
            activeOrQueued,
            totalFilesVerified,
            totalBytesVerified,
            totalBytesSent,
            totalRetries,
            totalThrottleWaits,
            Math.Round(totalApiWaitSeconds, 3),
            peakSpeed,
            avgSpeed,
            peakFilesPerSec,
            byEngine,
            orderedHistory);
    }

    private static string ResolveEngineName(MigrationRequest request) =>
        request.Engine != EnginePreference.Automatic
            ? request.Engine.ToString()
            : RemoteLocation.IsCloud(request.SourcePath) || RemoteLocation.IsCloud(request.DestinationPath)
                ? EnginePreference.DirectCloud.ToString()
                : RemoteLocation.IsRemote(request.SourcePath) || RemoteLocation.IsRemote(request.DestinationPath)
                    ? EnginePreference.Rclone.ToString()
                    : EnginePreference.Native.ToString();
}
