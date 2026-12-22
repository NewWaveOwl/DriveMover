using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DriveMover.Domain;
using DriveMover.Engines.Native;
using DriveMover.Infrastructure;

namespace DriveMover.Desktop;

public sealed class TransferInsightsDialog : Window
{
    private readonly AppRuntime _runtime;
    private readonly Action _onSettingsChanged;
    private readonly TextBlock _statsSummary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ListBox _engineList = new() { MaxHeight = 110 };
    private readonly ListBox _speedHistory = new() { MaxHeight = 160 };
    private readonly CheckBox _notifyCompletion = new() { Content = "Notify locally when a migration completes and verifies" };
    private readonly CheckBox _notifyFailure = new() { Content = "Notify locally when a migration fails, blocks or needs review" };
    private readonly ListBox _notificationFeed = new() { MaxHeight = 130 };
    private readonly CheckBox _enableStaging = new() { Content = "Enable explicit temporary disk staging for native filesystem copies" };
    private readonly TextBox _stagingDir = new() { PlaceholderText = "Choose an dedicated local staging folder (never source or destination)" };
    private readonly ComboBox _stagingBudget = new() { ItemsSource = new[] { 128, 256, 512, 1024, 2048, 4096, 8192, 16384 }, SelectedItem = 1024 };
    private readonly TextBlock _stagingStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _statusNotice = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _panel = new() { Spacing = 14, Margin = new Thickness(22) };
    private readonly CancellationTokenSource _closed = new();

