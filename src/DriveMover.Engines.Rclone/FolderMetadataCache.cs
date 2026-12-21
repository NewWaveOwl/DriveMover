using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DriveMover.Engines.Rclone;

// Optional, bounded metadata journal. Keys contain a hash of the account binding,
// validated parent ID and folder name. No credentials or file contents are saved.
// Provider lookups must always validate the current path before reusing a reservation.
internal sealed class FolderMetadataCache : IDisposable
{
    internal sealed record Entry(string Id, bool Pending);
    private const int MaximumEntries = 50_000;
    private const long MaximumBytes = 16 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _dirty;

    public FolderMetadataCache(string? path)
    {
        _path = path;
        if (path is null) return;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaximumBytes) return;
            var entries = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllBytes(path));
            if (entries is null || entries.Count > MaximumEntries) return;
            foreach (var (key, value) in entries)
                if (key.Length == 64 && key.All(Uri.IsHexDigit) && value is not null &&
                    value.Id is { Length: > 0 and <= 256 } && value.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    _entries[key] = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public static string Key(string binding, string parent, string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{binding}\0{parent}\0{name}")));

    public Entry? Get(string key)
    {
        lock (_gate) return _entries.GetValueOrDefault(key);
    }

    public void Remember(string key, string id, bool pending)
    {
        lock (_gate)
        {
            var entry = new Entry(id, pending);
            if (_entries.GetValueOrDefault(key) == entry) return;
            if (_entries.Count >= MaximumEntries && !_entries.ContainsKey(key)) return;
            _entries[key] = entry;
            _dirty = true;
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_path is null || !_dirty) return;
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(_entries);
                if (bytes.Length > MaximumBytes) return;
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, _path, overwrite: true);
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public void Dispose() => Flush();
}
