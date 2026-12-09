using Avalonia.Threading;
using STool.Core.Diagnostics;
using STool.Platform.Windows.Capture;

namespace STool.Overlay;

/// <summary>
/// Anti-zombie screenshot session coordinator (ARCHITECTURE.md §2.3):
/// - Captures screen + window snap rects OFF the UI thread.
/// - Marks active ONLY AFTER overlay.Show() succeeds.
/// - Guarantees cleanup and state reset on any exception.
/// </summary>
public sealed class ScreenshotSessionCoordinator
{
    private readonly ScreenCaptureService _captureService;
    private readonly DiagnosticLogger _logger;
    private readonly ScreenshotSessionCallbacks _callbacks;
    private readonly object _gate = new();
    private readonly List<PinWindow> _openPins = [];

    private bool _isLaunchingOrActive;
    private bool _isShuttingDown;
    private ScreenshotOverlayWindow? _activeOverlay;

    public ScreenshotSessionCoordinator(
        ScreenCaptureService captureService,
        DiagnosticLogger logger,
        ScreenshotSessionCallbacks callbacks)
    {
        _captureService = captureService;
        _logger = logger;
        _callbacks = callbacks;
    }

    internal void RegisterPinWindow(PinWindow pin)
    {
        lock (_gate)
        {
            if (_isShuttingDown)
            {
                pin.Close();
                return;
            }

            _openPins.Add(pin);
        }

        pin.Closed += (_, _) =>
        {
            lock (_gate)
            {
                _openPins.Remove(pin);
            }
        };
    }

    public async Task TriggerScreenshotAsync()
    {
        lock (_gate)
        {
            if (_isLaunchingOrActive || _isShuttingDown) return;
            _isLaunchingOrActive = true;
        }

        try
        {
            // Capture desktop pixels and window snap bounds off the UI thread.
            var (frame, snapRects) = await Task.Run(() =>
            {
                var captured = _captureService.CaptureVirtualScreenSync();
                var rects = WindowSnapService.CaptureVisibleWindowRects(
                    captured.VirtualLeft,
                    captured.VirtualTop,
                    captured.Width,
                    captured.Height);
                return (captured, rects);
            });

            lock (_gate)
            {
                if (_isShuttingDown)
                {
                    _isLaunchingOrActive = false;
                    return;
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                lock (_gate)
                {
                    if (_isShuttingDown)
                    {
                        _isLaunchingOrActive = false;
                        return;
                    }
                }

                ScreenshotOverlayWindow? overlay = null;
                var closedSynchronously = false;
                try
                {
                    overlay = new ScreenshotOverlayWindow(frame, snapRects, _callbacks, RegisterPinWindow);
                    overlay.Closed += (_, _) =>
                    {
                        closedSynchronously = true;
                        lock (_gate)
                        {
                            if (_activeOverlay == overlay)
                            {
                                _activeOverlay = null;
                            }

                            _isLaunchingOrActive = false;
                        }
                    };

                    overlay.Show();

                    // Register active overlay ONLY AFTER Show() succeeds and hasn't already closed.
                    lock (_gate)
                    {
                        if (!closedSynchronously && !_isShuttingDown)
                        {
                            _activeOverlay = overlay;
                        }
                        else if (_isShuttingDown && !closedSynchronously)
                        {
                            overlay.CloseSafely();
                        }
                    }
                }
                catch
                {
                    overlay?.CloseSafely();
                    overlay?.ReleaseResources();
                    lock (_gate)
                    {
                        _activeOverlay = null;
                        _isLaunchingOrActive = false;
                    }

                    throw;
                }
            });
        }
        catch (Exception ex)
        {
            _logger.Error("Screenshot", "Failed to start screenshot overlay session", ex);
            lock (_gate)
            {
                _activeOverlay = null;
                _isLaunchingOrActive = false;
            }

            _callbacks.ShowSystemFeedback?.Invoke($"截图启动失败：{ex.Message}", true);
        }
    }

    public void ForceCloseActive()
    {
        ScreenshotOverlayWindow? current;
        List<PinWindow> pins;
        lock (_gate)
        {
            _isShuttingDown = true;
            current = _activeOverlay;
            _activeOverlay = null;
            pins = [.. _openPins];
            _openPins.Clear();
        }

        void CloseAllOnUi()
        {
            if (current is not null)
            {
                current.CloseSafely();
                current.ReleaseResources();
            }

            foreach (var pin in pins)
            {
                try { pin.Close(); } catch { }
            }
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseAllOnUi();
        }
        else
        {
            Dispatcher.UIThread.Post(CloseAllOnUi);
        }
    }
}
