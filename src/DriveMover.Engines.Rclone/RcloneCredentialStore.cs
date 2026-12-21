using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace DriveMover.Engines.Rclone;

[SupportedOSPlatform("windows")]
public sealed class RcloneCredentialStore(string root)
{
    private readonly string _path = Path.Combine(root, "rclone-password.dpapi");
    private readonly string _lock = Path.Combine(root, "rclone-password.lock");
    private bool _validated;

    private static string PasswordCommand
    {
        get
        {
            var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            const string script = "if ($env:RCLONE_PASSWORD_CHANGE -eq '1') { [Console]::WriteLine($env:DRIVEMOVER_RCLONE_NEW_PASSWORD) } else { [Console]::WriteLine($env:DRIVEMOVER_RCLONE_OLD_PASSWORD) }";
            return $"\"{shell}\" -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";
        }
    }

    internal async Task<string> EnsureAsync(RcloneProcess process, string config, CancellationToken token)
    {
        using var lease = await LockAsync(token);
        var password = GetOrCreate();
        if (!File.Exists(config)) await File.WriteAllTextAsync(config, "", token);
        if (Encrypted(config))
        {
            if (_validated) return password;
            var current = await process.RunCoreAsync(["config", "dump"], token, password: password);
            if (current.ExitCode == 0) { _validated = true; return password; }
            // Only migrate an encrypted legacy config when its password is explicitly supplied.
            var supplied = Environment.GetEnvironmentVariable("RCLONE_CONFIG_PASS");
            if (string.IsNullOrWhiteSpace(supplied))
                throw new IOException("The dedicated Rclone configuration cannot be unlocked with Windows credentials. Supply its existing password to import it again.");
            await RekeyAsync(process, supplied, password, config, token);
        }
        else await RekeyAsync(process, "", password, config, token);
        _validated = true;
        return password;
    }

    internal async Task ProtectImportedAsync(RcloneProcess process, string config, CancellationToken token)
    {
        using var lease = await LockAsync(token);
        var password = GetOrCreate();
        var old = Encrypted(config) ? Environment.GetEnvironmentVariable("RCLONE_CONFIG_PASS") : "";
        if (old is null) throw new IOException("Supply the imported configuration password through RCLONE_CONFIG_PASS.");
        await RekeyAsync(process, old, password, config, token);
    }

    internal async Task ExportAsync(RcloneProcess process, string config, string destination, CancellationToken token)
    {
        var exportPassword = Environment.GetEnvironmentVariable("DRIVEMOVER_EXPORT_PASSWORD");
        if (string.IsNullOrWhiteSpace(exportPassword)) throw new IOException("Set DRIVEMOVER_EXPORT_PASSWORD to encrypt the portable config export.");
        var password = await EnsureAsync(process, config, token);
        var temporary = config + "." + Guid.NewGuid().ToString("N") + ".export";
        try
        {
            File.Copy(config, temporary);
            await RekeyAsync(process.WithConfig(temporary), password, exportPassword, temporary, token);
            await using var source = File.OpenRead(temporary);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(output, token);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static async Task RekeyAsync(RcloneProcess process, string oldPassword, string newPassword, string config, CancellationToken token)
    {
        var response = await process.RunCoreAsync(["config", "encryption", "set", "--password-command", PasswordCommand],
            token, password: oldPassword, newPassword: newPassword);
        if (response.ExitCode != 0 || !Encrypted(config))
            throw new IOException("Could not encrypt the dedicated Rclone configuration.");
        (await process.RunCoreAsync(["config", "dump"], token, password: newPassword)).RequireSuccess();
    }

    private static bool Encrypted(string config) =>
        File.ReadLines(config).Take(6).Any(line => line == "RCLONE_ENCRYPT_V0:");

    private string GetOrCreate()
    {
        if (File.Exists(_path))
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { throw new IOException("Windows cannot unlock the saved DriveMover credential key."); }
        }
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, protectedBytes);
            File.Move(temporary, _path);
            return password;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(_lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 100) { await Task.Delay(100, token); }
        }
    }
}
