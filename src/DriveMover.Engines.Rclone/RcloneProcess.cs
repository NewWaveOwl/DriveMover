using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DriveMover.Engines.Rclone;

public enum RcloneFailure { None, Missing, Authentication, RateLimited, Quota, Transient, Permanent }

public sealed record RcloneResponse(int ExitCode, string Output, RcloneFailure Failure, TimeSpan? RetryAfter = null)
{
    public void RequireSuccess()
    {
        if (ExitCode != 0) throw new RcloneException(Failure, RetryAfter);
    }
}

public sealed class RcloneException(RcloneFailure failure, TimeSpan? retryAfter = null) : IOException(failure switch
{
    RcloneFailure.Missing => "Remote folder was not found.",
    RcloneFailure.Authentication => "Cloud authorization failed or expired. Reconnect the cloud account.",
    RcloneFailure.RateLimited => "Provider rate limit reached.",
    RcloneFailure.Quota => "Cloud storage or daily transfer quota reached. Retry after quota is available.",
    RcloneFailure.Transient => "Temporary cloud or network failure.",
    _ => "Rclone could not complete the operation. Check the connection and route."
})
{
    public RcloneFailure Failure { get; } = failure;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public interface IRcloneRunner
{
    Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
        string? input = null, Action<long>? transferred = null);
}

public sealed class RcloneProcess(RcloneProvisioner provisioner, string configPath, OwnedProcesses? owned = null) : IRcloneRunner
{
    public RcloneProcess WithConfig(string path) => new(provisioner, path, owned);
    public async Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
        string? input = null, Action<long>? transferred = null)
    {
        var start = new ProcessStartInfo(provisioner.Resolve())
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToArray())
            if (!key.Equals("RCLONE_CONFIG_PASS", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(key);
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(configPath);
        start.ArgumentList.Add("--ask-password=false");
        start.ArgumentList.Add("--use-json-log");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        HttpClient? rc = null;
        if (transferred is not null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            start.Environment["RCLONE_RC_USER"] = "drivemover";
            start.Environment["RCLONE_RC_PASS"] = password;
            start.ArgumentList.Add("--rc");
            start.ArgumentList.Add("--rc-addr");
            start.ArgumentList.Add($"127.0.0.1:{port}");
            rc = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(2) };
            rc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"drivemover:{password}")));
        }

        using (rc)
        using (var process = Process.Start(start) ?? throw new IOException("Could not start Rclone."))
        using (var ownership = owned?.Register(process, start.FileName))
        using (var monitor = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var polling = rc is null ? Task.CompletedTask : PollAsync(rc, transferred!, monitor.Token);
            using var registration = token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            });
            try
            {
                if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), token);
                process.StandardInput.Close();
                await process.WaitForExitAsync(token);
                var output = await stdout;
                var errors = await stderr;
                var failure = Classify(process.ExitCode, errors);
                var after = Regex.Match(errors, @"retry[- ]after[^\d]{0,8}(\d{1,5})", RegexOptions.IgnoreCase);
                return new(process.ExitCode, output, failure,
                    after.Success ? TimeSpan.FromSeconds(int.Parse(after.Groups[1].Value)) : null);
            }
            finally
            {
                await monitor.CancelAsync();
                await polling;
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
        }
    }

    private static async Task PollAsync(HttpClient client, Action<long> report, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var response = await client.PostAsync("core/stats", null, token);
                if (response.IsSuccessStatusCode)
                {
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                    if (body.RootElement.TryGetProperty("bytes", out var bytes) && bytes.TryGetInt64(out var count))
                        report(count);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            { try { await Task.Delay(1000, token); } catch (OperationCanceledException) { break; } }
        }
    }

    private static RcloneFailure Classify(int code, string errors)
    {
        if (code == 0) return RcloneFailure.None;
        if (code == 3 || code == 4) return RcloneFailure.Missing;
        if (Regex.IsMatch(errors, "dailyLimitExceeded|storageQuotaExceeded|quota exceeded|uploadLimitExceeded|downloadQuotaExceeded|insufficientstorage|upload limit|download limit", RegexOptions.IgnoreCase))
            return RcloneFailure.Quota;
        if (Regex.IsMatch(errors, "429|rateLimitExceeded|userRateLimitExceeded|too many requests", RegexOptions.IgnoreCase))
            return RcloneFailure.RateLimited;
        if (Regex.IsMatch(errors, "invalid_grant|unauthorized|401|invalid token|access denied|permission denied", RegexOptions.IgnoreCase))
            return RcloneFailure.Authentication;
        if (code == 5 || Regex.IsMatch(errors, "timeout|temporar|connection reset|HTTP 5[0-9][0-9]", RegexOptions.IgnoreCase))
            return RcloneFailure.Transient;
        return RcloneFailure.Permanent;
    }
}
