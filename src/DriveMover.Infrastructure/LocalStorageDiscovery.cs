using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed class LocalStorageDiscovery : IStorageDiscovery
{
    public IReadOnlyList<StorageEndpoint> Discover()
    {
        var endpoints = new List<StorageEndpoint>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        void Consider(string? path, string name, string provider, string initials, bool cloud)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
            var full = Path.GetFullPath(path);
            if (endpoints.Any(e => string.Equals(e.Path, full, comparison))) return;
            endpoints.Add(new StorageEndpoint(name, full, provider, initials, cloud));
        }

        Consider(Path.Combine(home, "YandexDisk"), "Yandex Disk", "Yandex", "YD", true);
        foreach (var variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            Consider(Environment.GetEnvironmentVariable(variable), "OneDrive", "Microsoft", "OD", true);
        Consider(Path.Combine(home, "OneDrive"), "OneDrive", "Microsoft", "OD", true);
        Consider(Path.Combine(home, "Dropbox"), "Dropbox", "Dropbox", "DB", true);
        Consider(Path.Combine(home, "Google Drive"), "Google Drive", "Google", "GD", true);

        // Google Drive exposes its stream-mode root through a virtual drive on Windows.
        if (OperatingSystem.IsWindows())
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady) continue;
                    Consider(Path.Combine(drive.RootDirectory.FullName, "My Drive"),
                        "Google Drive", "Google", "GD", true);
                }
                catch (IOException) { /* A removable drive can disappear mid-discovery. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
        else
        {
            var cloudStorage = Path.Combine(home, "Library", "CloudStorage");
            if (Directory.Exists(cloudStorage))
            {
                try
                {
                    foreach (var folder in Directory.EnumerateDirectories(cloudStorage))
                    {
                        var name = Path.GetFileName(folder);
                        if (name.StartsWith("GoogleDrive", StringComparison.OrdinalIgnoreCase))
                            Consider(Path.Combine(folder, "My Drive"), "Google Drive", "Google", "GD", true);
                        else if (name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                            Consider(folder, "OneDrive", "Microsoft", "OD", true);
                        else if (name.StartsWith("Dropbox", StringComparison.OrdinalIgnoreCase))
                            Consider(folder, "Dropbox", "Dropbox", "DB", true);
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        Consider(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Documents", "Local", "DO", false);
        return endpoints;
    }
}
