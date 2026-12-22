namespace DriveMover.Infrastructure;

public sealed record BrowserEntry(string Path, string Name, bool IsDirectory, long? Length, string? Problem);
public sealed record FolderEstimate(long Bytes, int Files, int UnsupportedEntries);

public sealed class LocalFileBrowser
{
    public IReadOnlyList<BrowserEntry> List(string directory, CancellationToken token = default)
    {
        directory = ValidateDirectory(directory);
        var entries = new List<BrowserEntry>();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            entries.Add(ReadEntry(path));
        }
        return entries
            .OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public string CreateFolder(string directory, string name)
    {
        directory = ValidateDirectory(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("Enter one folder name, without path separators.");
        var path = Path.Combine(directory, name);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException("An entry with that name already exists.");
        return Directory.CreateDirectory(path).FullName;
    }

    public Task<FolderEstimate> EstimateAsync(IEnumerable<string> selected, CancellationToken token = default) =>
        Task.Run(() =>
        {
            var pending = new Stack<string>(selected);
            long bytes = 0;
            var files = 0;
            var unsupported = 0;
            while (pending.TryPop(out var path))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var entry = ReadEntry(path);
                    if (entry.Problem is not null) { unsupported++; continue; }
                    if (entry.IsDirectory)
                    {
                        foreach (var child in Directory.EnumerateFileSystemEntries(ValidateDirectory(path))) pending.Push(child);
                    }
                    else
                    {
                        bytes += entry.Length ?? 0;
                        files++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                { unsupported++; }
            }
            return new FolderEstimate(bytes, files, unsupported);
        }, token);

    private static BrowserEntry ReadEntry(string path)
    {
        var name = Path.GetFileName(path);
        try
        {
            var attributes = File.GetAttributes(path);
            var directory = attributes.HasFlag(FileAttributes.Directory);
            if (Unsupported(attributes))
                return new BrowserEntry(path, name, directory, null, "Link or cloud placeholder");
            return new BrowserEntry(path, name, directory, directory ? null : new FileInfo(path).Length, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        { return new BrowserEntry(path, name, false, null, "Unavailable"); }
    }

    private static string ValidateDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (IsMacSystemRootAlias(current)) continue;
            if (Unsupported(File.GetAttributes(current)))
                throw new NotSupportedException("Links, junctions and offline cloud placeholders cannot be browsed by the native engine.");
        }
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        return path;
    }

    private static bool IsMacSystemRootAlias(string path) =>
        OperatingSystem.IsMacOS() && path is "/var" or "/tmp" or "/etc" &&
        Directory.Exists("/private" + path) && !Unsupported(File.GetAttributes("/private" + path)) &&
        !Unsupported(File.GetAttributes("/private"));

    private static bool Unsupported(FileAttributes attributes)
    {
        var flags = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if (OperatingSystem.IsWindows()) flags |= (FileAttributes)0x00440000;
        return (attributes & flags) != 0;
    }
}
