namespace DriveMover.Domain;

/// <summary>Explicit named cloud remote; never interpreted as a mounted filesystem.</summary>
public sealed record RemoteLocation(string Name, string Folder)
{
    public const string Prefix = "rclone://";
    public const string CloudPrefix = "cloud://";
    public string Scheme { get; init; } = Prefix;
    public bool IsNativeCloud => Scheme.Equals(CloudPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsRclone(string path) => path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
    public static bool IsCloud(string path) => path.StartsWith(CloudPrefix, StringComparison.OrdinalIgnoreCase);
    public static bool IsRemote(string path) => IsRclone(path) || IsCloud(path);

    public static RemoteLocation Parse(string path)
    {
        string scheme;
        if (IsRclone(path)) scheme = Prefix;
        else if (IsCloud(path)) scheme = CloudPrefix;
        else throw new ArgumentException("Use rclone://remote/folder or cloud://remote/folder for a direct cloud endpoint.");
        var parts = path[scheme.Length..].Split('/', 2);
        if (!ValidName(parts[0])) throw new ArgumentException("Invalid Rclone connection name.");
        var folder = parts.Length == 2 ? parts[1].TrimEnd('/') : "";
        if (folder.Length > 0 && !ValidRelative(folder)) throw new ArgumentException("Invalid remote folder.");
        return new(parts[0], folder) { Scheme = scheme };
    }

    public static bool ValidName(string name) => name.Length is > 0 and <= 64 &&
        !(name.Length == 1 && char.IsAsciiLetter(name[0])) &&
        char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    public static bool ValidRelative(string value) => value.Length > 0 &&
        !value.Any(c => char.IsControl(c) || c == '\\') &&
        value.Split('/').All(part => part.Length > 0 && part is not ("." or ".."));

    public RemoteLocation Child(string relative)
    {
        if (!ValidRelative(relative)) throw new ArgumentException("Invalid relative remote path.");
        return this with { Folder = Folder.Length == 0 ? relative : $"{Folder}/{relative}" };
    }

    public string Argument => ValidName(Name) && (Folder.Length == 0 || ValidRelative(Folder))
        ? $"{Name}:{Folder}"
        : throw new ArgumentException("Invalid or ambiguous Rclone connection path.");
    public override string ToString() => $"{Scheme}{Name}/{Folder}";
}
