using Avalonia;
using DriveMover.Infrastructure;

namespace DriveMover.Desktop;

internal static class Program
{
    public static bool IsPreview { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--worker"])
        {
            new WorkerHost(new AppRuntime(workerProcess: true)).RunAsync().GetAwaiter().GetResult();
            return;
        }
        IsPreview = args.Contains("--preview", StringComparer.OrdinalIgnoreCase);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
