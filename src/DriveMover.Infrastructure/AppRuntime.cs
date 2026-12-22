using System.Security.AccessControl;
using System.Security.Principal;
using DriveMover.Application;
using DriveMover.Engines.Cloud;
using DriveMover.Engines.Native;
using DriveMover.Engines.Rclone;

namespace DriveMover.Infrastructure;

public sealed class AppRuntime
{
    private readonly CloudPublisher _publisher;
    private readonly RcloneTransferEngine _rclone;
    private readonly NativeCloudTransferEngine _directCloud;
    private AgentStore? _agents;
    public AppRuntime(string? root = null, bool workerProcess = false)
    {
        Root = Path.GetFullPath(root ?? Environment.GetEnvironmentVariable("DRIVEMOVER_STATE_DIR") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveMover"));
        CreatePrivateDirectory(Root);
        var config = Path.Combine(Root, "rclone.conf");
        Provisioner = new(Root);
        OwnedProcesses = new(Path.Combine(Root, "worker-processes"), Provisioner.ExecutablePath);
        var runner = new RcloneProcess(Provisioner, config, workerProcess ? OwnedProcesses : null,
            new RcloneCredentialStore(Root));
        Connections = new(runner, config);
        _publisher = new CloudPublisher(runner, Connections, folderCachePath: () =>
        {
            try { return Settings.Load().PersistFolderMetadata ? Path.Combine(Root, "folder-metadata.json") : null; }
            catch (IOException) { return null; }
        });
        _rclone = new RcloneTransferEngine(runner, Connections, _publisher);
        CloudAuth = new CloudConnectionsAuthBridge(Connections);
        _directCloud = new NativeCloudTransferEngine(CloudAuth);
        Router = new([new NativeTransferEngine(), _rclone, _directCloud]);
    }

    public string Root { get; }
    public RcloneProvisioner Provisioner { get; }
    public CloudConnections Connections { get; }
    public CloudConnectionsAuthBridge CloudAuth { get; }
    public MigrationRouter Router { get; }
    public OwnedProcesses OwnedProcesses { get; }
    public WorkerClient Worker => new(Root);
    public SettingsStore Settings => new(Root);
    public LocalNotificationService Notifications => new(Root);
    public AgentStore Agents => _agents ??= new(Root);

    public async Task<AgentProfile> GrantAgentScopeAsync(Guid profileId, string path, bool read, bool write,
        CancellationToken cancellationToken = default)
    {
        path = AgentPermissions.Normalize(path);
        if (!DriveMover.Domain.RemoteLocation.IsRemote(path)) return Agents.Grant(profileId, new(path, read, write));
        var remote = DriveMover.Domain.RemoteLocation.Parse(path);
        if (remote.IsNativeCloud)
        {
            using var cloudLease = CloudAuth.AcquireLease();
            var cloudBinding = await _directCloud.Transport.GetAccountBindingAsync(remote.Name, cancellationToken);
            return Agents.Grant(profileId, new(path, read, write, cloudBinding, CloudAuth.Revision()));
        }
        using var lease = Connections.AcquireLease();
        var connection = await Connections.RequireAsync(remote.Name, cancellationToken);
        var binding = await _publisher.GetAccountBindingAsync(connection, cancellationToken);
        return Agents.Grant(profileId, new(path, read, write, binding, Connections.Revision()));
    }

    internal Task<DriveMover.Domain.MigrationPlan> PlanAgentBoundAsync(DriveMover.Domain.MigrationRequest request,
        string sourceBinding, string destinationBinding, CancellationToken token) =>
        Router.Select(request).Kind == DriveMover.Domain.EnginePreference.DirectCloud
            ? _directCloud.PlanBoundAsync(request, sourceBinding, destinationBinding, token)
            : _rclone.PlanBoundAsync(request, sourceBinding, destinationBinding, token);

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
