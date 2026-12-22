using System.Collections.Concurrent;
using System.Text.Json;
using DriveMover.Domain;

namespace DriveMover.Engines.Cloud;

public sealed record NativeCloudCredential(
    string Name,
    string Provider,
    string AccessToken,
    string TokenType = "Bearer",
    DateTimeOffset? ExpiresAt = null,
    string? RefreshToken = null,
    string ClientId = "",
    string ClientSecret = "",
    string Scope = "",
    string RootFolderId = "",
    string TeamDriveId = "",
    bool AppFolder = false)
{
    public CloudEndpointConfig ToEndpointConfig()
    {
        var config = new CloudEndpointConfig(Name, Provider, Scope, RootFolderId, TeamDriveId, AppFolder, ClientId);
        config.Validate();
        return config;
    }
}

/// <summary>
/// Pure .NET OAuth2 credential store and token refresher for native direct cloud transfers.
/// Refreshes expired or 401-rejected access tokens directly over HTTPS without Rclone child processes.
/// </summary>
public sealed class NativeCloudAuthSource : ICloudAuthSource
{
    private const string DefaultGoogleTokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string DefaultYandexTokenEndpoint = "https://oauth.yandex.com/token";

    private readonly HttpClient _http;
    private readonly Uri _googleTokenEndpoint;
    private readonly Uri _yandexTokenEndpoint;
    private readonly ConcurrentDictionary<string, NativeCloudCredential> _credentials = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _refreshGates = new(StringComparer.Ordinal);
    private readonly Action<NativeCloudCredential>? _onCredentialUpdated;
    private string _revision = Guid.NewGuid().ToString("N");

    public NativeCloudAuthSource(
        IEnumerable<NativeCloudCredential>? initialCredentials = null,
        HttpClient? httpClient = null,
        Uri? googleTokenEndpoint = null,
        Uri? yandexTokenEndpoint = null,
        string? initialRevision = null,
        Action<NativeCloudCredential>? onCredentialUpdated = null)
    {
        _http = httpClient ?? CloudHttpHelpers.CreateDefaultHttpClient();
        _googleTokenEndpoint = googleTokenEndpoint ?? new Uri(DefaultGoogleTokenEndpoint);
        _yandexTokenEndpoint = yandexTokenEndpoint ?? new Uri(DefaultYandexTokenEndpoint);
        if (_googleTokenEndpoint.Scheme != Uri.UriSchemeHttps || _yandexTokenEndpoint.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("OAuth token endpoints must use HTTPS.");
        if (!string.IsNullOrWhiteSpace(initialRevision))
            _revision = initialRevision;
        _onCredentialUpdated = onCredentialUpdated;

        if (initialCredentials is not null)
            foreach (var credential in initialCredentials)
                Upsert(credential, rotateRevision: false);
    }

    public string Revision() => Volatile.Read(ref _revision);

    public void RotateRevision() => Volatile.Write(ref _revision, Guid.NewGuid().ToString("N"));

    public IDisposable AcquireLease() => NoOpLease.Instance;

    public bool Contains(string connectionName) => _credentials.ContainsKey(connectionName);

    public IReadOnlyList<CloudEndpointConfig> ListEndpoints() =>
        _credentials.Values
            .OrderBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => c.ToEndpointConfig())
            .ToArray();

    public void Upsert(NativeCloudCredential credential, bool rotateRevision = true)
    {
        ArgumentNullException.ThrowIfNull(credential);
        credential.ToEndpointConfig();
        _credentials[credential.Name] = credential;
        if (rotateRevision) RotateRevision();
    }

    public bool Remove(string connectionName)
    {
        var removed = _credentials.TryRemove(connectionName, out _);
        if (removed) RotateRevision();
        return removed;
    }

    public Task<CloudEndpointConfig> GetEndpointAsync(string connectionName, CancellationToken cancellationToken = default)
    {
        if (!RemoteLocation.ValidName(connectionName))
            throw new ArgumentException("Invalid or ambiguous cloud connection name.");
        if (!_credentials.TryGetValue(connectionName, out var credential))
            throw new IOException($"Cloud connection '{connectionName}' is missing. Connect the account first.");
        return Task.FromResult(credential.ToEndpointConfig());
    }

