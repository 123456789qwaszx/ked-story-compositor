using Avalonia;

namespace Vn.CatalogTool;

internal static class Program
{
    /// <summary>명령줄로 받은 초안 폴더(또는 draft.json). 없으면 창에서 연다.</summary>
    public static string? StartPath { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        StartPath = args.Length > 0 ? args[0] : null;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
