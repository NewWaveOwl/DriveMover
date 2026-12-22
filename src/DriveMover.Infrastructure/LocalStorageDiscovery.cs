using System.Text;
using System.Text.Json;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed record MountedFilesystem(string Path, string Label, DriveType Type,
    bool IsCloud = false, string? Provider = null, string? Initials = null);

public sealed record LinuxMountEntry(string MountPoint, string FileSystemType, string MountSource);

public sealed class LocalStorageDiscovery : IStorageDiscovery
{
    private static readonly HashSet<string> LinuxPseudoFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "ramfs", "securityfs", "debugfs",
        "tracefs", "pstore", "efivarfs", "bpf", "autofs", "mqueue", "hugetlbfs", "configfs",
        "fusectl", "binfmt_misc", "nsfs", "rpc_pipefs", "squashfs", "overlay", "erofs",
        "fuse.portal", "fuse.snapfuse", "fuse.lxcfs"
    };

    private static readonly HashSet<string> LinuxNetworkOrUserFuseFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "fuse", "rclone", "cifs", "smb3", "smbfs", "nfs", "nfs4", "davfs", "9p", "ceph", "glusterfs"
    };

    public IReadOnlyList<StorageEndpoint> Discover()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = DiscoverHostMounts(home);
        var dropboxLocations = ReadDropboxLocations(
            home,
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var documents = ResolveDocumentsDirectory(home, Environment.GetEnvironmentVariable);
        return DiscoverLocations(home, Environment.GetEnvironmentVariable, roots, dropboxLocations, documents);
    }

    public static IReadOnlyList<StorageEndpoint> DiscoverLocations(string home, Func<string, string?> environment,
        IEnumerable<MountedFilesystem> roots, IEnumerable<string> dropboxLocations, string? documents = null,
        string? volumesRoot = null, Func<string, string?>? resolveLinkTarget = null, string systemRoot = "/")
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(dropboxLocations);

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

        if (!string.IsNullOrWhiteSpace(home))
        {
            foreach (var name in new[] { "YandexDisk", "Yandex Disk", "Yandex.Disk", "Яндекс.Диск" })
                Consider(Path.Combine(home, name), "Yandex Disk", "Yandex", "YD", true);
        }
        foreach (var variable in new[] { "YandexDisk", "YandexDiskPath" })
            Consider(environment(variable), "Yandex Disk", "Yandex", "YD", true);
        foreach (var variable in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            Consider(environment(variable), "OneDrive", "Microsoft", "OD", true);
        if (!string.IsNullOrWhiteSpace(home))
        {
            Consider(Path.Combine(home, "OneDrive"), "OneDrive", "Microsoft", "OD", true);
            Consider(Path.Combine(home, "Dropbox"), "Dropbox", "Dropbox", "DB", true);
        }
        foreach (var path in dropboxLocations) Consider(path, "Dropbox", "Dropbox", "DB", true);
        if (!string.IsNullOrWhiteSpace(home))
        {
            Consider(Path.Combine(home, "Google Drive"), "Google Drive", "Google", "GD", true);
            Consider(Path.Combine(home, "Nextcloud"), "Nextcloud", "Nextcloud", "NC", true);
            Consider(Path.Combine(home, "Box"), "Box", "Box", "BX", true);
            Consider(Path.Combine(home, "Library", "Mobile Documents", "com~apple~CloudDocs"),
                "iCloud Drive", "Apple", "IC", true);

            var cloudStorage = Path.Combine(home, "Library", "CloudStorage");
            foreach (var folder in SafeDirectories(cloudStorage))
            {
                var name = Path.GetFileName(folder);
                if (name.StartsWith("GoogleDrive", StringComparison.OrdinalIgnoreCase))
                {
                    var myDrive = Path.Combine(folder, "My Drive");
                    Consider(Directory.Exists(myDrive) ? myDrive : folder, "Google Drive", "Google", "GD", true);
                }
                else if (name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                    Consider(folder, "OneDrive", "Microsoft", "OD", true);
                else if (name.StartsWith("Dropbox", StringComparison.OrdinalIgnoreCase))
                    Consider(folder, "Dropbox", "Dropbox", "DB", true);
                else if (name.StartsWith("Box", StringComparison.OrdinalIgnoreCase))
                    Consider(folder, "Box", "Box", "BX", true);
                else if (name.StartsWith("Yandex", StringComparison.OrdinalIgnoreCase))
                    Consider(folder, "Yandex Disk", "Yandex", "YD", true);
                else if (name.StartsWith("Nextcloud", StringComparison.OrdinalIgnoreCase))
                    Consider(folder, "Nextcloud", "Nextcloud", "NC", true);
            }
        }

        var allRoots = volumesRoot is null
            ? roots
            : DiscoverMacVolumes(volumesRoot, resolveLinkTarget, systemRoot).Concat(roots);

        foreach (var drive in allRoots)
        {
            if (drive.Provider is not null)
            {
                Consider(drive.Path, string.IsNullOrWhiteSpace(drive.Label) ? drive.Path : drive.Label,
                    drive.Provider, drive.Initials ?? "CL", drive.IsCloud);
                continue;
            }

            var googleLabel = drive.Label.Contains("Google Drive", StringComparison.OrdinalIgnoreCase) ||
                              drive.Label.Contains("GoogleDrive", StringComparison.OrdinalIgnoreCase);
            var myDrive = new[] { "My Drive", "Мой диск" }.Select(name => Path.Combine(drive.Path, name))
                .FirstOrDefault(Directory.Exists);
            if (googleLabel || myDrive is not null && Directory.Exists(Path.Combine(drive.Path, "Shared drives")))
                Consider(myDrive ?? drive.Path, "Google Drive", "Google", "GD", true);
            else if (drive.Label.StartsWith("Yandex.Disk", StringComparison.OrdinalIgnoreCase) ||
                     drive.Label.StartsWith("Yandex Disk", StringComparison.OrdinalIgnoreCase) ||
                     drive.Label.Equals("YandexDisk", StringComparison.OrdinalIgnoreCase))
                Consider(drive.Path, "Yandex Disk", "Yandex", "YD", true);
            else if (drive.Label.Equals("Dropbox", StringComparison.OrdinalIgnoreCase))
                Consider(drive.Path, "Dropbox", "Dropbox", "DB", true);
            else if (drive.Label.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase))
                Consider(drive.Path, "OneDrive", "Microsoft", "OD", true);
            else if (drive.Label.Equals("Box", StringComparison.OrdinalIgnoreCase) ||
                     drive.Label.Equals("Box Drive", StringComparison.OrdinalIgnoreCase))
                Consider(drive.Path, "Box", "Box", "BX", true);
            else if (drive.Label.StartsWith("Nextcloud", StringComparison.OrdinalIgnoreCase))
                Consider(drive.Path, "Nextcloud", "Nextcloud", "NC", true);
            else if (drive.Type is DriveType.Fixed or DriveType.Removable or DriveType.Network)
                Consider(drive.Path, string.IsNullOrWhiteSpace(drive.Label) ? drive.Path : drive.Label,
                    "Local", "PC", drive.IsCloud);
        }

        Consider(documents, "Documents", "Local", "DO", false);
        return endpoints.OrderBy(endpoint => endpoint.Provider switch
        {
            "Yandex" => 0,
            "Google" => 1,
            "Microsoft" => 2,
            "Dropbox" => 3,
            "Apple" or "Box" or "Nextcloud" or "Cloud" => 4,
            _ => 5
        }).ToArray();
    }

    public static IReadOnlyList<MountedFilesystem> DiscoverMacVolumes(string volumesRoot,
        Func<string, string?>? resolveLinkTarget = null, string systemRoot = "/")
    {
        if (string.IsNullOrWhiteSpace(volumesRoot)) return [];
        resolveLinkTarget ??= DefaultResolveLinkTarget;
        var normalizedSystemRoot = NormalizeComparablePath(systemRoot);
        var volumes = new List<MountedFilesystem>();
        foreach (var folder in SafeDirectories(volumesRoot).OrderBy(path => path, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(folder);
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.')) continue;
            var target = resolveLinkTarget(folder);
            if (target is not null)
            {
                if (target == "/") continue;
                var resolved = Path.IsPathRooted(target) ? target : Path.Combine(volumesRoot, target);
                if (string.Equals(NormalizeComparablePath(resolved), normalizedSystemRoot,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    continue;
            }
            volumes.Add(new MountedFilesystem(folder, name, DriveType.Removable));
        }
        return volumes;
    }

    public static string UnescapeMountInfoToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (!token.Contains('\\', StringComparison.Ordinal)) return token;
        var bytes = new List<byte>(token.Length);
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] == '\\' && i + 3 < token.Length &&
                IsOctalDigit(token[i + 1]) && IsOctalDigit(token[i + 2]) && IsOctalDigit(token[i + 3]))
            {
                var value = ((token[i + 1] - '0') << 6) | ((token[i + 2] - '0') << 3) | (token[i + 3] - '0');
                if (value <= 255)
                {
                    bytes.Add((byte)value);
                    i += 3;
                    continue;
                }
            }
            bytes.AddRange(Encoding.UTF8.GetBytes(token.Substring(i, 1)));
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    public static IReadOnlyList<LinuxMountEntry> ParseLinuxMountInfo(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return ParseLinuxMountInfo(content.Split('\n'));
    }

    public static IReadOnlyList<LinuxMountEntry> ParseLinuxMountInfo(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var entries = new List<LinuxMountEntry>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 9) continue;
            var separator = Array.IndexOf(tokens, "-", 6);
            if (separator < 6 || separator + 2 >= tokens.Length) continue;
            var mountPoint = UnescapeMountInfoToken(tokens[4]);
            var fsType = UnescapeMountInfoToken(tokens[separator + 1]);
            var mountSource = UnescapeMountInfoToken(tokens[separator + 2]);
            entries.Add(new LinuxMountEntry(mountPoint, fsType, mountSource));
        }
        return entries;
    }

    public static IReadOnlyList<MountedFilesystem> SelectLinuxMounts(IEnumerable<LinuxMountEntry> entries,
        string? home = null, Func<string, IEnumerable<string>>? listSubdirectories = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        listSubdirectories ??= SafeDirectories;
        var trimmedHome = string.IsNullOrWhiteSpace(home) ? null : TrimUnixTrailingSlash(home);
        var results = new List<MountedFilesystem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddMount(MountedFilesystem mount)
        {
            if (seen.Add(mount.Path)) results.Add(mount);
        }

        foreach (var entry in entries)
        {
            var mountPoint = TrimUnixTrailingSlash(entry.MountPoint);
            var fsType = entry.FileSystemType;
            if (string.IsNullOrWhiteSpace(mountPoint) || mountPoint == "/") continue;
            if (LinuxPseudoFileSystems.Contains(fsType) ||
                fsType.StartsWith("cgroup", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsExcludedLinuxMountPoint(mountPoint, trimmedHome)) continue;

            if (fsType.Equals("fuse.gvfsd-fuse", StringComparison.OrdinalIgnoreCase) && IsGvfsRoot(mountPoint))
            {
                foreach (var child in listSubdirectories(mountPoint).OrderBy(path => path, StringComparer.Ordinal))
                {
                    var name = GetUnixFileName(child);
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.')) continue;
                    AddMount(ClassifyGvfsShare(TrimUnixTrailingSlash(child), name));
                }
                continue;
            }

            if (IsGvfsChild(mountPoint))
            {
                AddMount(ClassifyGvfsShare(mountPoint, GetUnixFileName(mountPoint)));
                continue;
            }

            var underMedia = IsStrictUnixDescendant(mountPoint, "/media") || IsStrictUnixDescendant(mountPoint, "/run/media");
            var underMnt = IsStrictUnixDescendant(mountPoint, "/mnt") &&
                           !mountPoint.Equals("/mnt/wslg", StringComparison.Ordinal) &&
                           !mountPoint.StartsWith("/mnt/wslg/", StringComparison.Ordinal);
            var isUserFuseOrNetwork = fsType.StartsWith("fuse.", StringComparison.OrdinalIgnoreCase) ||
                                      LinuxNetworkOrUserFuseFileSystems.Contains(fsType);

            if (!underMedia && !underMnt && !isUserFuseOrNetwork) continue;

            var label = GetUnixFileName(mountPoint);
            if (string.IsNullOrWhiteSpace(label)) label = mountPoint;

            if (fsType.Equals("fuse.rclone", StringComparison.OrdinalIgnoreCase) ||
                fsType.Equals("rclone", StringComparison.OrdinalIgnoreCase))
            {
                AddMount(ClassifyRcloneFuseMount(mountPoint, label, entry.MountSource));
                continue;
            }

            var driveType = isUserFuseOrNetwork ? DriveType.Network : underMedia ? DriveType.Removable : DriveType.Fixed;
            AddMount(new MountedFilesystem(mountPoint, label, driveType));
        }

        return results;
    }

    public static string? ParseXdgDocumentsDirectory(IEnumerable<string> lines, string home)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (string.IsNullOrWhiteSpace(home)) return null;
        var normalizedHome = TrimUnixTrailingSlash(home);
        string? resolved = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') ||
                !line.StartsWith("XDG_DOCUMENTS_DIR=", StringComparison.Ordinal))
                continue;
            var value = line["XDG_DOCUMENTS_DIR=".Length..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = UnescapeXdgQuoted(value[1..^1]);
            if (value.Length == 0) continue;

            if (value == "$HOME" || value == "${HOME}")
            {
                resolved = null;
                continue;
            }
            if (value.StartsWith("$HOME/", StringComparison.Ordinal))
                value = CombineHomeAndRelative(normalizedHome, value["$HOME/".Length..]);
            else if (value.StartsWith("${HOME}/", StringComparison.Ordinal))
                value = CombineHomeAndRelative(normalizedHome, value["${HOME}/".Length..]);
            else if (!Path.IsPathRooted(value) && !value.StartsWith('/'))
                continue;

            var trimmed = TrimUnixTrailingSlash(value);
            resolved = string.Equals(trimmed, normalizedHome,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? null
                : trimmed;
        }
        return resolved;
    }

    public static string? ReadXdgDocumentsDirectory(string home, Func<string, string?>? environment = null)
    {
        if (string.IsNullOrWhiteSpace(home)) return null;
        var configHome = environment?.Invoke("XDG_CONFIG_HOME");
        var configDir = !string.IsNullOrWhiteSpace(configHome) && Path.IsPathRooted(configHome)
            ? configHome
            : Path.Combine(home, ".config");
        var userDirs = Path.Combine(configDir, "user-dirs.dirs");
        try
        {
            return File.Exists(userDirs) ? ParseXdgDocumentsDirectory(File.ReadLines(userDirs), home) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IReadOnlyList<string> ReadDropboxInfoJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var locations = new List<string>();
        // Dropbox publishes local folder paths in this file. Do not import credentials.
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return locations;
        foreach (var account in document.RootElement.EnumerateObject())
        {
            if (account.Value.ValueKind == JsonValueKind.Object &&
                account.Value.TryGetProperty("path", out var path) &&
                path.ValueKind == JsonValueKind.String &&
                path.GetString() is { Length: > 0 } location)
                locations.Add(location);
        }
        return locations;
    }

    public static IReadOnlyList<string> ReadDropboxLocations(string? home, params string[] appDataPaths)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(home))
            candidates.Add(Path.Combine(home, ".dropbox", "info.json"));
        if (appDataPaths is not null)
        {
            foreach (var appData in appDataPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
                candidates.Add(Path.Combine(appData, "Dropbox", "info.json"));
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var locations = new List<string>();
        foreach (var config in candidates.Distinct(comparison))
        {
            try
            {
                if (!File.Exists(config)) continue;
                locations.AddRange(ReadDropboxInfoJson(File.ReadAllText(config)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return locations;
    }

    private static List<MountedFilesystem> DiscoverHostMounts(string home)
    {
        if (OperatingSystem.IsMacOS())
        {
            var volumes = new List<MountedFilesystem>(DiscoverMacVolumes("/Volumes"));
            foreach (var drive in SafeSystemDrives())
            {
                if (drive.Path.StartsWith("/Volumes/", StringComparison.Ordinal) &&
                    volumes.All(existing => !string.Equals(existing.Path, drive.Path, StringComparison.Ordinal)))
                    volumes.Add(drive);
            }
            return volumes;
        }

        if (OperatingSystem.IsLinux())
        {
            const string mountInfo = "/proc/self/mountinfo";
            try
            {
                if (File.Exists(mountInfo))
                    return SelectLinuxMounts(ParseLinuxMountInfo(File.ReadLines(mountInfo)), home).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            return SafeSystemDrives()
                .Where(drive => IsStrictUnixDescendant(drive.Path, "/media") ||
                                IsStrictUnixDescendant(drive.Path, "/run/media") ||
                                IsStrictUnixDescendant(drive.Path, "/mnt"))
                .ToList();
        }

        return SafeSystemDrives();
    }

    private static List<MountedFilesystem> SafeSystemDrives()
    {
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
        return roots;
    }

    private static string ResolveDocumentsDirectory(string home, Func<string, string?> environment)
    {
        if (OperatingSystem.IsWindows())
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (OperatingSystem.IsLinux() && ReadXdgDocumentsDirectory(home, environment) is { } xdg)
            return xdg;
        return string.IsNullOrWhiteSpace(home) ? "" : Path.Combine(home, "Documents");
    }

    private static MountedFilesystem ClassifyGvfsShare(string path, string shareName)
    {
        if (shareName.StartsWith("google-drive:", StringComparison.OrdinalIgnoreCase))
            return new MountedFilesystem(path, "Google Drive", DriveType.Network, true, "Google", "GD");
        if (shareName.StartsWith("onedrive:", StringComparison.OrdinalIgnoreCase))
            return new MountedFilesystem(path, "OneDrive", DriveType.Network, true, "Microsoft", "OD");
        return new MountedFilesystem(path, shareName, DriveType.Network);
    }

    private static MountedFilesystem ClassifyRcloneFuseMount(string mountPoint, string label, string mountSource)
    {
        if (mountSource.Contains("yandex", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("yandex", StringComparison.OrdinalIgnoreCase))
            return new MountedFilesystem(mountPoint, label, DriveType.Network, true, "Yandex", "YD");
        if (mountSource.Contains("google", StringComparison.OrdinalIgnoreCase) ||
            mountSource.Contains("gdrive", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("google", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("gdrive", StringComparison.OrdinalIgnoreCase))
            return new MountedFilesystem(mountPoint, label, DriveType.Network, true, "Google", "GD");
        return new MountedFilesystem(mountPoint, label, DriveType.Network, true, "Cloud", "CL");
    }

    private static bool IsExcludedLinuxMountPoint(string mountPoint, string? home)
    {
        if (mountPoint == "/" ||
            mountPoint.Equals("/home", StringComparison.Ordinal) ||
            (home is not null && mountPoint.Equals(home, StringComparison.Ordinal)) ||
            mountPoint.Equals("/boot", StringComparison.Ordinal) ||
            mountPoint.StartsWith("/boot/", StringComparison.Ordinal) ||
            mountPoint.StartsWith("/boot-", StringComparison.Ordinal) ||
            mountPoint.Equals("/snap", StringComparison.Ordinal) ||
            mountPoint.StartsWith("/snap/", StringComparison.Ordinal) ||
            mountPoint.StartsWith("/var/snap/", StringComparison.Ordinal) ||
            mountPoint.StartsWith("/var/lib/snapd/", StringComparison.Ordinal))
            return true;

        foreach (var systemRoot in new[]
                 {
                     "/proc", "/sys", "/dev", "/etc", "/usr", "/opt", "/tmp", "/root",
                     "/var/tmp", "/var/log", "/var/cache", "/var/lib"
                 })
        {
            if (mountPoint.Equals(systemRoot, StringComparison.Ordinal) ||
                mountPoint.StartsWith(systemRoot + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsGvfsRoot(string mountPoint)
    {
        const string prefix = "/run/user/";
        if (!mountPoint.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = mountPoint[prefix.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && rest[..slash].All(char.IsAsciiDigit) &&
               rest[(slash + 1)..].Equals("gvfs", StringComparison.Ordinal);
    }

    private static bool IsGvfsChild(string mountPoint)
    {
        const string prefix = "/run/user/";
        if (!mountPoint.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = mountPoint[prefix.Length..];
        var firstSlash = rest.IndexOf('/', StringComparison.Ordinal);
        if (firstSlash <= 0 || !rest[..firstSlash].All(char.IsAsciiDigit)) return false;
        var afterUid = rest[(firstSlash + 1)..];
        return afterUid.StartsWith("gvfs/", StringComparison.Ordinal) && afterUid.Length > "gvfs/".Length;
    }

    private static bool IsStrictUnixDescendant(string path, string root) =>
        path.StartsWith(root + "/", StringComparison.Ordinal) && path.Length > root.Length + 1;

    private static string TrimUnixTrailingSlash(string path) =>
        path.Length > 1 ? path.TrimEnd('/', '\\') : path;

    private static string GetUnixFileName(string path)
    {
        var trimmed = TrimUnixTrailingSlash(path);
        var index = trimmed.LastIndexOfAny(['/', '\\']);
        return index >= 0 ? trimmed[(index + 1)..] : trimmed;
    }

    private static string CombineHomeAndRelative(string home, string relative) =>
        OperatingSystem.IsWindows() && home.Contains('\\', StringComparison.Ordinal)
            ? Path.Combine(home, relative.Replace('/', Path.DirectorySeparatorChar))
            : home + "/" + relative.TrimStart('/');

    private static string UnescapeXdgQuoted(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal)) return value;
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length && value[i + 1] is '"' or '\\' or '$' or '`')
                i++;
            builder.Append(value[i]);
        }
        return builder.ToString();
    }

    private static string NormalizeComparablePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                ? full
                : Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return path;
        }
    }

    private static string? DefaultResolveLinkTarget(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsOctalDigit(char c) => c is >= '0' and <= '7';

    private static string[] SafeDirectories(string path)
    {
        try { return Directory.Exists(path) ? Directory.GetDirectories(path) : []; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
