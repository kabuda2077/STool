using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using STool.App.DesignSystem.Controls;
using STool.App.Services;
using STool.App.ViewModels;
using STool.App.Views;
using STool.Core.AI;
using STool.Core.Clipboard;
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Core.Lan;
using STool.Core.Ocr;
using STool.Core.Security;
using STool.Core.Translation;
using STool.Overlay;
using STool.Platform.Windows;
using STool.Platform.Windows.Capture;
using STool.Platform.Windows.Clipboard;
using STool.Platform.Windows.Ocr;

namespace STool.App;

[SuppressMessage("Design", "CA1001", Justification = "Managed resources are disposed in OnDesktopExit.")]
public partial class App : Application
{
    private ServiceProvider? _services;
    private WindowsTrayIconService? _trayIcon;
    private TrayMenuWindow? _trayMenuWindow;
    private SettingsWindow? _settingsWindow;
    private SettingsViewModel? _settingsViewModel;
    private TranslationWindow? _translationWindow;
    private TranslationViewModel? _translationViewModel;
    private ClipboardWindow? _clipboardWindow;
    private ClipboardViewModel? _clipboardViewModel;
    private LanTransferWindow? _lanTransferWindow;
    private LanTransferViewModel? _lanTransferViewModel;
    private LanTransferServer? _lanTransferServer;
    private GlobalHotkeyService? _hotkeyService;
    private WindowsClipboardService? _clipboardService;
    private ScreenshotSessionCoordinator? _screenshotCoordinator;
    private readonly List<OcrResultWindow> _ocrResultWindows = [];
    private IClassicDesktopStyleApplicationLifetime? _desktopLifetime;
    private bool _isOpeningLanTransfer;
    private bool _isShuttingDown;
    private SingleInstanceGuard? _singleInstanceGuard;

    internal static SingleInstanceGuard? StartupSingleInstanceGuard { get; set; }
    internal static PortablePaths? StartupPaths { get; set; }
    internal static DiagnosticLogger? StartupCrashLogger { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);

        // FluentTheme sets inline Opacity="0.5" on TextBox PART_Watermark, dropping #70707C to #B8B8BE (1.97:1).
        // Override to 1.0 on template application so all placeholders render at true WCAG AA #70707C (4.9:1).
        TextBox.TemplateAppliedEvent.AddClassHandler<TextBox>((_, e) =>
        {
            if (e.NameScope.Find<TextBlock>("PART_Watermark") is { } watermark)
            {
                watermark.Opacity = 1.0;
            }
        });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktopLifetime = desktop;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.ShutdownRequested += OnShutdownRequested;
            desktop.Exit += OnDesktopExit;

            Dispatcher.UIThread.UnhandledException += (_, args) =>
            {
                (_services?.GetService<DiagnosticLogger>() ?? StartupCrashLogger)
                    ?.Fatal("UIThread", "Unhandled UI thread exception", args.Exception);
            };

            InitializeServices(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        _isShuttingDown = true;
        _screenshotCoordinator?.ForceCloseActive();
        CloseAllTransientWindows();
        _lanTransferWindow?.ForceClose();
        _clipboardWindow?.ForceClose();
        _translationWindow?.ForceClose();
        _settingsWindow?.ForceClose();
        _trayMenuWindow?.ForceClose();
    }

