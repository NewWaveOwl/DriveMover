using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed record AppSettings(EnginePreference Engine = EnginePreference.Automatic, int BufferMiB = 64,
    int ParallelTransfers = 1, int MemoryBudgetMiB = 256, bool ZeroLocalFileCopies = false,
    int BandwidthLimitMiB = 0, int ApiRequestsPerSecond = 0, bool EasyMode = true, bool ModeSelected = false,
    bool PersistFolderMetadata = false,
    bool NotifyOnCompletion = false, bool NotifyOnFailure = false,
    bool EnableDiskStaging = false, string? StagingDirectory = null, int StagingBudgetMiB = 0)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Engine)) throw new ArgumentException("Unknown transfer engine.");
        if (ZeroLocalFileCopies && Engine == EnginePreference.Native)
            throw new ArgumentException("Zero Local File Copies requires a direct cloud engine.");
        if (EnableDiskStaging)
        {
            if (ZeroLocalFileCopies)
                throw new ArgumentException("Disable Zero Local File Copies before enabling temporary disk staging.");
            if (Engine is EnginePreference.Rclone or EnginePreference.DirectCloud)
                throw new ArgumentException("Temporary disk staging applies only to native filesystem routes.");
            if (string.IsNullOrWhiteSpace(StagingDirectory))
                throw new ArgumentException("Choose an explicit temporary staging directory.");
            if (StagingBudgetMiB is < 1 or > 1048576)
                throw new ArgumentOutOfRangeException(nameof(StagingBudgetMiB), "Temporary disk-staging budget must be between 1 and 1048576 MiB.");
        }
        else if (StagingBudgetMiB is < 0 or > 1048576)
        {
            throw new ArgumentOutOfRangeException(nameof(StagingBudgetMiB), "Temporary disk-staging budget must be between 0 and 1048576 MiB.");
        }
        MigrationRouter.ValidateResources(new("", "", BufferMiB, ZeroLocalFileCopies, Engine,
            ParallelTransfers: ParallelTransfers, MemoryBudgetMiB: MemoryBudgetMiB,
            BandwidthLimitMiB: BandwidthLimitMiB, ApiRequestsPerSecond: ApiRequestsPerSecond,
            StagingDirectory: EnableDiskStaging ? StagingDirectory : null,
            StagingBudgetMiB: EnableDiskStaging ? StagingBudgetMiB : 0));
    }
}

public sealed class SettingsStore(string root)
{
    private readonly string _path = Path.Combine(root, "settings.json");
    public AppSettings Load()
    {
        if (!File.Exists(_path)) return new();
        try
        {
            var json = File.ReadAllText(_path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? throw new IOException("Empty settings.");
            using var document = JsonDocument.Parse(json);
            // Earlier builds stored EasyMode without a separate first-launch marker.
            if (!document.RootElement.TryGetProperty(nameof(AppSettings.ModeSelected), out _) &&
                document.RootElement.TryGetProperty(nameof(AppSettings.EasyMode), out _))
                settings = settings with { ModeSelected = true };
            settings.Validate();
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { throw new IOException("Settings could not be read. Review or reset saved preferences.", ex); }
    }
    public void SelectMode(bool easy)
    {
        Save(Load() with { EasyMode = easy, ModeSelected = true });
    }
    public void Save(AppSettings settings)
    {
        settings.Validate();
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, _path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
