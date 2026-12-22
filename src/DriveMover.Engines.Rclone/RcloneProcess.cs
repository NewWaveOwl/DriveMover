using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DriveMover.Domain;

namespace DriveMover.Engines.Rclone;

public enum RcloneFailure { None, Missing, Authentication, RateLimited, Quota, Transient, Permanent, Conflict, Overdraft }

public sealed record RcloneResponse(int ExitCode, string Output, RcloneFailure Failure, TimeSpan? RetryAfter = null)
{
    public void RequireSuccess()
    {
        if (ExitCode != 0) throw new RcloneException(Failure, RetryAfter);
    }
}

public sealed record RcloneListingResponse<T>(RcloneResponse Response, IReadOnlyList<T> Entries);

public sealed class RcloneException(RcloneFailure failure, TimeSpan? retryAfter = null, string? context = null) : IOException((failure switch
{
    RcloneFailure.Missing => "Remote folder was not found.",
    RcloneFailure.Authentication => "Cloud authorization failed or expired. Reconnect the cloud account.",
    RcloneFailure.RateLimited => "Provider rate limit reached.",
    RcloneFailure.Overdraft => "Yandex reports a storage restriction. Check available account space.",
    RcloneFailure.Quota => "Cloud storage or daily transfer quota reached. Retry after quota is available.",
    RcloneFailure.Transient => "Temporary cloud or network failure.",
    RcloneFailure.Conflict => "The destination changed during publication. Existing cloud content was preserved.",
    _ => "Rclone could not complete the operation. Check the connection and route."
}) + (context is null ? "" : " " + context))
{
    public RcloneFailure Failure { get; } = failure;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public interface IRcloneRunner
{
    IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot);
    Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
        string? input = null, Action<long>? transferred = null);
    async Task<RcloneListingResponse<T>> ListAsync<T>(IReadOnlyList<string> args, CancellationToken token, Action<int>? discovered = null)
    {
        var response = await RunAsync(args, token);
        if (response.ExitCode != 0) return new(response, []);
        var entries = JsonSerializer.Deserialize<T[]>(response.Output) ?? throw new IOException("Invalid remote listing.");
        discovered?.Invoke(entries.Length);
        return new(response, entries);
    }
    Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token);
}

