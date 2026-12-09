using System.Threading;

namespace STool.Platform.Windows;

public sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\STool_v2_SingleInstance";
    private const string WakeEventName = @"Local\STool_v2_WakeSettings";

    private Mutex? _mutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _cts;
    private Thread? _listenerThread;
    private bool _disposed;

    public bool IsPrimaryInstance { get; private set; }

    public event Action? SecondaryInstanceActivated;

    public bool TryAcquire()
    {
        bool createdNew;
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out createdNew);
        }
        catch (UnauthorizedAccessException)
        {
            // Existing primary instance is running under a higher elevation level.
            SignalPrimaryInstance();
            IsPrimaryInstance = false;
            return false;
        }

        if (!createdNew)
        {
            _mutex.Dispose();
            _mutex = null;
            SignalPrimaryInstance();
            IsPrimaryInstance = false;
            return false;
        }

        IsPrimaryInstance = true;
        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _cts = new CancellationTokenSource();
            _listenerThread = new Thread(ListenLoop)
            {
                Name = "STool.SingleInstanceWake",
                IsBackground = true
            };
            _listenerThread.Start();
        }
        catch
        {
            // Non-fatal: single-instance mutex is still held even if wake event fails.
        }

        return true;
    }

    private static void SignalPrimaryInstance()
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting(WakeEventName);
            existing.Set();
        }
        catch
        {
            // Existing instance might be starting up or shutting down.
        }
    }

    private void ListenLoop()
    {
        if (_wakeEvent is null || _cts is null) return;
        var handles = new WaitHandle[] { _wakeEvent, _cts.Token.WaitHandle };

        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0)
                {
                    SecondaryInstanceActivated?.Invoke();
                }
                else
                {
                    break;
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                // Keep listening until cancelled.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _cts?.Cancel(); } catch { }
        try { _listenerThread?.Join(500); } catch { }
        try { _wakeEvent?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }

        if (_mutex is not null)
        {
            try
            {
                if (IsPrimaryInstance)
                {
                    _mutex.ReleaseMutex();
                }
            }
            catch
            {
                // Ignore if already abandoned.
            }
            finally
            {
                _mutex.Dispose();
                _mutex = null;
            }
        }
    }
}
