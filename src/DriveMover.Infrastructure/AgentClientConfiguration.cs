using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DriveMover.Infrastructure;

public sealed record AgentClientLaunch(string Command, IReadOnlyList<string> PrefixArguments)
{
    public string[] ServerArguments(Guid profile, string stateDirectory) =>
        [.. PrefixArguments, "mcp", "serve", profile.ToString(), "--state-dir", stateDirectory];

    public string Render(Guid profile, string stateDirectory, bool codex)
    {
        var args = ServerArguments(profile, stateDirectory);
        var options = new JsonSerializerOptions { WriteIndented = true };
        if (codex)
            return $"[mcp_servers.drivemover]\ncommand = {TomlString(Command)}\nargs = [{string.Join(", ", args.Select(TomlString))}]\n";
        return JsonSerializer.Serialize(new
        {
            mcpServers = new { drivemover = new { command = Command, args } }
        }, options);
    }

    private static string TomlString(string value)
    {
        var result = new StringBuilder().Append('"');
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out var rune, out var consumed) != OperationStatus.Done)
                throw new ArgumentException("MCP launch configuration contains invalid Unicode.");
            remaining = remaining[consumed..];
            switch (rune.Value)
            {
                case '"': result.Append("\\\""); break;
                case '\\': result.Append("\\\\"); break;
                case > 0xFFFF:
                    result.Append("\\U").Append(rune.Value.ToString("X8", CultureInfo.InvariantCulture));
                    break;
                case <= 0x1F or >= 0x7F:
                    result.Append("\\u").Append(rune.Value.ToString("X4", CultureInfo.InvariantCulture));
                    break;
                default: result.Append(rune.ToString()); break;
            }
        }
        return result.Append('"').ToString();
    }

    public static AgentClientLaunch? LocateCli()
    {
        var executable = OperatingSystem.IsWindows() ? "DriveMover.Cli.exe" : "DriveMover.Cli";
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var parent = bin.Parent?.FullName ?? bin.FullName;
        foreach (var candidate in new[]
        {
            Path.Combine(parent, "cli", executable),
            Path.Combine(parent, "Helpers", "cli", executable),
            Path.Combine(bin.FullName, executable)
        })
        {
            if (File.Exists(candidate)) return new(candidate, []);
        }
        for (var directory = bin; directory is not null; directory = directory.Parent)
        {
            if (!File.Exists(Path.Combine(directory.FullName, "DriveMover.sln"))) continue;
            var configuration = bin.Parent?.Name == "Release" ? "Release" : "Debug";
            foreach (var build in new[] { configuration, configuration == "Release" ? "Debug" : "Release" })
            {
                var path = Path.Combine(directory.FullName, "src", "DriveMover.Cli", "bin", build, "net10.0", executable);
                if (File.Exists(path)) return new(path, []);
            }
            break;
        }
        return null;
    }
}