public sealed class RcloneProcess(RcloneProvisioner provisioner, string configPath, OwnedProcesses? owned = null,
    RcloneCredentialStore? credentials = null) : IRcloneRunner
{
    private const string SnapshotRemote = "drivemoverreadonly";
    private static readonly string[] CatFlags = ["--buffer-size", "0", "--multi-thread-streams", "0",
        "--retries", "1", "--low-level-retries", "3", "--drive-stop-on-download-limit"];
    private readonly RcloneReadSnapshot? _snapshot;

    private RcloneProcess(RcloneProvisioner provisioner, OwnedProcesses? owned, RcloneReadSnapshot snapshot)
        : this(provisioner, "", owned) => _snapshot = snapshot;

    public IRcloneRunner WithSnapshot(RcloneReadSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new RcloneProcess(provisioner, owned, snapshot);
    }

    public RcloneProcess WithConfig(string path) => _snapshot is null ? new(provisioner, path, owned) :
        throw new IOException("A bound reader cannot switch to a mutable configuration.");
    internal bool UsesManagedCredentials => credentials is not null;
    private ProcessStartInfo CreateStartInfo(IReadOnlyList<string> args, string? password = null)
    {
        var start = new ProcessStartInfo(provisioner.Resolve())
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToArray())
            if (_snapshot is not null || !key.Equals("RCLONE_CONFIG_PASS", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(key);
        if (password is not null) start.Environment["RCLONE_CONFIG_PASS"] = password;
        start.ArgumentList.Add("--config");
        // The pinned Rclone treats an empty config path as memory-only. No live config file,
        // inherited remote options or refresh token can change the bound account or root.
        start.ArgumentList.Add(_snapshot is null ? configPath : "");
        start.ArgumentList.Add("--ask-password=false");
        start.ArgumentList.Add("--use-json-log");
        if (_snapshot is null)
        {
            foreach (var arg in args) start.ArgumentList.Add(arg);
        }
        else
        {
            var flags = args.Count < 2 ? null : args[0] switch
            {
                "cat" => CatFlags,
                "lsjson" => new[] { "--recursive", "--hash" },
                "about" => new[] { "--json" },
                _ => null
            };
            var prefix = _snapshot.Name + ":";
            if (flags is null || !args.Skip(2).SequenceEqual(flags) || !args[1].StartsWith(prefix, StringComparison.Ordinal))
                throw new IOException("Only reviewed reads of the bound cloud remote are supported.");
            var folder = args[1][prefix.Length..];
            if (folder.Length > 0 && !RemoteLocation.ValidRelative(folder)) throw new IOException("Invalid bound remote path.");
            foreach (var option in _snapshot.Options)
                start.Environment[$"RCLONE_CONFIG_{SnapshotRemote.ToUpperInvariant()}_{option.Key.ToUpperInvariant()}"] = option.Value;
            start.ArgumentList.Add(args[0]);
            start.ArgumentList.Add(new RemoteLocation(SnapshotRemote, folder).Argument);
            foreach (var flag in flags) start.ArgumentList.Add(flag);
        }
        if (DriveMover.Application.TransferLimits.ApiRate > 0)
        {
            start.ArgumentList.Add("--tpslimit");
            start.ArgumentList.Add(DriveMover.Application.TransferLimits.ApiRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--tpslimit-burst");
            start.ArgumentList.Add("1");
        }
        return start;
    }

    public async Task ReadFileAsync(RemoteLocation source, Func<Stream, CancellationToken, Task> consume, CancellationToken token)
    {
        var start = CreateStartInfo(["cat", source.Argument, .. CatFlags]);
        using var rc = ConfigureRemoteControl(start);
        var launch = owned?.BeginLaunch();
        using var process = Process.Start(start) ?? throw new IOException("Could not start Rclone.");
        using var ownership = owned?.Register(process, start.FileName);
        launch?.ConfirmRegistered();
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Close();
        try
        {
            await consume(process.StandardOutput.BaseStream, token);
            await process.WaitForExitAsync(token);
            var errors = await stderr;
            if (process.ExitCode != 0) throw ReadFailure(process.ExitCode, errors);
        }
        catch (EndOfStreamException)
        {
            // EOF may be the first symptom of a provider-side failure. The pipe has closed,
            // so wait for the child and classify its real status before reporting a short read.
            // A successful child with a shorter source retains the original size-change error.
            try { await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token); }
            catch (TimeoutException) { /* No child status is available yet; preserve the short read. */ }
            if (!process.HasExited) throw;
            var errors = await stderr;
            if (process.ExitCode != 0) throw ReadFailure(process.ExitCode, errors);
            throw;
        }
        finally
        {
            if (!process.HasExited)
            {
                // Prefer Rclone's authenticated quit command when the consumer fails.
                // Cancellation still kills the child promptly to unblock a pending pipe read.
                try { using var ignored = await rc.PostAsync("core/quit", null); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
        }
    }

    public async Task<RcloneResponse> RunAsync(IReadOnlyList<string> args, CancellationToken token,
        string? input = null, Action<long>? transferred = null)
    {
        var password = credentials is null || !OperatingSystem.IsWindows() ? null : await credentials.EnsureAsync(this, configPath, token);
        return await RunCoreAsync(args, token, input, transferred, password);
    }

    public async Task<RcloneListingResponse<T>> ListAsync<T>(IReadOnlyList<string> args, CancellationToken token, Action<int>? discovered = null)
    {
        var password = credentials is null || !OperatingSystem.IsWindows() ? null : await credentials.EnsureAsync(this, configPath, token);
        var entries = new List<T>();
        var response = await RunCoreAsync(args, token, password: password, readOutput: async (stream, ct) =>
        {
            await foreach (var entry in JsonSerializer.DeserializeAsyncEnumerable<T>(stream, cancellationToken: ct))
            {
                if (entry is null) throw new JsonException("Invalid remote listing entry.");
                entries.Add(entry);
                discovered?.Invoke(entries.Count);
            }
            return "";
        });
        return new(response, response.ExitCode == 0 ? entries : []);
    }

    internal async Task<RcloneResponse> RunCoreAsync(IReadOnlyList<string> args, CancellationToken token,
        string? input = null, Action<long>? transferred = null, string? password = null, string? newPassword = null,
        Func<Stream, CancellationToken, Task<string>>? readOutput = null)
    {
        var start = CreateStartInfo(args, password);
        if (newPassword is not null)
        {
            start.Environment["DRIVEMOVER_RCLONE_OLD_PASSWORD"] = password ?? "";
            start.Environment["DRIVEMOVER_RCLONE_NEW_PASSWORD"] = newPassword;
        }
        var rc = transferred is null ? null : ConfigureRemoteControl(start);

        var launch = owned?.BeginLaunch();
        using (rc)
        using (var process = Process.Start(start) ?? throw new IOException("Could not start Rclone."))
        using (var ownership = owned?.Register(process, start.FileName))
        using (var monitor = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            launch?.ConfirmRegistered();
            var stdout = readOutput is null ? process.StandardOutput.ReadToEndAsync() : ReadOutputAsync(process, readOutput, token);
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
                var errors = await stderr;
                var failure = Classify(process.ExitCode, errors);
                string output;
                try { output = await stdout; }
                catch (JsonException) when (failure != RcloneFailure.None) { output = ""; }
                catch (JsonException ex) { throw new IOException("Invalid remote listing.", ex); }
                return new(process.ExitCode, output, failure, RetryAfter(errors));
            }
            finally
            {
                await monitor.CancelAsync();
                await polling;
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
        }
    }

    private static async Task<string> ReadOutputAsync(Process process, Func<Stream, CancellationToken, Task<string>> readOutput,
        CancellationToken token)
    {
        var stream = process.StandardOutput.BaseStream;
        try { return await readOutput(stream, token); }
        catch (JsonException)
        {
            // A failed child can leave a partial JSON array. Drain its pipe so the
            // exit status and stderr still determine the provider failure class.
            await stream.CopyToAsync(Stream.Null, token);
            throw;
        }
        catch
        {
            // A progress consumer or cancellation must never leave a blocked child.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    internal Task ProtectImportedAsync(string path, CancellationToken token) =>
        credentials is null || !OperatingSystem.IsWindows() ? Task.CompletedTask : credentials.ProtectImportedAsync(WithConfig(path), path, token);

    internal Task ExportProtectedAsync(string destination, CancellationToken token) =>
        credentials is null || !OperatingSystem.IsWindows() ? throw new InvalidOperationException("No managed credential store.") :
        credentials.ExportAsync(this, configPath, destination, token);

    private static HttpClient ConfigureRemoteControl(ProcessStartInfo start)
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
        var rc = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri($"http://127.0.0.1:{port}/"), Timeout = TimeSpan.FromSeconds(2) };
        rc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"drivemover:{password}")));
        return rc;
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

    private static RcloneException ReadFailure(int code, string errors)
    {
        var failure = Classify(code, errors);
        var after = RetryAfter(errors);
        if (failure == RcloneFailure.RateLimited) DriveMover.Application.TransferLimits.RateLimited(after);
        return new RcloneException(failure, after);
    }

    private static RcloneFailure Classify(int code, string errors)
    {
        if (code == 0) return RcloneFailure.None;
        if (errors.Contains("DiskAPIDisabledForOverdraftUserError", StringComparison.Ordinal)) return RcloneFailure.Overdraft;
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

    private static TimeSpan? RetryAfter(string errors)
    {
        var match = Regex.Match(errors, @"retry[- ]after[^\d]{0,8}(\d{1,5})", RegexOptions.IgnoreCase);
        return match.Success ? TimeSpan.FromSeconds(int.Parse(match.Groups[1].Value)) : null;
    }
}
