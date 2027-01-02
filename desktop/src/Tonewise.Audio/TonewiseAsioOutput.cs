using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Hardened <see cref="IWavePlayer"/> wrapper for NAudio <see cref="AsioOut"/> that hosts all
/// ASIO COM creation/control/disposal on a dedicated STA thread (required by XMOS/Thesycon,
/// RME, Focusrite, ASIO4ALL drivers when invoked from MTA ThreadPool workers).
/// </summary>
internal sealed class TonewiseAsioOutput : IWavePlayer
{
    private readonly BlockingQueueActor _staActor;
    private AsioOut? _asio;
    private int _disposed;
    private float _volume = 1.0f;

    public TonewiseAsioOutput(string driverName)
    {
        if (string.IsNullOrWhiteSpace(driverName))
        {
            throw new ArgumentException("ASIO driver name cannot be empty.", nameof(driverName));
        }
        _staActor = new BlockingQueueActor("Tonewise-AsioSta");
        try
        {
            _staActor.Invoke(() =>
            {
                var asio = new AsioOut(driverName);
                asio.PlaybackStopped += OnAsioPlaybackStopped;
                _asio = asio;
            });
        }
        catch
        {
            _staActor.Dispose();
            throw;
        }
    }

    public float Volume
    {
        get => _volume;
        set => _volume = value;
    }

    public PlaybackState PlaybackState =>
        Volatile.Read(ref _disposed) != 0 ? PlaybackState.Stopped : (_asio?.PlaybackState ?? PlaybackState.Stopped);

    public WaveFormat OutputWaveFormat =>
        _asio?.OutputWaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public bool IsSampleRateSupported(int sampleRateHz)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        return _staActor.Invoke(() =>
        {
            try
            {
                return _asio?.IsSampleRateSupported(sampleRateHz) ?? false;
            }
            catch
            {
                return true;
            }
        });
    }

    public void Init(IWaveProvider waveProvider)
    {
        ArgumentNullException.ThrowIfNull(waveProvider);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _staActor.Invoke(() =>
        {
            if (_asio is null) throw new ObjectDisposedException(nameof(TonewiseAsioOutput));
            bool supported;
            try
            {
                supported = _asio.IsSampleRateSupported(waveProvider.WaveFormat.SampleRate);
            }
            catch
            {
                supported = true;
            }
            if (!supported)
            {
                throw new NotSupportedException(
                    $"ASIO driver does not support sample rate {waveProvider.WaveFormat.SampleRate} Hz.");
            }
            _asio.Init(waveProvider);
        });
    }

    public void Play()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _staActor.Invoke(() => _asio?.Play());
    }

    public void Stop()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _staActor.Invoke(() => _asio?.Stop());
    }

    public void Pause()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _staActor.Invoke(() => _asio?.Pause());
    }

    private void OnAsioPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        PlaybackStopped?.Invoke(this, e);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _staActor.Invoke(() =>
            {
                if (_asio is null) return;
                _asio.PlaybackStopped -= OnAsioPlaybackStopped;
                try { _asio.Stop(); } catch { }
                try { _asio.Dispose(); } catch { }
                _asio = null;
            });
        }
        catch
        {
            // Ignore shutdown races
        }
        _staActor.Dispose();
    }

    internal sealed class BlockingQueueActor : IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        private int _disposed;

        public BlockingQueueActor(string name)
        {
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = name,
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        private void RunLoop()
        {
            foreach (var work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }

        public void Invoke(Action action)
        {
            Invoke(() => { action(); return 0; });
        }

        public T Invoke<T>(Func<T> func, int timeoutMs = 3000)
        {
            if (Thread.CurrentThread == _thread)
            {
                return func();
            }
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using var done = new ManualResetEventSlim(false);
            T? result = default;
            Exception? err = null;
            int abandoned = 0;
            try
            {
                _queue.Add(() =>
                {
                    if (Volatile.Read(ref abandoned) != 0)
                    {
                        return;
                    }
                    try { result = func(); }
                    catch (Exception ex) { err = ex; }
                    finally
                    {
                        try { done.Set(); } catch (ObjectDisposedException) { }
                    }
                });
            }
            catch (InvalidOperationException)
            {
                return default!;
            }
            if (!done.Wait(timeoutMs))
            {
                Interlocked.Exchange(ref abandoned, 1);
                throw new TimeoutException($"ASIO STA actor call timed out after {timeoutMs} ms.");
            }
            if (err is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(err);
            }
            return result!;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _queue.CompleteAdding();
            if (Thread.CurrentThread != _thread)
            {
                _ = _thread.Join(2000);
            }
            _queue.Dispose();
        }
    }
}
