using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DriveMover.Application;
using DriveMover.Domain;

namespace DriveMover.Desktop;

public partial class EasyMigrationDialog : Window
{
    private readonly MigrationRouter _router;
    private readonly MigrationRequest _defaults;
    private readonly Func<IReadOnlyList<DriveCard>> _drives;
    private readonly Func<Window, Task> _connect;
    private int _step;
    private MigrationPlan? _plan;
    private CancellationTokenSource? _reviewCancellation;
    private string? _reviewedSource;

    public EasyMigrationDialog() : this(new MigrationRouter([new DriveMover.Engines.Native.NativeTransferEngine()]),
        new MigrationRequest("", ""), () => [], _ => Task.CompletedTask) { }

    public EasyMigrationDialog(MigrationRouter router, MigrationRequest defaults,
        Func<IReadOnlyList<DriveCard>> drives, Func<Window, Task> connect)
    {
        _router = router;
        _defaults = defaults;
        _drives = drives;
        _connect = connect;
        InitializeComponent();
        SourcePath.Text = defaults.SourcePath;
        DestinationPath.Text = defaults.DestinationPath;
        _reviewedSource = defaults.SourcePath;
        ZeroCopies.IsChecked = defaults.ZeroLocalFileCopies;
        if (defaults.SelectedRelativePaths is { Count: > 0 } paths)
        {
            SelectedFolders.IsChecked = true;
            SelectedPaths.Text = string.Join(Environment.NewLine, paths);
        }
        SourceEndpoint.SelectionChanged += (_, _) =>
        {
            if (SourceEndpoint.SelectedItem is DriveCard drive) SourcePath.Text = drive.Path;
        };
        DestinationEndpoint.SelectionChanged += (_, _) =>
        {
            if (DestinationEndpoint.SelectedItem is DriveCard drive) DestinationPath.Text = drive.Path;
        };
        SelectedFolders.IsCheckedChanged += (_, _) => SelectionFields.IsVisible = SelectedFolders.IsChecked == true;
        SelectionFields.IsVisible = SelectedFolders.IsChecked == true;
        Closing += (_, _) => _reviewCancellation?.Cancel();
        RefreshEndpoints();
        ShowStep();
    }

    private void RefreshEndpoints()
    {
        var source = SourcePath.Text;
        var destination = DestinationPath.Text;
        var drives = _drives();
        SourceEndpoint.ItemsSource = drives;
        DestinationEndpoint.ItemsSource = drives;
        SourcePath.Text = source;
        DestinationPath.Text = destination;
    }

    private void ShowStep()
    {
        SourceStep.IsVisible = _step == 0;
        DestinationStep.IsVisible = _step == 1;
        SelectionStep.IsVisible = _step == 2;
        ReviewStep.IsVisible = _step == 3;
        StepCaption.Text = $"Step {_step + 1} of 4";
        StepTitle.Text = new[] { "Choose your source", "Choose your destination", "Choose what to copy", "Review your migration" }[_step];
        StepProgress.Value = _step + 1;
        BackButton.IsEnabled = _step > 0 && _reviewCancellation is null;
        ToolTip.SetTip(BackButton, _reviewCancellation is not null ? "Wait for plan review to finish."
            : _step == 0 ? "Already on the first step." : "Return to the previous step.");
        NextButton.Content = _step == 3 ? "Start verified copy" : _step == 2 ? "Review plan" : "Next";
        NextButton.IsEnabled = _reviewCancellation is null && (_step != 3 || _plan?.CanStart == true);
        UpdateNextTooltip();
        AddLocalFolder.IsVisible = !RemoteLocation.IsRemote(SourcePath.Text ?? "");
        ErrorText.Text = "";
        if (_step == 0) SourcePath.Focus();
        if (_step == 1) DestinationPath.Focus();
    }

    private void UpdateNextTooltip()
    {
        var tip = _reviewCancellation is not null ? "Plan review is currently in progress."
            : _step == 3 && _plan?.CanStart != true ? "Resolve blocking issues or conflicts before starting."
            : NextButton.Content?.ToString();
        ToolTip.SetTip(NextButton, tip);
    }

