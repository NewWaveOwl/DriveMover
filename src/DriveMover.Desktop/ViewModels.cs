using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;

namespace DriveMover.Desktop;

public abstract class Bindable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public sealed class NavItem(string title) : Bindable
{
    public string Title { get; } = title;
    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set { _isActive = value; Notify(); }
    }
}

public sealed record DriveCard(StorageEndpoint Endpoint)
{
    public string Name => Endpoint.Name;
    public string Initials => Endpoint.Initials;
    public string Subtitle => Endpoint.ConnectionDescription;
    public string ShortSubtitle => Endpoint.IsMountedCloud ? "Mounted drive" : "Local folder";
    public string Path => Endpoint.Path;
    public IBrush Accent => Brush.Parse(Endpoint.Provider switch
    {
        "Yandex" => "#F54007", "Google" => "#1B8FEF", "Microsoft" => "#C3F531",
        "Dropbox" => "#1B8FEF", _ => "#E2E8BD"
    });
}

public sealed class JobViewModel(MigrationRequest request, string sourceName, string destinationName) : Bindable
{
    public MigrationRequest Request { get; } = request;
    public string SourceName { get; } = sourceName;
    public string DestinationName { get; } = destinationName;
    public string MigrationName => $"{SourceName} → {DestinationName}";
    public string Engine => Request.Engine == EnginePreference.Automatic ? "Native" : Request.Engine.ToString();
    public MigrationPlan? ReviewedPlan { get; init; }
    public MigrationResult? Result { get; set; }
    public bool CleanupComplete { get; set; }
    public bool CanCleanup => !CleanupComplete && Request.Action == MigrationAction.MoveAfterVerification &&
        Result is { FilesVerified: > 0, VerifiedItems: not null };

    public MigrationProgress Progress { get; private set; } = new(MigrationPhase.Scanning, 0, 0, 0, 0);
    public double BytesPerSecond { get; private set; }
    public string Status { get; private set; } = "Queued";
    public bool IsFailed => Status == "Failed";
    public string? Error { get; private set; }
    public string Amount => $"{FormatBytes(Progress.TransferredBytes)} / {FormatBytes(Progress.TotalBytes)}";
    public string Percent => $"{Progress.Percent:F1}%";
    public string Speed => BytesPerSecond > 0 ? $"{BytesPerSecond / 1048576:F1} MiB/s" : "—";
    public string Action => Status is "Running" or "Scanning" or "Verifying" ? "Pause" : Status == "Paused" ? "Resume" : "Details";
    public string FileCount => $"{Progress.VerifiedFiles:N0} / {Progress.TotalFiles:N0} files";
    public string Estimate => BytesPerSecond <= 0 || Progress.TotalBytes <= Progress.TransferredBytes ? "—"
        : TimeSpan.FromSeconds((Progress.TotalBytes - Progress.TransferredBytes) / BytesPerSecond).ToString(@"d\.hh\:mm", CultureInfo.InvariantCulture) + " estimated";

    public void Update(MigrationProgress value, double rate)
    {
        Progress = value; BytesPerSecond = Math.Max(0, rate);
        Status = value.Phase switch
        {
            MigrationPhase.Scanning => "Scanning",
            MigrationPhase.Copying => "Running",
            MigrationPhase.Verifying => "Verifying",
            MigrationPhase.Completed => "Verified",
            MigrationPhase.Paused => "Paused",
            _ => "Failed"
        };
        Notify(string.Empty);
    }

    public void SetStatus(string status, string? error = null)
    {
        Status = status; Error = error;
        if (status is "Paused" or "Failed" or "Verified") BytesPerSecond = 0;
        Notify(string.Empty);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes >= 1_000_000_000) return $"{bytes / 1e9:F1} GB";
        if (bytes >= 1_000_000) return $"{bytes / 1e6:F1} MB";
        if (bytes >= 1_000) return $"{bytes / 1e3:F1} KB";
        return $"{bytes:N0} B";
    }
}

public sealed class MainViewModel : Bindable
{
    private readonly IStorageDiscovery _discovery = new LocalStorageDiscovery();
    private readonly NativeTransferEngine _native = new();
    private readonly MigrationRouter _router;
    private CancellationTokenSource? _transferCancellation;
    private JobViewModel? _current;
    private string _page = "Dashboard";
    private string _notice = "Local session · Ready";
    private bool _busy;

    public MainViewModel()
    {
        _router = new MigrationRouter([_native]);
        SourceExplorer.PropertyChanged += (_, _) => Notify(nameof(CanReviewSelection));
        DestinationExplorer.PropertyChanged += (_, _) => Notify(nameof(CanReviewSelection));
        foreach (var name in new[] { "Dashboard", "Connections", "New migration", "File explorer", "Active transfers", "History", "Settings" })
            Navigation.Add(new NavItem(name) { IsActive = name == _page });
        if (Program.IsPreview) PopulatePreview();
        else RefreshDrives();
    }

