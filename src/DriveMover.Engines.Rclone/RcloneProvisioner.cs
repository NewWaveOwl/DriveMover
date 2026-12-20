using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DriveMover.Engines.Rclone;

public sealed class RcloneProvisioner(string root)
{
    public const string Version = "v1.76.1";
    private static readonly Dictionary<string, string> Checksums = new()
    {
        ["linux-amd64"] = "76e009a1d5d9325eeec3f9e0f6140c48f7b06a8cc66cec4d8ce8f1024ffa6c31",
        ["linux-arm64"] = "3eef4b7ed3f71f9d8c37ab63939caafb35f61441819bb91c53b4ce5c1181c698",
        ["osx-amd64"] = "e87e6578a46f1f4fc6c47f06cc998b738c6ef4499ead8409f1a85fef63386213",
        ["osx-arm64"] = "f8a11796fca19cf93e8f2ea9975c63ce976b48975af3f3ccf734441479eac292",
        ["windows-amd64"] = "dd427474e0cdb8bf1461c742340c893f153ec7bede92e5c1c80659248ec1dfa8",
        ["windows-arm64"] = "66b5f01604aa913284689a6b0c1111523c4d8317d47650232cf995a9fe50f805"
    };
    private string Tools => Path.Combine(root, "tools", Version);
    private string Binary => Path.Combine(Tools, OperatingSystem.IsWindows() ? "rclone.exe" : "rclone");
    public string ExecutablePath => Binary;
    private string Receipt => Binary + ".sha256";

    public bool IsInstalled => File.Exists(Binary) && File.Exists(Receipt);

    public string Resolve()
    {
        if (!IsInstalled) throw new IOException("Install the pinned Rclone executable from Connections or run rclone install.");
        using var stream = File.OpenRead(Binary);
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(File.ReadAllText(Receipt).Trim(), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Rclone executable integrity check failed. Reinstall the pinned release.");
        return Binary;
    }

    public async Task InstallAsync(string? archivePath = null, CancellationToken token = default)
    {
        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "";
        var arch = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "amd64", Architecture.Arm64 => "arm64", _ => "" };
        var platform = $"{os}-{arch}";
        if (!Checksums.TryGetValue(platform, out var hash)) throw new NotSupportedException("Rclone is unavailable for this OS or architecture.");
        var name = $"rclone-{Version}-{platform}";
        byte[] archive;
        if (archivePath is null)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            archive = await http.GetByteArrayAsync($"https://downloads.rclone.org/{Version}/{name}.zip", token);
        }
        else archive = await File.ReadAllBytesAsync(archivePath, token);
        if (!Convert.ToHexString(SHA256.HashData(archive)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Rclone archive does not match the official pinned SHA-256.");
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var entry = zip.GetEntry($"{name}/{Path.GetFileName(Binary)}") ?? throw new IOException("Expected Rclone binary is missing.");
        Directory.CreateDirectory(Tools);
        var temporary = Binary + "." + Guid.NewGuid().ToString("N");
        var receipt = temporary + ".sha256";
        try
        {
            using (var source = entry.Open())
            using (var destination = File.Create(temporary))
                await source.CopyToAsync(destination, token);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var source = File.OpenRead(temporary))
                await File.WriteAllTextAsync(receipt, Convert.ToHexString(await SHA256.HashDataAsync(source, token)), token);
            File.Move(temporary, Binary, true);
            File.Move(receipt, Receipt, true);
            foreach (var document in zip.Entries.Where(item => item.FullName == $"{name}/README.txt" || item.FullName == $"{name}/COPYING"))
                document.ExtractToFile(Path.Combine(Tools, document.Name), true);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(receipt);
        }
    }
}
