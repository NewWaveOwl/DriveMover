using System.Text.Json;
using DriveMover.Domain;
using DriveMover.Engines.Cloud;
using DriveMover.Engines.Rclone;

namespace DriveMover.Infrastructure;

/// <summary>
/// Bridges managed CloudConnections credentials into NativeCloudAuthSource so both cloud:// and
/// rclone:// endpoints execute directly over HTTPS without spawning Rclone processes during transfer.
/// </summary>
public sealed class CloudConnectionsAuthBridge : ICloudAuthSource
{
    private readonly CloudConnections _connections;
    private readonly NativeCloudAuthSource _nativeAuth;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private string? _loadedRevision;
    private string? _loadedFingerprint;

    public CloudConnectionsAuthBridge(CloudConnections connections, NativeCloudAuthSource? nativeAuth = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        _connections = connections;
        _nativeAuth = nativeAuth ?? new NativeCloudAuthSource();
    }

    public NativeCloudAuthSource DirectAuth => _nativeAuth;

    public string Revision() => $"{_connections.Revision()}:{_nativeAuth.Revision()}";

    public IDisposable AcquireLease() => _connections.AcquireLease();

    public async Task<CloudEndpointConfig> GetEndpointAsync(string connectionName, CancellationToken cancellationToken = default)
    {
        if (!RemoteLocation.ValidName(connectionName))
            throw new ArgumentException("Invalid or ambiguous cloud connection name.");

        await EnsureSynchronizedAsync(connectionName, cancellationToken);
        return await _nativeAuth.GetEndpointAsync(connectionName, cancellationToken);
    }

    public async Task<CloudAccessToken> GetAccessTokenAsync(
        string connectionName,
        bool forceRefresh,
        CancellationToken cancellationToken = default)
    {
        if (!RemoteLocation.ValidName(connectionName))
            throw new ArgumentException("Invalid or ambiguous cloud connection name.");

        var fromManagedConfig = await EnsureSynchronizedAsync(connectionName, cancellationToken);
        try
        {
            return await _nativeAuth.GetAccessTokenAsync(connectionName, forceRefresh, cancellationToken);
        }
        catch (CloudTransportException ex) when (ex.Failure == CloudFailureKind.Authentication && fromManagedConfig)
        {
            // Connections created with Rclone's built-in default OAuth client omit client_secret in rclone.conf.
            // Fall back to a single managed refresh and cache the updated access token in NativeCloudAuthSource.
            await _syncGate.WaitAsync(cancellationToken);
            try
            {
                var refreshedJson = await _connections.RefreshAndReadRawConfigJsonAsync(connectionName, cancellationToken);
                ImportManagedJson(refreshedJson);
                _loadedRevision = _connections.Revision();
                _loadedFingerprint = _connections.TryGetConfigFingerprint();
            }
            finally
            {
                _syncGate.Release();
            }

            return await _nativeAuth.GetAccessTokenAsync(connectionName, forceRefresh: false, cancellationToken);
        }
    }

    private async Task<bool> EnsureSynchronizedAsync(string connectionName, CancellationToken cancellationToken)
    {
        var currentRevision = _connections.Revision();
        var currentFingerprint = _connections.TryGetConfigFingerprint();

        if (_loadedRevision == currentRevision &&
            _loadedFingerprint == currentFingerprint &&
            _nativeAuth.Contains(connectionName))
        {
            return currentFingerprint is not null;
        }

        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            currentRevision = _connections.Revision();
            currentFingerprint = _connections.TryGetConfigFingerprint();
            if (_loadedRevision == currentRevision &&
                _loadedFingerprint == currentFingerprint &&
                _nativeAuth.Contains(connectionName))
            {
                return currentFingerprint is not null;
            }

            if (currentFingerprint is null)
            {
                _loadedRevision = currentRevision;
                _loadedFingerprint = null;
                return false;
            }

            var json = await _connections.ReadRawConfigJsonAsync(cancellationToken);
            ImportManagedJson(json);
            _loadedRevision = currentRevision;
            _loadedFingerprint = _connections.TryGetConfigFingerprint();
            return _nativeAuth.Contains(connectionName);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private void ImportManagedJson(string json)
    {
        CloudConnections.ReadConnections(json);
        using var document = JsonDocument.Parse(json);
        foreach (var remote in document.RootElement.EnumerateObject())
        {
            var config = remote.Value;
            var provider = config.GetProperty("type").GetString()!;
            var scope = config.TryGetProperty("scope", out var scopeProp) ? scopeProp.GetString() ?? "" : "";
            var rootFolderId = config.TryGetProperty("root_folder_id", out var rootProp) ? rootProp.GetString() ?? "" : "";
            var teamDriveId = config.TryGetProperty("team_drive", out var teamProp) ? teamProp.GetString() ?? "" : "";
            var appFolder = config.TryGetProperty("app_folder", out var appProp) && ParseRcloneBoolean(appProp.GetString());
            var clientId = config.TryGetProperty("client_id", out var clientProp) ? clientProp.GetString() ?? "" : "";
            var clientSecret = config.TryGetProperty("client_secret", out var secretProp) ? secretProp.GetString() ?? "" : "";

            string accessToken;
            string tokenType;
            string? refreshToken = null;
            DateTimeOffset? expiresAt = null;
            try
            {
                using var oauth = JsonDocument.Parse(config.GetProperty("token").GetString() ?? "{}");
                var oauthRoot = oauth.RootElement;
                accessToken = oauthRoot.GetProperty("access_token").GetString() ?? "";
                if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Any(char.IsControl))
                    throw new CloudTransportException(CloudFailureKind.Authentication);

                var defaultType = provider == "yandex" ? "OAuth" : "Bearer";
                tokenType = oauthRoot.TryGetProperty("token_type", out var typeProp) && !string.IsNullOrEmpty(typeProp.GetString())
                    ? typeProp.GetString()!
                    : defaultType;
                if (provider == "yandex" && tokenType.Equals("bearer", StringComparison.OrdinalIgnoreCase))
                    tokenType = "OAuth";

                if (oauthRoot.TryGetProperty("refresh_token", out var refreshProp) &&
                    refreshProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(refreshProp.GetString()))
                {
                    refreshToken = refreshProp.GetString();
                }

                if (oauthRoot.TryGetProperty("expiry", out var expiryProp) &&
                    DateTimeOffset.TryParse(expiryProp.GetString(), out var parsedExpiry) &&
                    parsedExpiry > DateTimeOffset.MinValue)
                {
                    expiresAt = parsedExpiry;
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                throw new CloudTransportException(CloudFailureKind.Authentication);
            }

            _nativeAuth.Upsert(
                new NativeCloudCredential(
                    Name: remote.Name,
                    Provider: provider,
                    AccessToken: accessToken,
                    TokenType: tokenType,
                    ExpiresAt: expiresAt,
                    RefreshToken: refreshToken,
                    ClientId: clientId,
                    ClientSecret: clientSecret,
                    Scope: scope,
                    RootFolderId: rootFolderId,
                    TeamDriveId: teamDriveId,
                    AppFolder: appFolder),
                rotateRevision: false);
        }
    }

    private static bool ParseRcloneBoolean(string? value) => value switch
    {
        "1" or "t" or "T" or "TRUE" or "true" or "True" => true,
        "0" or "f" or "F" or "FALSE" or "false" or "False" => false,
        _ => throw new IOException("Unsupported Rclone app_folder Boolean value. Correct the dedicated configuration before use.")
    };
}
