using System.Collections.ObjectModel;
using DriveMover.Infrastructure;

namespace DriveMover.Desktop;

public sealed record Breadcrumb(string Name, string Path);

public sealed class ExplorerRow(BrowserEntry entry) : Bindable
{
    private bool _selected;
    public string Path => entry.Path;
    public string Name => entry.Name;
    public bool IsDirectory => entry.IsDirectory;
    public string Kind => !Supported ? "Blocked" : IsDirectory ? "Folder" : "File";
    public string Size => entry.Length.HasValue ? JobViewModel.FormatBytes(entry.Length.Value) : "—";
    public long Bytes => entry.Length ?? 0;
    public bool Supported => entry.Problem is null;
    public string Status => entry.Problem ?? "Ready";
    public bool Selected
    {
        get => _selected;
        set { _selected = value && Supported; Notify(); }
    }
}

public sealed class ExplorerPaneViewModel(string title, bool canCreateFolder) : Bindable
{
    private readonly LocalFileBrowser _browser = new();
    private ExplorerRow[] _all = [];
    private string _search = "";
    private string _summary = "Choose a folder to browse.";
    private string _folderName = "";
    private int _visibleLimit = 250;
    private CancellationTokenSource? _estimateCancellation;
    private CancellationTokenSource? _browseCancellation;
    private int _revision;

    public string Title { get; } = title;
    public bool CanCreateFolder { get; } = canCreateFolder;
    public string? CurrentPath { get; private set; }
    public bool HasFolder => CurrentPath is not null;
    public bool IsLoading => _browseCancellation is not null;
    public bool CanGoUp => CurrentPath is not null && System.IO.Path.GetDirectoryName(CurrentPath) is not null;
    public ObservableCollection<ExplorerRow> Entries { get; } = [];
    public ObservableCollection<Breadcrumb> Breadcrumbs { get; } = [];
    public string Search
    {
        get => _search;
        set { _search = value ?? ""; _visibleLimit = 250; ApplySearch(); Notify(); }
    }
    public string FolderName { get => _folderName; set { _folderName = value ?? ""; Notify(); } }
    public string Summary { get => _summary; private set { _summary = value; Notify(); } }
    public bool HasMore => _all.Count(MatchesSearch) > Entries.Count;
    public IReadOnlyList<string> SelectedRelativePaths => CurrentPath is null ? [] :
        _all.Where(entry => entry.Selected).Select(entry => Path.GetRelativePath(CurrentPath, entry.Path)).ToArray();

    public async Task OpenAsync(string path)
    {
        CancelEstimate();
        _browseCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _browseCancellation = cancellation;
        Summary = "Loading visible filesystem entries…";
        Notify(nameof(IsLoading));
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var retained = string.Equals(full, CurrentPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                ? _all.Where(row => row.Selected).Select(row => row.Path).ToHashSet()
                : new HashSet<string>();
            var entries = await Task.Run(() => _browser.List(full, cancellation.Token), cancellation.Token);
            if (!ReferenceEquals(_browseCancellation, cancellation)) return;
            var rows = entries.Select(entry => new ExplorerRow(entry)).ToArray();
            foreach (var old in _all) old.PropertyChanged -= SelectionChanged;
            foreach (var row in rows)
            {
                row.Selected = retained.Contains(row.Path);
                row.PropertyChanged += SelectionChanged;
            }
            CurrentPath = full;
            _all = rows;
            _search = "";
            _visibleLimit = 250;
            Breadcrumbs.Clear();
            var parts = new Stack<Breadcrumb>();
            for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
            {
                var name = Path.GetFileName(current);
                parts.Push(new Breadcrumb(string.IsNullOrWhiteSpace(name) ? current : name, current));
            }
            var ordered = parts.ToArray();
            if (ordered.Length > 4)
            {
                Breadcrumbs.Add(ordered[0]);
                Breadcrumbs.Add(new Breadcrumb("…", ordered[^3].Path));
                ordered = ordered[^2..];
            }
            foreach (var part in ordered)
                Breadcrumbs.Add(part with { Name = part.Name.Length > 24 ? part.Name[..21] + "…" : part.Name });
            ApplySearch();
            UpdateSelection();
            Notify(string.Empty);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { if (ReferenceEquals(_browseCancellation, cancellation)) Summary = ex.Message; }
        finally
        {
            if (ReferenceEquals(_browseCancellation, cancellation))
            {
                _browseCancellation = null;
                Notify(nameof(IsLoading));
            }
        }
    }

    public void SetPreview(string folder, params (string Name, bool Directory, long? Size)[] entries)
    {
        CurrentPath = folder;
        _all = entries.Select(item => new ExplorerRow(new BrowserEntry(Path.Combine(folder, item.Name),
            item.Name, item.Directory, item.Size, null))).ToArray();
        foreach (var row in _all) row.PropertyChanged += SelectionChanged;
        Breadcrumbs.Clear();
        Breadcrumbs.Add(new Breadcrumb(folder, folder));
        ApplySearch();
        Notify(string.Empty);
    }

    public async Task UpAsync()
    {
        if (CurrentPath is not null && Path.GetDirectoryName(CurrentPath) is { } parent) await OpenAsync(parent);
    }

    public async Task RefreshAsync()
    {
        if (CurrentPath is not null) await OpenAsync(CurrentPath);
    }

    public void More()
    {
        _visibleLimit += 250;
        ApplySearch();
    }

    public void SelectVisible(bool selected)
    {
        foreach (var entry in Entries) entry.Selected = selected;
    }

    public async Task CreateFolderAsync()
    {
        if (!CanCreateFolder || CurrentPath is null) return;
        try
        {
            var directory = CurrentPath;
            var name = FolderName;
            var path = await Task.Run(() => _browser.CreateFolder(directory, name));
            FolderName = "";
            await OpenAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { Summary = ex.Message; }
    }

    public async Task EstimateAsync()
    {
        var selected = _all.Where(row => row.Selected).Select(row => row.Path).ToArray();
        if (selected.Length == 0) { Summary = "Select one or more entries to estimate their total size."; return; }
        CancelEstimate();
        var revision = _revision;
        using var cts = new CancellationTokenSource();
        _estimateCancellation = cts;
        Summary = "Estimating selected files…";
        try
        {
            var estimate = await _browser.EstimateAsync(selected, cts.Token);
            if (_revision == revision)
                Summary = $"Files: {estimate.Files:N0} · {JobViewModel.FormatBytes(estimate.Bytes)} estimated · {estimate.UnsupportedEntries} unsupported";
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(_estimateCancellation, cts)) _estimateCancellation = null; }
    }

    private void CancelEstimate()
    {
        _revision++;
        _estimateCancellation?.Cancel();
    }

    private void ApplySearch()
    {
        Entries.Clear();
        foreach (var entry in _all.Where(MatchesSearch).Take(_visibleLimit)) Entries.Add(entry);
        Notify(nameof(HasMore));
    }

    private bool MatchesSearch(ExplorerRow row) => row.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase);

    private void SelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExplorerRow.Selected))
        {
            CancelEstimate();
            UpdateSelection();
            Notify(nameof(SelectedRelativePaths));
        }
    }

    private void UpdateSelection()
    {
        var selected = _all.Where(entry => entry.Selected).ToArray();
        Summary = selected.Length == 0
            ? $"{_all.Length:N0} entries · visible local filesystem"
            : $"{selected.Length:N0} selected · {JobViewModel.FormatBytes(selected.Sum(entry => entry.Bytes))} known · estimate folders";
    }
}
