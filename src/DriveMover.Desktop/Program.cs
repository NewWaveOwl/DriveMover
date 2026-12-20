using Avalonia;

namespace DriveMover.Desktop;

internal static class Program
{
    public static bool IsPreview { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        IsPreview = args.Contains("--preview", StringComparer.OrdinalIgnoreCase);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
