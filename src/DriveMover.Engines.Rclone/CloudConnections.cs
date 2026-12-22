using System.Text.Json;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public sealed record CloudConnection(string Name, string Provider, string Scope)
{
    public StorageEndpoint Endpoint => new(Name, new RemoteLocation(Name, "").ToString(),
        Provider == "drive" ? "Google" : "Yandex", Provider == "drive" ? "GD" : "YD", false, true);
}

internal sealed class CloudAccess(string token, string tokenType, string rootFolderId, string teamDriveId, bool appFolder,
    string clientId, string clientSecret, DateTimeOffset? tokenExpiry)
{
    public string Token { get; } = token;
    private string TokenType { get; } = tokenType;
    public string RootFolderId { get; } = rootFolderId;
    public string RootId => RootFolderId.Length > 0 ? RootFolderId : TeamDriveId.Length > 0 ? TeamDriveId : "root";
    public string TeamDriveId { get; } = teamDriveId;
    public bool AppFolder { get; } = appFolder;
    public string ClientId { get; } = clientId;
    private string ClientSecret { get; } = clientSecret;
    private DateTimeOffset? TokenExpiry { get; } = tokenExpiry;
    public DateTimeOffset ExpiresAt { get; } = tokenExpiry ?? DateTimeOffset.UtcNow.AddMinutes(5);

    public RcloneReadSnapshot ReadSnapshot(CloudConnection connection)
    {
        // Supply only the verified access token. A child cannot refresh it into a different
        // account using an unrelated refresh token or read the mutable managed config file.
        var oauth = new Dictionary<string, object> { ["access_token"] = Token, ["token_type"] = TokenType };
        // Pinned Yandex NewFs requires a nonempty refresh_token even when the access
        // token is valid. Satisfy that startup check with a noncredential sentinel.
        // If the child needs to refresh, the NUL value cannot authorize a refresh;
        // the publisher must bind the account again using the managed configuration.
        if (connection.Provider == "yandex") oauth["refresh_token"] = "\u0000";
        if (TokenExpiry.HasValue) oauth["expiry"] = TokenExpiry.Value;
        var options = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["type"] = connection.Provider,
            ["token"] = JsonSerializer.Serialize(oauth)
        };
        if (ClientId.Length > 0) options["client_id"] = ClientId;
        if (ClientSecret.Length > 0) options["client_secret"] = ClientSecret;
        if (connection.Provider == "drive")
        {
            if (connection.Scope.Length > 0) options["scope"] = connection.Scope;
            if (RootFolderId.Length > 0) options["root_folder_id"] = RootFolderId;
            if (TeamDriveId.Length > 0) options["team_drive"] = TeamDriveId;
        }
        else if (connection.Provider == "yandex") options["app_folder"] = AppFolder ? "true" : "false";
        else throw new NotSupportedException("Unsupported bound cloud provider.");
        return new(connection.Name, options);
    }
}

public sealed class CloudConnections(IRcloneRunner runner, string configPath)
{
    private static readonly HashSet<string> SafeKeys = new(StringComparer.Ordinal)
        { "type", "token", "scope", "client_id", "client_secret", "root_folder_id", "team_drive", "config_is_local", "app_folder" };

    public IDisposable AcquireLease()
    {
        try { return new FileStream(configPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new IOException("Cloud configuration is in use by another operation. Try again when it finishes."); }
    }

    internal string ConfigFingerprint()
    {
        using var file = File.OpenRead(configPath);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
    }

    internal string? TryConfigFingerprint() => File.Exists(configPath) ? ConfigFingerprint() : null;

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
            if (remote.Value.EnumerateObject().Any(option => option.Value.ValueKind != JsonValueKind.String))
                throw new IOException("Remote configuration options must be strings.");
            if (remote.Value.TryGetProperty("app_folder", out var appFolder)) ReadRcloneBoolean(appFolder.GetString());
            var provider = remote.Value.TryGetProperty("type", out var type) ? type.GetString() : null;
            if (provider is not ("drive" or "yandex")) throw new IOException("Only Google Drive and Yandex Disk connections are supported.");
            if (provider == "drive")
                foreach (var key in new[] { "root_folder_id", "team_drive" })
                    if (remote.Value.TryGetProperty(key, out var root) && root.GetString() is { Length: > 0 } id &&
                        !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                        throw new IOException("Unsupported Google Drive root or shared-drive ID.");
            var scope = remote.Value.TryGetProperty("scope", out var value) ? value.GetString() ?? "" : "";
            if (provider == "drive" && scope is not ("" or "drive" or "drive.readonly" or "drive.file"))
                throw new IOException("Unsupported Google Drive scope.");
            result.Add(new(remote.Name, provider, scope));
        }
        return result;
    }

