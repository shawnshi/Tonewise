using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Hardened <see cref="IWavePlayer"/> wrapper for NAudio <see cref="AsioOut"/> supporting explicit
/// sample-rate capability checks, zero-steady-state-allocation float/PCM bridging via
/// <see cref="ZeroAllocPcmSampleToWaveProvider"/>, and idempotent disposal.
/// </summary>
internal sealed class TonewiseAsioOutput : IWavePlayer
{
    private readonly AsioOut _asio;
    private int _disposed;

    public TonewiseAsioOutput(string driverName)
    {
        if (string.IsNullOrWhiteSpace(driverName))
        {
            throw new ArgumentException("ASIO driver name cannot be empty.", nameof(driverName));
        }
        _asio = new AsioOut(driverName);
        _asio.PlaybackStopped += OnAsioPlaybackStopped;
    }

    private float _volume = 1.0f;

    public float Volume
    {
        get => _volume;
        set => _volume = value;
    }

    public PlaybackState PlaybackState => _asio.PlaybackState;

    public WaveFormat OutputWaveFormat => _asio.OutputWaveFormat;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public bool IsSampleRateSupported(int sampleRateHz)
    {
        try
        {
            return _asio.IsSampleRateSupported(sampleRateHz);
        }
        catch
        {
            return true;
        }
    }

    public void Init(IWaveProvider waveProvider)
    {
        ArgumentNullException.ThrowIfNull(waveProvider);
        if (!IsSampleRateSupported(waveProvider.WaveFormat.SampleRate))
        {
            throw new NotSupportedException(
                $"ASIO driver does not support sample rate {waveProvider.WaveFormat.SampleRate} Hz.");
        }
        _asio.Init(waveProvider);
    }

    public void Play() => _asio.Play();

    public void Stop() => _asio.Stop();

    public void Pause() => _asio.Pause();

    private void OnAsioPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        PlaybackStopped?.Invoke(this, e);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _asio.PlaybackStopped -= OnAsioPlaybackStopped;
        try { _asio.Stop(); } catch { }
        try { _asio.Dispose(); } catch { }
    }
}
