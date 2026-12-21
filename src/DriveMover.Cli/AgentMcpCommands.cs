using System.Reflection;
using System.Text.Json;
using DriveMover.Infrastructure;
using ModelContextProtocol.Client;

namespace DriveMover.Cli;

public static class AgentMcpCommands
{
    public static async Task<int> RunAsync(string[] arguments, CancellationToken token = default)
    {
        var args = arguments.ToList();
        string? root = null;
        var index = args.IndexOf("--state-dir");
        if (index >= 0)
        {
            if (index + 1 >= args.Count) { Console.Error.WriteLine("State directory is missing."); return 2; }
            root = args[index + 1];
            args.RemoveRange(index, 2);
        }
        args.Remove("--json");
        var runtime = new AppRuntime(root);
        var launch = CurrentLaunch();

        void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, MigrationReports.Json));
        try
        {
            switch (args.ToArray())
            {
                case ["serve", var profile]:
                    await AgentMcpServer.RunAsync(runtime, Guid.Parse(profile), token);
                    return 0;
                case ["profiles"]:
                    Print(runtime.Agents.ListProfiles()); break;
                case ["create", var name]:
                    Print(runtime.Agents.CreateProfile(name)); break;
                case ["enable", var profile]:
                    Print(runtime.Agents.SetEnabled(Guid.Parse(profile), true)); break;
                case ["disable", var profile]:
                    Print(runtime.Agents.SetEnabled(Guid.Parse(profile), false)); break;
                case ["grant", var profile, var path, var access] when access is "read" or "write" or "read-write":
                    Print(await runtime.GrantAgentScopeAsync(Guid.Parse(profile), path, access != "write", access != "read", token)); break;
                case ["revoke", var profile, var path]:
                    Print(runtime.Agents.Revoke(Guid.Parse(profile), path)); break;
                case ["pending", var profile]:
                    Print(runtime.Agents.ListPlans(Guid.Parse(profile))); break;
                case ["review", var plan]:
                    Print(runtime.Agents.GetPlan(Guid.Parse(plan))); break;
                case ["approve", var plan, var digest, "--yes"]:
                    Print(runtime.Agents.Approve(Guid.Parse(plan), digest)); break;
                case ["audit", var profile]:
                    Print(runtime.Agents.ListAudit(Guid.Parse(profile))); break;
                case ["config", var profile, var client] when client is "codex" or "claude":
                    runtime.Agents.GetProfile(Guid.Parse(profile));
                    Console.WriteLine(launch.Render(Guid.Parse(profile), runtime.Root, client == "codex"));
                    break;
                case ["smoke", var profile]:
                    runtime.Agents.RequireEnabled(Guid.Parse(profile));
                    Print(await SmokeAsync(launch, runtime.Root, Guid.Parse(profile), token));
                    break;
                default:
                    Console.WriteLine("""
                        DriveMover local MCP
                          mcp profiles | create <name>
                          mcp enable <profile-id> | disable <profile-id>
                          mcp grant <profile-id> <exact-root> read|write|read-write
                          mcp revoke <profile-id> <exact-root>
                          mcp pending <profile-id> | review <plan-id>
                          mcp approve <plan-id> <reviewed-digest> --yes
                          mcp audit <profile-id>
                          mcp config <profile-id> codex|claude
                          mcp smoke <profile-id> | serve <profile-id>

                        All profiles start disabled. User-side approval is required for every new agent plan.
                        Set --state-dir PATH to select an isolated DriveMover state directory.
                        """);
                    return args.Count == 0 || args[0] is "help" or "--help" ? 0 : 2;
            }
            return 0;
        }
        catch (OperationCanceledException) { return 3; }
        catch (AgentAccessException ex) { Console.Error.WriteLine($"{ex.Code}: {DiagnosticRedactor.Redact(ex.Message)}"); return 1; }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        { Console.Error.WriteLine("Invalid MCP command, ID or arguments."); return 2; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or NotSupportedException or HttpRequestException)
        { Console.Error.WriteLine("The local agent operation failed. Check DriveMover settings or the worker."); return 1; }
    }

    public static AgentClientLaunch CurrentLaunch()
    {
        var exe = Environment.ProcessPath ?? throw new IOException("CLI executable unavailable.");
        return Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? new(exe, [Assembly.GetEntryAssembly()!.Location]) : new(exe, []);
    }

    public static async Task<object> SmokeAsync(AgentClientLaunch launch, string root, Guid profile, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "DriveMover smoke test",
            Command = launch.Command,
            Arguments = launch.ServerArguments(profile, root),
            InheritEnvironmentVariables = false,
            EnvironmentVariables = StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        var result = await client.CallToolAsync(AgentMcpServer.ToolPrefix + "discover", cancellationToken: timeout.Token);
        if (result.IsError == true || result.StructuredContent is null)
            throw new IOException("MCP discovery could not complete.");
        // Return the handshake and tool count rather than copying approved paths to logs.
        return new { Connected = true, ToolCount = tools.Count, Version = AgentMcpServer.Version };
    }
}