    public TransferInsightsDialog(AppRuntime runtime, Action onSettingsChanged)
    {
        _runtime = runtime;
        _onSettingsChanged = onSettingsChanged;
        Title = "Transfer statistics, notifications & staging";
        Width = 840;
        Height = 820;
        MinWidth = 540;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        AutomationProperties.SetName(_engineList, "Per-engine transfer statistics");
        AutomationProperties.SetName(_speedHistory, "Recorded transfer speed history");
        AutomationProperties.SetName(_notifyCompletion, "Notify locally on verified completion");
        AutomationProperties.SetName(_notifyFailure, "Notify locally on failure or blocked migration");
        AutomationProperties.SetName(_notificationFeed, "Recent local migration notifications");
        AutomationProperties.SetName(_enableStaging, "Enable temporary disk staging");
        AutomationProperties.SetName(_stagingDir, "Temporary disk-staging directory");
        AutomationProperties.SetName(_stagingBudget, "Temporary disk-staging budget in MiB");

        _panel.Children.Add(new TextBlock { Text = "Transfer statistics & speed history", FontSize = 20 });
        _panel.Children.Add(_statsSummary);
        _panel.Children.Add(_engineList);
        _panel.Children.Add(_speedHistory);
        _panel.Children.Add(Row(Button("Refresh statistics", RefreshStatisticsAsync)));

        _panel.Children.Add(new TextBlock { Text = "Local notifications", FontSize = 20 });
        _panel.Children.Add(new TextBlock
        {
            Text = "Notifications run locally on this device only. No external push service, account or telemetry is used.",
            TextWrapping = TextWrapping.Wrap
        });
        _panel.Children.Add(_notifyCompletion);
        _panel.Children.Add(_notifyFailure);
        _panel.Children.Add(_notificationFeed);
        _panel.Children.Add(Row(
            Button("Clear notification history", () => { _runtime.Notifications.Clear(); RefreshNotifications(); _statusNotice.Text = "Notification history cleared."; return Task.CompletedTask; })));

        _panel.Children.Add(new TextBlock { Text = "Optional temporary disk staging", FontSize = 20 });
        _panel.Children.Add(new TextBlock
        {
            Text = "Disabled by default and blocked when Zero Local File Copies is active. Native filesystem copies stage into an owned .drivemover-staging workspace within your byte budget, verify SHA-256, and purge staged files automatically on completion and worker recovery.",
            TextWrapping = TextWrapping.Wrap
        });
        _panel.Children.Add(_enableStaging);
        _panel.Children.Add(_stagingDir);
        _panel.Children.Add(Row(
            Button("Browse staging folder", BrowseStagingAsync),
            new TextBlock { Text = "Staging budget (MiB):", VerticalAlignment = VerticalAlignment.Center },
            _stagingBudget,
            Button("Inspect staging", () => { RefreshStagingStatus(); return Task.CompletedTask; }),
            Button("Purge staging files", PurgeStagingAsync)));
        _panel.Children.Add(_stagingStatus);

        var save = new Button { Content = "Save notification & staging settings", Classes = { "primary" }, Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(save, "Save notification and disk-staging settings");
        save.Click += (_, _) => SavePreferences();

        var close = new Button { Content = "Close", Classes = { "outline" }, IsCancel = true, Margin = new Thickness(0, 0, 0, 6) };
        AutomationProperties.SetName(close, "Close statistics and staging dialog");
        close.Click += (_, _) => Close();

        _panel.Children.Add(_statusNotice);
        _panel.Children.Add(new WrapPanel { Orientation = Orientation.Horizontal, Children = { save, close } });

        Content = new ScrollViewer { Content = _panel };
        Closed += (_, _) => _closed.Cancel();
        Opened += async (_, _) =>
        {
            LoadPreferences();
            RefreshNotifications();
            RefreshStagingStatus();
            await RefreshStatisticsAsync();
        };
    }

    private void LoadPreferences()
    {
        try
        {
            var settings = _runtime.Settings.Load();
            _notifyCompletion.IsChecked = settings.NotifyOnCompletion;
            _notifyFailure.IsChecked = settings.NotifyOnFailure;
            _enableStaging.IsChecked = settings.EnableDiskStaging;
            _stagingDir.Text = settings.StagingDirectory ?? "";
            _stagingBudget.SelectedItem = settings.StagingBudgetMiB > 0 ? settings.StagingBudgetMiB : 1024;
        }
        catch (IOException ex)
        {
            _statusNotice.Text = ex.Message;
        }
    }

    private void SavePreferences()
    {
        try
        {
            var current = _runtime.Settings.Load();
            var enabled = _enableStaging.IsChecked == true;
            var dir = string.IsNullOrWhiteSpace(_stagingDir.Text) ? null : _stagingDir.Text.Trim();
            var budget = _stagingBudget.SelectedItem is int b ? b : 1024;
            if (enabled && !string.IsNullOrWhiteSpace(dir))
                _ = DiskStagingWorkspace.Inspect(dir);

            var updated = current with
            {
                NotifyOnCompletion = _notifyCompletion.IsChecked == true,
                NotifyOnFailure = _notifyFailure.IsChecked == true,
                EnableDiskStaging = enabled,
                StagingDirectory = dir,
                StagingBudgetMiB = enabled ? budget : (dir is not null ? budget : 0)
            };
            _runtime.Settings.Save(updated);
            _onSettingsChanged();
            RefreshStagingStatus();
            _statusNotice.Text = "Notification and disk-staging preferences saved.";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            _statusNotice.Text = ex.Message;
        }
    }

    private void RefreshNotifications()
    {
        var items = _runtime.Notifications.List();
        _notificationFeed.ItemsSource = items.Count == 0
            ? new[] { "No local notifications recorded yet." }
            : items.Select(n => $"{n.At.ToLocalTime():g} · {n.Title} — {n.Message}").ToArray();
    }

    private void RefreshStagingStatus()
    {
        var dir = _stagingDir.Text?.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            _stagingStatus.Text = "No temporary staging directory selected.";
            return;
        }
        try
        {
            var info = DiskStagingWorkspace.Inspect(dir);
            var free = info.AvailableVolumeBytes.HasValue ? JobViewModel.FormatBytes(info.AvailableVolumeBytes.Value) : "unknown";
            _stagingStatus.Text = $"Workspace: {info.WorkspacePath}\nActive temporary files: {info.ActiveStageFiles:N0} ({JobViewModel.FormatBytes(info.UsedBytes)}) · Volume free space: {free}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            _stagingStatus.Text = ex.Message;
        }
    }

