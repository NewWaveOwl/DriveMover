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
using Avalonia.Threading;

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
    public string ShortSubtitle => Endpoint.IsDirectCloud ? "Direct cloud" : Endpoint.IsMountedCloud ? "Mounted drive" : "Local folder";
    public string Path => Endpoint.Path;
    public IBrush Accent => Brush.Parse(Endpoint.Provider switch
    {
        "Yandex" => "#F54007", "Google" => "#1B8FEF", "Microsoft" => "#C3F531",
        "Dropbox" => "#1B8FEF", _ => "#E2E8BD"
    });
}

public sealed class JobViewModel(MigrationRequest request, string sourceName, string destinationName) : Bindable
{
    public Guid Id { get; init; }
    public MigrationRequest Request { get; internal set; } = request;
    public string SourceName { get; } = sourceName;
    public string DestinationName { get; } = destinationName;
    public string? AgentName { get; set; }
    public string MigrationName => $"{SourceName} → {DestinationName}" + (AgentName is null ? "" : $" · Agent: {AgentName}");
    public string Engine => Request.Engine == EnginePreference.Automatic
        ? (RemoteLocation.IsCloud(Request.SourcePath) ? "DirectCloud" : RemoteLocation.IsRemote(Request.SourcePath) ? "Rclone" : "Native")
        : Request.Engine.ToString();
    public VerificationSummary? Result { get; set; }
    public IReadOnlyList<PlanIssue> VerificationIssues { get; set; } = [];
    public string? ReviewedPlanSummary { get; set; }
    public bool CleanupComplete { get; set; }
    public bool VerifyOnly { get; set; }
    public bool CanCleanup => Status == "Verified" && !CleanupComplete && Request.Action == MigrationAction.MoveAfterVerification &&
        Result is { FilesVerified: > 0, ReceiptCount: > 0 };

