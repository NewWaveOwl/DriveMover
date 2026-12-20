using System.Diagnostics;
using System.Text.Json;

namespace DriveMover.Engines.Rclone;

/// <summary>Recovery metadata for Rclone children launched by the worker only.</summary>
public sealed class OwnedProcesses(string directory)
{
    private sealed record Identity(int Id, long StartedUtcTicks, string Executable);

    public IDisposable? Register(Process process, string executable)
    {
        if (process.HasExited) return null;
        Directory.CreateDirectory(directory);
        Identity identity;
        try { identity = new Identity(process.Id, process.StartTime.ToUniversalTime().Ticks, executable); }
        catch (InvalidOperationException) when (process.HasExited) { return null; }
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}.json");
        try { File.WriteAllText(path, JsonSerializer.Serialize(identity)); }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        return new Registration(path);
    }

    public void Recover()
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var identity = JsonSerializer.Deserialize<Identity>(File.ReadAllText(path))
                ?? throw new IOException("Invalid worker process recovery record.");
            try
            {
                using var process = Process.GetProcessById(identity.Id);
                if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == identity.StartedUtcTicks &&
                    string.Equals(process.MainModule?.FileName, identity.Executable,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(10000)) throw new IOException("Previous Rclone child has not stopped.");
                }
            }
            catch (ArgumentException) { /* PID no longer exists. */ }
            File.Delete(path);
        }
    }

    private sealed class Registration(string path) : IDisposable
    {
        public void Dispose() => File.Delete(path);
    }
}
