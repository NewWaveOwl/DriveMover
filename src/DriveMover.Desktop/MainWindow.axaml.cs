using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DriveMover.Domain;

namespace DriveMover.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Closing += (_, e) => { if (_viewModel.IsBusy) e.Cancel = true; };
    }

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
        if (_viewModel.IsBusy) _ = ShowInformationAsync("Migration running", "Pause the current transfer before closing. Background worker support is planned.");
        else Close();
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
        var dialog = new MigrationDialog(_viewModel.Router, _viewModel.SetupDefaults(fromExplorer));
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

    private void RefreshClick(object? sender, RoutedEventArgs e) => _viewModel.RefreshDrives();
    private void HistoryClick(object? sender, RoutedEventArgs e) => _viewModel.Navigate("History");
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
    private async void BrowseDriveClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.Preview && sender is Button { Tag: string path }) await _viewModel.BrowseAsync(path);
    }
    private async Task ShowJobDetailsAsync(JobViewModel job)
    {
        if (!job.CanCleanup || _viewModel.Preview || _viewModel.IsBusy)
        {
            await ShowInformationAsync("Migration details", MainViewModel.DescribeJob(job));
            return;
        }
        var dialog = new Window
        {
            Title = "Verified migration", Width = 660, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, CanResize = false
        };
        var panel = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = MainViewModel.DescribeJob(job), TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Move intent was selected. You may review a separate source cleanup now.", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var actions = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var close = new Button { Content = "Keep originals" };
        var review = new Button { Content = "Review source cleanup" };
        review.Classes.Add("outline");
        close.Classes.Add("primary");
        close.Click += (_, _) => dialog.Close(false);
        review.Click += (_, _) => dialog.Close(true);
        actions.Children.Add(close);
        actions.Children.Add(review);
        panel.Children.Add(actions);
        dialog.Content = panel;
        if (await dialog.ShowDialog<bool>(this)) await ReviewCleanupAsync(job);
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

    private Task ShowInformationAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title, Width = 550, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var close = new Button { Content = "Close", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        close.Click += (_, _) => dialog.Close();
        var content = new StackPanel { Spacing = 18, Margin = new Thickness(22) };
        content.Children.Add(new TextBlock { Text = title, FontSize = 22 });
        content.Children.Add(new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        content.Children.Add(close);
        dialog.Content = content;
        return dialog.ShowDialog(this);
    }
}
