using System.Security.Cryptography;
using DriveMover.Domain;

namespace DriveMover.Engines.Native;

internal static class NativePathSafety
{
    public static StringComparison Comparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer Comparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (OperatingSystem.IsWindows() &&
            (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)))
            throw new NotSupportedException("Device paths are unsupported. Use a normal filesystem path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static bool IsWithin(string candidate, string parent)
    {
        var prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, Comparison);
    }

    public static bool Equal(string left, string right) => string.Equals(left, right, Comparison);

    public static FileAttributes? TryAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static bool IsUnsupported(FileAttributes attributes)
    {
        const FileAttributes recallOnDataAccess = (FileAttributes)0x00400000;
        const FileAttributes recallOnOpen = (FileAttributes)0x00040000;
        var flags = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if (OperatingSystem.IsWindows()) flags |= recallOnDataAccess | recallOnOpen;
        return (attributes & flags) != 0;
    }

    public static FileAttributes RequireSafeExisting(string path)
    {
        var attributes = TryAttributes(path) ?? throw new FileNotFoundException("Filesystem entry is unavailable.", path);
        if (IsUnsupported(attributes))
            throw new NotSupportedException($"Link, junction, offline placeholder or device is unsupported: {path}");
        return attributes;
    }

    public static bool IsMacSystemRootAlias(string path)
    {
        if (!OperatingSystem.IsMacOS() || path is not ("/var" or "/tmp" or "/etc")) return false;
        var target = "/private" + path;
        return TryAttributes(target) is { } targetAttributes && !IsUnsupported(targetAttributes) &&
               TryAttributes("/private") is { } privateAttributes && !IsUnsupported(privateAttributes);
    }

    public static string CanonicalOverlapPath(string normalizedPath)
    {
        if (!OperatingSystem.IsMacOS()) return normalizedPath;
        foreach (var alias in new[] { "/var", "/tmp", "/etc" })
        {
            if (string.Equals(normalizedPath, alias, StringComparison.Ordinal) ||
                normalizedPath.StartsWith(alias + "/", StringComparison.Ordinal))
                return "/private" + normalizedPath;
        }
        return normalizedPath;
    }

    public static void CheckAncestors(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (IsMacSystemRootAlias(current)) continue;
            var attributes = TryAttributes(current);
            if (attributes.HasValue && IsUnsupported(attributes.Value))
                throw new NotSupportedException($"Filesystem path uses an unsupported link or cloud placeholder: {current}");
        }
    }

    public static void CheckSource(PlannedFile file)
    {
        CheckAncestors(file.SourcePath);
        RequireSafeExisting(file.SourcePath);
        var current = new FileInfo(file.SourcePath);
        if (!current.Exists || current.Length != file.Length || current.LastWriteTimeUtc != file.ModifiedUtc)
            throw new IOException($"Source changed since planning: {file.RelativePath}");
    }

    public static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public static async Task<string> HashAsync(string path, CancellationToken token)
    {
        CheckAncestors(path);
        RequireSafeExisting(path);
        await using var stream = OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }
}