    private void InitializeServices(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var paths = StartupPaths ?? new PortablePaths();
        var collection = new ServiceCollection();
        collection.AddSingleton(paths);
        if (StartupCrashLogger is not null)
        {
            collection.AddSingleton(StartupCrashLogger);
        }
        else
        {
            collection.AddSingleton<DiagnosticLogger>();
        }
        collection.AddSingleton<PortableSecretProtector>();
        collection.AddSingleton<ConfigStore>();
        collection.AddSingleton<AiConnectionClient>();
        collection.AddSingleton<BingTranslationClient>();
        collection.AddSingleton<AiTranslationClient>();
        collection.AddSingleton<TranslationService>();
        collection.AddSingleton<ILocalOcrProvider, WindowsLocalOcrProvider>();
        collection.AddSingleton<AiVisionOcrClient>();
        collection.AddSingleton<OcrService>();
        collection.AddSingleton<InPlaceTranslationPipeline>();
        collection.AddSingleton<ScreenCaptureService>();
        collection.AddSingleton<ClipboardRepository>();
        collection.AddSingleton<ClipboardThumbnailCache>();
        collection.AddSingleton<LanTransferServer>();
        collection.AddSingleton<GlobalHotkeyService>();
        collection.AddSingleton<WindowsTrayIconService>();

        _services = collection.BuildServiceProvider();

        var logger = _services.GetRequiredService<DiagnosticLogger>();
        var configStore = _services.GetRequiredService<ConfigStore>();
        var loadResult = configStore.Load();
        logger.IsEnabled = loadResult.Config.General.EnableDiagnosticLog;

        if (loadResult.Config.General.AutoStart)
        {
            AutoStartManager.Sync(enabled: true);
        }

        var clipboardRepo = _services.GetRequiredService<ClipboardRepository>();
        clipboardRepo.Initialize();

        _clipboardService = new WindowsClipboardService(
            logger,
            isRecordingEnabled: () => configStore.Current.Clipboard.Enabled && !clipboardRepo.IsDisabledDueToCorruption,
            isProcessExcluded: proc => configStore.Current.Clipboard.ExcludedApps
                .Any(a => string.Equals(a, proc, StringComparison.OrdinalIgnoreCase)));
        _clipboardService.ClipboardCaptured += payload =>
        {
            try
            {
                var record = clipboardRepo.AddOrBump(payload, configStore.Current.Clipboard.MaxHistoryItems);
                if (record is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_clipboardWindow is { IsVisible: true })
                        {
                            _clipboardViewModel?.RefreshList();
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                logger.Error("Clipboard", "Failed saving captured clipboard item", ex);
            }
        };
        _clipboardService.Start();

        var ocrService = _services.GetRequiredService<OcrService>();
        var inPlacePipeline = _services.GetRequiredService<InPlaceTranslationPipeline>();
        _screenshotCoordinator = new ScreenshotSessionCoordinator(
            _services.GetRequiredService<ScreenCaptureService>(),
            logger,
            new ScreenshotSessionCallbacks(
                CopyImagePngAsync: bytes => _clipboardService.WriteImagePngAsync(bytes, suppressHistoryRecord: false),
                CopyTextAsync: text => _clipboardService.WriteTextAsync(text),
                OnOcrCompleted: result => Dispatcher.UIThread.Post(() => ShowOcrResultWindow(result.FullText)),
                RunOcrAsync: (bgra, w, h, png, ct) => ocrService.RecognizeAsync(bgra, w, h, png, ct),
                RunInPlaceTranslateAsync: (bgra, w, h, ct) => inPlacePipeline.TranslateInPlaceAsync(bgra, w, h, ct),
                ShowSystemFeedback: (msg, isErr) => Dispatcher.UIThread.Post(() =>
                {
                    if (_settingsWindow is { IsVisible: true })
                    {
                        _settingsWindow.ShowFeedback(msg, isErr ? FeedbackTone.Danger : FeedbackTone.Normal);
                    }
                })));

        _lanTransferServer = _services.GetRequiredService<LanTransferServer>();

        _hotkeyService = _services.GetRequiredService<GlobalHotkeyService>();
        _hotkeyService.Start();
        var hotkeyResults = _hotkeyService.ApplyBindings(loadResult.Config.General.Hotkeys);
        _hotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;

        HotkeyCapsule.AnyRecordingChanged += recording => _hotkeyService.SetPaused(recording);

        _singleInstanceGuard = StartupSingleInstanceGuard;
        if (_singleInstanceGuard is not null)
        {
            _singleInstanceGuard.SecondaryInstanceActivated += () =>
                Dispatcher.UIThread.Post(() => ShowSettingsWindow());
        }

        SetupTrayIcon(desktop, !loadResult.Config.General.HideTrayIcon);

        _settingsViewModel = new SettingsViewModel(
            configStore,
            _services.GetRequiredService<PortableSecretProtector>(),
            logger,
            _services.GetRequiredService<AiConnectionClient>(),
            _hotkeyService,
            visible =>
            {
                _trayIcon?.SetVisible(visible);
                if (!visible)
                {
                    _trayMenuWindow?.Dismiss();
                }
            });
        _settingsViewModel.UpdateHotkeyConflictStates(hotkeyResults);

        _translationViewModel = new TranslationViewModel(
            configStore,
            _services.GetRequiredService<TranslationService>(),
            text => _clipboardService.WriteTextAsync(text),
            () => ShowSettingsWindow(initialTabIndex: 3));

        _clipboardViewModel = new ClipboardViewModel(
            clipboardRepo,
            _clipboardService,
            configStore,
            _services.GetRequiredService<ClipboardThumbnailCache>());

        _lanTransferViewModel = new LanTransferViewModel(
            _lanTransferServer,
            configStore,
            text => _clipboardService.WriteTextAsync(text));

        var startupArgs = desktop.Args ?? [];
        var isSilentStart = startupArgs.Contains(AutoStartManager.SilentArg, StringComparer.OrdinalIgnoreCase);

        if (startupArgs.Contains("--translate", StringComparer.OrdinalIgnoreCase))
        {
            ShowTranslationWindow();
        }
        else if (startupArgs.Contains("--clipboard", StringComparer.OrdinalIgnoreCase))
        {
            ShowClipboardWindow();
        }
        else if (startupArgs.Contains("--lan", StringComparer.OrdinalIgnoreCase))
        {
            ShowLanTransferWindow();
        }
        else if (!isSilentStart)
        {
            ShowSettingsWindow();
        }

        if (!isSilentStart)
        {
            if (!string.IsNullOrWhiteSpace(loadResult.WarningMessage))
            {
                _settingsWindow?.ShowFeedback(loadResult.WarningMessage, FeedbackTone.Warning);
            }
            else if (clipboardRepo.IsDisabledDueToCorruption && !string.IsNullOrWhiteSpace(clipboardRepo.CorruptionWarning))
            {
                _settingsWindow?.ShowFeedback(clipboardRepo.CorruptionWarning, FeedbackTone.Warning);
            }
            else if (hotkeyResults.Values.Any(r => !r.Success))
            {
                var first = hotkeyResults.Values.First(r => !r.Success);
                _settingsWindow?.ShowFeedback(first.ErrorMessage ?? "部分快捷键注册冲突", FeedbackTone.Warning);
            }
        }
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, bool isVisible)
    {
        _trayIcon = _services!.GetRequiredService<WindowsTrayIconService>();
        _trayIcon.LeftClicked += () => Dispatcher.UIThread.Post(() =>
        {
            _trayMenuWindow?.Dismiss();
            ShowSettingsWindow();
        });
        _trayIcon.RightClicked += (px, py) => Dispatcher.UIThread.Post(() =>
        {
            if (_isShuttingDown) return;
            if (_trayMenuWindow is null)
            {
                var menu = new TrayMenuWindow(
                    onOpenSettings: () => ShowSettingsWindow(),
                    onExitApp: () => desktop.Shutdown());
                menu.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_trayMenuWindow, menu))
                    {
                        _trayMenuWindow = null;
                    }
                };
                _trayMenuWindow = menu;
            }
            _trayMenuWindow.ShowAtPhysicalCursor(px, py);
        });
        _trayIcon.SystemThemeChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
            {
                _trayIcon?.UpdateIcon(AppIconFactory.CreateTrayIconPngBytes());
            }
        });
        _trayIcon.OsShutdownRequested += () => Dispatcher.UIThread.Post(() =>
        {
            if (!_isShuttingDown)
            {
                desktop.Shutdown();
            }
        });
        ActualThemeVariantChanged += (_, _) =>
        {
            if (!_isShuttingDown)
            {
                _trayIcon?.UpdateIcon(AppIconFactory.CreateTrayIconPngBytes());
            }
        };

        _trayIcon.Start(AppIconFactory.CreateTrayIconPngBytes(), "STool", isVisible);
    }

    private void OnGlobalHotkeyPressed(HotkeyAction action)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (action)
            {
                case HotkeyAction.Screenshot:
                    if (_screenshotCoordinator is not null)
                    {
                        _ = _screenshotCoordinator.TriggerScreenshotAsync();
                    }
                    break;
                case HotkeyAction.Translate:
                    ShowTranslationWindow();
                    break;
                case HotkeyAction.Clipboard:
                    ShowClipboardWindow();
                    break;
                case HotkeyAction.LanTransfer:
                    ShowLanTransferWindow();
                    break;
                case HotkeyAction.Settings:
                    ShowSettingsWindow();
                    break;
            }
        });
    }

    private void ShowSettingsWindow(int? initialTabIndex = null)
    {
        if (_settingsViewModel is null || _isShuttingDown) return;

        if (initialTabIndex.HasValue)
        {
            _settingsViewModel.SelectedTabIndex = initialTabIndex.Value;
        }

        if (_settingsWindow is null)
        {
            var win = new SettingsWindow(_settingsViewModel);
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_settingsWindow, win))
                {
                    _settingsWindow = null;
                }
            };
            _settingsWindow = win;
        }

        WindowPresentationHelper.PresentSmoothly(_settingsWindow);
    }

    private void ShowTranslationWindow(string? initialSourceText = null)
    {
        if (_translationViewModel is null || _isShuttingDown) return;

        if (_translationWindow is null)
        {
            var win = new TranslationWindow(_translationViewModel);
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_translationWindow, win))
                {
                    _translationWindow = null;
                }
            };
            _translationWindow = win;
        }

        if (!string.IsNullOrWhiteSpace(initialSourceText))
        {
            _translationViewModel.LoadSourceAndTranslate(initialSourceText);
        }

        var target = _translationWindow;
        WindowPresentationHelper.PresentSmoothly(target, () => target.FocusInput());
    }

    private void ShowClipboardWindow()
    {
        if (_clipboardViewModel is null || _isShuttingDown) return;

        if (_clipboardWindow is null)
        {
            var win = new ClipboardWindow(_clipboardViewModel);
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_clipboardWindow, win))
                {
                    _clipboardWindow = null;
                }
            };
            _clipboardWindow = win;
        }

        // Populate records & cached thumbnails BEFORE revealing window so Frame 1 renders full content.
        _clipboardViewModel.RefreshList();
        var target = _clipboardWindow;
        WindowPresentationHelper.PresentSmoothly(target, () => target.FocusSearch());
    }

    private void ShowLanTransferWindow()
    {
        _ = ShowLanTransferWindowAsync();
    }

    private async Task ShowLanTransferWindowAsync()
    {
        if (_lanTransferViewModel is null || _isOpeningLanTransfer || _isShuttingDown) return;
        _isOpeningLanTransfer = true;
        try
        {
            if (_lanTransferWindow is null)
            {
                var created = new LanTransferWindow(
                    _lanTransferViewModel,
                    notice => Dispatcher.UIThread.Post(() =>
                    {
                        if (_settingsWindow is { IsVisible: true })
                        {
                            _settingsWindow.ShowFeedback(notice, FeedbackTone.Normal);
                        }
                    }));
                created.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_lanTransferWindow, created))
                    {
                        _lanTransferWindow = null;
                    }
                };
                _lanTransferWindow = created;
            }

            var target = _lanTransferWindow;
            if (!target.IsVisible)
            {
                // Let Kestrel bind & generate QR/pair code before revealing (250ms cap so UI stays snappy).
                var startTask = target.PrepareAndStartAsync();
                _ = startTask.ContinueWith(
                    t => _services?.GetService<DiagnosticLogger>()?.Error("LanTransfer", "Failed starting LAN transfer server", t.Exception),
                    TaskContinuationOptions.OnlyOnFaulted);
                await Task.WhenAny(startTask, Task.Delay(250));
            }
            else
            {
                var startTask = target.PrepareAndStartAsync();
                _ = startTask.ContinueWith(
                    t => _services?.GetService<DiagnosticLogger>()?.Error("LanTransfer", "Failed refreshing LAN transfer server", t.Exception),
                    TaskContinuationOptions.OnlyOnFaulted);
            }

            if (!_isShuttingDown && ReferenceEquals(_lanTransferWindow, target))
            {
                _lanTransferViewModel.SetWindowVisible(true);
                WindowPresentationHelper.PresentSmoothly(target);
            }
        }
        catch (Exception ex)
        {
            _services?.GetService<DiagnosticLogger>()?.Error("LanTransfer", "ShowLanTransferWindowAsync failed", ex);
        }
        finally
        {
            _isOpeningLanTransfer = false;
        }
    }

    private void ShowOcrResultWindow(string recognizedText)
    {
        if (_clipboardService is null || _isShuttingDown) return;

        var win = new OcrResultWindow(
            recognizedText,
            text => _clipboardService.WriteTextAsync(text),
            text => ShowTranslationWindow(text));
        _ocrResultWindows.Add(win);
        win.Closed += (_, _) => _ocrResultWindows.Remove(win);
        WindowPresentationHelper.PresentSmoothly(win);
    }

    private void CloseAllTransientWindows()
    {
        foreach (var win in _ocrResultWindows.ToList())
        {
            try { win.Close(); } catch { }
        }

        _ocrResultWindows.Clear();
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        _isShuttingDown = true;
        _screenshotCoordinator?.ForceCloseActive();
        CloseAllTransientWindows();
        _lanTransferWindow?.ForceClose();
        if (_lanTransferServer is not null)
        {
            try
            {
                // Offload to thread pool so Kestrel async shutdown never deadlocks the UI thread.
                Task.Run(_lanTransferServer.StopAsync).Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
        }

        _clipboardWindow?.ForceClose();
        _clipboardViewModel?.Dispose();
        _translationWindow?.ForceClose();
        _translationViewModel?.Dispose();
        _settingsWindow?.ForceClose();
        _trayMenuWindow?.ForceClose();
        _clipboardService?.Dispose();

        // Disposes all DI singletons cleanly (LanTransferServer, ClipboardRepository WAL checkpoint,
        // ScreenCaptureService, GlobalHotkeyService, WindowsTrayIconService, HttpClients).
        try
        {
            _services?.Dispose();
        }
        catch (Exception ex)
        {
            StartupCrashLogger?.Fatal("Exit", "DI container disposal failed", ex);
        }

        _singleInstanceGuard?.Dispose();
        _ = _desktopLifetime;
    }
}