    private async void NextClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_step == 3)
            {
                if (_plan?.CanStart == true && _reviewCancellation is null) Close(_plan);
                return;
            }
            if (_step == 0)
            {
                var source = RequirePath(SourcePath.Text, "source");
                if (!string.Equals(source, _reviewedSource, StringComparison.Ordinal))
                {
                    SelectedPaths.Text = "";
                    AllFiles.IsChecked = true;
                    _reviewedSource = source;
                }
            }
            if (_step == 1)
            {
                var destination = RequirePath(DestinationPath.Text, "destination");
                _ = EasyMigrationSetup.Create(RequirePath(SourcePath.Text, "source"), destination, false);
                if (RemoteLocation.IsRemote(destination)) ZeroCopies.IsChecked = true;
            }
            _step++;
            ShowStep();
            if (_step == 3) await ReviewAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { ErrorText.Text = ex.Message; }
    }

    private static string RequirePath(string? text, string label) =>
        string.IsNullOrWhiteSpace(text) ? throw new ArgumentException($"Choose a {label} folder.") : text;

    internal static string[] ParseSelectionLines(string? text) =>
        (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private void BackClick(object? sender, RoutedEventArgs e)
    {
        if (_step == 0 || _reviewCancellation is not null) return;
        _plan = null;
        _step--;
        ShowStep();
    }

    private async void ReviewAgainClick(object? sender, RoutedEventArgs e) => await ReviewAsync();

    private async Task ReviewAsync()
    {
        if (_reviewCancellation is not null) return;
        _plan = null;
        using var cancellation = new CancellationTokenSource();
        _reviewCancellation = cancellation;
        BackButton.IsEnabled = NextButton.IsEnabled = ReviewAgain.IsEnabled = false;
        ReviewSummary.Text = "Checking the selected files, destination capacity and conflicts…";
        ReviewIssues.Text = "";
        ReviewEntries.ItemsSource = null;
        ErrorText.Text = "";
        try
        {
            var source = RequirePath(SourcePath.Text, "source");
            var destination = RequirePath(DestinationPath.Text, "destination");
            var selected = SelectedFolders.IsChecked == true
                ? ParseSelectionLines(SelectedPaths.Text)
                : null;
            var request = EasyMigrationSetup.Create(source, destination, ZeroCopies.IsChecked == true, selected,
                _defaults.BandwidthLimitMiB, _defaults.ApiRequestsPerSecond);
            ReviewRoute.Text = $"{request.SourcePath}\n→ {request.DestinationPath}";
            var plan = await _router.PlanAsync(request, cancellation.Token);
            _plan = plan;
            ReviewSummary.Text = $"{plan.Files.Count:N0} files · {JobViewModel.FormatBytes(plan.TotalBytes)} reviewed\n" +
                $"{JobViewModel.FormatBytes(plan.TransferBytes)} to copy · {plan.IdenticalFiles:N0} identical · {plan.SkippedEntries:N0} skipped\n" +
                $"{plan.Conflicts:N0} conflicts · Destination space: {(plan.AvailableBytes is long bytes ? JobViewModel.FormatBytes(bytes) : "unknown")}\n" +
                $"{_router.Select(request).Kind} · {plan.EffectiveParallelTransfers} workers · Copy and verify, keep originals.";
            ReviewIssues.Text = plan.CanStart ? "Ready to start." : "Resolve the problems before starting.";
            ReviewEntries.ItemsSource = plan.Issues.Select(issue => $"{(issue.IsBlocking ? "Blocked" : "Note")}: {issue.Path} · {issue.Message}")
                .Concat(plan.Files.Take(250).Select(file => $"{file.Disposition} · {file.RelativePath} · {JobViewModel.FormatBytes(file.Length)}"))
                .Concat(plan.Files.Count > 250 ? [$"Showing the first 250 of {plan.Files.Count:N0} reviewed files."] : Array.Empty<string>())
                .ToArray();
        }
        catch (OperationCanceledException) { ReviewSummary.Text = "Review cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or HttpRequestException)
        {
            ReviewSummary.Text = "Review could not finish. Go back to change the route or try again.";
            ErrorText.Text = ex.Message;
        }
        finally
        {
            _reviewCancellation = null;
            BackButton.IsEnabled = true;
            ReviewAgain.IsEnabled = true;
            NextButton.IsEnabled = _plan?.CanStart == true;
            UpdateNextTooltip();
        }
    }

    private async void ConnectClick(object? sender, RoutedEventArgs e)
    {
        await _connect(this);
        RefreshEndpoints();
    }

    private async Task<string?> BrowseAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async void BrowseSourceClick(object? sender, RoutedEventArgs e)
    {
        if (await BrowseAsync("Select source folder") is { } path) SourcePath.Text = path;
    }

    private async void BrowseDestinationClick(object? sender, RoutedEventArgs e)
    {
        if (await BrowseAsync("Select destination folder") is { } path) DestinationPath.Text = path;
    }

    private async void AddFolderClick(object? sender, RoutedEventArgs e)
    {
        if (await BrowseAsync("Select a folder within the source") is not { } folder) return;
        try
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(RequirePath(SourcePath.Text, "source")), folder);
            if (relative is "." or ".." || Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new ArgumentException("Choose a subfolder within the source.");
            if (relative.Contains('\r') || relative.Contains('\n'))
                throw new NotSupportedException("Use the Pro file explorer for folder names containing line breaks.");
            SelectedPaths.Text = string.IsNullOrEmpty(SelectedPaths.Text) ? relative : SelectedPaths.Text + Environment.NewLine + relative;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { ErrorText.Text = ex.Message; }
    }

    private void CancelClick(object? sender, RoutedEventArgs e)
    {
        _reviewCancellation?.Cancel();
        Close(null);
    }
}
