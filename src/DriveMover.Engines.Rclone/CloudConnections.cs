using System.Text.Json;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public sealed record CloudConnection(string Name, string Provider, string Scope)
{
    public StorageEndpoint Endpoint => new(Name, new RemoteLocation(Name, "").ToString(),
        Provider == "drive" ? "Google" : "Yandex", Provider == "drive" ? "GD" : "YD", false, true);
}

internal sealed class CloudAccess(string token, string rootId, string teamDriveId, bool appFolder, string clientId, DateTimeOffset expiresAt)
{
    public string Token { get; } = token;
    public string RootId { get; } = rootId;
    public string TeamDriveId { get; } = teamDriveId;
    public bool AppFolder { get; } = appFolder;
    public string ClientId { get; } = clientId;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;
}

public sealed class CloudConnections(IRcloneRunner runner, string configPath)
{
    private static readonly HashSet<string> SafeKeys = new(StringComparer.OrdinalIgnoreCase)
        { "type", "token", "scope", "client_id", "client_secret", "root_folder_id", "team_drive", "config_is_local", "app_folder" };

    public IDisposable AcquireLease()
    {
        try { return new FileStream(configPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new IOException("Cloud configuration is in use by another operation. Try again when it finishes."); }
    }

    public string Revision()
    {
        var path = configPath + ".revision";
        if (!File.Exists(path)) RotateRevision();
        return File.ReadAllText(path);
    }

    private void RotateRevision() => File.WriteAllText(configPath + ".revision", Guid.NewGuid().ToString("N"));

    public async Task<IReadOnlyList<CloudConnection>> ListAsync(CancellationToken token = default)
    {
        if (!File.Exists(configPath)) return [];
        var response = await runner.RunAsync(["config", "dump"], token);
        response.RequireSuccess();
        return ReadConnections(response.Output);
    }

    public static IReadOnlyList<CloudConnection> ReadConnections(string json)
    {
        using var document = JsonDocument.Parse(json);
        var result = new List<CloudConnection>();
        foreach (var remote in document.RootElement.EnumerateObject())
        {
            if (!RemoteLocation.ValidName(remote.Name) || remote.Value.ValueKind != JsonValueKind.Object)
                throw new IOException("Unsupported connection name or configuration.");
            if (remote.Value.EnumerateObject().Any(option => !SafeKeys.Contains(option.Name)))
                throw new IOException("Configuration contains unsupported backend options. Import a dedicated DriveMover configuration.");
            var provider = remote.Value.TryGetProperty("type", out var type) ? type.GetString() : null;
            if (provider is not ("drive" or "yandex")) throw new IOException("Only Google Drive and Yandex Disk connections are supported.");
            var scope = remote.Value.TryGetProperty("scope", out var value) ? value.GetString() ?? "" : "";
            if (provider == "drive" && scope is not ("" or "drive" or "drive.readonly" or "drive.file"))
                throw new IOException("Unsupported Google Drive scope.");
            result.Add(new(remote.Name, provider, scope));
        }
        return result;
    }

    public async Task ConnectAsync(string name, string provider, string scope, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        if (!RemoteLocation.ValidName(name) || provider is not ("drive" or "yandex"))
            throw new ArgumentException("Use a valid connection name and Google Drive or Yandex Disk.");
        if ((await ListAsync(token)).Any(remote => remote.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The connection already exists. Use reconnect.");
        var args = new List<string> { "config", "create", name, provider, "config_is_local", "true", "--no-output", "--auto-confirm" };
        if (provider == "drive")
        {
            if (scope is not ("drive.readonly" or "drive.file" or "drive"))
                throw new ArgumentException("Choose drive.readonly, drive.file or drive.");
            args.AddRange(["scope", scope]);
        }
        RotateRevision();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var response = await runner.RunAsync(args, timeout.Token);
        response.RequireSuccess();
        await TestCoreAsync(name, token);
    }

    public async Task ReconnectAsync(string name, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        await RequireAsync(name, token);
        RotateRevision();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        (await runner.RunAsync(["config", "reconnect", name + ":", "--auto-confirm"], timeout.Token)).RequireSuccess();
        await TestCoreAsync(name, token);
    }

    public async Task DisconnectAsync(string name, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        await RequireAsync(name, token);
        RotateRevision();
        (await runner.RunAsync(["config", "delete", name], token)).RequireSuccess();
    }

    public async Task TestAsync(string name, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        await TestCoreAsync(name, token);
    }

    private async Task TestCoreAsync(string name, CancellationToken token)
    {
        await RequireAsync(name, token);
        (await runner.RunAsync(["lsjson", name + ":", "--max-depth", "1"], token)).RequireSuccess();
    }

    public async Task<CloudConnection> RequireAsync(string name, CancellationToken token)
    {
        if (!RemoteLocation.ValidName(name)) throw new ArgumentException("Invalid or ambiguous Rclone connection name.");
        return (await ListAsync(token)).SingleOrDefault(remote => remote.Name == name)
            ?? throw new IOException("Cloud connection is missing. Connect the account first.");
    }

    internal async Task<CloudAccess> AccessAsync(CloudConnection remote, CancellationToken token)
    {
        // Rclone owns token refresh and configuration. The access token stays in process memory,
        // and is only used against the fixed provider API endpoint by the create-only publisher.
        var response = await runner.RunAsync(["config", "dump"], token);
        response.RequireSuccess();
        if (!ReadConnections(response.Output).Contains(remote)) throw new IOException("Cloud connection changed since review.");
        using var document = JsonDocument.Parse(response.Output);
        var config = document.RootElement.GetProperty(remote.Name);
        try
        {
            using var oauth = JsonDocument.Parse(config.GetProperty("token").GetString() ?? "{}");
            var access = oauth.RootElement.GetProperty("access_token").GetString();
            if (string.IsNullOrWhiteSpace(access) || access.Any(char.IsControl)) throw new RcloneException(RcloneFailure.Authentication);
            var root = config.TryGetProperty("root_folder_id", out var folder) ? folder.GetString() : null;
            var teamDrive = config.TryGetProperty("team_drive", out var drive) ? drive.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(root)) root = teamDrive;
            var app = config.TryGetProperty("app_folder", out var appValue) && bool.TryParse(appValue.GetString(), out var appFolder) && appFolder;
            var client = config.TryGetProperty("client_id", out var clientId) ? clientId.GetString() ?? "" : "";
            var expiry = oauth.RootElement.TryGetProperty("expiry", out var value) && DateTimeOffset.TryParse(value.GetString(), out var at)
                ? at : DateTimeOffset.UtcNow.AddMinutes(5);
            return new(access, string.IsNullOrWhiteSpace(root) ? "root" : root, teamDrive, app, client, expiry);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw new RcloneException(RcloneFailure.Authentication); }
    }

    // Import a dedicated, explicitly selected config. Inspect its data without executing its backends.
    public async Task ImportAsync(string source, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        if ((await ListAsync(token)).Count != 0) throw new IOException("Disconnect existing remotes before importing a configuration.");
        if (new FileInfo(source).Length > 2 * 1024 * 1024) throw new IOException("Configuration is too large.");
        var bytes = await File.ReadAllBytesAsync(source, token);
        if (bytes.Length > 2 * 1024 * 1024) throw new IOException("Configuration is too large.");
        var temporary = configPath + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (runner is not RcloneProcess process) throw new NotSupportedException("Import requires the isolated Rclone process.");
            var response = await process.WithConfig(temporary).RunAsync(["config", "dump"], token);
            response.RequireSuccess();
            ReadConnections(response.Output);
            RotateRevision();
            File.Move(temporary, configPath, true);
        }
        finally { File.Delete(temporary); }
    }

    // Rclone's encrypted format can be exported without writing plaintext credentials at the destination.
    public async Task ExportAsync(string destination, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        var bytes = await File.ReadAllBytesAsync(configPath, token);
        var header = System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512));
        if (!header.Split('\n').Any(line => line.TrimEnd('\r') == "RCLONE_ENCRYPT_V0:"))
            throw new IOException("Encrypt the Rclone configuration before export. Plaintext credential export is disabled.");
        using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes, token);
    }
}
