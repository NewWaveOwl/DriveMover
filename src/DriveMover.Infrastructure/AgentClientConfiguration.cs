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
            return $"[mcp_servers.drivemover]\ncommand = {JsonSerializer.Serialize(Command)}\nargs = [{string.Join(", ", args.Select(arg => JsonSerializer.Serialize(arg)))}]\n";
        return JsonSerializer.Serialize(new
        {
            mcpServers = new { drivemover = new { command = Command, args } }
        }, options);
    }

    public static AgentClientLaunch? LocateCli()
    {
        var executable = OperatingSystem.IsWindows() ? "DriveMover.Cli.exe" : "DriveMover.Cli";
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        var installed = Path.Combine(bin.Parent?.FullName ?? bin.FullName, "cli", executable);
        if (File.Exists(installed)) return new(installed, []);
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
