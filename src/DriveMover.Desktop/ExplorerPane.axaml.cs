using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace DriveMover.Desktop;

public partial class ExplorerPane : UserControl
{
    public ExplorerPane() => InitializeComponent();
    private ExplorerPaneViewModel? Pane => DataContext as ExplorerPaneViewModel;

    private async void ChooseClick(object? sender, RoutedEventArgs e)
    {
        if (Program.IsPreview || TopLevel.GetTopLevel(this) is not { } top) return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose " + Pane?.Title.ToLowerInvariant() + " folder", AllowMultiple = false
        });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path && Pane is { } pane) await pane.OpenAsync(path);
    }

    private async void UpClick(object? sender, RoutedEventArgs e) { if (!Program.IsPreview && Pane is { } pane) await pane.UpAsync(); }
    private async void RefreshClick(object? sender, RoutedEventArgs e) { if (!Program.IsPreview && Pane is { } pane) await pane.RefreshAsync(); }
    private void SelectClick(object? sender, RoutedEventArgs e) => Pane?.SelectVisible(true);
    private void ClearClick(object? sender, RoutedEventArgs e) => Pane?.SelectVisible(false);
    private void MoreClick(object? sender, RoutedEventArgs e) => Pane?.More();
    private async void CreateClick(object? sender, RoutedEventArgs e) { if (!Program.IsPreview && Pane is { } pane) await pane.CreateFolderAsync(); }
    private async void EstimateClick(object? sender, RoutedEventArgs e)
    {
        if (!Program.IsPreview && Pane is { } pane) await pane.EstimateAsync();
    }
    private async void BreadcrumbClick(object? sender, RoutedEventArgs e)
    {
        if (!Program.IsPreview && sender is Button { Tag: string path } && Pane is { } pane) await pane.OpenAsync(path);
    }
    private async void OpenEntryClick(object? sender, RoutedEventArgs e)
    {
        if (!Program.IsPreview && sender is Button { Tag: ExplorerRow { IsDirectory: true, Supported: true } entry } && Pane is { } pane)
            await pane.OpenAsync(entry.Path);
    }
}