    public async Task<CloudAccessToken> GetAccessTokenAsync(
        string connectionName,
        bool forceRefresh,
        CancellationToken cancellationToken = default)
    {
        if (!RemoteLocation.ValidName(connectionName))
            throw new ArgumentException("Invalid or ambiguous cloud connection name.");
        if (!_credentials.TryGetValue(connectionName, out var snapshot))
            throw new IOException($"Cloud connection '{connectionName}' is missing. Connect the account first.");

        var config = snapshot.ToEndpointConfig();
        var defaultType = config.Provider == "yandex" ? "OAuth" : "Bearer";
        var tokenType = string.IsNullOrWhiteSpace(snapshot.TokenType) ? defaultType : snapshot.TokenType;
        var expiresAt = snapshot.ExpiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5);

        if (!forceRefresh && !string.IsNullOrWhiteSpace(snapshot.AccessToken) &&
            expiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            return new CloudAccessToken(snapshot.AccessToken, tokenType, expiresAt, config);

        var gate = _refreshGates.GetOrAdd(connectionName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!_credentials.TryGetValue(connectionName, out var current))
                throw new IOException($"Cloud connection '{connectionName}' is missing. Connect the account first.");

            // If a concurrent worker already refreshed the stale token while we waited, reuse it.
            var currentExpiry = current.ExpiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5);
            if (!string.IsNullOrWhiteSpace(current.AccessToken) &&
                currentExpiry > DateTimeOffset.UtcNow.AddMinutes(1) &&
                (!forceRefresh || !string.Equals(current.AccessToken, snapshot.AccessToken, StringComparison.Ordinal)))
            {
                var updatedType = string.IsNullOrWhiteSpace(current.TokenType) ? defaultType : current.TokenType;
                return new CloudAccessToken(current.AccessToken, updatedType, currentExpiry, current.ToEndpointConfig());
            }

            if (string.IsNullOrWhiteSpace(current.RefreshToken))
                throw new CloudTransportException(CloudFailureKind.Authentication);

            var refreshed = await RefreshOAuthTokenAsync(current, cancellationToken);
            _credentials[connectionName] = refreshed;
            _onCredentialUpdated?.Invoke(refreshed);
            var refreshedType = string.IsNullOrWhiteSpace(refreshed.TokenType) ? defaultType : refreshed.TokenType;
            return new CloudAccessToken(
                refreshed.AccessToken,
                refreshedType,
                refreshed.ExpiresAt ?? DateTimeOffset.UtcNow.AddMinutes(55),
                refreshed.ToEndpointConfig());
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<NativeCloudCredential> RefreshOAuthTokenAsync(
        NativeCloudCredential current,
        CancellationToken cancellationToken)
    {
        var endpoint = current.Provider switch
        {
            "drive" => _googleTokenEndpoint,
            "yandex" => _yandexTokenEndpoint,
            _ => throw new NotSupportedException("Unsupported cloud OAuth provider.")
        };

        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "refresh_token"),
            new("refresh_token", current.RefreshToken!)
        };
        if (!string.IsNullOrWhiteSpace(current.ClientId))
            form.Add(new("client_id", current.ClientId));
        if (!string.IsNullOrWhiteSpace(current.ClientSecret))
            form.Add(new("client_secret", current.ClientSecret));

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var response = await CloudHttpHelpers.SendPacedAsync(_http, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new CloudTransportException(CloudFailureKind.Authentication);
            throw await CloudHttpHelpers.ClassifyFailureAsync(response, current.Provider, cancellationToken);
        }

        using var doc = CloudHttpHelpers.ParseJson(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = doc.RootElement;
        var accessToken = root.TryGetProperty("access_token", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String
            ? tokenProp.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Any(char.IsControl))
            throw new CloudTransportException(CloudFailureKind.Authentication);

        var expiresInSeconds = root.TryGetProperty("expires_in", out var expProp) && expProp.TryGetInt32(out var secs) && secs > 0
            ? secs
            : 3600;
        var tokenType = root.TryGetProperty("token_type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(typeProp.GetString())
            ? typeProp.GetString()!
            : (current.Provider == "yandex" ? "OAuth" : "Bearer");
        if (current.Provider == "yandex" && tokenType.Equals("bearer", StringComparison.OrdinalIgnoreCase))
            tokenType = "OAuth";

        var rotatedRefresh = root.TryGetProperty("refresh_token", out var refreshProp) &&
            refreshProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(refreshProp.GetString())
            ? refreshProp.GetString()!
            : current.RefreshToken;

        return current with
        {
            AccessToken = accessToken,
            TokenType = tokenType,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds),
            RefreshToken = rotatedRefresh
        };
    }

    private sealed class NoOpLease : IDisposable
    {
        public static readonly NoOpLease Instance = new();
        public void Dispose() { }
    }
}
