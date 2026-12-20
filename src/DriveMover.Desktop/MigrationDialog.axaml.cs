using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DriveMover.Domain;

namespace DriveMover.Desktop;

public partial class MigrationDialog : Window
{
    public MigrationDialog() : this(64, EnginePreference.Automatic, false) { }

    public MigrationDialog(int buffer, EnginePreference engine, bool zero)
    {
        InitializeComponent();
        EngineBox.ItemsSource = Enum.GetValues<EnginePreference>();
        EngineBox.SelectedItem = engine;
        BufferBox.ItemsSource = new[] { 16, 32, 64, 128, 256 };
        BufferBox.SelectedItem = buffer;
        ZeroBox.IsChecked = zero;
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
        var path = await FolderAsync("Choose source folder");
        if (path is not null) SourceBox.Text = path;
    }

    private async void BrowseFileClick(object? sender, RoutedEventArgs e)
    {
        var results = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose source file", AllowMultiple = false });
        if (results.Count > 0) SourceBox.Text = results[0].TryGetLocalPath();
    }

    private async void BrowseDestinationClick(object? sender, RoutedEventArgs e)
    {
        var path = await FolderAsync("Choose existing destination folder");
        if (path is not null) DestinationBox.Text = path;
    }

    private void CancelClick(object? sender, RoutedEventArgs e) => Close(null);

    private void StartClick(object? sender, RoutedEventArgs e)
    {
        var source = SourceBox.Text?.Trim();
        var destination = DestinationBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(source) || (!Directory.Exists(source) && !File.Exists(source)))
        {
            ErrorText.Text = "Choose an existing source file or folder.";
            return;
        }
        if (string.IsNullOrWhiteSpace(destination) || !Directory.Exists(destination))
        {
            ErrorText.Text = "Choose an existing destination folder.";
            return;
        }
        var engine = EngineBox.SelectedItem is EnginePreference selected ? selected : EnginePreference.Automatic;
        var zero = ZeroBox.IsChecked == true;
        if (zero || engine == EnginePreference.Rclone)
        {
            ErrorText.Text = "Direct-cloud/Rclone is planned but is not available in this foundation build. Select Native or Automatic with zero-copy off.";
            return;
        }
        var buffer = BufferBox.SelectedItem is int selectedBuffer ? selectedBuffer : 64;
        Close(new MigrationRequest(source, destination, buffer, zero, engine));
    }
}
