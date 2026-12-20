using System.Collections.ObjectModel;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

/// <summary>Immutable, process-memory-only configuration for a single reviewed remote read.</summary>
public sealed class RcloneReadSnapshot
{
    internal RcloneReadSnapshot(string name, IReadOnlyDictionary<string, string> options)
    {
        if (!RemoteLocation.ValidName(name)) throw new ArgumentException("Invalid snapshot remote name.");
        Name = name;
        Options = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(options, StringComparer.Ordinal));
    }

    public string Name { get; }
    public string Provider => Options["type"];
    public string RootFolderId => Options.GetValueOrDefault("root_folder_id", "");
    internal IReadOnlyDictionary<string, string> Options { get; }
}

public sealed record BoundCloudRead(string AccountBinding, RcloneReadSnapshot Snapshot);
