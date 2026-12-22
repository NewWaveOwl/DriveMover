using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DriveMover.Application;
using DriveMover.Domain;
using DriveMover.Engines.Native;

namespace DriveMover.Desktop;

public partial class MigrationDialog : Window
{
    private readonly MigrationRouter _router;
    private readonly MigrationRequest? _seed;
    private MigrationPlan? _plan;
    private CancellationTokenSource? _planningCancellation;

    public MigrationDialog() : this(new MigrationRouter([new NativeTransferEngine()]), null) { }

    public MigrationDialog(MigrationRouter router, MigrationRequest? defaults, IReadOnlyList<string>? directCloudPaths = null)
    {
        _router = router;
        _seed = defaults;
        InitializeComponent();
        EngineBox.ItemsSource = Enum.GetValues<EnginePreference>();
        EngineBox.SelectedItem = defaults?.Engine ?? EnginePreference.Automatic;
        BufferBox.ItemsSource = new[] { 1, 2, 4, 8, 16, 32, 64, 128, 256 };
        BufferBox.SelectedItem = defaults?.BufferMiB ?? 64;
        ParallelBox.ItemsSource = new[] { 1, 2, 4, 8, 16 };
        ParallelBox.SelectedItem = defaults?.ParallelTransfers ?? 1;
        BudgetBox.ItemsSource = new[] { 64, 128, 256, 512, 1024, 2048, 4096 };
        BudgetBox.SelectedItem = defaults?.MemoryBudgetMiB ?? 256;
        ActionBox.ItemsSource = new[] { "Copy and verify", "Move intent (separate cleanup)" };
        ActionBox.SelectedIndex = defaults?.Action == MigrationAction.MoveAfterVerification ? 1 : 0;
        ConflictBox.ItemsSource = new[] { "Verify identical; stop on differences", "Keep both (rename copy)", "Replace different files after review" };
        ConflictBox.SelectedIndex = (int)(defaults?.ConflictPolicy ?? ConflictPolicy.VerifyOrFail);
        ZeroBox.IsChecked = defaults?.ZeroLocalFileCopies ?? false;
        SourceBox.Text = defaults?.SourcePath;
        DestinationBox.Text = defaults?.DestinationPath;
        if (directCloudPaths is { Count: > 0 })
        {
            SourceRemoteBox.ItemsSource = directCloudPaths;
            DestinationRemoteBox.ItemsSource = directCloudPaths;
            SourceRemoteBox.IsVisible = DestinationRemoteBox.IsVisible = true;
            SourceRemoteBox.SelectionChanged += (_, _) => { if (SourceRemoteBox.SelectedItem is string path) SourceBox.Text = path; };
            DestinationRemoteBox.SelectionChanged += (_, _) => { if (DestinationRemoteBox.SelectedItem is string path) DestinationBox.Text = path; };
        }
        IncludeBox.Text = defaults?.Filter?.Include;
        ExcludeBox.Text = defaults?.Filter?.Exclude;
        ExtensionsBox.Text = defaults?.Filter?.Extensions;
        MinBox.Text = defaults?.Filter?.MinimumBytes?.ToString();
        MaxBox.Text = defaults?.Filter?.MaximumBytes?.ToString();
        BandwidthBox.Text = (defaults?.BandwidthLimitMiB ?? 0).ToString();
        ApiRateBox.Text = (defaults?.ApiRequestsPerSecond ?? 0).ToString();
        SelectionText.Text = defaults?.SelectedRelativePaths is { Count: > 0 } selection
            ? $"Explorer selection: {selection.Count}. Changing the source clears the selection."
            : "All eligible files under the chosen source.";
        foreach (var box in new[] { SourceBox, DestinationBox, IncludeBox, ExcludeBox, ExtensionsBox, MinBox, MaxBox, BandwidthBox, ApiRateBox })
            box.TextChanged += (_, _) => InvalidatePlan();
        foreach (var box in new[] { EngineBox, BufferBox, ParallelBox, BudgetBox, ActionBox, ConflictBox })
            box.SelectionChanged += (_, _) => InvalidatePlan();
        ZeroBox.IsCheckedChanged += (_, _) => InvalidatePlan();
        ApproveReplacementBox.IsCheckedChanged += (_, _) => UpdateStartAvailability();
        Closing += (_, _) => _planningCancellation?.Cancel();
    }

