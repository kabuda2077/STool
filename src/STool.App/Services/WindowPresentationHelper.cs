using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using STool.Platform.Windows;
using STool.Platform.Windows.Capture;

namespace STool.App.Services;

/// <summary>
/// Per-window DPI physical 1px hairline resource synchronization and DWMWA_CLOAK atomic reveal
/// so desktop windows appear completely rendered in a single frame with zero empty-frame/skeleton flash.
/// </summary>
public static class WindowPresentationHelper
{
    private sealed class PresentationState
    {
        public bool HairlinesAttached;
        public int PresentationGeneration;
    }

    private static readonly ConditionalWeakTable<Window, PresentationState> States = new();

    public static void AttachDpiHairlines(Window window)
    {
        var state = States.GetOrCreateValue(window);
        if (state.HairlinesAttached) return;
        state.HairlinesAttached = true;

        // Pre-apply using primary screen scaling before first Show() so Frame 1 already has exact 1px hairlines.
        var initialScale = window.Screens.Primary?.Scaling ?? window.RenderScaling;
        ApplyHairlineResources(window, initialScale);

        window.Opened += (_, _) => ApplyHairlineResources(window, window.RenderScaling);
        window.ScalingChanged += (_, _) => ApplyHairlineResources(window, window.RenderScaling);
    }

    public static void ApplyHairlineResources(Window window, double renderScaling)
    {
        var scale = Math.Max(1.0, renderScaling);
        var px = 1.0 / scale;

        window.Resources["HairlineSize"] = px;
        window.Resources["HairlineThickness"] = new Thickness(px);
        window.Resources["HairlineTopThickness"] = new Thickness(0, px, 0, 0);
        window.Resources["HairlineBottomThickness"] = new Thickness(0, 0, 0, px);
    }

    /// <summary>
    /// Reveals a desktop window atomically via DWMWA_CLOAK:
    /// Cloaks before Show() so Avalonia completes layout and submits Frame 1 to the GPU invisibly,
    /// then uncloaks in a single frame once presented (with a 120ms safety net).
    /// </summary>
    public static void PresentSmoothly(Window window, Action? afterReveal = null)
    {
        AttachDpiHairlines(window);
        var state = States.GetOrCreateValue(window);
        var generation = ++state.PresentationGeneration;

        if (window.IsVisible)
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            if (window.TryGetPlatformHandle() is { Handle: var visibleHwnd } && visibleHwnd != 0)
            {
                WindowsDwmHelper.SetCloaked(visibleHwnd, false);
                GlobalEscHook.EnsureForeground(visibleHwnd);
            }

            window.Activate();
            afterReveal?.Invoke();
            return;
        }

        var preHwnd = window.TryGetPlatformHandle()?.Handle ?? 0;
        var cloaked = preHwnd != 0 && WindowsDwmHelper.SetCloaked(preHwnd, true);

        try
        {
            window.Show();
        }
        catch
        {
            if (cloaked && preHwnd != 0)
            {
                WindowsDwmHelper.SetCloaked(preHwnd, false);
            }
            throw;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        var revealed = false;
        IDisposable? fallbackTimer = null;

        void Reveal()
        {
            fallbackTimer?.Dispose();
            fallbackTimer = null;

            if (revealed || state.PresentationGeneration != generation) return;
            revealed = true;

            var handle = window.TryGetPlatformHandle()?.Handle ?? 0;
            if (cloaked && handle != 0)
            {
                WindowsDwmHelper.SetCloaked(handle, false);
            }

            if (!window.IsVisible) return;

            if (handle != 0)
            {
                GlobalEscHook.EnsureForeground(handle);
            }

            window.Activate();
            afterReveal?.Invoke();
        }

        if (!cloaked)
        {
            Reveal();
            return;
        }

        // Wait 2 compositor ticks: tick 1 builds & renders visual tree, tick 2 guarantees presentation.
        window.RequestAnimationFrame(_ =>
        {
            if (revealed || state.PresentationGeneration != generation) return;
            window.RequestAnimationFrame(_ => Reveal());
        });

        // Safety fallback so a window can never stay cloaked if compositor callbacks are throttled.
        fallbackTimer = DispatcherTimer.RunOnce(Reveal, TimeSpan.FromMilliseconds(120));
    }
}
