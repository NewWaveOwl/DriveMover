using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace DriveMover.Engines.Rclone;

internal sealed record ExternalCommandResult(int ExitCode, string StandardOutput, string StandardError);
internal delegate ExternalCommandResult ExternalCommandRunner(string fileName, IReadOnlyList<string> arguments, string? standardInput = null);

internal interface ICredentialProtector
{
    string? TryRead();
    void Write(string secret);
}

public sealed class RcloneCredentialStore
{
    public const string PassphraseEnvironmentVariable = "DRIVEMOVER_CREDENTIAL_PASSPHRASE";
    internal const string KeychainServiceName = "DriveMover.RcloneConfig";

    private readonly string _root;
    private readonly string _lock;
    private readonly ICredentialProtector? _explicitProtector;
    private readonly Func<string, string?> _environment = Environment.GetEnvironmentVariable;
    private readonly ExternalCommandRunner _commandRunner = RunExternalCommand;
    private bool _validated;

    public RcloneCredentialStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        _lock = Path.Combine(_root, "rclone-password.lock");
    }

    internal RcloneCredentialStore(string root, ICredentialProtector protector) : this(root)
    {
        ArgumentNullException.ThrowIfNull(protector);
        _explicitProtector = protector;
    }

    internal RcloneCredentialStore(string root, Func<string, string?> environment,
        ExternalCommandRunner? commandRunner = null) : this(root)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _environment = environment;
        if (commandRunner is not null) _commandRunner = commandRunner;
    }

    private static string PasswordCommand => BuildPasswordCommand(OperatingSystem.IsWindows());

    internal static string BuildPasswordCommand(bool isWindows)
    {
        if (isWindows)
        {
            var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            const string script = "if ($env:RCLONE_PASSWORD_CHANGE -eq '1') { [Console]::WriteLine($env:DRIVEMOVER_RCLONE_NEW_PASSWORD) } else { [Console]::WriteLine($env:DRIVEMOVER_RCLONE_OLD_PASSWORD) }";
            return $"\"{shell}\" -NoProfile -NonInteractive -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";
        }

        // Rclone parses --password-command via Go's encoding/csv with Comma = ' ',
        // so double-quote the POSIX shell script and double internal quotes per CSV rules.
        const string posixScript = "if [ \"$RCLONE_PASSWORD_CHANGE\" = \"1\" ]; then printf \"%s\\n\" \"$DRIVEMOVER_RCLONE_NEW_PASSWORD\"; else printf \"%s\\n\" \"$DRIVEMOVER_RCLONE_OLD_PASSWORD\"; fi";
        return $"/bin/sh -c \"{posixScript.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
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
            var supplied = _environment("RCLONE_CONFIG_PASS");
            if (string.IsNullOrWhiteSpace(supplied))
                throw new IOException(OperatingSystem.IsWindows()
                    ? "The dedicated Rclone configuration cannot be unlocked with Windows credentials. Supply its existing password to import it again."
                    : "The dedicated Rclone configuration cannot be unlocked with the active credential store. Supply its existing password through RCLONE_CONFIG_PASS to import it again.");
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
        var old = Encrypted(config) ? _environment("RCLONE_CONFIG_PASS") : "";
        if (old is null) throw new IOException("Supply the imported configuration password through RCLONE_CONFIG_PASS.");
        await RekeyAsync(process, old, password, config, token);
    }

    internal async Task ExportAsync(RcloneProcess process, string config, string destination, CancellationToken token)
    {
        var exportPassword = _environment("DRIVEMOVER_EXPORT_PASSWORD");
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

    internal string GetOrCreate()
    {
        var protector = _explicitProtector ?? ResolveDefaultProtector();
        if (protector.TryRead() is { Length: > 0 } existing) return existing;
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        protector.Write(password);
        return password;
    }

    private ICredentialProtector ResolveDefaultProtector()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsDpapiCredentialProtector(_root);

        var passphrase = _environment(PassphraseEnvironmentVariable);
        var envelopePath = Path.Combine(_root, PassphraseCredentialProtector.FileName);
        if (!string.IsNullOrWhiteSpace(passphrase) || File.Exists(envelopePath))
            return new PassphraseCredentialProtector(_root, passphrase);

        if (OperatingSystem.IsMacOS())
            return new MacKeychainCredentialProtector(_root, _commandRunner);

        return new LinuxSecretToolCredentialProtector(_root, _commandRunner);
    }

    internal static string ComputeRootDigestHex(string root)
    {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static ExternalCommandResult RunExternalCommand(string fileName, IReadOnlyList<string> arguments, string? standardInput = null)
    {
        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);

        Process? process;
        try { process = Process.Start(start); }
        catch (Win32Exception ex) { return new ExternalCommandResult(-1, "", ex.Message); }
        if (process is null) return new ExternalCommandResult(-1, "", "Could not start credential helper.");

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            try
            {
                if (standardInput is not null)
                    process.StandardInput.Write(standardInput);
                process.StandardInput.Close();
            }
            catch (IOException) { }

            if (!process.WaitForExit(15000))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new ExternalCommandResult(-1, "", "Credential helper timed out.");
            }
            process.WaitForExit();
            return new ExternalCommandResult(
                process.ExitCode,
                stdoutTask.GetAwaiter().GetResult(),
                stderrTask.GetAwaiter().GetResult());
        }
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

