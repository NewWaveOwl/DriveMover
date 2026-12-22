using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DriveMover.Infrastructure;
using DriveMover.Application;
using Microsoft.Data.Sqlite;

namespace DriveMover.Desktop;

public sealed class AgentSettingsDialog : Window
{
    private readonly AppRuntime _runtime;
    private readonly ComboBox _profiles = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _name = new() { PlaceholderText = "Agent name" };
    private readonly TextBox _path = new() { PlaceholderText = "Exact folder path or rclone://connection/folder" };
    private readonly CheckBox _read = new() { Content = "Read", IsChecked = true };
    private readonly CheckBox _write = new() { Content = "Write" };
    private readonly ListBox _grants = WrappedList(108);
    private readonly ListBox _plans = WrappedList(160);
    private readonly TextBlock _status = Label("");
    private readonly TextBlock _profileStatus = Label("");
    private readonly ComboBox _client = new() { ItemsSource = new[] { "Codex (TOML)", "Claude Desktop (JSON)" }, SelectedIndex = 0 };
    private readonly TextBox _configuration = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 92 };
    private readonly StackPanel _panel = new() { Spacing = 12, Margin = new Thickness(22) };
    private readonly CancellationTokenSource _closed = new();
    private IReadOnlyList<AgentProfile> _items = [];
    private IReadOnlyList<AgentScope> _scopes = [];
    private IReadOnlyList<AgentPlanHeader> _pending = [];
    private AgentProfile? Selected => _profiles.SelectedIndex is var i && i >= 0 && i < _items.Count ? _items[i] : null;

    public AgentSettingsDialog(AppRuntime runtime, string[] paths)
    {
        _runtime = runtime;
        Title = "Agent integration";
        Width = 820; Height = 850; MinWidth = 520; MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var connections = new ComboBox { ItemsSource = paths, PlaceholderText = "Choose a connection root", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(_profiles, "Local agent profile");
        AutomationProperties.SetName(_name, "New agent profile name");
        AutomationProperties.SetName(connections, "Detected connection roots");
        AutomationProperties.SetName(_path, "Approved root folder or cloud path");
        AutomationProperties.SetName(_read, "Grant read permission");
        AutomationProperties.SetName(_write, "Grant write permission");
        AutomationProperties.SetName(_grants, "Granted root permissions");
        AutomationProperties.SetName(_plans, "Agent migration plans awaiting review");
        AutomationProperties.SetName(_client, "MCP client format");
        AutomationProperties.SetName(_configuration, "Generated MCP client configuration");
        connections.SelectionChanged += (_, _) => { if (connections.SelectedItem is string path) _path.Text = path; };
        _profiles.SelectionChanged += (_, _) => RefreshDetails();
        _client.SelectionChanged += (_, _) => RenderConfiguration();
        _panel.Children.Add(Heading("Local agent profiles"));
        _panel.Children.Add(Label("Each profile starts disabled. Grant only the folders and access the agent needs. Every new migration requires your approval."));
        _panel.Children.Add(_profiles);
        _panel.Children.Add(_profileStatus);
        _panel.Children.Add(_name);
        _panel.Children.Add(Row(Action("Create profile", () => { Refresh(_runtime.Agents.CreateProfile(_name.Text ?? "").Id); return Task.CompletedTask; }),
            Action("Enable", () => ChangeEnabled(true)), Action("Disable", () => ChangeEnabled(false)),
            Action("Refresh", () => { Refresh(); return Task.CompletedTask; })));
        _panel.Children.Add(Heading("Approved roots"));
        _panel.Children.Add(connections);
        _panel.Children.Add(_path);
        _panel.Children.Add(Row(_read, _write, Action("Browse local folder", BrowseAsync), Action("Grant access", GrantAsync)));
        _panel.Children.Add(_grants);
        _panel.Children.Add(Action("Revoke selected root", () =>
        {
            if (_grants.SelectedIndex is var i && i >= 0 && i < _scopes.Count)
                _runtime.Agents.Revoke(RequireProfile().Id, _scopes[i].Path);
            Refresh(); return Task.CompletedTask;
        }));
        _panel.Children.Add(Heading("Migration approvals"));
        _panel.Children.Add(Label("Refresh for new agent plans. Review the complete selection before approving. Grants or account changes require a new plan."));
        _panel.Children.Add(_plans);
        _panel.Children.Add(Row(Action("Review selected plan", ReviewAsync), Action("Recent audit", AuditAsync)));
        _panel.Children.Add(Heading("Connect an MCP client"));
        _panel.Children.Add(Label("Copy the local launch configuration into your client. Previously submitted jobs remain available in DriveMover after access is revoked."));
        _panel.Children.Add(_client);
        _panel.Children.Add(_configuration);
        var closeDialog = new Button { Content = "Close", Classes = { "outline" }, IsCancel = true };
        AutomationProperties.SetName(closeDialog, "Close agent integration settings");
        closeDialog.Click += (_, _) => Close();
        _panel.Children.Add(Row(Action("Copy configuration", async () =>
        {
            if (!string.IsNullOrEmpty(_configuration.Text) && Clipboard is { } clipboard)
                await clipboard.SetTextAsync(_configuration.Text);
            _status.Text = "Configuration copied.";
        }), Action("Test MCP connection", SmokeAsync), closeDialog));
        _panel.Children.Add(_status);
        Content = new ScrollViewer { Content = _panel };
        Closed += (_, _) => _closed.Cancel();
        Opened += (_, _) => { try { Refresh(); } catch (Exception ex) when (Expected(ex)) { ShowError(ex); } };
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string text) => new() { Text = text, FontSize = 19 };
    private static ListBox WrappedList(double height = double.NaN)
    {
        var list = new ListBox { Height = height, ItemTemplate = new FuncDataTemplate<string>((value, _) => Label(value ?? "")) };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        return list;
    }
    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var control in controls) { control.Margin = new Thickness(0, 0, 8, 8); row.Children.Add(control); }
        return row;
    }

    private Button Action(string title, Func<Task> operation)
    {
        var button = new Button { Content = title, Classes = { "outline" } };
        button.Click += async (_, _) =>
        {
            _panel.IsEnabled = false;
            _status.Text = "";
            try { await operation(); }
            catch (Exception ex) when (Expected(ex)) { ShowError(ex); }
            finally { _panel.IsEnabled = true; }
        };
        return button;
    }

    private static bool Expected(Exception ex) => ex is IOException or ArgumentException or InvalidOperationException or
        UnauthorizedAccessException or HttpRequestException or TimeoutException or OperationCanceledException or NotSupportedException or SqliteException;
    private void ShowError(Exception ex) => _status.Text = ex is AgentAccessException or ArgumentException ? ex.Message : "Agent operation could not complete. Check your settings and try again.";
    private AgentProfile RequireProfile() => Selected ?? throw new ArgumentException("Select or create an agent profile first.");

    private void Refresh(Guid? selected = null)
    {
        var id = selected ?? Selected?.Id;
        _items = _runtime.Agents.ListProfiles();
        _profiles.ItemsSource = _items.Select(item => $"{item.Name} · {item.Id} · {(item.Enabled ? "Enabled" : "Disabled")}").ToArray();
        var index = _items.ToList().FindIndex(item => item.Id == id);
        _profiles.SelectedIndex = index >= 0 ? index : _items.Count > 0 ? 0 : -1;
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        try
        {
            var profile = Selected;
            _profileStatus.Text = profile is null ? "Create an agent profile to begin." : $"{(profile.Enabled ? "Enabled" : "Disabled")} · Grant revision {profile.Revision}";
            _scopes = profile?.Scopes ?? [];
            _grants.ItemsSource = _scopes.Select(scope => $"{(scope.Read ? "Read " : "")}{(scope.Write ? "Write " : "")}· {scope.Path}").ToArray();
            _pending = profile is null ? [] : _runtime.Agents.ListPlans(profile.Id);
            _plans.ItemsSource = _pending.Select(plan => $"{(plan.Revision != profile!.Revision ? "Stale" : plan.Approved ? "Approved" : "Awaiting review")} · {plan.Files:N0} files · {plan.Bytes:N0} bytes · {plan.Id}\n{plan.Source} → {plan.Destination}").ToArray();
            RenderConfiguration();
        }
        catch (Exception ex) when (Expected(ex)) { ShowError(ex); }
    }

    private Task ChangeEnabled(bool enabled)
    {
        _runtime.Agents.SetEnabled(RequireProfile().Id, enabled);
        Refresh(); return Task.CompletedTask;
    }

    private async Task BrowseAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose exact agent root" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } path) _path.Text = path;
    }

    private async Task GrantAsync()
    {
        await _runtime.GrantAgentScopeAsync(RequireProfile().Id, _path.Text ?? "", _read.IsChecked == true, _write.IsChecked == true, _closed.Token);
        Refresh();
    }

    private void RenderConfiguration()
    {
        var launch = AgentClientLaunch.LocateCli();
        _configuration.Text = Selected is { } profile && launch is not null
            ? launch.Render(profile.Id, _runtime.Root, _client.SelectedIndex == 0) : "";
    }

    private async Task SmokeAsync()
    {
        var profile = RequireProfile();
        if (!profile.Enabled) throw new ArgumentException("Enable the profile before testing the connection.");
        var launch = AgentClientLaunch.LocateCli() ?? throw new ArgumentException("DriveMover CLI is not installed.");
        var start = new ProcessStartInfo(launch.Command) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in launch.PrefixArguments.Concat(new[] { "mcp", "smoke", profile.Id.ToString(), "--state-dir", _runtime.Root })) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Unable to start CLI.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        await Task.WhenAll(output, errors);
        _status.Text = process.ExitCode == 0 ? "MCP handshake, tool discovery and granted-root query passed." : "MCP connection test failed. Check profile and CLI settings.";
    }

    private async Task ReviewAsync()
    {
        var index = _plans.SelectedIndex;
        if (index < 0 || index >= _pending.Count) throw new ArgumentException("Select a migration plan to review.");
        var reviewed = _runtime.Agents.GetPlan(_pending[index].Id);
        var plan = reviewed.Plan;
        var request = plan.Request;
        var dialog = new Window { Title = "Review agent migration", Width = 860, Height = 700, MinWidth = 560, MinHeight = 440,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var details = Label($"Source: {request.SourcePath}\nDestination: {request.DestinationPath}\n" +
            $"Copy · Preserve existing files · Zero Local File Copies: {request.ZeroLocalFileCopies}\n" +
            $"{plan.Files.Count:N0} files · {plan.TotalBytes:N0} bytes · {plan.Conflicts:N0} conflicts · {plan.SkippedEntries:N0} skipped\n" +
            $"Buffer: {(MigrationRouter.UsesDoubleBuffering(request) ? "2 × " : "")}{request.BufferMiB} MiB · RAM budget: {request.MemoryBudgetMiB} MiB · Parallel: {plan.EffectiveParallelTransfers}/{request.ParallelTransfers}\n" +
            $"Bandwidth: {request.BandwidthLimitMiB} MiB/s · API: {request.ApiRequestsPerSecond}/s\n" +
            $"Expires: {reviewed.Header.ExpiresAt.ToLocalTime():g}\nPlan: {reviewed.Header.Id}\nDigest: {reviewed.Header.Digest}");
        var files = WrappedList();
        files.ItemsSource = plan.Files.Select(file => $"{file.Disposition} · {file.Length:N0} bytes · {System.Text.Json.JsonSerializer.Serialize(file.RelativePath)}").ToArray();
        var directories = WrappedList();
        directories.ItemsSource = plan.DestinationDirectories.Select(path => System.Text.Json.JsonSerializer.Serialize(path)).ToArray();
        var issues = WrappedList();
        issues.ItemsSource = plan.Issues.Select(issue => $"{(issue.IsBlocking ? "Blocking" : "Warning")} · {issue.Path} · {issue.Message}").ToArray();
        var tabs = new TabControl { ItemsSource = new[]
        {
            new TabItem { Header = "Files", Content = files },
            new TabItem { Header = "Directories", Content = directories },
            new TabItem { Header = "Issues", Content = issues }
        } };
        var approve = new Button { Content = "Approve exact plan", Classes = { "primary" }, IsEnabled = plan.CanStart && !reviewed.Header.Approved &&
            RequireProfile().Enabled && reviewed.Header.Revision == RequireProfile().Revision && reviewed.Header.ExpiresAt > DateTimeOffset.UtcNow };
        ToolTip.SetTip(approve, approve.IsEnabled ? "Approve this exact immutable migration plan."
            : "Plan cannot be approved (profile disabled, plan expired/stale, already approved, or has blocking issues).");
        var close = new Button { Content = "Close", Classes = { "outline" }, IsCancel = true };
        approve.Click += (_, _) => dialog.Close(true);
        close.Click += (_, _) => dialog.Close(false);
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(20), RowSpacing = 12 };
        Grid.SetRow(tabs, 1); var actions = Row(close, approve); Grid.SetRow(actions, 2);
        grid.Children.Add(details); grid.Children.Add(tabs); grid.Children.Add(actions); dialog.Content = grid;
        if (await dialog.ShowDialog<bool>(this)) _runtime.Agents.Approve(reviewed.Header.Id, reviewed.Header.Digest);
        Refresh();
    }

    private async Task AuditAsync()
    {
        var entries = _runtime.Agents.ListAudit(RequireProfile().Id);
        var auditList = new ListBox { ItemsSource = entries.Select(entry => $"{entry.At.ToLocalTime():g} · {entry.Operation} · {entry.Outcome} · {entry.ReferenceId}").ToArray() };
        AutomationProperties.SetName(auditList, "Agent audit log entries");
        var closeAudit = new Button { Content = "Close", Classes = { "outline" }, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
        Grid.SetRow(closeAudit, 1);
        layout.Children.Add(auditList);
        layout.Children.Add(closeAudit);
        var window = new Window { Title = "Agent audit", Width = 740, Height = 480, MinWidth = 480, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = layout };
        closeAudit.Click += (_, _) => window.Close();
        await window.ShowDialog(this);
    }
}
