using System.Security.AccessControl;
using System.Security.Principal;
using DriveMover.Application;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;

namespace DriveMover.Infrastructure;

public sealed class AppRuntime
{
    public AppRuntime(string? root = null, bool workerProcess = false)
    {
        Root = Path.GetFullPath(root ?? Environment.GetEnvironmentVariable("DRIVEMOVER_STATE_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveMover"));
        CreatePrivateDirectory(Root);
        var config = Path.Combine(Root, "rclone.conf");
        Provisioner = new(Root);
        OwnedProcesses = new(Path.Combine(Root, "worker-processes"), Provisioner.ExecutablePath);
        var runner = new RcloneProcess(Provisioner, config, workerProcess ? OwnedProcesses : null,
            OperatingSystem.IsWindows() ? new RcloneCredentialStore(Root) : null);
        Connections = new(runner, config);
        Router = new([new NativeTransferEngine(), new RcloneTransferEngine(runner, Connections, new CloudPublisher(runner, Connections))]);
    }

    public string Root { get; }
    public RcloneProvisioner Provisioner { get; }
    public CloudConnections Connections { get; }
    public MigrationRouter Router { get; }
    public OwnedProcesses OwnedProcesses { get; }
    public WorkerClient Worker => new(Root);
    public SettingsStore Settings => new(Root);

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("Current user is unavailable.");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var directory = new DirectoryInfo(path);
            if (!directory.Exists) directory.Create(security);
            else directory.SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
