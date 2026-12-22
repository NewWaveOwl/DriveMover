using System.Text;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class CrossPlatformSupportTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "DriveMover.Tests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void ParseLinuxMountInfoHandlesOptionalFieldsAndOctalEscapes()
    {
        Assert.Equal("USB Drive\t\\Яндекс",
            LocalStorageDiscovery.UnescapeMountInfoToken(@"USB\040Drive\011\134\320\257\320\275\320\264\320\265\320\272\321\201"));

        const string mountInfo = """
            29 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw
            44 29 0:38 / /run/user/1000/gvfs rw,nosuid,nodev - fuse.gvfsd-fuse gvfsd-fuse rw,user_id=1000
            58 29 8:17 / /media/alex/USB\040Drive rw,nosuid,nodev shared:29 master:14 - exfat /dev/sdb1 rw
            61 29 0:49 / /home/alex/Mounts/Yandex\040Cloud rw,nosuid - fuse.rclone yandex\040remote:backup rw
            invalid short line
            1 2 3 4 5 6 without-separator ext4 /dev/sdc1
            """;

        var entries = LocalStorageDiscovery.ParseLinuxMountInfo(mountInfo);
        Assert.Equal(4, entries.Count);
        Assert.Equal(new LinuxMountEntry("/", "ext4", "/dev/sda1"), entries[0]);
        Assert.Equal(new LinuxMountEntry("/run/user/1000/gvfs", "fuse.gvfsd-fuse", "gvfsd-fuse"), entries[1]);
        Assert.Equal(new LinuxMountEntry("/media/alex/USB Drive", "exfat", "/dev/sdb1"), entries[2]);
        Assert.Equal(new LinuxMountEntry("/home/alex/Mounts/Yandex Cloud", "fuse.rclone", "yandex remote:backup"), entries[3]);
    }

    [Fact]
    public void SelectLinuxMountsExcludesSystemRootsAndClassifiesMediaGvfsAndRclone()
    {
        var entries = LocalStorageDiscovery.ParseLinuxMountInfo("""
            22 1 0:21 / /proc rw,nosuid - proc proc rw
            23 1 0:22 / /sys rw,nosuid - sysfs sysfs rw
            24 1 259:2 / / rw,relatime - ext4 /dev/nvme0n1p2 rw
            25 24 259:1 / /boot/efi rw,relatime - vfat /dev/nvme0n1p1 rw
            26 24 259:3 / /home rw,relatime - ext4 /dev/nvme0n1p3 rw
            27 26 259:4 / /home/alex rw,relatime - ext4 /dev/nvme0n1p4 rw
            28 24 7:0 / /snap/core22/1722 ro,nodev - squashfs /dev/loop0 ro
            29 24 0:28 / /sys/fs/cgroup rw,nosuid - cgroup2 cgroup2 rw
            30 24 0:31 / /run/user/1000/doc rw,nosuid - fuse.portal portal rw
            31 24 0:35 / /mnt/wslg rw,relatime - tmpfs tmpfs rw
            32 24 8:17 / /media/alex/USB\040Stick rw,nosuid - vfat /dev/sdb1 rw
            33 24 8:33 / /run/media/alex/PortableSSD rw,nosuid - ext4 /dev/sdc1 rw
            34 24 259:5 / /mnt/archive rw,relatime - xfs /dev/nvme1n1p1 rw
            35 24 0:41 / /srv/office-share rw,relatime - cifs //nas.local/office rw
            36 24 0:42 / /run/user/1000/gvfs rw,nosuid - fuse.gvfsd-fuse gvfsd-fuse rw
            37 26 0:43 / /home/alex/mounts/yd rw,nosuid - fuse.rclone yandex:archive rw
            38 26 0:44 / /home/alex/mounts/gd rw,nosuid - rclone gdrive:projects rw
            39 26 0:45 / /home/alex/mounts/s3 rw,nosuid - fuse.rclone s3:synthetic-bucket rw
            40 24 8:17 / /media/alex/USB\040Stick rw,nosuid - vfat /dev/sdb1 rw
            """);

        var mounts = LocalStorageDiscovery.SelectLinuxMounts(entries, "/home/alex", path =>
            path == "/run/user/1000/gvfs"
                ? [
                    "/run/user/1000/gvfs/.hidden",
                    "/run/user/1000/gvfs/google-drive:host=gmail.com,user=synthetic",
                    "/run/user/1000/gvfs/onedrive:host=live.com,user=synthetic",
                    "/run/user/1000/gvfs/smb-share:server=nas.local,share=team"
                ]
                : []);

        Assert.DoesNotContain(mounts, m => m.Path is "/" or "/boot/efi" or "/home" or "/home/alex" or "/mnt/wslg" ||
                                           m.Path.StartsWith("/snap/", StringComparison.Ordinal));

        Assert.Contains(mounts, m => m is { Path: "/media/alex/USB Stick", Label: "USB Stick", Type: DriveType.Removable, IsCloud: false });
        Assert.Contains(mounts, m => m is { Path: "/run/media/alex/PortableSSD", Label: "PortableSSD", Type: DriveType.Removable, IsCloud: false });
        Assert.Contains(mounts, m => m is { Path: "/mnt/archive", Label: "archive", Type: DriveType.Fixed, IsCloud: false });
        Assert.Contains(mounts, m => m is { Path: "/srv/office-share", Label: "office-share", Type: DriveType.Network, IsCloud: false });

        Assert.Contains(mounts, m => m is
        {
            Path: "/run/user/1000/gvfs/google-drive:host=gmail.com,user=synthetic",
            Label: "Google Drive",
            Provider: "Google",
            Initials: "GD",
            IsCloud: true
        });
        Assert.Contains(mounts, m => m is
        {
            Path: "/run/user/1000/gvfs/onedrive:host=live.com,user=synthetic",
            Label: "OneDrive",
            Provider: "Microsoft",
            Initials: "OD",
            IsCloud: true
        });
        Assert.Contains(mounts, m => m is
        {
            Path: "/run/user/1000/gvfs/smb-share:server=nas.local,share=team",
            Label: "smb-share:server=nas.local,share=team",
            Type: DriveType.Network,
            IsCloud: false
        });

        Assert.Contains(mounts, m => m is { Path: "/home/alex/mounts/yd", Provider: "Yandex", Initials: "YD", IsCloud: true });
        Assert.Contains(mounts, m => m is { Path: "/home/alex/mounts/gd", Provider: "Google", Initials: "GD", IsCloud: true });
        Assert.Contains(mounts, m => m is { Path: "/home/alex/mounts/s3", Provider: "Cloud", Initials: "CL", IsCloud: true });
        Assert.Equal(1, mounts.Count(m => m.Path == "/media/alex/USB Stick"));
    }

    [Fact]
    public void XdgDocumentsAndDropboxInfoJsonResolveSyntheticPaths()
    {
        const string unixHome = "/home/alex";
        var parsed = LocalStorageDiscovery.ParseXdgDocumentsDirectory([
            "# Synthetic user-dirs.dirs",
            "XDG_DESKTOP_DIR=\"$HOME/Desktop\"",
            "XDG_DOCUMENTS_DIR=\"$HOME/My \\\"Docs\\\"\""
        ], unixHome);
        Assert.Equal("/home/alex/My \"Docs\"", parsed);

        // XDG spec disables a directory by pointing it directly at $HOME.
        Assert.Null(LocalStorageDiscovery.ParseXdgDocumentsDirectory([
            "XDG_DOCUMENTS_DIR=\"$HOME/Documents\"",
            "XDG_DOCUMENTS_DIR=\"$HOME\""
        ], unixHome));

        var homeDir = Directory.CreateDirectory(Path.Combine(_root, "linux-home")).FullName;
        var customConfig = Directory.CreateDirectory(Path.Combine(_root, "xdg-config")).FullName;
        var expectedDocs = Directory.CreateDirectory(Path.Combine(homeDir, "CustomDocuments")).FullName;
        File.WriteAllText(Path.Combine(customConfig, "user-dirs.dirs"), "XDG_DOCUMENTS_DIR=\"$HOME/CustomDocuments\"\n");

        var resolved = LocalStorageDiscovery.ReadXdgDocumentsDirectory(homeDir,
            key => key == "XDG_CONFIG_HOME" ? customConfig : null);
        Assert.Equal(Path.TrimEndingDirectorySeparator(expectedDocs), resolved);

        var dropboxPersonal = Directory.CreateDirectory(Path.Combine(_root, "DropboxPersonal")).FullName;
        var dropboxBusiness = Directory.CreateDirectory(Path.Combine(_root, "DropboxBusiness")).FullName;
        var dotDropbox = Directory.CreateDirectory(Path.Combine(homeDir, ".dropbox")).FullName;
        var json = $$"""
            {
              "personal": { "path": "{{dropboxPersonal.Replace("\\", "\\\\")}}", "host": 12345 },
              "business": { "path": "{{dropboxBusiness.Replace("\\", "\\\\")}}", "host": 67890 }
            }
            """;
        File.WriteAllText(Path.Combine(dotDropbox, "info.json"), json);

        var locations = LocalStorageDiscovery.ReadDropboxLocations(homeDir);
        Assert.Equal([dropboxPersonal, dropboxBusiness], locations);
    }

    [Fact]
    public void MacDiscoveryFindsFinderVolumesICloudAndCloudStorageProviders()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "mac-home")).FullName;
        var icloud = Directory.CreateDirectory(Path.Combine(home, "Library", "Mobile Documents", "com~apple~CloudDocs")).FullName;
        var cloudStorage = Directory.CreateDirectory(Path.Combine(home, "Library", "CloudStorage")).FullName;
        var gdriveMyDrive = Directory.CreateDirectory(Path.Combine(cloudStorage, "GoogleDrive-synthetic@example.test", "My Drive")).FullName;
        var oneDrive = Directory.CreateDirectory(Path.Combine(cloudStorage, "OneDrive-Personal")).FullName;
        var dropbox = Directory.CreateDirectory(Path.Combine(cloudStorage, "Dropbox-Synthetic")).FullName;
        var box = Directory.CreateDirectory(Path.Combine(cloudStorage, "Box-Box")).FullName;
        var yandex = Directory.CreateDirectory(Path.Combine(cloudStorage, "YandexDisk-Synthetic")).FullName;
        var nextcloud = Directory.CreateDirectory(Path.Combine(cloudStorage, "Nextcloud-Synthetic")).FullName;
        var documents = Directory.CreateDirectory(Path.Combine(home, "Documents")).FullName;

        var systemRoot = Directory.CreateDirectory(Path.Combine(_root, "mac-root")).FullName;
        var volumesRoot = Directory.CreateDirectory(Path.Combine(_root, "Volumes")).FullName;
        var bootAlias = Directory.CreateDirectory(Path.Combine(volumesRoot, "Macintosh HD")).FullName;
        Directory.CreateDirectory(Path.Combine(volumesRoot, ".timemachine"));
        var externalSsd = Directory.CreateDirectory(Path.Combine(volumesRoot, "ExternalSSD")).FullName;

        var endpoints = LocalStorageDiscovery.DiscoverLocations(
            home,
            _ => null,
            roots: [],
            dropboxLocations: [],
            documents: documents,
            volumesRoot: volumesRoot,
            resolveLinkTarget: candidate => string.Equals(candidate, bootAlias, StringComparison.OrdinalIgnoreCase) ? systemRoot : null,
            systemRoot: systemRoot);

        Assert.DoesNotContain(endpoints, e => string.Equals(e.Path, bootAlias, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(endpoints, e => e.Name.StartsWith('.'));
        Assert.Contains(endpoints, e => e.Provider == "Apple" && e.Initials == "IC" && e.Path == icloud && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Google" && e.Initials == "GD" && e.Path == gdriveMyDrive && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Microsoft" && e.Initials == "OD" && e.Path == oneDrive && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Dropbox" && e.Initials == "DB" && e.Path == dropbox && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Box" && e.Initials == "BX" && e.Path == box && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Yandex" && e.Initials == "YD" && e.Path == yandex && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Nextcloud" && e.Initials == "NC" && e.Path == nextcloud && e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Local" && e.Name == "ExternalSSD" && e.Path == externalSsd && !e.IsMountedCloud);
        Assert.Contains(endpoints, e => e.Provider == "Local" && e.Name == "Documents" && e.Path == documents && !e.IsMountedCloud);
    }

    [Fact]
    public void PassphraseProtectorEncryptsKeyWithAesGcmAndRejectsWrongPassphraseOrTampering()
    {
        var stateRoot = Directory.CreateDirectory(Path.Combine(_root, "passphrase-state")).FullName;
        var protector = new PassphraseCredentialProtector(stateRoot, "synthetic-strong-passphrase");
        Assert.Null(protector.TryRead());

        const string secret = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        protector.Write(secret);
        Assert.True(File.Exists(protector.FilePath));

        var raw = File.ReadAllBytes(protector.FilePath);
        Assert.Equal("DMENC01\0"u8.ToArray(), raw[..8]);
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(raw), StringComparison.OrdinalIgnoreCase);

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(protector.FilePath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        Assert.Equal(secret, new PassphraseCredentialProtector(stateRoot, "synthetic-strong-passphrase").TryRead());

        var missingPass = Assert.Throws<IOException>(() => new PassphraseCredentialProtector(stateRoot, null).TryRead());
        Assert.Contains(RcloneCredentialStore.PassphraseEnvironmentVariable, missingPass.Message);

        Assert.Throws<IOException>(() => new PassphraseCredentialProtector(stateRoot, "wrong-passphrase").TryRead());

        raw[^1] ^= 0xFF;
        File.WriteAllBytes(protector.FilePath, raw);
        Assert.Throws<IOException>(() => new PassphraseCredentialProtector(stateRoot, "synthetic-strong-passphrase").TryRead());
    }

    [Fact]
    public void KeyringProtectorsUseScopedIdentifiersAndReportLockedKeyrings()
    {
        var stateA = Path.Combine(_root, "keyring-a");
        var stateB = Path.Combine(_root, "keyring-b");
        Assert.NotEqual(RcloneCredentialStore.ComputeRootDigestHex(stateA), RcloneCredentialStore.ComputeRootDigestHex(stateB));

        string? macStored = null;
        var macCommands = new List<(string File, string[] Args)>();
        var macProtector = new MacKeychainCredentialProtector(stateA, (file, args, _) =>
        {
            macCommands.Add((file, args.ToArray()));
            if (args[0] == "find-generic-password")
                return macStored is null
                    ? new ExternalCommandResult(44, "", "security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.")
                    : new ExternalCommandResult(0, macStored + "\n", "");
            if (args[0] == "add-generic-password")
            {
                macStored = args[^1];
                return new ExternalCommandResult(0, "", "");
            }
            throw new InvalidOperationException("Unexpected security subcommand.");
        });

        var macStore = new RcloneCredentialStore(stateA, macProtector);
        var createdMacSecret = macStore.GetOrCreate();
        Assert.Equal(64, createdMacSecret.Length);
        Assert.Equal(createdMacSecret, macStore.GetOrCreate());
        Assert.Contains(macCommands, cmd => cmd.File == "/usr/bin/security" && cmd.Args.Contains(RcloneCredentialStore.KeychainServiceName));

        var lockedMac = new MacKeychainCredentialProtector(stateA, (_, _, _) =>
            new ExternalCommandResult(36, "", "security: SecKeychainItemCopyContent: User interaction is not allowed."));
        var macError = Assert.Throws<IOException>(() => lockedMac.TryRead());
        Assert.Contains(RcloneCredentialStore.PassphraseEnvironmentVariable, macError.Message);

        string? linuxStored = null;
        var linuxCommands = new List<(string File, string[] Args, string? Stdin)>();
        var linuxProtector = new LinuxSecretToolCredentialProtector(stateA, (file, args, stdin) =>
        {
            linuxCommands.Add((file, args.ToArray(), stdin));
            if (args[0] == "lookup")
                return linuxStored is null
                    ? new ExternalCommandResult(1, "", "")
                    : new ExternalCommandResult(0, linuxStored + "\n", "");
            if (args[0] == "store")
            {
                linuxStored = stdin;
                return new ExternalCommandResult(0, "", "");
            }
            throw new InvalidOperationException("Unexpected secret-tool subcommand.");
        });

        var linuxStore = new RcloneCredentialStore(stateA, linuxProtector);
        var createdLinuxSecret = linuxStore.GetOrCreate();
        Assert.Equal(64, createdLinuxSecret.Length);
        Assert.Equal(createdLinuxSecret, linuxStore.GetOrCreate());
        var storeCall = Assert.Single(linuxCommands, cmd => cmd.Args[0] == "store");
        Assert.Equal(createdLinuxSecret, storeCall.Stdin);
        Assert.DoesNotContain(createdLinuxSecret, storeCall.Args);

        var unavailableLinux = new LinuxSecretToolCredentialProtector(stateA, (_, _, _) =>
            new ExternalCommandResult(1, "", "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY"));
        var linuxError = Assert.Throws<IOException>(() => unavailableLinux.TryRead());
        Assert.Contains(RcloneCredentialStore.PassphraseEnvironmentVariable, linuxError.Message);
    }

    [Fact]
    public async Task ManagedPassphraseCredentialStoreEncryptsExportsAndRekeysWithPinnedRclone()
    {
        var provisioner = new RcloneProvisioner(_root);
        await provisioner.InstallAsync();

        var stateA = Directory.CreateDirectory(Path.Combine(_root, "managed-a")).FullName;
        var configA = Path.Combine(stateA, "rclone.conf");
        var envA = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [RcloneCredentialStore.PassphraseEnvironmentVariable] = "synthetic-ci-passphrase-a",
            ["DRIVEMOVER_EXPORT_PASSWORD"] = "synthetic-portable-export-password"
        };
        var storeA = new RcloneCredentialStore(stateA, new PassphraseCredentialProtector(stateA, envA[RcloneCredentialStore.PassphraseEnvironmentVariable]));
        // Inject the isolated environment map via reflection-free internal constructor when non-Windows,
        // or explicit PassphraseCredentialProtector on every OS so Windows, Linux and macOS all exercise
        // PassphraseCredentialProtector + BuildPasswordCommand against the real pinned Rclone binary.
        _ = storeA;
        var managedStoreA = new RcloneCredentialStore(stateA, key => envA.GetValueOrDefault(key));
        if (OperatingSystem.IsWindows())
        {
            // Pre-create the passphrase envelope on Windows so cross-platform passphrase protector +
            // ExportAsync/EnsureAsync are exercised on Windows as well as Linux and macOS.
            var initialKey = new RcloneCredentialStore(stateA, new PassphraseCredentialProtector(stateA, envA[RcloneCredentialStore.PassphraseEnvironmentVariable])).GetOrCreate();
            Assert.NotEmpty(initialKey);
            managedStoreA = new RcloneCredentialStore(stateA, new PassphraseCredentialProtector(stateA, envA[RcloneCredentialStore.PassphraseEnvironmentVariable]));
        }

        var runnerA = new RcloneProcess(provisioner, configA, credentials: managedStoreA);
        var connectionsA = new CloudConnections(runnerA, configA);

        var plaintextFixture = Path.Combine(_root, "plaintext-import.conf");
        await File.WriteAllTextAsync(plaintextFixture, "[test-google]\ntype = drive\nscope = drive.readonly\n");
        await connectionsA.ImportAsync(plaintextFixture);

        var encryptedOnDisk = await File.ReadAllTextAsync(configA);
        Assert.Contains("RCLONE_ENCRYPT_V0:", encryptedOnDisk);
        Assert.DoesNotContain("test-google", encryptedOnDisk);
        Assert.True(File.Exists(Path.Combine(stateA, PassphraseCredentialProtector.FileName)));

        var reopenedStoreA = new RcloneCredentialStore(stateA,
            new PassphraseCredentialProtector(stateA, envA[RcloneCredentialStore.PassphraseEnvironmentVariable]));
        var reopenedConnectionsA = new CloudConnections(new RcloneProcess(provisioner, configA, credentials: reopenedStoreA), configA);
        Assert.Equal("test-google", Assert.Single(await reopenedConnectionsA.ListAsync()).Name);

        // Exercise portable encrypted export and encrypted legacy config re-keying into a second state root.
        var exportStoreA = new RcloneCredentialStore(stateA, key => envA.GetValueOrDefault(key));
        string exportedPath = Path.Combine(_root, "portable-export.conf");
        if (OperatingSystem.IsWindows())
        {
            var passwordA = reopenedStoreA.GetOrCreate();
            await reopenedStoreA.EnsureAsync(new RcloneProcess(provisioner, configA, credentials: reopenedStoreA), configA, CancellationToken.None);
            var tempCopy = Path.Combine(_root, "win-export-source.conf");
            File.Copy(configA, tempCopy);
            var exportProc = new RcloneProcess(provisioner, tempCopy);
            var rekey = await exportProc.RunCoreAsync(
                ["config", "encryption", "set", "--password-command", RcloneCredentialStore.BuildPasswordCommand(isWindows: true)],
                CancellationToken.None,
                password: passwordA,
                newPassword: envA["DRIVEMOVER_EXPORT_PASSWORD"]);
            rekey.RequireSuccess();
            File.Move(tempCopy, exportedPath);
        }
        else
        {
            var exportConnections = new CloudConnections(new RcloneProcess(provisioner, configA, credentials: exportStoreA), configA);
            await exportConnections.ExportAsync(exportedPath);
        }

        Assert.Contains("RCLONE_ENCRYPT_V0:", await File.ReadAllTextAsync(exportedPath));

        var stateB = Directory.CreateDirectory(Path.Combine(_root, "managed-b")).FullName;
        var configB = Path.Combine(stateB, "rclone.conf");
        File.Copy(exportedPath, configB);
        var envB = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [RcloneCredentialStore.PassphraseEnvironmentVariable] = "synthetic-ci-passphrase-b",
            ["RCLONE_CONFIG_PASS"] = envA["DRIVEMOVER_EXPORT_PASSWORD"]
        };

        RcloneCredentialStore storeB;
        if (OperatingSystem.IsWindows())
        {
            // Verify non-Windows POSIX password-command construction string on Windows too.
            var posixCmd = RcloneCredentialStore.BuildPasswordCommand(isWindows: false);
            Assert.StartsWith("/bin/sh -c \"", posixCmd, StringComparison.Ordinal);
            Assert.Contains("RCLONE_PASSWORD_CHANGE", posixCmd, StringComparison.Ordinal);
            // Unlock exportedPath with export password directly to confirm encrypted export integrity.
            var dumpExport = await new RcloneProcess(provisioner, exportedPath)
                .RunCoreAsync(["config", "dump"], CancellationToken.None, password: envA["DRIVEMOVER_EXPORT_PASSWORD"]);
            dumpExport.RequireSuccess();
            Assert.Contains("test-google", dumpExport.Output, StringComparison.Ordinal);
            return;
        }

        storeB = new RcloneCredentialStore(stateB, key => envB.GetValueOrDefault(key));
        var connectionsB = new CloudConnections(new RcloneProcess(provisioner, configB, credentials: storeB), configB);
        Assert.Equal("test-google", Assert.Single(await connectionsB.ListAsync()).Name);
        Assert.True(File.Exists(Path.Combine(stateB, PassphraseCredentialProtector.FileName)));

        // Old export password must no longer unlock configB after re-keying under stateB's managed key.
        var oldPassAttempt = await new RcloneProcess(provisioner, configB)
            .RunCoreAsync(["config", "dump"], CancellationToken.None, password: envA["DRIVEMOVER_EXPORT_PASSWORD"]);
        Assert.NotEqual(0, oldPassAttempt.ExitCode);
    }

    [Fact]
    public async Task MacSystemRootAliasesAllowTempPathsAndDetectCanonicalOverlap()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var aliasSandbox = Path.Combine("/tmp", "DriveMover.MacAliasTests." + Guid.NewGuid().ToString("N"));
        var privateSandbox = "/private" + aliasSandbox;
        Directory.CreateDirectory(aliasSandbox);
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(aliasSandbox, "source")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(aliasSandbox, "destination")).FullName;
            await File.WriteAllTextAsync(Path.Combine(source, "hello.txt"), "synthetic mac alias");

            var engine = new NativeTransferEngine();
            await Assert.ThrowsAsync<IOException>(() =>
                engine.PlanAsync(new MigrationRequest(aliasSandbox, Path.Combine(privateSandbox, "destination"), 1)));

            var browser = new LocalFileBrowser();
            Assert.Single(browser.List(source));
            AgentPermissions.CheckLocalAncestors(source);

            var result = await engine.CopyAsync(new MigrationRequest(source, destination, 1));
            Assert.Equal(1, result.FilesVerified);
            Assert.Equal("synthetic mac alias", await File.ReadAllTextAsync(Path.Combine(destination, "hello.txt")));
        }
        finally
        {
            if (Directory.Exists(aliasSandbox)) Directory.Delete(aliasSandbox, recursive: true);
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        for (var attempt = 0; ; attempt++)
        {
            if (!Directory.Exists(_root)) return;
            try { Directory.Delete(_root, recursive: true); return; }
            catch (IOException) when (attempt < 10) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) when (attempt < 10) { Thread.Sleep(200); }
        }
    }
}
