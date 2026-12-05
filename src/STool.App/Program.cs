using System.Runtime.InteropServices;
using Avalonia;
using STool.Core.Configuration;
using STool.Platform.Windows;

namespace STool.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        using var singleInstance = new SingleInstanceGuard();
        if (!singleInstance.TryAcquire())
        {
            return 0;
        }

        var paths = new PortablePaths();
        var (writable, errorMessage) = paths.EnsureDataDirectoryWritable();
        if (!writable)
        {
            ShowStartupError(errorMessage ?? "Data 目录不可写，STool 无法启动。");
            return 1;
        }

        App.StartupSingleInstanceGuard = singleInstance;
        App.StartupPaths = paths;

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);

    private static void ShowStartupError(string message)
    {
        try
        {
            _ = MessageBoxW(0, message, "STool", 0x00000010);
        }
        catch
        {
            // Fallback silently if message box fails.
        }
    }
}