    public ObservableCollection<NavItem> Navigation { get; } = [];
    public ObservableCollection<DriveCard> Drives { get; } = [];
    public IReadOnlyList<DriveCard> DashboardDrives => Drives.Take(2).ToArray();
    public ObservableCollection<JobViewModel> Jobs { get; } = [];
    public ExplorerPaneViewModel SourceExplorer { get; } = new("Source", false);
    public ExplorerPaneViewModel DestinationExplorer { get; } = new("Destination", true);
    public MigrationRouter Router => _router;
    public bool CanReviewSelection => !Preview && CanStart && SourceExplorer.HasFolder &&
        DestinationExplorer.HasFolder && !SourceExplorer.IsLoading && !DestinationExplorer.IsLoading &&
        SourceExplorer.SelectedRelativePaths.Count > 0;
    public bool Preview => Program.IsPreview;
    public string Page => _page;
    public bool ShowDashboard => Page is "Dashboard" or "Active transfers" or "History";
    public bool ShowConnections => Page == "Connections";
    public bool ShowExplorer => Page == "File explorer";
    public bool ShowSettings => Page == "Settings";
    public bool CanStart => !_busy;
    public bool IsBusy => _busy;
    public string Notice { get => _notice; private set { _notice = value; Notify(); } }
    public string FooterState => Preview ? "Design preview · Sample data" : "Local transfer session";
    public int DefaultBufferMiB { get; set; } = 64;
    public int DefaultParallelTransfers { get; set; } = 1;
    public int DefaultMemoryBudgetMiB { get; set; } = 256;
    public bool DefaultZeroCopies { get; set; }
    public EnginePreference DefaultEngine { get; set; } = EnginePreference.Automatic;
    public int[] BufferChoices { get; } = [16, 32, 64, 128, 256];
    public int[] ParallelChoices { get; } = [1, 2, 4, 8, 16];
    public int[] BudgetChoices { get; } = [64, 128, 256, 512, 1024, 2048, 4096];
    public EnginePreference[] EngineChoices { get; } = Enum.GetValues<EnginePreference>();

    public IReadOnlyList<JobViewModel> DisplayJobs => Page == "Active transfers"
        ? Jobs.Where(j => j.Status is "Running" or "Scanning" or "Verifying" or "Paused" or "Queued").ToArray()
        : Page == "History" ? Jobs.Where(j => j.Status is "Verified" or "Failed").ToArray() : Jobs.ToArray();
    public bool HasJobs => DisplayJobs.Count > 0;
    public string QueueHeading => Page == "History" ? "Migration history" : "Recent migrations";
    public string ActiveCount => Jobs.Count(j => j.Status is "Running" or "Scanning" or "Verifying" or "Paused" or "Queued").ToString("D2");
    public string ActiveSummary => $"{Jobs.Count(j => j.Status is "Running" or "Scanning" or "Verifying")} running · {Jobs.Count(j => j.Status == "Queued")} queued";
    public string TransferAmount => _current is null ? "0 B" : JobViewModel.FormatBytes(_current.Progress.ActualBytesCopied ?? _current.Progress.TransferredBytes);
    public string TransferTotal => _current is null ? "Awaiting a migration" : $"of {JobViewModel.FormatBytes(_current.Progress.TotalBytes)} estimated";
    public string CurrentSpeed => _current?.Speed ?? "—";
    public string VerifiedFiles => Jobs.Sum(j => j.Progress.VerifiedFiles).ToString("N0");
    public string ConnectionsSummary => $"{Drives.Count} detected";
    public string SourceName => _current?.SourceName ?? Drives.FirstOrDefault()?.Name ?? "Choose source";
    public string DestinationName => _current?.DestinationName ?? Drives.Skip(1).FirstOrDefault()?.Name ?? "Choose destination";
    public string SourceInitials => Drives.FirstOrDefault(d => d.Name == SourceName)?.Initials ?? "S";
    public string DestinationInitials => Drives.FirstOrDefault(d => d.Name == DestinationName)?.Initials ?? "D";
    public string SourceCaption => Preview ? "Source · API" : _current is null ? "Available source" : "Source · filesystem";
    public string DestinationCaption => Preview ? "Destination · cloud" : _current is null ? "Available destination" : "Destination · filesystem";
    public string MigrationStatus => _current?.Status ?? "Idle";
    public bool CurrentFailed => _current?.IsFailed == true;
    public string ProgressAmount => _current?.Amount ?? "0 B / 0 B";
    public double ProgressPercent => _current?.Progress.Percent ?? 0;
    public string ProgressLabel => _current?.Percent ?? "0.0%";
    public string TransferEstimate => _current is null ? "Select a source and destination to start" : $"{_current.Speed} · {_current.Estimate}";
    public string FileCount => _current?.FileCount ?? "0 / 0 files";
    public string EngineSummary => _current is null ? "Automatic engine · 64 MiB buffer" : $"{_current.Engine} · {_current.Request.BufferMiB} MiB buffer";
    public string ZeroSummary => _current?.Request.ZeroLocalFileCopies == true ? "Zero Local File Copies: ON" : "Zero Local File Copies: OFF";
    public string ActionLabel => _current is null ? "Start migration" : _current.Action;
    public string StorageHeading => Preview ? "Storage check passed" : "Detected drives";
    public string StorageDescription => Preview ? "Sample destination has enough free space." : "Cloud clients may cache mounted drive files.";
    public bool HasConnections => Drives.Count > 0;

