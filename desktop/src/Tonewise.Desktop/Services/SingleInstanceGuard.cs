namespace Tonewise.Desktop.Services;

/// <summary>
/// Process-wide single-instance guard backed by a named Mutex and AutoReset activation event.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\ShawnShi.Tonewise.Desktop.SingleInstance";
    public const string DefaultActivateEventName = @"Local\ShawnShi.Tonewise.Desktop.ActivateEvent";

    private readonly string _activateEventName;
    private Mutex? _mutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _waitHandle;
    private int _disposed;

    public bool IsPrimaryInstance { get; }

    public SingleInstanceGuard(string? mutexName = null, string? activateEventName = null)
    {
        string effectiveMutexName = string.IsNullOrWhiteSpace(mutexName) ? DefaultMutexName : mutexName;
        _activateEventName = string.IsNullOrWhiteSpace(activateEventName) ? DefaultActivateEventName : activateEventName;

        var mutex = new Mutex(initiallyOwned: true, effectiveMutexName, out bool createdNew);
        if (createdNew)
        {
            IsPrimaryInstance = true;
            _mutex = mutex;
            _activateEvent = new EventWaitHandle(initialState: false, EventResetMode.AutoReset, _activateEventName);
        }
        else
        {
            IsPrimaryInstance = false;
            mutex.Dispose();
        }
    }

    public void StartListeningForActivation(Action onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        if (!IsPrimaryInstance || Volatile.Read(ref _disposed) != 0 || _activateEvent is null)
        {
            return;
        }

        var wait = ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, timedOut) =>
            {
                if (!timedOut && Volatile.Read(ref _disposed) == 0)
                {
                    onActivate();
                }
            },
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);

        Interlocked.Exchange(ref _waitHandle, wait)?.Unregister(null);
    }

    public bool SignalPrimaryInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(_activateEventName, out var existingEvent))
            {
                using (existingEvent)
                {
                    return existingEvent.Set();
                }
            }
        }
        catch
        {
            // Best-effort activation signal to primary instance
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _waitHandle, null)?.Unregister(null);
        Interlocked.Exchange(ref _activateEvent, null)?.Dispose();

        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is not null)
        {
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ignore if released from a different thread during teardown
            }
            finally
            {
                mutex.Dispose();
            }
        }
    }
}
