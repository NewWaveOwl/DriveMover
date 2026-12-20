using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace DriveMover.Engines.Rclone;

/// <summary>Recovery metadata for Rclone children launched by the worker only.</summary>
public sealed class OwnedProcesses(string directory, string executable)
{
    private sealed record Identity(int Id, long StartedUtcTicks, string Executable);
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // A crash before identity publication leaves a marker that recovery can investigate.
    public LaunchMarker BeginLaunch()
    {
        Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, $"{Guid.NewGuid():N}.pending");
        using (var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Flush(true);
        return new LaunchMarker(marker);
    }

    public IDisposable? Register(Process process, string path)
    {
        if (!string.Equals(executable, path, PathComparison)) throw new IOException("Unexpected worker child executable.");
        if (process.HasExited) return null;
        Identity identity;
        try { identity = new(process.Id, process.StartTime.ToUniversalTime().Ticks, path); }
        catch (InvalidOperationException) when (process.HasExited) { return null; }
        var record = Path.Combine(directory, $"{identity.Id}-{identity.StartedUtcTicks}-{Guid.NewGuid():N}.json");
        var temporary = record + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, identity);
                file.Flush(true);
            }
            File.Move(temporary, record);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        return new Registration(record);
    }

    /// <summary>Returns a reason to block new work when an unknown child might still be active.</summary>
    public string? Recover()
    {
        if (!Directory.Exists(directory)) return null;
        var unresolved = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory).Where(path =>
                     path.EndsWith(".json", StringComparison.Ordinal) || path.EndsWith(".json.tmp", StringComparison.Ordinal) ||
                     path.EndsWith(".pending", StringComparison.Ordinal)))
        {
            var identity = ReadIdentity(path);
            if (identity is null) { unresolved.Add(path); continue; }
            try
            {
                using var process = Process.GetProcessById(identity.Id);
                if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == identity.StartedUtcTicks)
                {
                    if (!string.Equals(process.MainModule?.FileName, executable, PathComparison))
                    { unresolved.Add(path); continue; }
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(10000)) return "Previous Rclone child has not stopped. Retry after it exits.";
                }
            }
            catch (ArgumentException) { /* PID no longer exists. */ }
            catch (InvalidOperationException) { unresolved.Add(path); continue; }
            catch (Win32Exception) { unresolved.Add(path); continue; }
            File.Delete(path);
        }
        if (unresolved.Count == 0) return null;
        if (MayHaveUnidentifiedChild())
            return "Unidentified Rclone process may belong to an interrupted worker. Wait for it to exit before resuming transfers.";
        foreach (var path in unresolved)
            File.Move(path, path + $".{Guid.NewGuid():N}.invalid");
        return null;
    }

    private Identity? ReadIdentity(string path)
    {
        if (!path.EndsWith(".pending", StringComparison.Ordinal))
        {
            try
            {
                var identity = new FileInfo(path).Length <= 16 * 1024
                    ? JsonSerializer.Deserialize<Identity>(File.ReadAllText(path)) : null;
                if (identity is { Id: > 0, StartedUtcTicks: > 0 } &&
                    string.Equals(identity.Executable, executable, PathComparison)) return identity;
            }
            catch (JsonException) { /* A partial record can still have its identity in the filename. */ }
            catch (IOException) { }
        }
        var parts = Path.GetFileName(path).Split('-', 3);
        if (parts.Length == 3 && int.TryParse(parts[0], out var id) && id > 0 &&
            long.TryParse(parts[1], out var started) && started > 0)
            return new(id, started, executable);
        return null;
    }

    private bool MayHaveUnidentifiedChild()
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited && string.Equals(process.MainModule?.FileName, executable, PathComparison)) return true;
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { return true; }
            }
            return false;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private sealed class Registration(string path) : IDisposable
    {
        public void Dispose() => File.Delete(path);
    }

    public sealed class LaunchMarker(string path)
    {
        // Leave the marker on disk if process launch or registration fails before this point.
        public void ConfirmRegistered()
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
