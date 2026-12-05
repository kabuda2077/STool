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
using STool.Core.Configuration;
using STool.Core.Diagnostics;
using STool.Core.Security;
using STool.Platform.Windows;

namespace STool.App;

[SuppressMessage("Design", "CA1001", Justification = "Managed resources are disposed in OnDesktopExit.")]
public partial class App : Application
{
    private ServiceProvider? _services;
    private TrayIcon? _trayIcon;
    private SettingsWindow? _settingsWindow;
    private SettingsViewModel? _settingsViewModel;
    private GlobalHotkeyService? _hotkeyService;
    private SingleInstanceGuard? _singleInstanceGuard;

    internal static SingleInstanceGuard? StartupSingleInstanceGuard { get; set; }
    internal static PortablePaths? StartupPaths { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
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
        collection.AddSingleton<GlobalHotkeyService>();

        _services = collection.BuildServiceProvider();

        var logger = _services.GetRequiredService<DiagnosticLogger>();
        var configStore = _services.GetRequiredService<ConfigStore>();
        var loadResult = configStore.Load();
        logger.IsEnabled = loadResult.Config.General.EnableDiagnosticLog;

        if (loadResult.Config.General.AutoStart)
        {
            // Keep portable exe path synced if folder moved.
            AutoStartManager.Sync(enabled: true);
        }

        _hotkeyService = _services.GetRequiredService<GlobalHotkeyService>();
        _hotkeyService.Start();
        var hotkeyResults = _hotkeyService.ApplyBindings(loadResult.Config.General.Hotkeys);
        _hotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;

        HotkeyCapsule.AnyRecordingChanged += recording => _hotkeyService.SetPaused(recording);

        _singleInstanceGuard = StartupSingleInstanceGuard;
        if (_singleInstanceGuard is not null)
        {
            _singleInstanceGuard.SecondaryInstanceActivated += () =>
                Dispatcher.UIThread.Post(ShowSettingsWindow);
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
                if (_trayIcon is not null)
                {
                    _trayIcon.IsVisible = visible;
                }
            });
        _settingsViewModel.UpdateHotkeyConflictStates(hotkeyResults);

        ShowSettingsWindow();

        if (!string.IsNullOrWhiteSpace(loadResult.WarningMessage))
        {
            _settingsWindow?.ShowFeedback(loadResult.WarningMessage, FeedbackTone.Warning);
        }
        else if (hotkeyResults.Values.Any(r => !r.Success))
        {
            var first = hotkeyResults.Values.First(r => !r.Success);
            _settingsWindow?.ShowFeedback(first.ErrorMessage ?? "部分快捷键注册冲突", FeedbackTone.Warning);
        }
    }

    private void SetupTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, bool isVisible)
    {
        var openSettingsItem = new NativeMenuItem("设置");
        openSettingsItem.Click += (_, _) => ShowSettingsWindow();

        var exitItem = new NativeMenuItem("退出 STool");
        exitItem.Click += (_, _) => desktop.Shutdown();

        // DESIGN.md §4.6: Minimal tray context menu (Settings / Exit STool only).
        var menu = new NativeMenu();
        menu.Items.Add(openSettingsItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = AppIconFactory.CreateAppIcon(),
            ToolTipText = "STool",
            Menu = menu,
            IsVisible = isVisible
        };
        _trayIcon.Clicked += (_, _) => ShowSettingsWindow();

        var icons = new TrayIcons { _trayIcon };
        TrayIcon.SetIcons(this, icons);
    }

    private void OnGlobalHotkeyPressed(HotkeyAction action)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (action)
            {
                case HotkeyAction.Settings:
                    ShowSettingsWindow();
                    break;
                case HotkeyAction.Screenshot:
                case HotkeyAction.Translate:
                case HotkeyAction.Clipboard:
                case HotkeyAction.LanTransfer:
                    ShowSettingsWindow();
                    var name = action switch
                    {
                        HotkeyAction.Screenshot => "截图",
                        HotkeyAction.Translate => "翻译",
                        HotkeyAction.Clipboard => "剪贴板",
                        HotkeyAction.LanTransfer => "局域网传输",
                        _ => action.ToString()
                    };
                    _settingsWindow?.ShowFeedback($"{name}模块将在后续阶段接入", FeedbackTone.Normal);
                    break;
            }
        });
    }

    private void ShowSettingsWindow()
    {
        if (_settingsViewModel is null) return;

        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(_settingsViewModel);
        }

        if (!_settingsWindow.IsVisible)
        {
            _settingsWindow.Show();
        }

        if (_settingsWindow.WindowState == WindowState.Minimized)
        {
            _settingsWindow.WindowState = WindowState.Normal;
        }

        _settingsWindow.Activate();
    }

    private void OnDesktopExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        _settingsWindow?.ForceClose();
        _trayIcon?.Dispose();
        _hotkeyService?.Dispose();
        _services?.Dispose();
        _singleInstanceGuard?.Dispose();
    }
}
