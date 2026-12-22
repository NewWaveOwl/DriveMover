using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DriveMover.Infrastructure;

public enum NotificationKind { MigrationVerified, MigrationActionRequired }

public sealed record LocalNotificationRecord(
    Guid Id,
    DateTimeOffset At,
    Guid JobId,
    int Attempt,
    JobState State,
    NotificationKind Kind,
    string Title,
    string Message);

public interface ILocalNotificationSink
{
    void Notify(LocalNotificationRecord record);
}

public sealed class LocalNotificationService(string root, ILocalNotificationSink? sink = null)
{
    public const int MaxStoredRecords = 100;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path = Path.Combine(root, "notifications.json");
    private readonly object _gate = new();
    private readonly ILocalNotificationSink _sink = sink ?? SystemNotificationSink.Instance;

    public LocalNotificationRecord? RecordJobOutcome(StoredJob job, AppSettings settings)
    {
        NotificationKind kind;
        string title;
        string message;

        if (job.State == JobState.Verified)
        {
            if (!settings.NotifyOnCompletion) return null;
            kind = NotificationKind.MigrationVerified;
            var files = job.Result?.FilesVerified ?? job.Progress.VerifiedFiles;
            var bytes = job.Result?.BytesVerified ?? job.Progress.VerifiedBytes ?? 0;
            title = job.VerifyOnly ? "Migration verification passed" : "Migration completed and verified";
            message = $"{files:N0} files ({FormatBytes(bytes)}) verified with {(job.Result?.ProviderVerified == true ? "provider checksums" : "SHA-256")}.";
        }
        else if (job.State is JobState.Failed or JobState.Blocked or JobState.Unverified)
        {
            if (!settings.NotifyOnFailure) return null;
            kind = NotificationKind.MigrationActionRequired;
            title = job.State switch
            {
                JobState.Blocked => "Migration blocked — action required",
                JobState.Unverified => "Migration unverified — inspect issues",
                _ => "Migration failed"
            };
            var detail = string.IsNullOrWhiteSpace(job.Error)
                ? $"Attempt {job.Attempt} ended in state {job.State}."
                : DiagnosticRedactor.Redact(job.Error);
            message = detail;
        }
        else
        {
            return null;
        }

        LocalNotificationRecord created;
        lock (_gate)
        {
            var existing = LoadCore();
            if (existing.Any(item => item.JobId == job.Id && item.Attempt == job.Attempt && item.State == job.State))
                return null;

            created = new LocalNotificationRecord(
                Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                job.Id,
                job.Attempt,
                job.State,
                kind,
                title,
                DiagnosticRedactor.Redact(message));

            var updated = new List<LocalNotificationRecord>(Math.Min(MaxStoredRecords, existing.Count + 1)) { created };
            updated.AddRange(existing.Take(MaxStoredRecords - 1));
            SaveCore(updated);
        }

        try { _sink.Notify(created); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return created;
    }

    public IReadOnlyList<LocalNotificationRecord> List()
    {
        lock (_gate) return LoadCore();
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (File.Exists(_path)) File.Delete(_path);
        }
    }

    private List<LocalNotificationRecord> LoadCore()
    {
        if (!File.Exists(_path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<LocalNotificationRecord>>(File.ReadAllText(_path), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private void SaveCore(List<LocalNotificationRecord> records)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(records, JsonOptions));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        var index = 0;
        while (value >= 1024 && index < units.Length - 1) { value /= 1024; index++; }
        return index == 0 ? $"{bytes:N0} B" : $"{value:F1} {units[index]}";
    }

    private sealed class SystemNotificationSink : ILocalNotificationSink
    {
        public static readonly SystemNotificationSink Instance = new();

        public void Notify(LocalNotificationRecord record)
        {
            if (Environment.GetEnvironmentVariable("DRIVEMOVER_DISABLE_OS_NOTIFICATIONS") == "1")
                return;

            if (OperatingSystem.IsLinux())
            {
                TryStartDetached("notify-send", ["--app-name=DriveMover", record.Title, record.Message]);
            }
            else if (OperatingSystem.IsMacOS())
            {
                // Pass untrusted text exclusively via argv so AppleScript source cannot be injected.
                TryStartDetached("/usr/bin/osascript",
                    ["-e", "on run argv", "-e", "display notification (item 2 of argv) with title \"DriveMover\" subtitle (item 1 of argv)", "-e", "end run", record.Title, record.Message]);
            }
        }

        private static void TryStartDetached(string fileName, IReadOnlyList<string> args)
        {
            try
            {
                var info = new ProcessStartInfo(fileName)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var arg in args) info.ArgumentList.Add(arg);
                using var process = Process.Start(info);
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
    }
}
