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

    private bool _isLaunchingOrActive;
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

    public async Task TriggerScreenshotAsync()
    {
        lock (_gate)
        {
            if (_isLaunchingOrActive) return;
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

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                ScreenshotOverlayWindow? overlay = null;
                try
                {
                    overlay = new ScreenshotOverlayWindow(frame, snapRects, _callbacks);
                    overlay.Closed += (_, _) =>
                    {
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

                    // Register active overlay ONLY AFTER Show() succeeds.
                    lock (_gate)
                    {
                        _activeOverlay = overlay;
                    }
                }
                catch
                {
                    overlay?.CloseSafely();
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
        lock (_gate)
        {
            current = _activeOverlay;
        }

        if (current is not null)
        {
            Dispatcher.UIThread.Post(current.CloseSafely);
        }
    }
}
