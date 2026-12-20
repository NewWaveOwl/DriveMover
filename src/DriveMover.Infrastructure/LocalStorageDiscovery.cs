using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed record MountedFilesystem(string Path, string Label, DriveType Type);

public sealed class LocalStorageDiscovery : IStorageDiscovery
{
    public IReadOnlyList<StorageEndpoint> Discover()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<MountedFilesystem>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory) continue;
                roots.Add(new MountedFilesystem(drive.RootDirectory.FullName, drive.VolumeLabel, drive.DriveType));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var dropboxLocations = ReadDropboxLocations(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        return DiscoverLocations(home, Environment.GetEnvironmentVariable, roots, dropboxLocations,
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
    }

    public static IReadOnlyList<StorageEndpoint> DiscoverLocations(string home, Func<string, string?> environment,
        IEnumerable<MountedFilesystem> roots, IEnumerable<string> dropboxLocations, string? documents = null)
    {
        var endpoints = new List<StorageEndpoint>();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        void Consider(string? path, string name, string provider, string initials, bool cloud)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (!Directory.Exists(full) || endpoints.Any(endpoint => string.Equals(endpoint.Path, full, comparison))) return;
                endpoints.Add(new StorageEndpoint(name, full, provider, initials, cloud));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        foreach (var name in new[] { "YandexDisk", "Yandex Disk", "Yandex.Disk", "Яндекс.Диск" })
            Consider(Path.Combine(home, name), "Yandex Disk", "Yandex", "YD", true);
        foreach (var variable in new[] { "YandexDisk", "YandexDiskPath" })
            Consider(environment(variable), "Yandex Disk", "Yandex", "YD", true);
        foreach (var variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            Consider(environment(variable), "OneDrive", "Microsoft", "OD", true);
        Consider(Path.Combine(home, "OneDrive"), "OneDrive", "Microsoft", "OD", true);
        Consider(Path.Combine(home, "Dropbox"), "Dropbox", "Dropbox", "DB", true);
        foreach (var path in dropboxLocations) Consider(path, "Dropbox", "Dropbox", "DB", true);
        Consider(Path.Combine(home, "Google Drive"), "Google Drive", "Google", "GD", true);

        var cloudStorage = Path.Combine(home, "Library", "CloudStorage");
        foreach (var folder in SafeDirectories(cloudStorage))
        {
            var name = Path.GetFileName(folder);
            if (name.StartsWith("GoogleDrive", StringComparison.OrdinalIgnoreCase))
                Consider(Path.Combine(folder, "My Drive"), "Google Drive", "Google", "GD", true);
            else if (name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                Consider(folder, "OneDrive", "Microsoft", "OD", true);
            else if (name.StartsWith("Dropbox", StringComparison.OrdinalIgnoreCase))
                Consider(folder, "Dropbox", "Dropbox", "DB", true);
        }

        foreach (var drive in roots)
        {
            var googleLabel = drive.Label.Contains("Google Drive", StringComparison.OrdinalIgnoreCase) ||
                              drive.Label.Contains("GoogleDrive", StringComparison.OrdinalIgnoreCase);
            var myDrive = new[] { "My Drive", "Мой диск" }.Select(name => Path.Combine(drive.Path, name))
                .FirstOrDefault(Directory.Exists);
            if (googleLabel || myDrive is not null && Directory.Exists(Path.Combine(drive.Path, "Shared drives")))
                Consider(myDrive ?? drive.Path, "Google Drive", "Google", "GD", true);
            else if (drive.Type is DriveType.Fixed or DriveType.Removable or DriveType.Network)
                Consider(drive.Path, string.IsNullOrWhiteSpace(drive.Label) ? drive.Path : drive.Label,
                    "Local", "PC", false);
        }

        Consider(documents, "Documents", "Local", "DO", false);
        return endpoints.OrderBy(endpoint => endpoint.Provider switch
        {
            "Yandex" => 0, "Google" => 1, "Microsoft" => 2, "Dropbox" => 3, _ => 4
        }).ToArray();
    }

    private static string[] SafeDirectories(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path) : []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> ReadDropboxLocations(params string[] appDataPaths)
    {
        var locations = new List<string>();
        foreach (var appData in appDataPaths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct())
        {
            var config = Path.Combine(appData, "Dropbox", "info.json");
            try
            {
                if (!File.Exists(config)) continue;
                // Dropbox publishes local folder paths in this file. Do not import credentials.
                using var document = JsonDocument.Parse(File.ReadAllText(config));
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var account in document.RootElement.EnumerateObject())
                {
                    if (account.Value.ValueKind == JsonValueKind.Object &&
                        account.Value.TryGetProperty("path", out var path) &&
                        path.ValueKind == JsonValueKind.String && path.GetString() is { } location)
                        locations.Add(location);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return locations;
    }
}