[SupportedOSPlatform("windows")]
internal sealed class WindowsDpapiCredentialProtector(string root) : ICredentialProtector
{
    private readonly string _path = Path.Combine(root, "rclone-password.dpapi");

    public string? TryRead()
    {
        if (!File.Exists(_path)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(_path), null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { throw new IOException("Windows cannot unlock the saved DriveMover credential key."); }
    }

    public void Write(string secret)
    {
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser);
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, protectedBytes);
            File.Move(temporary, _path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed class MacKeychainCredentialProtector(string root, ExternalCommandRunner runner) : ICredentialProtector
{
    private const string SecurityExecutable = "/usr/bin/security";
    private readonly string _account = RcloneCredentialStore.ComputeRootDigestHex(root)[..32];

    public string Account => _account;

    public string? TryRead()
    {
        var result = runner(SecurityExecutable,
            ["find-generic-password", "-s", RcloneCredentialStore.KeychainServiceName, "-a", _account, "-w"]);
        if (result.ExitCode == 0)
        {
            var secret = result.StandardOutput.TrimEnd('\r', '\n');
            return secret.Length > 0 ? secret : null;
        }
        if (result.ExitCode == 44 ||
            result.StandardError.Contains("could not be found", StringComparison.OrdinalIgnoreCase) ||
            result.StandardError.Contains("SecKeychainSearchCopyNext", StringComparison.OrdinalIgnoreCase))
            return null;

        throw new IOException(
            $"macOS Keychain could not unlock the DriveMover Rclone credential key. Unlock your login Keychain in a desktop session (or run 'security unlock-keychain'), or set {RcloneCredentialStore.PassphraseEnvironmentVariable} to use an AES-256-GCM encrypted key file.");
    }

    public void Write(string secret)
    {
        var result = runner(SecurityExecutable,
            ["add-generic-password", "-U", "-s", RcloneCredentialStore.KeychainServiceName, "-a", _account, "-w", secret]);
        if (result.ExitCode != 0)
            throw new IOException(
                $"macOS Keychain could not store the DriveMover Rclone credential key. Unlock your login Keychain in a desktop session (or run 'security unlock-keychain'), or set {RcloneCredentialStore.PassphraseEnvironmentVariable} to use an AES-256-GCM encrypted key file.");
    }
}

internal sealed class LinuxSecretToolCredentialProtector(string root, ExternalCommandRunner runner) : ICredentialProtector
{
    private const string SecretToolExecutable = "secret-tool";
    private readonly string _state = RcloneCredentialStore.ComputeRootDigestHex(root);

    public string State => _state;

    public string? TryRead()
    {
        var result = runner(SecretToolExecutable,
            ["lookup", "service", RcloneCredentialStore.KeychainServiceName, "state", _state]);
        if (result.ExitCode == 0)
        {
            var secret = result.StandardOutput.TrimEnd('\r', '\n');
            return secret.Length > 0 ? secret : null;
        }
        if (result.ExitCode == 1 && string.IsNullOrWhiteSpace(result.StandardError))
            return null;

        throw new IOException(
            $"Freedesktop Secret Service keyring is unavailable or locked (secret-tool). Install libsecret-tools and unlock your desktop keyring (e.g. GNOME Keyring or KWallet), or set {RcloneCredentialStore.PassphraseEnvironmentVariable} to use an AES-256-GCM encrypted key file.");
    }

    public void Write(string secret)
    {
        var result = runner(SecretToolExecutable,
            ["store", "--label=DriveMover Rclone Configuration Key", "service", RcloneCredentialStore.KeychainServiceName, "state", _state],
            standardInput: secret);
        if (result.ExitCode != 0)
            throw new IOException(
                $"Freedesktop Secret Service keyring could not store the DriveMover Rclone credential key (secret-tool). Unlock your desktop keyring, or set {RcloneCredentialStore.PassphraseEnvironmentVariable} to use an AES-256-GCM encrypted key file.");
    }
}

internal sealed class PassphraseCredentialProtector(string root, string? passphrase) : ICredentialProtector
{
    internal const string FileName = "rclone-password.enc";
    internal const int Pbkdf2Iterations = 210_000;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;
    private static ReadOnlySpan<byte> Header => "DMENC01\0"u8;

    private readonly string _path = Path.Combine(root, FileName);

    public string FilePath => _path;

    public string? TryRead()
    {
        if (!File.Exists(_path))
        {
            if (string.IsNullOrWhiteSpace(passphrase))
                throw new IOException($"Set {RcloneCredentialStore.PassphraseEnvironmentVariable} to protect the DriveMover Rclone credential key.");
            return null;
        }

        if (string.IsNullOrWhiteSpace(passphrase))
            throw new IOException(
                $"The saved DriveMover Rclone credential key is protected with a passphrase ({FileName}). Set {RcloneCredentialStore.PassphraseEnvironmentVariable} to unlock it.");

        var envelope = File.ReadAllBytes(_path);
        var metadataLength = Header.Length + SaltBytes + NonceBytes + TagBytes;
        if (envelope.Length < metadataLength + 16 || envelope.Length > 4096 ||
            !envelope.AsSpan(0, Header.Length).SequenceEqual(Header))
            throw new IOException($"Saved DriveMover credential key envelope ({FileName}) is invalid or corrupted.");

        var salt = envelope.AsSpan(Header.Length, SaltBytes);
        var nonce = envelope.AsSpan(Header.Length + SaltBytes, NonceBytes);
        var tag = envelope.AsSpan(Header.Length + SaltBytes + NonceBytes, TagBytes);
        var ciphertext = envelope.AsSpan(metadataLength);

        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeyBytes);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Header);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException)
        {
            throw new IOException(
                $"Could not unlock {FileName}. Check {RcloneCredentialStore.PassphraseEnvironmentVariable} and verify the encrypted key file has not been modified.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void Write(string secret)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new IOException($"Set {RcloneCredentialStore.PassphraseEnvironmentVariable} to encrypt the DriveMover Rclone credential key.");
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);

        var plaintext = Encoding.UTF8.GetBytes(secret);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        var ciphertext = new byte[plaintext.Length];
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeyBytes);

        byte[] envelope;
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Header);
            envelope = new byte[Header.Length + SaltBytes + NonceBytes + TagBytes + ciphertext.Length];
            Header.CopyTo(envelope);
            salt.CopyTo(envelope.AsSpan(Header.Length));
            nonce.CopyTo(envelope.AsSpan(Header.Length + SaltBytes));
            tag.CopyTo(envelope.AsSpan(Header.Length + SaltBytes + NonceBytes));
            ciphertext.CopyTo(envelope.AsSpan(Header.Length + SaltBytes + NonceBytes + TagBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        Directory.CreateDirectory(root);
        var temporary = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(envelope);
                stream.Flush(true);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
