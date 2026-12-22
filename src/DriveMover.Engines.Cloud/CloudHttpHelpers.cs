using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DriveMover.Application;

namespace DriveMover.Engines.Cloud;

internal static class CloudHttpHelpers
{
    private const int BandwidthSliceBytes = 256 * 1024;

    public static HttpClient CreateDefaultHttpClient() =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

    public static async Task<HttpResponseMessage> SendPacedAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        await TransferLimits.ApiAsync(cancellationToken);
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.IsSuccessStatusCode || (int)response.StatusCode == 308)
                TransferLimits.ApiSucceeded();
            return response;
        }
        catch (HttpRequestException ex)
        {
            for (var inner = ex.InnerException; inner is not null; inner = inner.InnerException)
            {
                if (inner is CloudTransportException transportEx) throw transportEx;
                if (inner is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
            }
            throw new CloudTransportException(CloudFailureKind.Transient, innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CloudTransportException(CloudFailureKind.Transient, innerException: ex);
        }
    }

    public static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
            return ClampRetry(delta);
        if (retry?.Date is { } date)
            return ClampRetry(date - DateTimeOffset.UtcNow);
        return null;
    }

    private static TimeSpan ClampRetry(TimeSpan value) =>
        value <= TimeSpan.Zero ? TimeSpan.Zero : value > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : value;

    public static async Task RequireSuccessAsync(HttpResponseMessage response, string providerId, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        throw await ClassifyFailureAsync(response, providerId, cancellationToken);
    }

    public static async Task<CloudTransportException> ClassifyFailureAsync(
        HttpResponseMessage response,
        string providerId,
        CancellationToken cancellationToken)
    {
        var retryAfter = ParseRetryAfter(response);
        var status = response.StatusCode;
        string body = "";
        if (response.Content is not null)
        {
            try { body = await response.Content.ReadAsStringAsync(cancellationToken); }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { }
        }

        if (status == HttpStatusCode.TooManyRequests)
        {
            TransferLimits.RateLimited(retryAfter);
            return new CloudTransportException(CloudFailureKind.RateLimited, retryAfter);
        }

        if (status == HttpStatusCode.ServiceUnavailable)
        {
            // Back off active concurrency and API pace when a cloud service sheds load with 503.
            TransferLimits.RateLimited(retryAfter);
            return new CloudTransportException(CloudFailureKind.Transient, retryAfter);
        }

        if (status is HttpStatusCode.RequestTimeout or HttpStatusCode.InternalServerError or
            HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            return new CloudTransportException(CloudFailureKind.Transient, retryAfter);

        if (status == HttpStatusCode.Unauthorized)
            return new CloudTransportException(CloudFailureKind.Authentication);

        if (status == HttpStatusCode.NotFound)
            return new CloudTransportException(CloudFailureKind.Missing);

        if (status is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            return new CloudTransportException(CloudFailureKind.Conflict);

        if (status == HttpStatusCode.InsufficientStorage)
            return new CloudTransportException(CloudFailureKind.Quota);

        if (status == HttpStatusCode.Forbidden)
        {
            var reason = ExtractProviderErrorCode(body);
            if (reason is not null)
            {
                if (reason.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("userRateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase))
                {
                    TransferLimits.RateLimited(retryAfter);
                    return new CloudTransportException(CloudFailureKind.RateLimited, retryAfter);
                }

                if (reason.Contains("QuotaExceeded", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("dailyLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("FileLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("DiskSpaceError", StringComparison.OrdinalIgnoreCase))
                    return new CloudTransportException(CloudFailureKind.Quota);

                if (providerId == "yandex" &&
                    (reason.Contains("Overdraft", StringComparison.OrdinalIgnoreCase) ||
                     reason.Contains("UnsupportedUserAccountType", StringComparison.OrdinalIgnoreCase)))
                    return new CloudTransportException(CloudFailureKind.Overdraft);
            }

            return new CloudTransportException(CloudFailureKind.Authentication);
        }

        return new CloudTransportException(CloudFailureKind.Permanent);
    }

    private static string? ExtractProviderErrorCode(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            // Yandex Disk format: { "error": "DiskOverdraftError", "description": "..." }
            if (root.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString();
                // Google Drive format: { "error": { "errors": [ { "reason": "userRateLimitExceeded" } ], "message": "..." } }
                if (err.ValueKind == JsonValueKind.Object)
                {
                    if (err.TryGetProperty("errors", out var errors) &&
                        errors.ValueKind == JsonValueKind.Array &&
                        errors.GetArrayLength() > 0 &&
                        errors[0].ValueKind == JsonValueKind.Object &&
                        errors[0].TryGetProperty("reason", out var reason) &&
                        reason.ValueKind == JsonValueKind.String)
                        return reason.GetString();
                    if (err.TryGetProperty("status", out var statusText) && statusText.ValueKind == JsonValueKind.String)
                        return statusText.GetString();
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    public static JsonDocument ParseJson(string content)
    {
        try { return JsonDocument.Parse(content); }
        catch (JsonException ex)
        {
            throw new IOException("Provider returned invalid JSON metadata.", ex);
        }
    }

    public static Uri ValidateHttpsUrl(string? rawUrl, params string[] allowedHostsOrSuffixes)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            throw new IOException("Provider returned an invalid transfer URL.");
        return ValidateHttpsUrl(uri, allowedHostsOrSuffixes);
    }

    public static Uri ValidateHttpsUrl(Uri? uri, params string[] allowedHostsOrSuffixes)
    {
        if (uri is null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
            throw new IOException("Provider returned an insecure or malformed transfer URL.");

        var host = uri.IdnHost;
        var matched = allowedHostsOrSuffixes.Any(rule =>
            rule.StartsWith('.')
                ? host.EndsWith(rule, StringComparison.OrdinalIgnoreCase) && host.Length > rule.Length
                : host.Equals(rule, StringComparison.OrdinalIgnoreCase));
        if (!matched)
            throw new IOException("Provider transfer URL pointed to an unexpected host.");

        return uri;
    }

    public static async Task WriteTrackedAsync(
        Stream destination,
        ReadOnlyMemory<byte> buffer,
        Action<int>? onSliceWritten,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < buffer.Length; offset += BandwidthSliceBytes)
        {
            var size = Math.Min(BandwidthSliceBytes, buffer.Length - offset);
            await TransferLimits.BandwidthAsync(size, cancellationToken);
            await destination.WriteAsync(buffer.Slice(offset, size), cancellationToken);
            TransferLimits.RecordSent(size);
            onSliceWritten?.Invoke(size);
        }
    }

    public static async Task RequireEofAsync(Stream stream, CancellationToken cancellationToken)
    {
        var probe = new byte[1];
        if (await stream.ReadAsync(probe, cancellationToken) != 0)
            throw new CloudTransportException(CloudFailureKind.Integrity, detail: "Source object grew beyond reviewed size during transfer.");
    }
}

internal sealed class TrackedSliceContent : HttpContent
{
    private readonly ReadOnlyMemory<byte> _payload;
    private readonly Action<int>? _onSliceWritten;

    public TrackedSliceContent(ReadOnlyMemory<byte> payload, Action<int>? onSliceWritten = null)
    {
        _payload = payload;
        _onSliceWritten = onSliceWritten;
        Headers.ContentLength = payload.Length;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
        CloudHttpHelpers.WriteTrackedAsync(stream, _payload, _onSliceWritten, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        length = _payload.Length;
        return true;
    }
}

internal sealed class ResponseDisposingStream(HttpResponseMessage response, Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            response.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        response.Dispose();
        await base.DisposeAsync();
    }
}
