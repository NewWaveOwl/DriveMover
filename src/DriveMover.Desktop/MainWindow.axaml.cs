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

    private async Task OpenMigrationAsync()
    {
        if (_viewModel.Preview)
        {
            await ShowInformationAsync("Design preview", "Launch DriveMover normally to create a real migration.");
            return;
        }
        if (!_viewModel.CanStart) return;
        var dialog = new MigrationDialog(_viewModel.DefaultBufferMiB, _viewModel.DefaultEngine, _viewModel.DefaultZeroCopies);
        var request = await dialog.ShowDialog<MigrationRequest?>(this);
        if (request is not null) await _viewModel.StartAsync(request);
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
    private async void DetailsClick(object? sender, RoutedEventArgs e) => await ShowInformationAsync("Migration details", _viewModel.DescribeCurrent());
    private async void CurrentActionClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel.Preview)
        {
            await ShowInformationAsync("Design preview", "The sample migrations contain no real transfers.");
            return;
        }
        if (_viewModel.Jobs.Count == 0) await OpenMigrationAsync();
        else await _viewModel.ExecuteCurrentActionAsync();
    }
    private async void JobActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: JobViewModel job }) await _viewModel.ExecuteJobActionAsync(job);
    }
    private void BrowseDriveClick(object? sender, RoutedEventArgs e)
    {
        if (!_viewModel.Preview && sender is Button { Tag: string path }) _viewModel.Browse(path);
    }
    private async void ChooseExplorerFolderClick(object? sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync("Inspect a local folder");
        if (path is not null) _viewModel.Browse(path);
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