    public MigrationProgress Progress { get; private set; } = new(MigrationPhase.Scanning, 0, 0, 0, 0);
    public double BytesPerSecond { get; private set; }
    public string Status { get; private set; } = "Queued";
    public bool IsFailed => Status == "Failed";
    public string? Error { get; private set; }
    public string Amount => $"{FormatBytes(Progress.TransferredBytes)} / {FormatBytes(Progress.TotalBytes)}";
    public string Percent => $"{Progress.Percent:F1}%";
    public bool InspectionActive => Status is "Scanning" or "Verifying" || Status == "Running" && Progress.Inspection is not null;
    private readonly InspectionRateTracker _inspectionRateTracker = new();
    private double? _localInspectionRate;
    private int? _reviewedSourceEntries, _reviewedDestinationEntries, _projectedDestinationEntries;
    private MigrationInspectionProgress? DisplayInspection => Progress.Inspection is { EstimatedTotal: null } inspection
        ? inspection with { EstimatedTotal = inspection.Stage switch
        {
            MigrationInspectionStage.ListingSource => _reviewedSourceEntries,
            MigrationInspectionStage.ListingDestination when Progress.Phase == MigrationPhase.Verifying => _projectedDestinationEntries,
            MigrationInspectionStage.ListingDestination => _reviewedDestinationEntries,
            _ => null
        } }
        : Progress.Inspection;
    public bool ProgressIndeterminate => InspectionActive && DisplayInspection?.DisplayTotal is null;
    public double DisplayProgressPercent
    {
        get
        {
            if (!InspectionActive) return Progress.Percent;
            if (DisplayInspection is not { DisplayTotal: int total } inspection) return 0;
            return total == 0 ? 100 : Math.Clamp(100d * inspection.Processed / total, 0, inspection.Total is null ? 99.9 : 100);
        }
    }
    public string DisplayProgressLabel => ProgressIndeterminate ? Status == "Verifying" ? "Verifying…" : "Scanning…" :
        InspectionActive && DisplayInspection is { Total: null, DisplayTotal: not null } ? $"≈ {DisplayProgressPercent:F1}%" : $"{DisplayProgressPercent:F1}%";
    public string InspectionLabel => Progress.Inspection?.Stage switch
    {
        MigrationInspectionStage.ListingSource => "Scanning source…",
        MigrationInspectionStage.ListingDestination => "Scanning destination…",
        MigrationInspectionStage.CheckingEntries => "Checking files and folders…",
        MigrationInspectionStage.PreparingFolders => "Preparing destination folders…",
        MigrationInspectionStage.VerifyingFiles => "Checking file hashes…",
        MigrationInspectionStage.VerifyingFolders => "Checking destination folders…",
        _ => Status == "Verifying" ? "Verifying destination…" : "Checking files…"
    };
    public string ProgressCount
    {
        get
        {
            if (!InspectionActive) return FileCount;
            if (DisplayInspection is not { } inspection) return "Checking metadata…";
            if (inspection.DisplayTotal is not int total) return $"{inspection.Processed:N0} entries listed";
            var unit = inspection.Stage switch
            {
                MigrationInspectionStage.PreparingFolders or MigrationInspectionStage.VerifyingFolders => "folders",
                MigrationInspectionStage.VerifyingFiles => "files",
                _ => "entries"
            };
            return $"{inspection.Processed:N0} / {(inspection.Total is null ? "≈ " : "")}{total:N0} {unit}";
        }
    }
    public bool InspectionTimingVisible => InspectionActive && Progress.Inspection is not null;
    public string InspectionTimingText
    {
        get
        {
            if (!InspectionTimingVisible) return "";
            var inspection = DisplayInspection!;
            var rate = Telemetry?.InspectionEntriesPerSecond ?? _localInspectionRate;
            if (rate is not > 0) return "Estimating inspection speed…";
            var unit = inspection.Stage switch
            {
                MigrationInspectionStage.PreparingFolders or MigrationInspectionStage.VerifyingFolders => "folders",
                MigrationInspectionStage.VerifyingFiles => "files",
                _ => "entries"
            };
            var speed = $"{rate.Value:N1} {unit}/s";
            var remaining = InspectionRateTracker.RemainingSeconds(inspection, rate);
            if (remaining is > 0 and < 315360000)
                return $"{speed} · about {FormatDuration(TimeSpan.FromSeconds(Math.Ceiling(remaining.Value)))} remaining";
            return inspection.DisplayTotal is null ? $"{speed} · total unknown" : speed;
        }
    }
    private static string FormatDuration(TimeSpan time) => time.TotalDays >= 1 ? $"{(int)time.TotalDays}d {time.Hours}h" :
        time.TotalHours >= 1 ? $"{(int)time.TotalHours}h {time.Minutes}m" : time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds}s" : $"{time.Seconds}s";

    public void SetReviewedListingEstimates(MigrationPlan plan)
    {
        _reviewedSourceEntries = plan.ReviewedSourceEntries;
        _reviewedDestinationEntries = plan.DestinationListingEntries;
        _projectedDestinationEntries = plan.ProjectedDestinationListingEntries;
        Notify(string.Empty);
    }
    public static string FormatSpeed(double bytes) => bytes switch
    {
        >= 1048576 => $"{bytes / 1048576:F2} MiB/s",
        >= 1024 => $"{bytes / 1024:F1} KiB/s",
        > 0 => $"{Math.Max(1, bytes):F0} B/s",
        _ => "—"
    };
    public string Speed => FormatSpeed(BytesPerSecond);
    public bool CanPause => Status is "Running" or "Scanning" or "Verifying" or "Retrying" or "Queued";
    public bool CanResume => Status is "Paused" or "Blocked" or "Stopped" or "Failed" or "Unverified";
    public bool CanStop => CanPause || Status is "Pausing" or "Paused" or "Blocked";
    public bool CanAct => Status is not ("Pausing" or "Stopping");
    public bool HasTransferAction => CanPause || CanResume || !CanAct;
    public string Action => Status is "Pausing" or "Stopping" ? Status + "…" :
        CanPause ? "Pause" : CanResume ? (VerifyOnly ? "Retry copy" :
            Status == "Stopped" || Status == "Failed" || Status == "Unverified" ? "Retry" : "Resume") : "Details";
    public JobTelemetry? Telemetry { get; set; }
    public string Metrics => $"Sent {FormatBytes(Telemetry?.SentBytes ?? Progress.SentBytes ?? 0)} · Verified {FormatBytes(Telemetry?.VerifiedBytes ?? Progress.VerifiedBytes ?? 0)} · {Telemetry?.ErrorCount ?? 0} errors · {Telemetry?.RetryCount ?? 0} retries · {Telemetry?.ThrottleWaits ?? 0} pacing waits" +
        (Telemetry is { } sample && (sample.FilesPerSecond > 0 || sample.ApiWaitSeconds > 0)
            ? $" · {sample.FilesPerSecond:F2} files/s · {sample.ApiWaitSeconds:N1}s API wait (summed)" : "") +
        (Progress.SourceStorageRestricted ? " · Yandex storage restriction · using Rclone" : "");
    public string RetryTime => Telemetry?.RetryAt is { } time ? $"Retry at {time.ToLocalTime():T}" : "";
    public string FileCount => $"{Progress.VerifiedFiles:N0} / {Progress.TotalFiles:N0} files";
    public string Estimate => Telemetry?.EtaSeconds is > 0 and < 315360000
        ? TimeSpan.FromSeconds(Telemetry.EtaSeconds.Value).ToString(@"d\.hh\:mm\:ss", CultureInfo.InvariantCulture) + " estimated" : "—";

    public void Update(MigrationProgress value, double rate, JobState state = JobState.Running, string? error = null)
    {
        Progress = value;
        Error = error;
        Status = state != JobState.Running ? state.ToString() : value.Phase switch
        {
            MigrationPhase.Scanning => "Scanning",
            MigrationPhase.Copying => "Running",
            MigrationPhase.Verifying => "Verifying",
            MigrationPhase.Completed => "Verified",
            MigrationPhase.Paused => "Paused",
            MigrationPhase.Retrying => "Retrying",
            MigrationPhase.Unverified => "Unverified",
            MigrationPhase.Blocked => "Blocked",
            _ => "Failed"
        };
        BytesPerSecond = Status is "Paused" or "Failed" or "Verified" ? 0 : Math.Max(0, rate);
        var sampleTime = Telemetry is { } telemetry ? TimeSpan.FromTicks(telemetry.At.UtcTicks) : Stopwatch.GetElapsedTime(0);
        _localInspectionRate = _inspectionRateTracker.Observe(value.Phase, InspectionActive ? value.Inspection : null,
            Telemetry?.Attempt ?? 0, sampleTime);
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
    private readonly AppRuntime? _runtime;
    private bool _refreshing;
    private long? _historyCursor;
    private bool _olderLoaded;
    private Guid? _lastActiveId;
    private readonly HashSet<Guid> _loadedLegacyInspectionEstimates = [];
    private readonly DispatcherTimer? _timer;
    private JobViewModel? _current;
    private string _page = "Dashboard";
    private string _notice = "Local session · Ready";
    private bool _busy;
    private bool _cleanupBusy;

    public MainViewModel() : this(Program.IsPreview) { }

    internal MainViewModel(bool preview)
    {
        Preview = preview;
        _runtime = Preview ? null : new AppRuntime();
        _router = _runtime?.Router ?? new MigrationRouter([_native]);
        if (_runtime is not null)
        {
            try
            {
                var saved = _runtime.Settings.Load();
                ApplyLoadedSettings(saved);
                NeedsModeChoice = !saved.ModeSelected;
            }
            catch (IOException ex) { Notice = ex.Message; }
        }
        SourceExplorer.PropertyChanged += (_, _) => Notify(nameof(CanReviewSelection));
        DestinationExplorer.PropertyChanged += (_, _) => Notify(nameof(CanReviewSelection));
        foreach (var name in new[] { "Dashboard", "Connections", "New migration", "File explorer", "Active transfers", "History", "Settings" })
            Navigation.Add(new NavItem(name) { IsActive = name == _page });
        if (Preview) PopulatePreview();
        else
        {
            RefreshDrives();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += async (_, _) => await RefreshJobsAsync();
            _timer.Start();
            _ = RefreshJobsAsync();
            _ = RefreshConnectionsAsync();
        }
    }

    public ObservableCollection<NavItem> Navigation { get; } = [];
    public ObservableCollection<DriveCard> Drives { get; } = [];
    public IReadOnlyList<DriveCard> DashboardDrives => Drives.Take(2).ToArray();
    public ObservableCollection<JobViewModel> Jobs { get; } = [];
    public ExplorerPaneViewModel SourceExplorer { get; } = new("Source", false);
    public ExplorerPaneViewModel DestinationExplorer { get; } = new("Destination", true);
    public MigrationRouter Router => _router;
    public AppRuntime Runtime => _runtime ?? throw new InvalidOperationException("Preview mode has no runtime.");
    public bool CanReviewSelection => !Preview && CanStart && SourceExplorer.HasFolder &&
        DestinationExplorer.HasFolder && !SourceExplorer.IsLoading && !DestinationExplorer.IsLoading &&
        SourceExplorer.SelectedRelativePaths.Count > 0;
    public bool Preview { get; }
    public string Page => _page;
    public bool ShowDashboard => Page is "Dashboard" or "Active transfers" or "History";
    public bool ShowConnections => Page == "Connections";
    public bool ShowExplorer => Page == "File explorer";
    public bool ShowSettings => Page == "Settings";
    public bool CanStart => !_cleanupBusy;
    public bool IsBusy => _busy || _cleanupBusy;
    public string Notice { get => _notice; private set { _notice = value; Notify(); } }
    public string FooterState => Preview ? "Design preview · Sample data" : "Local transfer session";
    public int DefaultBufferMiB { get; set; } = 64;
    public int DefaultParallelTransfers { get; set; } = 1;
    public int DefaultMemoryBudgetMiB { get; set; } = 256;
    public bool DefaultZeroCopies { get; set; }
    public EnginePreference DefaultEngine { get; set; } = EnginePreference.Automatic;
    public int DefaultBandwidth { get; set; }
    public int DefaultApiRate { get; set; }
    public bool PersistFolderMetadata { get; set; }
    public bool NotifyOnCompletion { get; set; }
    public bool NotifyOnFailure { get; set; }
    public bool EnableDiskStaging { get; set; }
    public string? DefaultStagingDirectory { get; set; }
    public int DefaultStagingBudgetMiB { get; set; }

    public void ReloadSavedPreferences()
    {
        if (Preview || _runtime is null) return;
        try
        {
            ApplyLoadedSettings(_runtime.Settings.Load());
            Notify(string.Empty);
        }
        catch (IOException ex) { Notice = ex.Message; }
    }

    private void ApplyLoadedSettings(AppSettings saved)
    {
        DefaultBufferMiB = saved.BufferMiB;
        DefaultParallelTransfers = saved.ParallelTransfers;
        DefaultMemoryBudgetMiB = saved.MemoryBudgetMiB;
        DefaultEngine = saved.Engine;
        DefaultZeroCopies = saved.ZeroLocalFileCopies;
        DefaultBandwidth = saved.BandwidthLimitMiB;
        DefaultApiRate = saved.ApiRequestsPerSecond;
        _easyMode = saved.EasyMode;
        PersistFolderMetadata = saved.PersistFolderMetadata;
        NotifyOnCompletion = saved.NotifyOnCompletion;
        NotifyOnFailure = saved.NotifyOnFailure;
        EnableDiskStaging = saved.EnableDiskStaging;
        DefaultStagingDirectory = saved.StagingDirectory;
        DefaultStagingBudgetMiB = saved.StagingBudgetMiB;
    }
    private bool _easyMode = true;
    public bool NeedsModeChoice { get; private set; }
    public bool EasyMode => _easyMode;
    public bool ProMode => !_easyMode;
    public void SelectMode(bool easy)
    {
        if (!Preview)
        {
            try { Runtime.Settings.SelectMode(easy); NeedsModeChoice = false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { Notice = ex.Message; }
        }
        _easyMode = easy;
        Notify(string.Empty);
    }
    public bool ShowProDashboard => ShowDashboard && !EasyMode;
    public bool ShowEasyDashboard => ShowDashboard && EasyMode;
    public string StateLocation => _runtime?.Root ?? "Local application state";
    public int[] BandwidthChoices { get; } = [0, 1, 2, 5, 10, 20, 50, 100, 250, 500];
    public int[] ApiRateChoices { get; } = [0, 1, 2, 5, 10, 20, 50, 100];
    public void SaveSettings()
    {
        if (Preview) return;
        try
        {
            var enableStaging = !DefaultZeroCopies && DefaultEngine is not (EnginePreference.Rclone or EnginePreference.DirectCloud) && EnableDiskStaging;
            Runtime.Settings.Save(new(DefaultEngine, DefaultBufferMiB, DefaultParallelTransfers, DefaultMemoryBudgetMiB,
                DefaultZeroCopies, DefaultBandwidth, DefaultApiRate, EasyMode, !NeedsModeChoice, PersistFolderMetadata,
                NotifyOnCompletion, NotifyOnFailure, enableStaging, DefaultStagingDirectory,
                enableStaging ? DefaultStagingBudgetMiB : 0));
            Notice = "Transfer preferences saved.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { Notice = ex.Message; }
    }
    public string[] QueueFilters { get; } = ["All", "Running", "Queued", "Paused", "Blocked", "Stopped", "Failed", "Verified", "Unverified"];
    private string _queueFilter = "All";
    public string QueueFilter { get => _queueFilter; set { _queueFilter = value; Notify(string.Empty); } }
    public bool ShowActivity => Page == "Active transfers";
    public ObservableCollection<ActivityBar> ActivityBars { get; } = [];
    public string ActivityCaption { get; private set; } = "No transfer samples yet.";
    public string CurrentMetrics => _current?.Metrics ?? "Awaiting a migration";
    public string CurrentRetryTime => _current?.RetryTime ?? "";
    public bool HasCurrentJob => _current is not null;
    public string CurrentError => _current?.Error ?? "";
    public bool HasCurrentError => !string.IsNullOrWhiteSpace(CurrentError);
    public bool HasCurrentRetry => !string.IsNullOrWhiteSpace(CurrentRetryTime);
    public string CurrentDestinationPath => _current?.Request.DestinationPath ?? "";
    public bool CanOpenDestination => _current is { Status: "Verified" } job && !RemoteLocation.IsRemote(job.Request.DestinationPath);
    public string CurrentVerification => _current switch
    {
        { Status: "Verified", Result.ProviderVerified: true } => "Verified with matching cloud-provider checksums.",
        { Status: "Verified" } => "Filesystem verification complete. Confirm cloud synchronization separately for mounted drives.",
        { Status: "Unverified" } => "Some files could not be verified. Open details to see the issues and retry.",
        { Status: "Paused" or "Stopped" } => "Completed destination files are preserved. Resume or retry when ready.",
        { Status: "Blocked" } => "Check account access, provider limits or available storage, then retry.",
        { Status: "Failed" } => "The transfer needs attention. Open details and review the error.",
        _ => "Original files are preserved. Files will be verified after transfer."
    };
    public bool CurrentCanStop => _current?.CanStop == true;
    public bool CurrentCanAct => _current?.CanAct != false;
    public bool CurrentHasTransferAction => _current?.HasTransferAction != false;
    public int[] BufferChoices { get; } = [1, 2, 4, 8, 16, 32, 64, 128, 256];
    public int[] ParallelChoices { get; } = [1, 2, 4, 8, 16];
    public int[] BudgetChoices { get; } = [64, 128, 256, 512, 1024, 2048, 4096];
    public EnginePreference[] EngineChoices { get; } = Enum.GetValues<EnginePreference>();

    public IReadOnlyList<JobViewModel> DisplayJobs => Jobs.Where(j =>
        (Page != "History" || j.Status is "Verified" or "Failed" or "Unverified" or "Stopped") &&
        (Page != "Active transfers" || EasyMode || QueueFilter == "All" || QueueFilter == j.Status ||
            QueueFilter == "Running" && j.Status is "Scanning" or "Verifying" or "Retrying" or "Pausing" or "Stopping")).ToArray();
    public bool HasJobs => DisplayJobs.Count > 0;
    public bool HasOlderJobs => Page is "History" or "Active transfers" && _historyCursor.HasValue;
    public string QueueHeading => Page == "History" ? "Migration history" : "Recent migrations";
    public string ActiveCount => Jobs.Count(j => j.Status is "Running" or "Scanning" or "Verifying" or "Retrying" or "Paused" or "Blocked" or "Queued").ToString("D2");
    public string ActiveSummary => $"{Jobs.Count(j => j.Status is "Running" or "Scanning" or "Verifying" or "Retrying")} running · {Jobs.Count(j => j.Status == "Queued")} queued";
    public string TransferAmount => _current is null ? "0 B" : JobViewModel.FormatBytes(_current.Progress.ActualBytesCopied ?? _current.Progress.TransferredBytes);
    public string TransferTotal => _current is null ? "Awaiting a migration" : $"of {JobViewModel.FormatBytes(_current.Progress.TotalBytes)} estimated";
    public string CurrentSpeed => _current?.Speed ?? "—";
    public string VerifiedFiles => Jobs.Sum(j => j.Progress.VerifiedFiles).ToString("N0");
    public string ConnectionsSummary => $"{Drives.Count} detected";
    public string SourceName => _current?.SourceName ?? Drives.FirstOrDefault()?.Name ?? "Choose source";
    public string DestinationName => _current?.DestinationName ?? Drives.Skip(1).FirstOrDefault()?.Name ?? "Choose destination";
    public string SourceInitials => Drives.FirstOrDefault(d => d.Name == SourceName)?.Initials ?? "S";
    public string DestinationInitials => Drives.FirstOrDefault(d => d.Name == DestinationName)?.Initials ?? "D";
    public string SourceCaption => Preview || _current?.Engine == "Rclone" ? "Source · API" : _current is null ? "Available source" : "Source · filesystem";
    public string DestinationCaption => Preview || _current?.Engine == "Rclone" ? "Destination · cloud" : _current is null ? "Available destination" : "Destination · filesystem";
    public string MigrationStatus => _current?.Status ?? "Idle";
    public bool CurrentFailed => _current?.IsFailed == true;
    public string ProgressAmount => _current?.Amount ?? "0 B / 0 B";
    public double ProgressPercent => _current?.DisplayProgressPercent ?? 0;
    public bool ProgressIndeterminate => _current?.ProgressIndeterminate == true;
    public string ProgressLabel => _current?.DisplayProgressLabel ?? "0.0%";
    public string TransferEstimate => _current is null ? "Select a source and destination to start" :
        _current.Status == "Verified" ? "Verification complete" :
        _current.InspectionActive ? _current.InspectionLabel :
        _current.BytesPerSecond > 0 ? $"{_current.Speed} · {(_current.Estimate == "—" ? "Estimating…" : _current.Estimate)}" : "Speed and time estimate unavailable";
    public string FileCount => _current?.ProgressCount ?? "0 / 0 files";
    public bool InspectionTimingVisible => _current?.InspectionTimingVisible == true;
    public string InspectionTimingText => _current?.InspectionTimingText ?? "";
    public string EngineSummary
    {
        get
        {
            if (_current is null) return "Automatic engine · 64 MiB buffer";
            var doubleBuffered = MigrationRouter.UsesDoubleBuffering(_current.Request);
            return $"{_current.Engine} · {(doubleBuffered ? "2 × " : "")}{_current.Request.BufferMiB} MiB buffer{(doubleBuffered ? "s" : "")}";
        }
    }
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
        var existing = Drives.Where(d => d.Endpoint.Provider == "Manual" || d.Endpoint.IsDirectCloud).ToArray();
        Drives.Clear();
        foreach (var endpoint in _discovery.Discover()) Drives.Add(new DriveCard(endpoint));
        foreach (var drive in existing)
            if (!Drives.Any(d => d.Path == drive.Path)) Drives.Add(drive);
        Notice = $"Local session · {Drives.Count} drives detected";
        Notify(string.Empty);
    }

    public async Task RefreshConnectionsAsync()
    {
        if (Preview) return;
        try
        {
            var connections = await Runtime.Connections.ListAsync();
            foreach (var existing in Drives.Where(drive => drive.Endpoint.IsDirectCloud).ToArray()) Drives.Remove(existing);
            foreach (var remote in connections) Drives.Add(new DriveCard(remote.Endpoint));
            Notify(string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { Notice = ex.Message; }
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
        if (RemoteLocation.IsRemote(path)) { Notice = $"Use {path} in New migration to select a direct cloud folder."; return; }
        Navigate("File explorer");
        await SourceExplorer.OpenAsync(path);
    }

    public MigrationRequest SetupDefaults(bool fromExplorer = false)
    {
        var useStaging = !DefaultZeroCopies && EnableDiskStaging && !string.IsNullOrWhiteSpace(DefaultStagingDirectory) &&
            DefaultStagingBudgetMiB > 0 && DefaultEngine is not (EnginePreference.Rclone or EnginePreference.DirectCloud);
        return new(fromExplorer ? SourceExplorer.CurrentPath ?? "" : "", fromExplorer ? DestinationExplorer.CurrentPath ?? "" : "",
            DefaultBufferMiB, DefaultZeroCopies, DefaultEngine, ParallelTransfers: DefaultParallelTransfers,
            MemoryBudgetMiB: DefaultMemoryBudgetMiB,
            SelectedRelativePaths: fromExplorer ? SourceExplorer.SelectedRelativePaths : null,
            BandwidthLimitMiB: DefaultBandwidth, ApiRequestsPerSecond: DefaultApiRate,
            StagingDirectory: useStaging ? DefaultStagingDirectory : null,
            StagingBudgetMiB: useStaging ? DefaultStagingBudgetMiB : 0);
    }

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
        try
        {
            var id = await Runtime.Worker.SubmitAsync(plan);
            await RefreshJobsAsync();
            _current = Jobs.FirstOrDefault(job => job.Id == id);
            Navigate("Dashboard");
            Notice = "Background worker started · Originals preserved";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Notice = ex.Message; }
    }

    public async Task ExecuteJobActionAsync(JobViewModel? job)
    {
        if (Preview || job is null) return;
        _current = job;
        try
        {
            if (job.Action == "Pause") await Runtime.Worker.PauseAsync(job.Id);
            else if (job.CanResume) await Runtime.Worker.ResumeAsync(job.Id);
            else Notice = job.Error ?? $"{job.MigrationName} — {job.Status}";
            await RefreshJobsAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Notice = ex.Message; }
        Notify(string.Empty);
    }

    public async Task StopJobAsync(JobViewModel job)
    {
        if (Preview || !job.CanStop) return;
        try { await Runtime.Worker.CancelAsync(job.Id, confirmed: true); await RefreshJobsAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Notice = ex.Message; }
    }

    public Task ExecuteCurrentActionAsync() => ExecuteJobActionAsync(_current);
    public JobViewModel? CurrentJob => _current;

    public string DescribeCurrent() => _current is null ? "Create a migration to see details." :
        DescribeJob(_current);

    public static string DescribeJob(JobViewModel job) =>
        $"{job.MigrationName}\nEngine: {job.Engine}\nStatus: {job.Status}\nAmount: {job.Amount}\nVerified: {job.FileCount}\n" +
        (job.Engine == "Rclone" ? "Verified files have matching provider hashes.\n" : "Native verification establishes filesystem equality. Cloud-provider upload requires independent confirmation.\n") +
        job.ReviewedPlanSummary + "\n" + string.Join("\n", job.VerificationIssues.Take(12).Select(issue => $"{issue.Path}: {issue.Message}")) + "\n" + job.Error;

    public async Task LoadJobDetailsAsync(JobViewModel job)
    {
        if (Preview) return;
        try
        {
            var reviewed = await Runtime.Worker.GetPlanAsync(job.Id);
            job.ReviewedPlanSummary = $"Reviewed selection: {reviewed.Files.Count:N0} files · {JobViewModel.FormatBytes(reviewed.TotalBytes)} · {reviewed.IdenticalFiles:N0} already identical · {reviewed.SkippedEntries:N0} skipped";
            job.VerificationIssues = job.Result is { IssueCount: > 0 }
                ? (await Runtime.Worker.GetVerificationPageAsync(job.Id)).Issues : [];
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Notice = ex.Message; }
    }

    public async Task LoadOlderJobsAsync()
    {
        if (_refreshing || _historyCursor is null || Preview) return;
        _refreshing = true;
        try
        {
            var page = await Runtime.Worker.ListPageAsync(_historyCursor);
            foreach (var snapshot in page.Jobs) ApplySummary(snapshot, append: true);
            _olderLoaded = true;
            _historyCursor = page.NextCursor;
            Notify(string.Empty);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { Notice = ex.Message; }
        finally { _refreshing = false; }
    }

    internal void ApplySummary(JobSummary snapshot, bool append = false)
    {
        var job = Jobs.FirstOrDefault(item => item.Id == snapshot.Id);
        if (job is null)
        {
            job = new(snapshot.Request, NameFor(snapshot.Request.SourcePath), NameFor(snapshot.Request.DestinationPath)) { Id = snapshot.Id };
            if (append) Jobs.Add(job); else Jobs.Insert(0, job);
        }
        job.Result = snapshot.Result;
        job.Request = snapshot.Request;
        job.AgentName = snapshot.AgentName;
        job.VerifyOnly = snapshot.VerifyOnly;
        job.Telemetry = snapshot.Telemetry;
        job.Update(snapshot.Progress, snapshot.Telemetry?.BytesPerSecond ?? 0, snapshot.State, snapshot.Error);
    }

    private async Task RefreshJobsAsync()
    {
        if (_refreshing || Preview) return;
        _refreshing = true;
        try
        {
            var page = await Runtime.Worker.ListPageAsync();
            foreach (var snapshot in page.Jobs.Reverse()) ApplySummary(snapshot);
            if (!_olderLoaded) _historyCursor = page.NextCursor;
            foreach (var id in new[] { page.ActiveJobId, _lastActiveId }.Distinct())
                if (id.HasValue && page.Jobs.All(job => job.Id != id.Value)) ApplySummary(await Runtime.Worker.GetSummaryAsync(id.Value));
            if (page.ActiveJobId != _lastActiveId && page.ActiveJobId.HasValue)
                _current = Jobs.FirstOrDefault(job => job.Id == page.ActiveJobId);
            _lastActiveId = page.ActiveJobId;
            _busy = page.ActiveJobId.HasValue;
            _current ??= Jobs.FirstOrDefault();
            if (_current is { InspectionActive: true, Progress.Inspection: { Stage: MigrationInspectionStage.ListingSource, EstimatedTotal: null } } inspecting &&
                _loadedLegacyInspectionEstimates.Add(inspecting.Id))
                _ = LoadLegacyInspectionEstimateAsync(inspecting);
            if (page.RecoveryWarning is { } warning) Notice = warning;
            if (ShowActivity && _current is { } selected)
            {
                var samples = (await Runtime.Worker.GetTelemetryAsync(selected.Id)).TakeLast(45).ToArray();
                var peak = samples.Select(sample => sample.BytesPerSecond).DefaultIfEmpty(0).Max();
                ActivityBars.Clear();
                foreach (var sample in samples)
                    ActivityBars.Add(new(peak > 0 ? Math.Max(1, 76 * sample.BytesPerSecond / peak) : 1,
                        $"{sample.At.ToLocalTime():T} · {JobViewModel.FormatSpeed(sample.BytesPerSecond)}"));
                ActivityCaption = $"{selected.MigrationName} · {samples.Length} samples · peak {JobViewModel.FormatSpeed(peak)}";
            }
            Notify(string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            Notice = ex.Message;
        }
        finally { _refreshing = false; }
    }

    private async Task LoadLegacyInspectionEstimateAsync(JobViewModel job)
    {
        // Older workers send counts but no reviewed listing estimate. Fetch the
        // selected job's reviewed plan once, never as part of recurring status polling.
        try
        {
            job.SetReviewedListingEstimates(await Runtime.Worker.GetPlanAsync(job.Id));
            Notify(string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException) { }
    }

    public async Task<CleanupResult?> CleanupAsync(JobViewModel job, string confirmation, bool confirmed)
    {
        if (Preview || IsBusy || !job.CanCleanup || job.Result is null) return null;
        _cleanupBusy = true;
        Notify(string.Empty);
        try
        {
            var receipts = await Runtime.Worker.GetResultAsync(job.Id, includeReceipts: true)
                ?? throw new IOException("Verification receipts are missing.");
            var result = await _native.CleanupAsync(receipts, confirmation, confirmed);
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
            _cleanupBusy = false;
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
