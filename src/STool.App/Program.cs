using System.Runtime.InteropServices;
using Avalonia;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Platform.Windows;

namespace STool.App;

internal static class Program
{
    private static DiagnosticLogger? _crashLogger;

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

        _crashLogger = new DiagnosticLogger(paths);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                _crashLogger.Fatal("AppDomain", $"Unhandled exception (IsTerminating={e.IsTerminating})", ex);
            }
            else
            {
                _crashLogger.Fatal("AppDomain", $"Unhandled non-Exception object: {e.ExceptionObject}");
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _crashLogger.Fatal("TaskScheduler", "Unobserved task exception", e.Exception);
            e.SetObserved();
        };

        App.StartupSingleInstanceGuard = singleInstance;
        App.StartupPaths = paths;
        App.StartupCrashLogger = _crashLogger;

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception ex)
        {
            _crashLogger.Fatal("Main", "Fatal application startup/runtime exception", ex);
            throw;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                // Pure software rendering avoids pulling NVIDIA/ANGLE driver thread pools (~135 threads / ~350 MB)
                // and eliminates 240Hz DwmRenderTimerLoop idle CPU wakeups on high-refresh displays.
                RenderingMode = [Win32RenderingMode.Software],
                CompositionMode = [Win32CompositionMode.RedirectionSurface]
            })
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
