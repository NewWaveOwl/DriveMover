using System.Text.Json;
using System.Text.Json.Serialization;

namespace DriveMover.Infrastructure;

public static class MigrationReports
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    public static async Task ExportAsync(WorkerClient worker, Guid id, string path, bool csv, CancellationToken token = default)
    {
        var job = await worker.GetSummaryAsync(id, token);
        var plan = await worker.GetPlanAsync(id, token);
        var result = await worker.GetResultAsync(job, includeReceipts: false, token);
        var report = new
        {
            job.Id, job.State, job.Attempt, job.CreatedAt, job.UpdatedAt, job.Request.Engine,
            ReviewedFiles = plan.Files.Count, ReviewedBytes = plan.TotalBytes,
            VerifiedFiles = result?.FilesVerified ?? job.Progress.VerifiedFiles,
            VerifiedBytes = result?.BytesVerified ?? job.Progress.VerifiedBytes ?? job.Telemetry?.VerifiedBytes ?? 0,
            SentBytes = job.Telemetry?.SentBytes ?? job.Progress.SentBytes ?? job.Progress.ActualBytesCopied ?? 0,
            job.LastCopyBytes,
            ErrorCount = job.Telemetry?.ErrorCount ?? job.Result?.IssueCount ??
                (job.State is JobState.Failed or JobState.Blocked ? 1 : 0),
            ProviderVerified = job.Result?.ProviderVerified, job.Telemetry,
            Error = job.Error is null ? null : DiagnosticRedactor.Redact(job.Error),
            Issues = result?.VerificationIssues?.Select(issue => new { Path = DiagnosticRedactor.Redact(issue.Path), Message = DiagnosticRedactor.Redact(issue.Message) })
        };
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        if (!csv) { await JsonSerializer.SerializeAsync(stream, report, Json, token); return; }

        await using var writer = new StreamWriter(stream);
        await writer.WriteLineAsync("Job,State,Attempt,ReviewedFiles,ReviewedBytes,VerifiedFiles,VerifiedBytes,SentBytes,ProviderVerified,Error,LastCopyBytes,ErrorCount");
        await writer.WriteLineAsync(string.Join(",", new object?[] { job.Id, job.State, job.Attempt, report.ReviewedFiles,
            report.ReviewedBytes, report.VerifiedFiles, report.VerifiedBytes, report.SentBytes, report.ProviderVerified, report.Error,
            report.LastCopyBytes, report.ErrorCount }.Select(Cell)));
        await writer.WriteLineAsync("Issue path,Message");
        foreach (var issue in report.Issues ?? [])
        {
            token.ThrowIfCancellationRequested();
            await writer.WriteLineAsync(Cell(issue.Path) + "," + Cell(issue.Message));
        }
    }

    public static async Task DiagnosticsAsync(WorkerClient worker, string path, CancellationToken token = default)
    {
        var page = await worker.ListPageAsync(token: token);
        var report = new
        {
            Version = typeof(MigrationReports).Assembly.GetName().Version?.ToString(),
            Platform = Environment.OSVersion.Platform.ToString(), page.Counts,
            RecoveryBlocked = page.RecoveryWarning is not null,
            Jobs = page.Jobs.Select(job => new { job.Id, job.State, job.Attempt, job.Request.Engine,
                job.Progress.Phase, job.Progress.TotalFiles, job.Progress.VerifiedFiles, job.Telemetry })
        };
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, report, Json, token);
    }

    private static string Cell(object? value)
    {
        var cell = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
        if (cell.TrimStart().StartsWith('=') || cell.TrimStart().StartsWith('+') ||
            cell.TrimStart().StartsWith('-') || cell.TrimStart().StartsWith('@')) cell = "'" + cell;
        return "\"" + cell.Replace("\"", "\"\"") + "\"";
    }
}
