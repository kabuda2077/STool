using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using STool.App.Services;
using STool.Platform.Windows;
using STool.Platform.Windows.Capture;

namespace STool.App.Views;

/// <summary>
/// Custom STool v2 tray context menu (DESIGN.md §4.6):
/// Pure-text two-item floating surface ("设置" / "退出 STool") with full-bleed 1px divider,
/// concentric 10px/6px radii, unclipped soft shadow, and light-dismiss on outside click or Esc.
/// </summary>
public partial class TrayMenuWindow : Window
{
    private const double ShadowPadLeft = 14;
    private const double ShadowPadTop = 12;
    private const double ShadowPadRight = 14;
    private const double ShadowPadBottom = 16;

    private readonly Action _onOpenSettings;
    private readonly Action _onExitApp;
    private int _anchorPhysicalX;
    private int _anchorPhysicalY;
    private bool _allowClose;

    public TrayMenuWindow()
    {
        InitializeComponent();
        WindowPresentationHelper.AttachDpiHairlines(this);
        _onOpenSettings = static () => { };
        _onExitApp = static () => { };
    }

    public TrayMenuWindow(Action onOpenSettings, Action onExitApp) : this()
    {
        _onOpenSettings = onOpenSettings;
        _onExitApp = onExitApp;

        Opened += OnMenuOpened;
        Deactivated += (_, _) => Dismiss();
        KeyDown += OnMenuKeyDown;
        Closing += OnMenuClosing;
    }

    private void OnMenuClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            return;
        }

        // Prevent Alt+F4 from permanently destroying the reused tray menu window.
        e.Cancel = true;
        Dismiss();
    }

    public void ShowAtPhysicalCursor(int physicalX, int physicalY)
    {
        _anchorPhysicalX = physicalX;
        _anchorPhysicalY = physicalY;

        if (TryGetPlatformHandle() is { Handle: var preHwnd } && preHwnd != 0)
        {
            WindowsDwmHelper.DisableNativeFrame(preHwnd);
        }

        PositionNearAnchor();

        if (!IsVisible)
        {
            Show();
        }
        else
        {
            PositionNearAnchor();
        }

        if (TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != 0)
        {
            WindowsDwmHelper.DisableNativeFrame(hwnd);
            GlobalEscHook.EnsureForeground(hwnd);
        }

        Activate();
    }

    private void OnMenuOpened(object? sender, EventArgs e)
    {
        if (TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != 0)
        {
            WindowsDwmHelper.DisableNativeFrame(hwnd);
            GlobalEscHook.EnsureForeground(hwnd);
        }

        PositionNearAnchor();
        Activate();
    }

    private void PositionNearAnchor()
    {
        var screen = Screens.ScreenFromPoint(new PixelPoint(_anchorPhysicalX, _anchorPhysicalY)) ?? Screens.Primary;
        var scale = Math.Max(0.25, screen?.Scaling ?? RenderScaling);

        var logicalW = Bounds.Width > 1 ? Bounds.Width : 136 + ShadowPadLeft + ShadowPadRight;
        var logicalH = Bounds.Height > 1 ? Bounds.Height : 77 + ShadowPadTop + ShadowPadBottom;

        var totalW = (int)Math.Round(logicalW * scale);
        var totalH = (int)Math.Round(logicalH * scale);
        var padL = (int)Math.Round(ShadowPadLeft * scale);
        var padT = (int)Math.Round(ShadowPadTop * scale);
        var padR = (int)Math.Round(ShadowPadRight * scale);
        var padB = (int)Math.Round(ShadowPadBottom * scale);
        var cardW = Math.Max(1, totalW - padL - padR);
        var cardH = Math.Max(1, totalH - padT - padB);
        var gap = (int)Math.Round(6 * scale);

        // Default: align card bottom-left near cursor, sitting just above the click point / taskbar.
        var cardX = _anchorPhysicalX - cardW / 2;
        var cardY = _anchorPhysicalY - cardH - gap;

        if (screen is not null)
        {
            var work = screen.WorkingArea;
            // If cursor is above working area (top taskbar), open below cursor instead.
            if (cardY < work.Y + gap)
            {
                cardY = _anchorPhysicalY + gap;
            }

            // Clamp visible card strictly inside the monitor working area.
            var minCardX = work.X + gap;
            var maxCardX = work.Right - cardW - gap;
            var minCardY = work.Y + gap;
            var maxCardY = work.Bottom - cardH - gap;

            cardX = Math.Clamp(cardX, minCardX, Math.Max(minCardX, maxCardX));
            cardY = Math.Clamp(cardY, minCardY, Math.Max(minCardY, maxCardY));
        }

        Position = new PixelPoint(cardX - padL, cardY - padT);
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        _onOpenSettings();
    }

    private void OnExitClick(object? sender, RoutedEventArgs e)
    {
        Dismiss();
        _onExitApp();
    }

    private void OnMenuKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismiss();
        }
        else if (e.Key == Key.Down)
        {
            e.Handled = true;
            if (SettingsItemButton.IsFocused)
            {
                ExitItemButton.Focus();
            }
            else
            {
                SettingsItemButton.Focus();
            }
        }
        else if (e.Key == Key.Up)
        {
            e.Handled = true;
            if (ExitItemButton.IsFocused)
            {
                SettingsItemButton.Focus();
            }
            else
            {
                ExitItemButton.Focus();
            }
        }
    }

    public void Dismiss()
    {
        if (IsVisible)
        {
            Hide();
        }
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }
}