    private async Task BrowseStagingAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose explicit temporary disk-staging folder",
            AllowMultiple = false
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } selected)
        {
            _stagingDir.Text = selected;
            RefreshStagingStatus();
        }
    }

    private Task PurgeStagingAsync()
    {
        var dir = _stagingDir.Text?.Trim();
        if (string.IsNullOrWhiteSpace(dir))
        {
            _statusNotice.Text = "Select a staging directory first.";
            return Task.CompletedTask;
        }
        var result = DiskStagingWorkspace.PurgeOwnedArtifacts(dir);
        RefreshStagingStatus();
        _statusNotice.Text = $"Purged {result.RemovedFiles:N0} owned temporary staging files ({JobViewModel.FormatBytes(result.ReclaimedBytes)}).";
        return Task.CompletedTask;
    }

    private async Task RefreshStatisticsAsync()
    {
        try
        {
            var report = await TransferStatisticsService.BuildAsync(_runtime.Worker, historyLimit: 90, cancellationToken: _closed.Token);
            _statsSummary.Text =
                $"Total migrations: {report.TotalJobs:N0} ({report.VerifiedJobs:N0} verified, {report.FailedOrBlockedJobs:N0} failed/blocked, {report.ActiveOrQueuedJobs:N0} active/queued)\n" +
                $"Verified payload: {report.TotalFilesVerified:N0} files · {JobViewModel.FormatBytes(report.TotalBytesVerified)} ({JobViewModel.FormatBytes(report.TotalBytesSent)} sent)\n" +
                $"Speed: peak {JobViewModel.FormatSpeed(report.PeakBytesPerSecond)} · average active {JobViewModel.FormatSpeed(report.AverageActiveBytesPerSecond)} · peak {report.PeakFilesPerSecond:F1} files/s\n" +
                $"Resilience: {report.TotalRetries:N0} retries · {report.TotalThrottleWaits:N0} throttle waits · {report.TotalApiWaitSeconds:F1}s API pacing wait";

            _engineList.ItemsSource = report.ByEngine.Count == 0
                ? new[] { "No engine history recorded yet." }
                : report.ByEngine.Select(e =>
                    $"{e.Engine}: {e.Jobs:N0} jobs ({e.VerifiedJobs:N0} verified) · {JobViewModel.FormatBytes(e.VerifiedBytes)} verified · peak {JobViewModel.FormatSpeed(e.PeakBytesPerSecond)}").ToArray();

            _speedHistory.ItemsSource = report.SpeedHistory.Count == 0
                ? new[] { "No active transfer speed samples recorded yet." }
                : report.SpeedHistory.Reverse().Select(s =>
                    $"{s.At.ToLocalTime():T} · {JobViewModel.FormatSpeed(s.BytesPerSecond)} · {s.FilesPerSecond:F1} files/s · {JobViewModel.FormatBytes(s.SentBytes)} sent ({s.Phase})").ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            _statsSummary.Text = "Statistics unavailable until the local worker responds.";
        }
    }

    private Button Button(string label, Func<Task> action)
    {
        var button = new Button { Content = label, Classes = { "outline" } };
        AutomationProperties.SetName(button, label);
        button.Click += async (_, _) =>
        {
            _panel.IsEnabled = false;
            try { await action(); }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
            {
                _statusNotice.Text = ex.Message;
            }
            finally { _panel.IsEnabled = true; }
        };
        return button;
    }

    private static WrapPanel Row(params Control[] controls)
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 8, 6);
            panel.Children.Add(control);
        }
        return panel;
    }
}