    // Match the exact accepted forms of Go's strconv.ParseBool, used by the pinned Rclone.
    private static bool ReadRcloneBoolean(string? value) => value switch
    {
        "1" or "t" or "T" or "TRUE" or "true" or "True" => true,
        "0" or "f" or "F" or "FALSE" or "false" or "False" => false,
        _ => throw new IOException("Unsupported Rclone app_folder Boolean value. Correct the dedicated configuration before use.")
    };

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
            var root = config.TryGetProperty("root_folder_id", out var folder) ? folder.GetString() ?? "" : "";
            var teamDrive = config.TryGetProperty("team_drive", out var drive) ? drive.GetString() ?? "" : "";
            var app = config.TryGetProperty("app_folder", out var appValue) && ReadRcloneBoolean(appValue.GetString());
            var client = config.TryGetProperty("client_id", out var clientId) ? clientId.GetString() ?? "" : "";
            var secret = config.TryGetProperty("client_secret", out var clientSecret) ? clientSecret.GetString() ?? "" : "";
            var tokenType = oauth.RootElement.TryGetProperty("token_type", out var type) ? type.GetString() ?? "Bearer" : "Bearer";
            if (tokenType.Length == 0) tokenType = "Bearer";
            if (!tokenType.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && !tokenType.Equals("OAuth", StringComparison.OrdinalIgnoreCase))
                throw new RcloneException(RcloneFailure.Authentication);
            DateTimeOffset? expiry = oauth.RootElement.TryGetProperty("expiry", out var value) && DateTimeOffset.TryParse(value.GetString(), out var at) && at > DateTimeOffset.MinValue
                ? at : null;
            return new(access, tokenType, root, teamDrive, app, client, secret, expiry);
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
            await process.ProtectImportedAsync(temporary, token);
            RotateRevision();
            File.Move(temporary, configPath, true);
        }
        finally { File.Delete(temporary); }
    }

    // Rclone's encrypted format can be exported without writing plaintext credentials at the destination.
    public async Task ExportAsync(string destination, CancellationToken token = default)
    {
        using var lease = AcquireLease();
        if (runner is RcloneProcess { UsesManagedCredentials: true } process)
        {
            await process.ExportProtectedAsync(destination, token);
            return;
        }
        var bytes = await File.ReadAllBytesAsync(configPath, token);
        var header = System.Text.Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 512));
        if (!header.Split('\n').Any(line => line.TrimEnd('\r') == "RCLONE_ENCRYPT_V0:"))
            throw new IOException("Encrypt the Rclone configuration before export. Plaintext credential export is disabled.");
        using var stream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await stream.WriteAsync(bytes, token);
    }

    public string? TryGetConfigFingerprint()
    {
        if (!File.Exists(configPath)) return null;
        return ConfigFingerprint();
    }

    public async Task<string> ReadRawConfigJsonAsync(CancellationToken token = default)
    {
        if (!File.Exists(configPath)) return "{}";
        var info = new FileInfo(configPath);
        if (info.Length > 0 && !File.ReadLines(configPath).Take(6).Any(line => line.TrimEnd('\r') == "RCLONE_ENCRYPT_V0:"))
        {
            var iniJson = ParseDedicatedIniToJson(await File.ReadAllTextAsync(configPath, token));
            ReadConnections(iniJson);
            return iniJson;
        }

        var response = await runner.RunAsync(["config", "dump"], token);
        response.RequireSuccess();
        ReadConnections(response.Output);
        return response.Output;
    }

    public async Task<string> RefreshAndReadRawConfigJsonAsync(string connectionName, CancellationToken token = default)
    {
        var remote = await RequireAsync(connectionName, token);
        var root = new RemoteLocation(remote.Name, "").Argument;
        var refreshed = await runner.RunAsync(["about", root, "--json"], token);
        if (refreshed.Failure is RcloneFailure.Permanent or RcloneFailure.Authentication or RcloneFailure.Missing)
            refreshed = await runner.RunAsync(["lsjson", root, "--max-depth", "1"], token);
        refreshed.RequireSuccess();
        return await ReadRawConfigJsonAsync(token);
    }

    private static string ParseDedicatedIniToJson(string iniContent)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        Dictionary<string, string>? current = null;
        foreach (var rawLine in iniContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] is '#' or ';')
                continue;

            if (line[0] == '[' && line[^1] == ']')
            {
                var sectionName = line[1..^1].Trim();
                if (!sections.TryGetValue(sectionName, out current))
                {
                    current = new Dictionary<string, string>(StringComparer.Ordinal);
                    sections[sectionName] = current;
                }
                else
                {
                    throw new IOException("Unsupported connection name or configuration.");
                }
                continue;
            }

            var separator = line.IndexOf('=');
            if (current is null || separator <= 0)
                throw new IOException("Unsupported connection name or configuration.");

            var key = line[..separator].Trim();
            var val = line[(separator + 1)..].Trim();
            if (val.Length >= 2 && val[0] == '`' && val[^1] == '`')
                val = val[1..^1];
            current[key] = val;
        }

        return JsonSerializer.Serialize(sections);
    }
}
