using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed record AppSettings(EnginePreference Engine = EnginePreference.Automatic, int BufferMiB = 64,
    int ParallelTransfers = 1, int MemoryBudgetMiB = 256, bool ZeroLocalFileCopies = false,
    int BandwidthLimitMiB = 0, int ApiRequestsPerSecond = 0, bool EasyMode = false)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Engine)) throw new ArgumentException("Unknown transfer engine.");
        if (ZeroLocalFileCopies && Engine == EnginePreference.Native)
            throw new ArgumentException("Zero Local File Copies requires a direct cloud engine.");
        MigrationRouter.ValidateResources(new("", "", BufferMiB, ZeroLocalFileCopies, Engine,
            ParallelTransfers: ParallelTransfers, MemoryBudgetMiB: MemoryBudgetMiB,
            BandwidthLimitMiB: BandwidthLimitMiB, ApiRequestsPerSecond: ApiRequestsPerSecond));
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
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path)) ?? throw new IOException("Empty settings.");
            settings.Validate();
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        { throw new IOException("Settings could not be read. Review or reset saved preferences.", ex); }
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