    public void Navigate(string page)
    {
        if (!Navigation.Any(n => n.Title == page)) return;
        _page = page;
        foreach (var n in Navigation) n.IsActive = n.Title == page;
        Notify(string.Empty);
    }

    public void RefreshDrives()
    {
        if (Preview) return;
        var existing = Drives.Where(d => d.Endpoint.Provider == "Manual").ToArray();
        Drives.Clear();
        foreach (var endpoint in _discovery.Discover()) Drives.Add(new DriveCard(endpoint));
        foreach (var drive in existing)
            if (!Drives.Any(d => d.Path == drive.Path)) Drives.Add(drive);
        Notice = $"Local session · {Drives.Count} drives detected";
        Notify(string.Empty);
    }

    public void AddFolder(string path)
    {
        if (Preview) return;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Drives.Any(d => string.Equals(d.Path, full, comparison))) return;
        var name = Path.GetFileName(full);
        var mounted = Drives.Any(d => d.Endpoint.IsMountedCloud &&
            full.StartsWith(Path.EndsInDirectorySeparator(d.Path) ? d.Path : d.Path + Path.DirectorySeparatorChar, comparison));
        Drives.Add(new DriveCard(new StorageEndpoint(string.IsNullOrWhiteSpace(name) ? full : name,
            full, "Manual", "LP", mounted)));
        Notice = "Local folder added";
        Notify(string.Empty);
    }

    public async Task BrowseAsync(string path)
    {
        if (Preview) return;
        Navigate("File explorer");
        await SourceExplorer.OpenAsync(path);
    }

    public MigrationRequest SetupDefaults(bool fromExplorer = false) =>
        new(fromExplorer ? SourceExplorer.CurrentPath ?? "" : "", fromExplorer ? DestinationExplorer.CurrentPath ?? "" : "",
            DefaultBufferMiB, DefaultZeroCopies, DefaultEngine, ParallelTransfers: DefaultParallelTransfers,
            MemoryBudgetMiB: DefaultMemoryBudgetMiB,
            SelectedRelativePaths: fromExplorer ? SourceExplorer.SelectedRelativePaths : null);

    public async Task StartAsync(MigrationPlan plan)
    {
        if (Preview || !CanStart) return;
        var request = plan.Request;
        try { _router.Select(request); }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            Notice = ex.Message;
            return;
        }
        var source = NameFor(request.SourcePath);
        var destination = NameFor(request.DestinationPath);
        var job = new JobViewModel(request, source, destination) { ReviewedPlan = plan };
        Jobs.Insert(0, job);
        _current = job;
        Navigate("Dashboard");
        await RunAsync(job);
    }

    public async Task ExecuteJobActionAsync(JobViewModel? job)
    {
        if (Preview || job is null) return;
        if (_busy && !ReferenceEquals(_current, job))
        {
            Notice = "Another migration is currently running.";
            return;
        }
        _current = job;
        if (_busy && job.Status is ("Running" or "Scanning" or "Verifying"))
        {
            Notice = "Pausing at a safe file boundary…";
            _transferCancellation?.Cancel();
        }
        else if (!_busy && job.Status == "Paused")
            await RunAsync(job);
        else
            Notice = job.Error ?? $"{job.MigrationName} — {job.Status}";
        Notify(string.Empty);
    }

    public Task ExecuteCurrentActionAsync() => ExecuteJobActionAsync(_current);
    public JobViewModel? CurrentJob => _current;

    public string DescribeCurrent() => _current is null ? "Create a migration to see details." :
        DescribeJob(_current);

    public static string DescribeJob(JobViewModel job) =>
        $"{job.MigrationName}\nEngine: {job.Engine}\nStatus: {job.Status}\nAmount: {job.Amount}\nVerified: {job.FileCount}\n" +
        "Native verification establishes filesystem equality. Cloud-provider upload requires independent confirmation.\n" + job.Error;

    private async Task RunAsync(JobViewModel job)
    {
        _busy = true;
        _transferCancellation = new CancellationTokenSource();
        job.Update(new MigrationProgress(MigrationPhase.Scanning, 0, 0, 0, 0), 0);
        Notice = "Native filesystem copy · Originals preserved";
        Notify(string.Empty);
        var clock = Stopwatch.StartNew();
        long lastBytes = 0;
        var lastTime = TimeSpan.Zero;
        var lastRate = 0d;
        var reporter = new Progress<MigrationProgress>(snapshot =>
        {
            if (!ReferenceEquals(_current, job) || !_busy) return;
            var elapsed = clock.Elapsed - lastTime;
            if (elapsed.TotalSeconds >= 0.2)
            {
                var actual = snapshot.ActualBytesCopied ?? snapshot.TransferredBytes;
                lastRate = Math.Max(0, (actual - lastBytes) / elapsed.TotalSeconds);
                lastTime = clock.Elapsed;
                lastBytes = actual;
            }
            job.Update(snapshot, snapshot.Phase == MigrationPhase.Completed ? 0 : lastRate);
            Notify(string.Empty);
        });
        try
        {
            var result = job.ReviewedPlan is { } plan
                ? await _router.ExecutePlanAsync(plan, reporter, _transferCancellation.Token)
                : await _router.CopyAsync(job.Request, reporter, _transferCancellation.Token);
            job.Result = result;
            job.Update(new MigrationProgress(MigrationPhase.Completed, result.BytesVerified,
                result.BytesVerified, result.FilesVerified, result.FilesVerified, ActualBytesCopied: result.BytesCopied), 0);
            Notice = "Filesystem copy verified · Cloud upload requires confirmation · Source files preserved";
        }
        catch (OperationCanceledException)
        {
            job.SetStatus("Paused");
            Notice = "Paused · Resume verifies identical destination files before skipping them";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            job.SetStatus("Failed", ex.Message);
            Notice = ex.Message;
        }
        finally
        {
            _transferCancellation.Dispose();
            _transferCancellation = null;
            _busy = false;
            Notify(string.Empty);
        }
    }

    public async Task<CleanupResult?> CleanupAsync(JobViewModel job, string confirmation, bool confirmed)
    {
        if (Preview || _busy || !job.CanCleanup || job.Result is null) return null;
        _busy = true;
        Notify(string.Empty);
        try
        {
            var result = await _native.CleanupAsync(job.Result, confirmation, confirmed);
            job.CleanupComplete = result.Issues.Count == 0;
            Notice = $"Cleanup: {result.DeletedFiles} removed, {result.AlreadyAbsentFiles} already absent, {result.Issues.Count} issues";
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            Notice = ex.Message;
            return new CleanupResult(0, 0, [new PlanIssue(job.Request.SourcePath, ex.Message)]);
        }
        finally
        {
            _busy = false;
            Notify(string.Empty);
        }
    }

    private string NameFor(string path)
    {
        var drive = Drives.FirstOrDefault(d => path.Equals(d.Path, StringComparison.OrdinalIgnoreCase));
        var fileName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return drive?.Name ?? (string.IsNullOrWhiteSpace(fileName) ? path : fileName);
    }

    private void PopulatePreview()
    {
        Drives.Add(new DriveCard(new StorageEndpoint("Yandex Disk", "Source sample", "Yandex", "YD", true)));
        Drives.Add(new DriveCard(new StorageEndpoint("Google Drive", "Destination sample", "Google", "GD", true)));
        var active = new JobViewModel(new MigrationRequest("sample-source", "sample-destination", 64, true, EnginePreference.Rclone),
            "Yandex Disk", "Google Drive");
        active.Update(new MigrationProgress(MigrationPhase.Copying, 829_400_000_000, 326_400_000_000, 20442, 8416), 6.4 * 1048576);
        var queued = new JobViewModel(new MigrationRequest("sample-source", "sample-destination"),
            "OneDrive", "Local archive");
        queued.Update(new MigrationProgress(MigrationPhase.Scanning, 18_200_000_000, 0, 300, 0), 0);
        queued.SetStatus("Queued");
        var completed = new JobViewModel(new MigrationRequest("sample-source", "sample-destination"),
            "Downloads", "Google Drive");
        completed.Update(new MigrationProgress(MigrationPhase.Completed, 42_600_000_000, 42_600_000_000, 271, 271), 0);
        Jobs.Add(active); Jobs.Add(queued); Jobs.Add(completed); _current = active;
        SourceExplorer.SetPreview("Yandex Disk (sample)", ("Documents", true, null), ("Photos", true, null),
            ("Project files", true, null), ("Notes.txt", false, 18000));
        DestinationExplorer.SetPreview("Google Drive / YANDEX (sample)", ("Backups", true, null), ("Report.pdf", false, 2600000));
        Notice = "Sample data · no cloud calls or file transfers in preview";
        Notify(string.Empty);
    }
}
