using NAudio.Wave;
using Tonewise.Interop;

namespace Tonewise.Audio;

/// <summary>
/// Native AirPlay 2 realtime ALAC (16-bit / 44.1 kHz / stereo) <see cref="IWavePlayer"/> output backend.
/// Runs a dedicated pump thread reading PCM16 frames from Tonewise's DSP pipeline and feeding
/// <see cref="TonewiseNativeAirPlaySession"/> over the LAN with zero virtual sound cards.
/// </summary>
internal sealed class TonewiseAirPlayOutput : IWavePlayer
{
    private const int SampleRateHz = 44_100;
    private const int Channels = 2;
    private const int ChunkFrames = 352;
    private const int ChunkBytes = ChunkFrames * Channels * sizeof(short);

    private readonly string _host;
    private readonly ushort _port;
    private readonly string _name;
    private readonly uint _latencyMs;
    private readonly Lock _stateLock = new();
    private TonewiseNativeAirPlaySession? _session;
    private IWaveProvider? _waveProvider;
    private Thread? _pumpThread;
    private readonly ManualResetEventSlim _runGate = new(false);
    private volatile bool _stopRequested;
    private volatile bool _paused;
    private int _disposed;
    private float _volume = 1.0f;
    private PlaybackState _playbackState = PlaybackState.Stopped;

    public TonewiseAirPlayOutput(string host, ushort port, string name, uint latencyMs = 250)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _host = host;
        _port = port == 0 ? (ushort)7000 : port;
        _name = string.IsNullOrWhiteSpace(name) ? host : name;
        _latencyMs = Math.Clamp(latencyMs, 150u, 2000u);
        OutputWaveFormat = new WaveFormat(SampleRateHz, 16, Channels);
        _session = TonewiseNativeAirPlaySession.Open(_host, _port, _name, _latencyMs);
    }

    public string DeviceName => _name;
    public string Host => _host;
    public ushort Port => _port;

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0.0f, 1.0f);
    }

    public PlaybackState PlaybackState => _playbackState;

    public WaveFormat OutputWaveFormat { get; }

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    /// <summary>
    /// Maps Tonewise master attenuation (-80..0 dB) into AirPlay 2 RAOP volume (-30..0 dB, or -144 mute).
    /// </summary>
    public static float MapAttenuationDbToAirPlayDb(double attenuationDb, bool muted)
    {
        if (muted || !double.IsFinite(attenuationDb) || attenuationDb <= -79.5)
        {
            return -144.0f;
        }
        double clamped = Math.Clamp(attenuationDb, -80.0, 0.0);
        // Smooth perceptual linear-dB mapping across AirPlay's usable -30..0 dB window.
        float mapped = (float)(clamped * (30.0 / 80.0));
        return Math.Clamp(mapped, -30.0f, 0.0f);
    }

    public bool TrySetVolumeDb(double attenuationDb, bool muted)
    {
        var s = Volatile.Read(ref _session);
        if (s is null || Volatile.Read(ref _disposed) != 0) return false;
        return s.SetVolumeDb(MapAttenuationDbToAirPlayDb(attenuationDb, muted));
    }

    public void Init(IWaveProvider waveProvider)
    {
        ArgumentNullException.ThrowIfNull(waveProvider);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var fmt = waveProvider.WaveFormat;
        if (fmt.SampleRate != SampleRateHz || fmt.Channels != Channels || fmt.BitsPerSample != 16)
        {
            throw new NotSupportedException(
                $"AirPlay 2 output requires 44100 Hz / 16-bit / 2ch PCM (got {fmt.SampleRate} Hz / {fmt.BitsPerSample}-bit / {fmt.Channels}ch)."
            );
        }
        lock (_stateLock)
        {
            _waveProvider = waveProvider;
        }
    }

    public void Play()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_stateLock)
        {
            if (_waveProvider is null)
            {
                throw new InvalidOperationException("TonewiseAirPlayOutput.Init must be called before Play.");
            }
            _stopRequested = false;
            _paused = false;
            _playbackState = PlaybackState.Playing;
            try { _session?.SetPaused(false); } catch { }
            _runGate.Set();
            if (_pumpThread is null)
            {
                _pumpThread = new Thread(PumpLoop)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = $"Tonewise-AirPlay-{_name}",
                };
                _pumpThread.Start();
            }
        }
    }

    public void Pause()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        lock (_stateLock)
        {
            if (_playbackState != PlaybackState.Playing) return;
            _paused = true;
            _playbackState = PlaybackState.Paused;
            _runGate.Reset();
        }
        try { Volatile.Read(ref _session)?.SetPaused(true); } catch { }
    }

    public void Flush()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { Volatile.Read(ref _session)?.Flush(); } catch { }
    }

    public void Stop()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Thread? toJoin;
        lock (_stateLock)
        {
            _stopRequested = true;
            _paused = false;
            _playbackState = PlaybackState.Stopped;
            _runGate.Set();
            toJoin = _pumpThread;
            _pumpThread = null;
        }
        if (toJoin is not null && Thread.CurrentThread != toJoin)
        {
            _ = toJoin.Join(1500);
        }
        try { Volatile.Read(ref _session)?.Flush(); } catch { }
    }

    private void PumpLoop()
    {
        byte[] rawBuf = new byte[ChunkBytes];
        short[] pcmBuf = new short[ChunkFrames * Channels];
        Exception? stopEx = null;
        try
        {
            while (!_stopRequested && Volatile.Read(ref _disposed) == 0)
            {
                if (_paused)
                {
                    _runGate.Wait(100);
                    continue;
                }
                IWaveProvider? wp;
                TonewiseNativeAirPlaySession? session;
                lock (_stateLock)
                {
                    wp = _waveProvider;
                    session = _session;
                }
                if (wp is null || session is null) break;

                int bytesRead = wp.Read(rawBuf, 0, rawBuf.Length);
                if (bytesRead <= 0)
                {
                    break;
                }
                int frames = bytesRead / (Channels * sizeof(short));
                if (frames <= 0)
                {
                    break;
                }
                Buffer.BlockCopy(rawBuf, 0, pcmBuf, 0, frames * Channels * sizeof(short));
                int written = session.WritePcm16(pcmBuf.AsSpan(0, frames * Channels));
                if (written < 0)
                {
                    var status = session.GetStatus();
                    stopEx = new IOException(status.LastError ?? "AirPlay 2 connection lost.");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            stopEx = ex;
        }
        finally
        {
            bool shouldNotify = false;
            lock (_stateLock)
            {
                if (_playbackState != PlaybackState.Stopped)
                {
                    _playbackState = PlaybackState.Stopped;
                    shouldNotify = true;
                }
                if (ReferenceEquals(_pumpThread, Thread.CurrentThread))
                {
                    _pumpThread = null;
                }
            }
            if (shouldNotify || stopEx is not null)
            {
                PlaybackStopped?.Invoke(this, new StoppedEventArgs(stopEx));
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Thread? toJoin;
        TonewiseNativeAirPlaySession? session;
        lock (_stateLock)
        {
            _stopRequested = true;
            _paused = false;
            _playbackState = PlaybackState.Stopped;
            _runGate.Set();
            toJoin = _pumpThread;
            _pumpThread = null;
            session = _session;
            _session = null;
        }
        if (toJoin is not null && Thread.CurrentThread != toJoin)
        {
            _ = toJoin.Join(1500);
        }
        try { session?.Dispose(); } catch { }
        _runGate.Dispose();
    }
}