    private void InvalidatePlan()
    {
        _plan = null;
        StartButton.IsEnabled = false;
        ApproveReplacementBox.IsVisible = false;
        ApproveReplacementBox.IsChecked = false;
        PlanSummary.Text = "Settings changed. Review a new plan before starting.";
        PlanIssues.Text = "";
        PlanEntries.ItemsSource = null;
        ErrorText.Text = "";
    }

    private async Task<string?> FolderAsync(string title)
    {
        var results = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title, AllowMultiple = false
        });
        return results.Count > 0 ? results[0].TryGetLocalPath() : null;
    }

    private async void BrowseSourceClick(object? sender, RoutedEventArgs e)
    {
        if (await FolderAsync("Choose source folder") is { } path) SourceBox.Text = path;
    }

    private async void BrowseFileClick(object? sender, RoutedEventArgs e)
    {
        var results = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose source file", AllowMultiple = false
        });
        if (results.Count > 0) SourceBox.Text = results[0].TryGetLocalPath();
    }

    private async void BrowseDestinationClick(object? sender, RoutedEventArgs e)
    {
        if (await FolderAsync("Choose existing destination folder") is { } path) DestinationBox.Text = path;
    }

    private static long? OptionalSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!long.TryParse(text, out var value) || value < 0) throw new ArgumentException("Use non-negative whole bytes for file-size filters.");
        return value;
    }

    private static int Limit(string? text, string name, int maximum)
    {
        if (!int.TryParse(text, out var value) || value < 0 || value > maximum)
            throw new ArgumentException($"{name} must be a whole number from 0 to {maximum}.");
        return value;
    }

    private MigrationRequest ReadRequest()
    {
        var source = SourceBox.Text?.Trim();
        var destination = DestinationBox.Text?.Trim();
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var selection = _seed?.SelectedRelativePaths;
        if (selection is not { Count: > 0 } || string.IsNullOrWhiteSpace(_seed?.SourcePath) ||
            RemoteLocation.IsRemote(source) || !string.Equals(Path.GetFullPath(source), Path.GetFullPath(_seed.SourcePath), comparison))
            selection = null;
        SelectionText.Text = selection is { Count: > 0 } ? $"Explorer selection: {selection.Count}." : "All eligible files under the chosen source.";
        var zero = ZeroBox.IsChecked == true;
        var engine = EngineBox.SelectedItem is EnginePreference chosen ? chosen : EnginePreference.Automatic;
        var useSeedStaging = !zero && engine is not (EnginePreference.Rclone or EnginePreference.DirectCloud) &&
            !RemoteLocation.IsRemote(source) && !RemoteLocation.IsRemote(destination) &&
            !string.IsNullOrWhiteSpace(_seed?.StagingDirectory) && _seed.StagingBudgetMiB > 0;
        return new MigrationRequest(source, destination,
            BufferBox.SelectedItem is int buffer ? buffer : 64,
            zero,
            engine,
            ActionBox.SelectedIndex == 1 ? MigrationAction.MoveAfterVerification : MigrationAction.Copy,
            ConflictBox.SelectedIndex switch { 1 => ConflictPolicy.KeepBoth, 2 => ConflictPolicy.ReplaceApproved, _ => ConflictPolicy.VerifyOrFail },
            new MigrationFilter(IncludeBox.Text ?? "", ExcludeBox.Text ?? "", ExtensionsBox.Text ?? "",
                OptionalSize(MinBox.Text), OptionalSize(MaxBox.Text)),
            ParallelBox.SelectedItem is int parallel ? parallel : 1,
            BudgetBox.SelectedItem is int budget ? budget : 256, selection,
            Limit(BandwidthBox.Text, "Bandwidth cap", 10240), Limit(ApiRateBox.Text, "API request cap", 100),
            useSeedStaging ? _seed!.StagingDirectory : null, useSeedStaging ? _seed!.StagingBudgetMiB : 0);
    }

    private async void PlanClick(object? sender, RoutedEventArgs e)
    {
        if (_planningCancellation is not null) return;
        InvalidatePlan();
        using var cancellation = new CancellationTokenSource();
        _planningCancellation = cancellation;
        ConfigPanel.IsEnabled = false;
        PlanButton.IsEnabled = false;
        PlanSummary.Text = "Scanning the selection and checking conflicts…";
        try
        {
            var request = ReadRequest();
            var plan = await _router.PlanAsync(request, cancellation.Token);
            _plan = plan;
            var replacements = plan.Files.Count(file => file.Disposition == FileDisposition.Replace);
            PlanSummary.Text = $"Selected files: {plan.Files.Count:N0} · {JobViewModel.FormatBytes(plan.TotalBytes)} planned\n" +
                $"{JobViewModel.FormatBytes(plan.TransferBytes)} to copy · {plan.IdenticalFiles:N0} identical · {plan.SkippedEntries:N0} filtered entries\n" +
                $"{plan.Conflicts:N0} conflicts · {replacements:N0} replacements · " +
                $"Space: {(plan.AvailableBytes.HasValue ? JobViewModel.FormatBytes(plan.AvailableBytes.Value) : "Unknown")}\n" +
                $"Effective workers: {plan.EffectiveParallelTransfers} × {(MigrationRouter.UsesDoubleBuffering(plan.Request) ? "2 × " : "")}{request.BufferMiB} MiB (budget {request.MemoryBudgetMiB} MiB)\n" +
                $"Bandwidth cap: {request.BandwidthLimitMiB} MiB/s · API cap: {request.ApiRequestsPerSecond}/s (0 = unlimited)\n" +
                (plan.CanStart ? "Ready for review. Write access will be checked at start." : "Blocked. Resolve the listed problems.");
            PlanIssues.Text = string.Join("\n", plan.Issues.Take(6).Select(issue => $"{(issue.IsBlocking ? "Blocked" : "Note")}: {issue.Message}"));
            PlanEntries.ItemsSource = plan.Files.Select(file => $"{file.Disposition}: {file.RelativePath} · {JobViewModel.FormatBytes(file.Length)}" +
                (file.Disposition == FileDisposition.Rename ? $" → {Path.GetFileName(file.DestinationPath)}" : ""))
                .Concat(plan.Issues.Select(issue => $"{(issue.IsBlocking ? "Blocked" : "Note")}: {issue.Path} — {issue.Message}"))
                .Concat(plan.DestinationDirectories.Select(path => $"Folder: {(RemoteLocation.IsRemote(path) ? path : Path.GetRelativePath(plan.Request.DestinationPath, path))}")).ToArray();
            ApproveReplacementBox.IsVisible = replacements > 0;
            UpdateStartAvailability();
        }
        catch (OperationCanceledException) { PlanSummary.Text = "Review cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            PlanSummary.Text = "The migration cannot start with this route or configuration.";
            ErrorText.Text = ex.Message;
        }
        finally
        {
            _planningCancellation = null;
            ConfigPanel.IsEnabled = true;
            PlanButton.IsEnabled = true;
            UpdateStartAvailability();
        }
    }

    private void UpdateStartAvailability()
    {
        StartButton.IsEnabled = _plan?.CanStart == true &&
            _planningCancellation is null && (!ApproveReplacementBox.IsVisible || ApproveReplacementBox.IsChecked == true);
        var tip = _planningCancellation is not null ? "Wait for dry-run plan review to complete."
            : _plan is null ? "Review a dry-run migration plan before starting."
            : !_plan.CanStart ? "Resolve blocking plan issues or conflicts before starting."
            : ApproveReplacementBox.IsVisible && ApproveReplacementBox.IsChecked != true ? "Check replacement approval to confirm replacing listed destination files."
            : "Submit the reviewed migration plan to the background worker.";
        ToolTip.SetTip(StartButton, tip);
    }

    private void CancelClick(object? sender, RoutedEventArgs e)
    {
        _planningCancellation?.Cancel();
        Close(null);
    }

    private void StartClick(object? sender, RoutedEventArgs e)
    {
        if (StartButton.IsEnabled && _plan is { CanStart: true } plan) Close(plan);
    }
}
