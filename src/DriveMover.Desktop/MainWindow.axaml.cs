using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DriveMover.Domain;
using DriveMover.Infrastructure;

namespace DriveMover.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Opened += async (_, _) =>
        {
            if (_viewModel.NeedsModeChoice) await ChooseModeAsync();
        };
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (ctrl && shift && e.Key == Key.E)
        {
            _viewModel.SelectMode(true);
            e.Handled = true;
        }
        else if (ctrl && shift && e.Key == Key.P)
        {
            _viewModel.SelectMode(false);
            e.Handled = true;
        }
        else if (ctrl && !shift && e.Key == Key.N)
        {
            e.Handled = true;
            await OpenMigrationAsync();
        }
        else if (ctrl && !shift && e.Key is >= Key.D1 and <= Key.D9)
        {
            var index = e.Key - Key.D1;
            if (index >= 0 && index < _viewModel.Navigation.Count)
            {
                var target = _viewModel.Navigation[index].Title;
                e.Handled = true;
                if (target == "New migration") await OpenMigrationAsync();
                else _viewModel.Navigate(target);
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F5 && !_viewModel.Preview)
        {
            e.Handled = true;
            _viewModel.RefreshDrives();
            await _viewModel.RefreshConnectionsAsync();
        }
    }

    private async Task ChooseModeAsync()
    {
        var choice = new Window { Title = "Welcome to DriveMover", Width = 650, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var easy = new Button { Content = "Start with Easy", Classes = { "primary" } };
        var pro = new Button { Content = "Start with Pro", Classes = { "outline" } };
        easy.Click += (_, _) => choice.Close(true);
        pro.Click += (_, _) => choice.Close(false);
        choice.Content = new StackPanel { Margin = new Thickness(30), Spacing = 18, Children =
        {
            new TextBlock { Text = "Choose how you want to migrate", FontSize = 27, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            new TextBlock { Text = "Easy · Step-by-step guidance with safe copy defaults." },
            easy,
            new TextBlock { Text = "Pro · Detailed plans, filters, engines and live transfer activity.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            pro,
            new TextBlock { Text = "Switch at any time. Both modes use your same local jobs and connections.", TextWrapping = Avalonia.Media.TextWrapping.Wrap }
        } };
        _viewModel.SelectMode(await choice.ShowDialog<bool?>(this) ?? true);
    }
    private void EasyModeClick(object? sender, RoutedEventArgs e) => _viewModel.SelectMode(true);
    private void ProModeClick(object? sender, RoutedEventArgs e) => _viewModel.SelectMode(false);

    private void TitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount == 2) ToggleMaximized();
            else BeginMoveDrag(e);
        }
    }

    private void MinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximized();
    private void CloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
    private void ToggleMaximized() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private async void NavigateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string page }) return;
        if (page == "New migration") await OpenMigrationAsync();
        else _viewModel.Navigate(page);
    }

    private async void NewMigrationClick(object? sender, RoutedEventArgs e) => await OpenMigrationAsync();

    private async void ReviewSelectionClick(object? sender, RoutedEventArgs e) => await OpenMigrationAsync(true);
    private async Task OpenMigrationAsync(bool fromExplorer = false)
    {
        if (_viewModel.Preview)
        {
            await ShowInformationAsync("Design preview", "Launch DriveMover normally to create a real migration.");
            return;
        }
        if (!_viewModel.CanStart || (fromExplorer && !_viewModel.CanReviewSelection)) return;
        var defaults = _viewModel.SetupDefaults(fromExplorer);
        if (_viewModel.EasyMode && defaults.SelectedRelativePaths?.Any(path => path.Contains('\r') || path.Contains('\n')) == true)
        {
            await ShowInformationAsync("Selection requires Pro", "Use the Pro file explorer for names containing line breaks.");
            return;
        }
        Window dialog = _viewModel.EasyMode
            ? new EasyMigrationDialog(_viewModel.Router, defaults,
                () => _viewModel.Drives.ToArray(), ConnectCloudAsync)
            : new MigrationDialog(_viewModel.Router, defaults,
                _viewModel.Drives.Select(drive => drive.Path).ToArray());
        var plan = await dialog.ShowDialog<MigrationPlan?>(this);
        if (plan is not null) await _viewModel.StartAsync(plan);
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var result = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title, AllowMultiple = false
        });
        return result.Count > 0 ? result[0].TryGetLocalPath() : null;
    }

    private async void AddConnectionClick(object? sender, RoutedEventArgs e)
    {
        var folder = await PickFolderAsync("Choose a mounted drive or local folder");
        if (folder is not null) _viewModel.AddFolder(folder);
    }

    private async void RefreshClick(object? sender, RoutedEventArgs e)
    {
        _viewModel.RefreshDrives();
        await _viewModel.RefreshConnectionsAsync();
    }

    private async void InstallRcloneClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview || _viewModel.IsBusy) return;
        await CloudOperationAsync("Install Rclone", token => _viewModel.Runtime.Provisioner.InstallAsync(token: token));
    }

    private async void ImportConfigClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview || _viewModel.IsBusy) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose a dedicated Rclone config to import" });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await CloudOperationAsync("Import connections", token => _viewModel.Runtime.Connections.ImportAsync(path, token));
    }

    private async void ConnectCloudClick(object? sender, RoutedEventArgs e) => await ConnectCloudAsync(this);

    private async Task ConnectCloudAsync(Window owner)
    {
        if (_viewModel.Preview) return;
        if (_viewModel.IsBusy)
        {
            await ShowInformationAsync("Connection in use", "Pause active migrations before changing cloud connections.", owner);
            return;
        }
        if (!_viewModel.Runtime.Provisioner.IsInstalled)
        {
            await CloudOperationAsync("Install pinned Rclone", token => _viewModel.Runtime.Provisioner.InstallAsync(token: token), owner);
            if (!_viewModel.Runtime.Provisioner.IsInstalled) return;
        }
        var dialog = new Window { Title = "Connect cloud account", Width = 560, MinWidth = 420, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var name = new TextBox { PlaceholderText = "Connection name (e.g. google)" };
        AutomationProperties.SetName(name, "Connection name");
        var provider = new ComboBox { ItemsSource = new[] { "Google Drive", "Yandex Disk" }, SelectedIndex = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        AutomationProperties.SetName(provider, "Cloud provider");
        var scope = new ComboBox { ItemsSource = new[] { "Read existing files (drive.readonly)", "App-created files only (drive.file)", "Read and write existing files (drive)" }, SelectedIndex = 0, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        AutomationProperties.SetName(scope, "Google Drive access scope");
        provider.SelectionChanged += (_, _) => scope.IsVisible = provider.SelectedIndex == 0;
        var connect = new Button { Content = "Authorize in browser", IsDefault = true };
        connect.Classes.Add("primary");
        var cancel = new Button { Content = "Cancel", Classes = { "outline" }, IsCancel = true };
        connect.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        var actions = new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
        connect.Margin = new Thickness(0, 0, 8, 4);
        actions.Children.Add(connect);
        actions.Children.Add(cancel);
        dialog.Content = new StackPanel { Margin = new Thickness(22), Spacing = 12, Children =
            { new TextBlock { Text = "Choose provider and access level. Consent opens in your browser; no DriveMover account is required.", TextWrapping = Avalonia.Media.TextWrapping.Wrap }, name, provider, scope, actions } };
        if (!await dialog.ShowDialog<bool>(owner)) return;
        var backend = provider.SelectedIndex == 0 ? "drive" : "yandex";
        var access = scope.SelectedIndex switch { 1 => "drive.file", 2 => "drive", _ => "drive.readonly" };
        await CloudOperationAsync("Authorize cloud account", token => _viewModel.Runtime.Connections.ConnectAsync(name.Text ?? "", backend, access, token), owner);
    }

    private async void ManageCloudClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview || _viewModel.IsBusy || sender is not Button { Tag: StorageEndpoint endpoint }) return;
        var dialog = new Window { Title = endpoint.Name, Width = 520, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(22), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = endpoint.Path, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        foreach (var action in new[] { "Test connection", "Reconnect in browser", "Disconnect local authorization" })
        {
            var button = new Button { Content = action };
            button.Click += (_, _) => dialog.Close(action);
            panel.Children.Add(button);
        }
        dialog.Content = panel;
        var selected = await dialog.ShowDialog<string?>(this);
        if (selected is null) return;
        var remote = RemoteLocation.Parse(endpoint.Path).Name;
        await CloudOperationAsync(selected, token => selected switch
        {
            "Test connection" => _viewModel.Runtime.Connections.TestAsync(remote, token),
            "Reconnect in browser" => _viewModel.Runtime.Connections.ReconnectAsync(remote, token),
            _ => _viewModel.Runtime.Connections.DisconnectAsync(remote, token)
        });
    }

    private async Task CloudOperationAsync(string title, Func<CancellationToken, Task> operation, Window? owner = null)
    {
        using var cancellation = new CancellationTokenSource();
        var dialog = new Window { Title = title, Width = 470, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => cancellation.Cancel();
        dialog.Closing += (_, _) => cancellation.Cancel();
        dialog.Content = new StackPanel { Margin = new Thickness(22), Spacing = 12, Children =
            { new TextBlock { Text = "Working… Complete browser consent if prompted.", TextWrapping = Avalonia.Media.TextWrapping.Wrap }, cancel } };
        var shown = dialog.ShowDialog(owner ?? this);
        string? error = null;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { error = "Operation cancelled or timed out."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or HttpRequestException)
        { error = ex.Message; }
        finally { dialog.Close(); await shown; }
        await _viewModel.RefreshConnectionsAsync();
        await ShowInformationAsync(title, error ?? "Completed successfully.", owner);
    }
    private void HistoryClick(object? sender, RoutedEventArgs e) => _viewModel.Navigate("History");
    private async void LoadOlderJobsClick(object? sender, RoutedEventArgs e) => await _viewModel.LoadOlderJobsAsync();
    private async void DetailsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentJob is { } job) await ShowJobDetailsAsync(job);
        else await ShowInformationAsync("Migration details", _viewModel.DescribeCurrent());
    }
    private async void CurrentActionClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview)
        {
            await ShowInformationAsync("Design preview", "The sample migrations contain no real transfers.");
            return;
        }
        if (_viewModel.Jobs.Count == 0) await OpenMigrationAsync();
        else if (_viewModel.CurrentJob is { Action: "Details" } job) await ShowJobDetailsAsync(job);
        else await _viewModel.ExecuteCurrentActionAsync();
    }
    private async void JobActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: JobViewModel job })
        {
            if (job.Action == "Details") await ShowJobDetailsAsync(job);
            else await _viewModel.ExecuteJobActionAsync(job);
        }
    }
    private async void CurrentStopClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentJob is { } job) await ConfirmStopAsync(job);
    }
    private async void JobStopClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: JobViewModel job }) await ConfirmStopAsync(job);
    }
    private async void JobDetailsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: JobViewModel job }) await ShowJobDetailsAsync(job);
    }
    private async Task ConfirmStopAsync(JobViewModel job)
    {
        if (_viewModel.Preview || !job.CanStop) return;
        var dialog = new Window { Title = "Stop migration", Width = 510, MinWidth = 380, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = new Button { Content = "Keep running", Classes = { "primary" }, IsCancel = true, Margin = new Thickness(0, 0, 8, 4) };
        var stop = new Button { Content = "Stop migration", Classes = { "outline" }, Margin = new Thickness(0, 0, 0, 4) };
        cancel.Click += (_, _) => dialog.Close(false);
        stop.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel { Margin = new Thickness(22), Spacing = 14, Children =
        {
            new TextBlock { Text = $"Stop {job.MigrationName}? Completed destination files and source files are retained. You can retry later.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
            new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { cancel, stop } }
        } };
        if (await dialog.ShowDialog<bool>(this)) await _viewModel.StopJobAsync(job);
    }
    private void SaveSettingsClick(object? sender, RoutedEventArgs e) => _viewModel.SaveSettings();
    private async void InsightsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview)
        {
            await ShowInformationAsync("Statistics & staging", "Launch DriveMover normally to inspect local transfer statistics, notification settings and disk-staging controls.");
            return;
        }
        await new TransferInsightsDialog(_viewModel.Runtime, _viewModel.ReloadSavedPreferences).ShowDialog(this);
    }
    private async void AgentSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview)
        {
            await ShowInformationAsync("Agent integration", "Launch DriveMover normally to configure a local agent profile.");
            return;
        }
        await new AgentSettingsDialog(_viewModel.Runtime, _viewModel.Drives.Select(drive => drive.Path).ToArray()).ShowDialog(this);
    }
    private async void DiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Export sanitized diagnostics", SuggestedFileName = "DriveMover-diagnostics.json" });
        if (file?.TryGetLocalPath() is not { } path) return;
        try { await MigrationReports.DiagnosticsAsync(_viewModel.Runtime.Worker, path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await ShowInformationAsync("Export failed", ex.Message); }
    }
    private async void BrowseDriveClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.Preview && sender is Button { Tag: string path }) await _viewModel.BrowseAsync(path);
    }
    private async Task ShowJobDetailsAsync(JobViewModel job)
    {
        await _viewModel.LoadJobDetailsAsync(job);
        if (!_viewModel.Preview)
        {
            var details = new Window { Title = "Migration details", Width = 760, Height = 650, MinWidth = 500, MinHeight = 420,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var close = new Button { Content = "Close", Classes = { "outline" }, IsCancel = true, Margin = new Thickness(0, 0, 8, 6) };
            var json = new Button { Content = "Export JSON", Classes = { "outline" }, Margin = new Thickness(0, 0, 8, 6) };
            var csv = new Button { Content = "Export CSV", Classes = { "outline" }, Margin = new Thickness(0, 0, 8, 6) };
            var verify = new Button { Content = "Verify again", Classes = { "outline" }, Margin = new Thickness(0, 0, 8, 6), IsEnabled = job.Status is "Verified" or "Unverified" or "Stopped" or "Failed" or "Paused" or "Blocked" };
            ToolTip.SetTip(verify, verify.IsEnabled ? "Queue a read-only checksum verification attempt." : "Pause or wait for the running transfer before queuing verification.");
            var cleanup = new Button { Content = "Review source cleanup", Classes = { "outline" }, Margin = new Thickness(0, 0, 8, 6), IsVisible = job.CanCleanup && !_viewModel.IsBusy };
            close.Click += (_, _) => details.Close();
            json.Click += async (_, _) => await ExportReportAsync(details, job, false);
            csv.Click += async (_, _) => await ExportReportAsync(details, job, true);
            verify.Click += async (_, _) =>
            {
                try { await _viewModel.Runtime.Worker.VerifyAsync(job.Id); details.Close(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                { await ShowInformationAsync("Verification could not be queued", ex.Message, details); }
            };
            cleanup.Click += async (_, _) => { details.Close(); await ReviewCleanupAsync(job); };
            var issueRows = new System.Collections.ObjectModel.ObservableCollection<string>(
                job.VerificationIssues.Select(issue => $"{issue.Path}: {issue.Message}"));
            var issueList = new ListBox { ItemsSource = issueRows, MaxHeight = 180 };
            var moreIssues = new Button { Content = "Load more verification issues",
                IsVisible = issueRows.Count < (job.Result?.IssueCount ?? 0) };
            moreIssues.Click += async (_, _) =>
            {
                moreIssues.IsEnabled = false;
                try
                {
                    var page = await _viewModel.Runtime.Worker.GetVerificationPageAsync(job.Id, issueRows.Count);
                    foreach (var issue in page.Issues) issueRows.Add($"{issue.Path}: {issue.Message}");
                    moreIssues.IsVisible = page.Issues.Count > 0 && issueRows.Count < (job.Result?.IssueCount ?? 0);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                { await ShowInformationAsync("Issues could not load", ex.Message, details); }
                finally { moreIssues.IsEnabled = true; }
            };
            var panel = new StackPanel { Margin = new Thickness(24), Spacing = 14, Children =
            {
                new TextBlock { Text = MainViewModel.DescribeJob(job), TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = job.Metrics + "\n" + job.RetryTime, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = $"Verification issues: {job.Result?.IssueCount ?? 0:N0}" },
                issueList,
                moreIssues,
                new WrapPanel { Children = { json, csv, verify, cleanup, close } }
            } };
            if (_viewModel.ProMode && DriveMover.Domain.RemoteLocation.IsRemote(job.Request.SourcePath) &&
                job.Status is "Running" or "Scanning" or "Retrying")
            {
                try
                {
                    var current = await _viewModel.Runtime.Worker.TuneAsync(job.Id);
                    var parallelBox = new TextBox { Width = 64, Text = current.Settings.Parallel.ToString() };
                    AutomationProperties.SetName(parallelBox, "Live parallel operations limit");
                    var rateBox = new TextBox { Width = 64, Text = current.Settings.ApiRate.ToString() };
                    AutomationProperties.SetName(rateBox, "Live API requests per second limit");
                    var automatic = new CheckBox { Content = "Auto", IsChecked = current.Settings.Automatic };
                    AutomationProperties.SetName(automatic, "Automatic rate-limit concurrency backoff");
                    var apply = new Button { Content = "Apply live", Classes = { "outline" } };
                    var result = new TextBlock { Text = $"Limit {current.CurrentParallel}, large streams up to {current.StreamLimit}. Applies to this attempt only.", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                    apply.Click += async (_, _) =>
                    {
                        if (!int.TryParse(parallelBox.Text, out var degree) || !int.TryParse(rateBox.Text, out var rate))
                        { result.Text = "Enter whole numbers."; return; }
                        try
                        {
                            var status = await _viewModel.Runtime.Worker.TuneAsync(job.Id, new(degree, rate, automatic.IsChecked == true));
                            result.Text = $"Applied for this attempt. Active limit {status.CurrentParallel}, API cap {status.Settings.ApiRate}/s.";
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                        { result.Text = ex.Message; }
                    };
                    panel.Children.Add(new WrapPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children =
                    {
                        new TextBlock { Text = $"Parallel (1–{current.MaximumParallel})", Margin = new Thickness(0, 0, 6, 4) }, parallelBox,
                        new TextBlock { Text = "API/s (0 unlimited)", Margin = new Thickness(8, 0, 6, 4) }, rateBox, automatic, apply
                    } });
                    panel.Children.Add(result);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                { panel.Children.Add(new TextBlock { Text = "Live tuning unavailable for this attempt." }); }
            }
            if (_viewModel.ProMode)
            {
                try
                {
                    var samples = await _viewModel.Runtime.Worker.GetTelemetryAsync(job.Id);
                    panel.Children.Add(new TextBlock { Text = "Recorded transfer activity", FontSize = 18 });
                    panel.Children.Add(new ListBox { MaxHeight = 180, ItemsSource = samples.Reverse().Select(sample =>
                        $"{sample.At.ToLocalTime():g} · attempt {sample.Attempt} · {sample.Phase} · " +
                        $"{JobViewModel.FormatBytes(sample.SentBytes)} sent · {sample.RetryCount} retries · {sample.ErrorCount} errors").ToArray() });
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
                {
                    panel.Children.Add(new TextBlock { Text = $"Transfer activity unavailable. {ex.Message}", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                }
            }
            details.Content = new ScrollViewer { Content = panel };
            await details.ShowDialog(this);
            return;
        }
        await ShowInformationAsync("Migration details", MainViewModel.DescribeJob(job));
    }

    private async Task ExportReportAsync(Window owner, JobViewModel job, bool csv)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export migration report", SuggestedFileName = $"DriveMover-{job.Id}.{(csv ? "csv" : "json")}"
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try { await MigrationReports.ExportAsync(_viewModel.Runtime.Worker, job.Id, path, csv); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        { await ShowInformationAsync("Export failed", ex.Message, owner); }
    }

    private async Task ReviewCleanupAsync(JobViewModel job)
    {
        if (_viewModel.Preview || _viewModel.IsBusy || !job.CanCleanup) return;
        var dialog = new Window
        {
            Title = "Review source cleanup", Width = 680, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var panel = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = $"Source: {job.Request.SourcePath}\nDestination: {job.Request.DestinationPath}\nVerified files: {job.Result!.FilesVerified:N0}",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Source deletion can be permanent. Native verification does not establish cloud upload completion. Independently confirm the destination, including provider-side upload if applicable.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var confirmed = new CheckBox { Content = "I independently confirmed the destination is available." };
        var confirmation = new TextBox { PlaceholderText = "Type DELETE to confirm" };
        panel.Children.Add(confirmed);
        panel.Children.Add(confirmation);
        var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var keep = new Button { Content = "Keep originals" };
        keep.Classes.Add("primary");
        var delete = new Button { Content = "Delete verified originals", IsEnabled = false };
        delete.Classes.Add("outline");
        void Update() => delete.IsEnabled = confirmed.IsChecked == true && confirmation.Text == "DELETE";
        confirmed.IsCheckedChanged += (_, _) => Update();
        confirmation.TextChanged += (_, _) => Update();
        keep.Click += (_, _) => dialog.Close(false);
        delete.Click += (_, _) => dialog.Close(delete.IsEnabled);
        actions.Children.Add(keep);
        actions.Children.Add(delete);
        panel.Children.Add(actions);
        dialog.Content = panel;
        if (!await dialog.ShowDialog<bool>(this)) return;
        var result = await _viewModel.CleanupAsync(job, confirmation.Text ?? "", confirmed.IsChecked == true);
        if (result is not null)
            await ShowInformationAsync("Source cleanup result", $"Removed: {result.DeletedFiles}\nAlready absent: {result.AlreadyAbsentFiles}\nIssues: {result.Issues.Count}\n" +
                string.Join("\n", result.Issues.Take(8).Select(issue => $"{issue.Path}: {issue.Message}")));
    }

    private async void CopyDestinationClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentJob is { } job && Clipboard is { } clipboard)
            await clipboard.SetTextAsync(job.Request.DestinationPath);
    }
    private async void OpenDestinationClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanOpenDestination || _viewModel.CurrentJob is not { } job) return;
        if (Directory.Exists(job.Request.DestinationPath))
            await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(job.Request.DestinationPath));
        else await ShowInformationAsync("Destination unavailable", "Choose the destination path in your file manager.");
    }
    private Task ShowInformationAsync(string title, string message, Window? owner = null)
    {
        var dialog = new Window
        {
            Title = title, Width = 550, MinWidth = 360, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var close = new Button { Content = "Close", Classes = { "outline" }, IsCancel = true, IsDefault = true, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        var content = new StackPanel { Spacing = 18, Margin = new Thickness(22) };
        content.Children.Add(new TextBlock { Text = title, FontSize = 22 });
        content.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        content.Children.Add(close);
        dialog.Content = content;
        return dialog.ShowDialog(owner ?? this);
    }
}
