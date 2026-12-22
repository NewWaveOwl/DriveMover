using System.Globalization;
using System.Xml.Linq;
using DriveMover.Desktop;
using DriveMover.Domain;
using DriveMover.Infrastructure;

namespace DriveMover.Tests;

public sealed class AccessibilityAndLayoutTests
{
    private static readonly XNamespace AvaloniaNs = "https://github.com/avaloniaui";
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string DesktopProjectDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "DriveMover.sln")))
            current = current.Parent;
        Assert.NotNull(current);
        return Path.Combine(current!.FullName, "src", "DriveMover.Desktop");
    }

    [Fact]
    public void DesignTokens_MeetWcagAaContrastThresholdsAcrossAllSurfaces()
    {
        var appXaml = XDocument.Load(Path.Combine(DesktopProjectDirectory(), "App.axaml"));
        var brushes = appXaml.Descendants(AvaloniaNs + "SolidColorBrush")
            .Where(el => el.Attribute(XamlNs + "Key") is not null && el.Attribute("Color") is not null)
            .ToDictionary(
                el => el.Attribute(XamlNs + "Key")!.Value,
                el => el.Attribute("Color")!.Value,
                StringComparer.Ordinal);

        string[] surfaces = ["PanelBrush", "CanvasBrush", "SubtleBrush", "SidebarBrush"];
        foreach (var surface in surfaces)
        {
            var bg = brushes[surface];
            Assert.True(ContrastRatio(brushes["InkBrush"], bg) >= 14.0,
                $"InkBrush on {surface} fell below expected AAA contrast.");
            Assert.True(ContrastRatio(brushes["MutedBrush"], bg) >= 4.5,
                $"MutedBrush on {surface} failed WCAG AA 4.5:1 ({ContrastRatio(brushes["MutedBrush"], bg):F2}:1).");
            Assert.True(ContrastRatio(brushes["ControlBorderBrush"], bg) >= 3.0,
                $"ControlBorderBrush on {surface} failed WCAG AA 3.0:1 ({ContrastRatio(brushes["ControlBorderBrush"], bg):F2}:1).");
            Assert.True(ContrastRatio(brushes["PurpleBrush"], bg) >= 4.5,
                $"PurpleBrush link/focus on {surface} failed 4.5:1 ({ContrastRatio(brushes["PurpleBrush"], bg):F2}:1).");
            Assert.True(ContrastRatio(brushes["GreenTextBrush"], bg) >= 4.5,
                $"GreenTextBrush on {surface} failed 4.5:1 ({ContrastRatio(brushes["GreenTextBrush"], bg):F2}:1).");
        }

        // Filled buttons & badges
        Assert.True(ContrastRatio("#FFFFFF", brushes["PurpleBrush"]) >= 4.5);
        Assert.True(ContrastRatio("#FFFFFF", brushes["PurpleHoverBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["InkBrush"], brushes["LimeBrush"]) >= 7.0);
        Assert.True(ContrastRatio(brushes["InkBrush"], brushes["LimeHoverBrush"]) >= 7.0);
        Assert.True(ContrastRatio(brushes["InkBrush"], brushes["BlueBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["InkBrush"], brushes["OrangeBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["BlueTextBrush"], brushes["PanelBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["WarningTextBrush"], brushes["WarningSurfaceBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["WarningTextBrush"], brushes["PanelBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["DisabledTextBrush"], brushes["DisabledSurfaceBrush"]) >= 4.5);
        Assert.True(ContrastRatio(brushes["FocusBrush"], brushes["PurpleBrush"]) >= 3.0 ||
                    ContrastRatio("#FFFFFF", brushes["FocusBrush"]) >= 15.0);
    }

    [Fact]
    public void AllXamlInteractiveControls_DeclareAccessibleNamesOrTextContent()
    {
        var desktopDir = DesktopProjectDirectory();
        var xamlFiles = Directory.GetFiles(desktopDir, "*.axaml", SearchOption.TopDirectoryOnly)
            .Where(path => !path.EndsWith("App.axaml", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(xamlFiles);

        HashSet<string> interactiveTags =
        [
            "Button", "ToggleButton", "CheckBox", "RadioButton",
            "ComboBox", "TextBox", "ListBox", "ProgressBar"
        ];

        foreach (var file in xamlFiles)
        {
            var doc = XDocument.Load(file);
            var fileName = Path.GetFileName(file);
            foreach (var element in doc.Descendants().Where(el => interactiveTags.Contains(el.Name.LocalName)))
            {
                var autoName = element.Attribute("AutomationProperties.Name")?.Value;
                var labeledBy = element.Attribute("AutomationProperties.LabeledBy")?.Value;
                var content = element.Attribute("Content")?.Value;
                var inlineText = element.Value?.Trim();

                var hasAccessibleName = !string.IsNullOrWhiteSpace(autoName) ||
                                        !string.IsNullOrWhiteSpace(labeledBy) ||
                                        !string.IsNullOrWhiteSpace(content) ||
                                        (element.Name.LocalName is "Button" or "ToggleButton" or "CheckBox" or "RadioButton" &&
                                         (!string.IsNullOrWhiteSpace(inlineText) || element.Descendants(AvaloniaNs + "TextBlock").Any()));

                Assert.True(hasAccessibleName,
                    $"{fileName}: <{element.Name.LocalName} x:Name=\"{element.Attribute(XamlNs + "Name")?.Value}\"> is missing AutomationProperties.Name or Content.");
            }
        }
    }

    [Fact]
    public void WindowsAndExplorerLayout_SupportHighDpiScalingMinimumSizesWithoutFixedClipping()
    {
        var desktopDir = DesktopProjectDirectory();
        (string File, double MaxAllowedMinWidth, double MaxAllowedMinHeight)[] windows =
        [
            ("MainWindow.axaml", 900, 560),
            ("MigrationDialog.axaml", 720, 500),
            ("EasyMigrationDialog.axaml", 560, 480)
        ];

        foreach (var (file, maxMinWidth, maxMinHeight) in windows)
        {
            var root = XDocument.Load(Path.Combine(desktopDir, file)).Root!;
            Assert.Equal("Window", root.Name.LocalName);
            var minWidth = double.Parse(root.Attribute("MinWidth")!.Value, CultureInfo.InvariantCulture);
            var minHeight = double.Parse(root.Attribute("MinHeight")!.Value, CultureInfo.InvariantCulture);
            Assert.InRange(minWidth, 400, maxMinWidth);
            Assert.InRange(minHeight, 360, maxMinHeight);
            Assert.NotEmpty(root.Descendants(AvaloniaNs + "ScrollViewer"));
        }

        // ExplorerPane entries ScrollViewer must scale dynamically instead of using a rigid Height.
        var explorer = XDocument.Load(Path.Combine(desktopDir, "ExplorerPane.axaml")).Root!;
        foreach (var scroll in explorer.Descendants(AvaloniaNs + "ScrollViewer"))
            Assert.Null(scroll.Attribute("Height"));

        // Global App.axaml styles must prevent ScrollViewer tab traps and show tooltips on disabled controls.
        var appText = File.ReadAllText(Path.Combine(desktopDir, "App.axaml"));
        Assert.Contains("ToolTip.ShowOnDisabled", appText, StringComparison.Ordinal);
        Assert.Contains("Selector=\"ScrollViewer\"", appText, StringComparison.Ordinal);
    }

    [Fact]
    public void DisabledStateSemantics_ReflectJobLifecycleAndModeSwitching()
    {
        var vm = new MainViewModel(preview: true);
        Assert.False(vm.CanReviewSelection);
        var job = vm.CurrentJob!;

        vm.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Pausing,
            new MigrationProgress(MigrationPhase.Pausing, 1000, 400, 10, 4), null, null, 1));
        Assert.False(vm.CurrentCanAct);

        vm.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Paused,
            new MigrationProgress(MigrationPhase.Paused, 1000, 400, 10, 4), null, null, 1));
        Assert.True(vm.CurrentCanAct);
        Assert.True(vm.CurrentCanStop);
        Assert.Equal("Resume", vm.ActionLabel);

        vm.ApplySummary(new JobSummary(job.Id, job.Request, JobState.Verified,
            new MigrationProgress(MigrationPhase.Completed, 1000, 1000, 10, 10),
            new VerificationSummary(10, 1000, 1000, false, 10, 0), null, 1));
        Assert.False(vm.CurrentCanStop);
    }

    private static double ContrastRatio(string hexA, string hexB)
    {
        var l1 = RelativeLuminance(hexA);
        var l2 = RelativeLuminance(hexB);
        var lighter = Math.Max(l1, l2);
        var darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(string hex)
    {
        var clean = hex.TrimStart('#');
        if (clean.Length == 8) clean = clean[2..];
        var r = Linearize(int.Parse(clean[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        var g = Linearize(int.Parse(clean[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        var b = Linearize(int.Parse(clean[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }

    private static double Linearize(double channel) =>
        channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
