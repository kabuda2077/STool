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
    private bool _isOpeningLanTransfer;
    private SingleInstanceGuard? _singleInstanceGuard;

    internal static SingleInstanceGuard? StartupSingleInstanceGuard { get; set; }
    internal static PortablePaths? StartupPaths { get; set; }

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
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            desktop.Exit += OnDesktopExit;

            InitializeServices(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void InitializeServices(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var paths = StartupPaths ?? new PortablePaths();
        var collection = new ServiceCollection();
        collection.AddSingleton(paths);
        collection.AddSingleton<DiagnosticLogger>();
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
        else
        {
            ShowSettingsWindow();
        }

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

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, bool isVisible)
    {
        // DESIGN.md §4.6: Custom-styled minimal tray context menu (Settings / Exit STool only).
        _trayMenuWindow = new TrayMenuWindow(
            onOpenSettings: () => ShowSettingsWindow(),
            onExitApp: () => desktop.Shutdown());

        _trayIcon = _services!.GetRequiredService<WindowsTrayIconService>();
        _trayIcon.LeftClicked += () => Dispatcher.UIThread.Post(() =>
        {
            _trayMenuWindow?.Dismiss();
            ShowSettingsWindow();
        });
        _trayIcon.RightClicked += (px, py) => Dispatcher.UIThread.Post(() =>
        {
            _trayMenuWindow?.ShowAtPhysicalCursor(px, py);
        });
        _trayIcon.SystemThemeChanged += () => Dispatcher.UIThread.Post(() =>
        {
            _trayIcon?.UpdateIcon(AppIconFactory.CreateTrayIconPngBytes());
        });
        ActualThemeVariantChanged += (_, _) =>
        {
            _trayIcon?.UpdateIcon(AppIconFactory.CreateTrayIconPngBytes());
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
        if (_settingsViewModel is null) return;

        if (initialTabIndex.HasValue)
        {
            _settingsViewModel.SelectedTabIndex = initialTabIndex.Value;
        }

        _settingsWindow ??= new SettingsWindow(_settingsViewModel);
        WindowPresentationHelper.PresentSmoothly(_settingsWindow);
    }

    private void ShowTranslationWindow(string? initialSourceText = null)
    {
        if (_translationViewModel is null) return;

        _translationWindow ??= new TranslationWindow(_translationViewModel);
        if (!string.IsNullOrWhiteSpace(initialSourceText))
        {
            _translationViewModel.LoadSourceAndTranslate(initialSourceText);
        }

        WindowPresentationHelper.PresentSmoothly(_translationWindow, () => _translationWindow.FocusInput());
    }

    private void ShowClipboardWindow()
    {
        if (_clipboardViewModel is null) return;

        _clipboardWindow ??= new ClipboardWindow(_clipboardViewModel);
        // Populate records & cached thumbnails BEFORE revealing window so Frame 1 renders full content.
        _clipboardViewModel.RefreshList();
        WindowPresentationHelper.PresentSmoothly(_clipboardWindow, () => _clipboardWindow.FocusSearch());
    }

    private void ShowLanTransferWindow()
    {
        _ = ShowLanTransferWindowAsync();
    }

    private async Task ShowLanTransferWindowAsync()
    {
        if (_lanTransferViewModel is null || _isOpeningLanTransfer) return;
        _isOpeningLanTransfer = true;
        try
        {
            _lanTransferWindow ??= new LanTransferWindow(
                _lanTransferViewModel,
                notice => Dispatcher.UIThread.Post(() =>
                {
                    if (_settingsWindow is { IsVisible: true })
                    {
                        _settingsWindow.ShowFeedback(notice, FeedbackTone.Normal);
                    }
                }));

            if (!_lanTransferWindow.IsVisible)
            {
                // Let Kestrel bind & generate QR/pair code before revealing (250ms cap so UI stays snappy).
                var startTask = _lanTransferWindow.PrepareAndStartAsync();
                await Task.WhenAny(startTask, Task.Delay(250));
            }
            else
            {
                _ = _lanTransferWindow.PrepareAndStartAsync();
            }

            WindowPresentationHelper.PresentSmoothly(_lanTransferWindow);
        }
        finally
        {
            _isOpeningLanTransfer = false;
        }
    }

    private void ShowOcrResultWindow(string recognizedText)
    {
        if (_clipboardService is null) return;

        var win = new OcrResultWindow(
            recognizedText,
            text => _clipboardService.WriteTextAsync(text),
            text => ShowTranslationWindow(text));
        WindowPresentationHelper.PresentSmoothly(win);
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        _screenshotCoordinator?.ForceCloseActive();
        _lanTransferWindow?.ForceClose();
        try { _lanTransferServer?.StopAsync().GetAwaiter().GetResult(); } catch { }
        _clipboardWindow?.ForceClose();
        _clipboardViewModel?.Dispose();
        _translationWindow?.ForceClose();
        _settingsWindow?.ForceClose();
        _trayMenuWindow?.ForceClose();
        _trayIcon?.Dispose();
        _clipboardService?.Dispose();
        _hotkeyService?.Dispose();
        _services?.Dispose();
        _singleInstanceGuard?.Dispose();
    }
}
