using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Custom low-latency WASAPI render loop replacing NAudio's <c>WasapiOut</c> so that:
/// 1) <see cref="Pause"/> stops and resets <see cref="AudioClient"/> immediately instead of leaving hardware DMA looping an unrefreshed ring;
/// 2) <c>AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED</c> re-initialization re-applies <c>AudioCategory_Media</c> and records exact hardware buffer duration;
/// 3) EOF drains the full active Exclusive ping-pong / Shared ring before stopping <see cref="AudioClient"/>;
/// 4) The render thread registers MMCSS <c>"Pro Audio"</c> Critical priority for its entire lifetime.
/// </summary>
internal sealed class TonewiseWasapiOut : IWavePlayer
{
    private const int AudclntEBufferSizeNotAligned = unchecked((int)0x88890019);

    private readonly MMDevice _mmDevice;
    private readonly AudioClientShareMode _shareMode;
    private readonly bool _isUsingEventSync;
    private readonly int _requestedLatencyMs;
    private readonly ManualResetEventSlim _resumeEvent = new(false);
    private readonly ManualResetEventSlim _pauseAckEvent = new(false);

    private AudioClient _audioClient;
    private AudioRenderClient? _renderClient;
    private IWaveProvider? _sourceProvider;
    private EventWaitHandle? _frameEventWaitHandle;
    private Thread? _playThread;
    private byte[] _readBuffer = [];

    private int _deviceDefaultPeriodMs = 10;
    private int _bytesPerFrame;
    private bool _dmoResamplerNeeded;
    private bool _mediaCategoryRequested;
    private int _playbackState = (int)PlaybackState.Stopped;
    private int _disposed;

    public TonewiseWasapiOut(MMDevice device, AudioClientShareMode shareMode, bool useEventSync, int latencyMilliseconds)
    {
        _mmDevice = device ?? throw new ArgumentNullException(nameof(device));
        _audioClient = device.AudioClient;
        _shareMode = shareMode;
        _isUsingEventSync = useEventSync;
        _requestedLatencyMs = Math.Clamp(latencyMilliseconds, 10, 500);
        OutputWaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    }

    public PlaybackState PlaybackState => (PlaybackState)Volatile.Read(ref _playbackState);

    public WaveFormat OutputWaveFormat { get; private set; }

    public int ActualBufferFrames { get; private set; }

    public int ActualBufferLatencyMs { get; private set; }

    public int SinglePullPeriodMs =>
        !_isUsingEventSync
            ? Math.Max(ActualBufferLatencyMs / 2, 5)
            : (_shareMode == AudioClientShareMode.Exclusive
                ? ActualBufferLatencyMs
                : Math.Max(10, _deviceDefaultPeriodMs));

    public int EffectiveDrainLatencyMs =>
        (_shareMode == AudioClientShareMode.Exclusive && _isUsingEventSync)
            ? ActualBufferLatencyMs * 2
            : ActualBufferLatencyMs;

    public bool IsExclusiveEventSync => _shareMode == AudioClientShareMode.Exclusive && _isUsingEventSync;

    public float Volume
    {
        get => 1.0f;
        set { }
    }

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public bool TryConfigureMediaCategory()
    {
        _mediaCategoryRequested = true;
        return WasapiMediaCategoryHelper.TryConfigureAudioClientMediaCategory(_audioClient);
    }

    public void Init(IWaveProvider waveProvider)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _sourceProvider = waveProvider ?? throw new ArgumentNullException(nameof(waveProvider));
        OutputWaveFormat = waveProvider.WaveFormat;

        try
        {
            long defaultPeriodRef = _audioClient.DefaultDevicePeriod;
            _deviceDefaultPeriodMs = defaultPeriodRef > 0
                ? Math.Max(3, (int)Math.Ceiling(defaultPeriodRef / 10_000.0))
                : 10;
        }
        catch
        {
            _deviceDefaultPeriodMs = 10;
        }

        _dmoResamplerNeeded = false;
        if (_shareMode == AudioClientShareMode.Exclusive)
        {
            // Never silently insert Microsoft ResamplerDmoStream in Exclusive mode; fail cleanly
            // so TonewiseAudioEngine drops back to its 64-bit 128-tap Sinc Shared pipeline.
            if (!_audioClient.IsFormatSupported(_shareMode, OutputWaveFormat, out _))
            {
                throw new NotSupportedException(
                    $"WASAPI Exclusive endpoint rejected native format {OutputWaveFormat}.");
            }
        }
        else
        {
            if (!_audioClient.IsFormatSupported(_shareMode, OutputWaveFormat, out var closestMatch))
            {
                OutputWaveFormat = closestMatch ?? _audioClient.MixFormat;
                using (new ResamplerDmoStream(waveProvider, OutputWaveFormat)) { }
                _dmoResamplerNeeded = true;
            }
        }

        long latencyRefTimes = _requestedLatencyMs * 10_000L;
        if (_isUsingEventSync)
        {
            if (_shareMode == AudioClientShareMode.Shared)
            {
                _audioClient.Initialize(
                    AudioClientShareMode.Shared,
                    AudioClientStreamFlags.EventCallback,
                    latencyRefTimes,
                    0,
                    OutputWaveFormat,
                    Guid.Empty);
            }
            else
            {
                try
                {
                    _audioClient.Initialize(
                        AudioClientShareMode.Exclusive,
                        AudioClientStreamFlags.EventCallback,
                        latencyRefTimes,
                        latencyRefTimes,
                        OutputWaveFormat,
                        Guid.Empty);
                }
                catch (COMException ex) when (ex.ErrorCode == AudclntEBufferSizeNotAligned)
                {
                    int alignedFrames = _audioClient.BufferSize;
                    long alignedRefTimes = (long)((10_000_000.0 / OutputWaveFormat.SampleRate * alignedFrames) + 0.5);
                    _audioClient.Dispose();
                    _audioClient = _mmDevice.AudioClient;
                    if (_mediaCategoryRequested)
                    {
                        _ = WasapiMediaCategoryHelper.TryConfigureAudioClientMediaCategory(_audioClient);
                    }
                    _audioClient.Initialize(
                        AudioClientShareMode.Exclusive,
                        AudioClientStreamFlags.EventCallback,
                        alignedRefTimes,
                        alignedRefTimes,
                        OutputWaveFormat,
                        Guid.Empty);
                }
            }

            _frameEventWaitHandle?.Dispose();
            _frameEventWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset);
            _audioClient.SetEventHandle(_frameEventWaitHandle.SafeWaitHandle.DangerousGetHandle());
        }
        else if (_shareMode == AudioClientShareMode.Exclusive)
        {
            try
            {
                _audioClient.Initialize(
                    AudioClientShareMode.Exclusive,
                    AudioClientStreamFlags.None,
                    latencyRefTimes,
                    0,
                    OutputWaveFormat,
                    Guid.Empty);
            }
            catch (COMException ex) when (ex.ErrorCode == AudclntEBufferSizeNotAligned)
            {
                int alignedFrames = _audioClient.BufferSize;
                long alignedRefTimes = (long)((10_000_000.0 / OutputWaveFormat.SampleRate * alignedFrames) + 0.5);
                _audioClient.Dispose();
                _audioClient = _mmDevice.AudioClient;
                if (_mediaCategoryRequested)
                {
                    _ = WasapiMediaCategoryHelper.TryConfigureAudioClientMediaCategory(_audioClient);
                }
                _audioClient.Initialize(
                    AudioClientShareMode.Exclusive,
                    AudioClientStreamFlags.None,
                    alignedRefTimes,
                    0,
                    OutputWaveFormat,
                    Guid.Empty);
            }
        }
        else
        {
            _audioClient.Initialize(
                _shareMode,
                AudioClientStreamFlags.None,
                latencyRefTimes,
                0,
                OutputWaveFormat,
                Guid.Empty);
        }

        ActualBufferFrames = Math.Max(1, _audioClient.BufferSize);
        ActualBufferLatencyMs = Math.Max(1, (int)Math.Ceiling(ActualBufferFrames * 1000.0 / Math.Max(OutputWaveFormat.SampleRate, 1)));
        _bytesPerFrame = Math.Max(1, OutputWaveFormat.Channels * (OutputWaveFormat.BitsPerSample / 8));
        _renderClient = _audioClient.AudioRenderClient;

        int requiredBytes = ActualBufferFrames * _bytesPerFrame;
        if (_readBuffer.Length < requiredBytes)
        {
            _readBuffer = new byte[requiredBytes];
        }
    }

    private WaveFormat GetFallbackFormat()
    {
        int sr = OutputWaveFormat.SampleRate;
        int ch = OutputWaveFormat.Channels;
        foreach (int bits in new[] { 32, 24, 16 })
        {
            var candidate = new WaveFormat(sr, bits, ch);
            if (_audioClient.IsFormatSupported(_shareMode, candidate))
            {
                return candidate;
            }
        }
        return _audioClient.MixFormat;
    }

    public void Play()
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        int current = Volatile.Read(ref _playbackState);
        if (current == (int)PlaybackState.Playing)
        {
            return;
        }

        if (current == (int)PlaybackState.Stopped)
        {
            _pauseAckEvent.Reset();
            Volatile.Write(ref _playbackState, (int)PlaybackState.Playing);
            _resumeEvent.Set();
            _playThread = new Thread(PlayThread)
            {
                IsBackground = true,
                Name = "Tonewise-WasapiRender",
            };
            _playThread.Start();
        }
        else
        {
            _pauseAckEvent.Reset();
            Volatile.Write(ref _playbackState, (int)PlaybackState.Playing);
            _resumeEvent.Set();
        }
    }

    public void Pause()
    {
        if (Volatile.Read(ref _playbackState) != (int)PlaybackState.Playing)
        {
            return;
        }

        _pauseAckEvent.Reset();
        _resumeEvent.Reset();
        Volatile.Write(ref _playbackState, (int)PlaybackState.Paused);
        try { _frameEventWaitHandle?.Set(); } catch { }

        if (_playThread is not null && Thread.CurrentThread != _playThread)
        {
            _pauseAckEvent.Wait(Math.Clamp(ActualBufferLatencyMs + 80, 100, 300));
        }
    }

    public void Stop()
    {
        Thread? threadToJoin = _playThread;
        if (Volatile.Read(ref _playbackState) != (int)PlaybackState.Stopped)
        {
            Volatile.Write(ref _playbackState, (int)PlaybackState.Stopped);
            _resumeEvent.Set();
            try { _frameEventWaitHandle?.Set(); } catch { }
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            _ = threadToJoin.Join(2000);
            _playThread = null;
        }
    }

    private void PlayThread()
    {
        using var mmcss = MmcssThreadGuard.RegisterProAudio(MmcssThreadGuard.AvrtPriorityCritical);
        try { Thread.CurrentThread.Priority = ThreadPriority.Highest; } catch { }

        ResamplerDmoStream? resampler = null;
        Exception? capturedException = null;
        try
        {
            IWaveProvider activeProvider = _sourceProvider ?? throw new InvalidOperationException("TonewiseWasapiOut not initialized.");
            if (_dmoResamplerNeeded)
            {
                resampler = new ResamplerDmoStream(activeProvider, OutputWaveFormat);
                activeProvider = resampler;
            }

            if (!StartStreamWithPrefill(activeProvider, out bool prefillHitEof))
            {
                return;
            }

            if (prefillHitEof)
            {
                DrainHardwareRingBeforeStop();
                return;
            }

            int eventWaitMs = Math.Max(3 * ActualBufferLatencyMs, 50);
            int pollSleepMs = Math.Max(ActualBufferLatencyMs / 2, 5);

            while (Volatile.Read(ref _playbackState) != (int)PlaybackState.Stopped)
            {
                if (Volatile.Read(ref _playbackState) == (int)PlaybackState.Paused)
                {
                    try { _audioClient.Stop(); } catch { }
                    try { _audioClient.Reset(); } catch { }
                    _pauseAckEvent.Set();

                    _resumeEvent.Wait();
                    if (Volatile.Read(ref _playbackState) == (int)PlaybackState.Stopped)
                    {
                        break;
                    }

                    if (!StartStreamWithPrefill(activeProvider, out bool resumeHitEof))
                    {
                        break;
                    }
                    if (resumeHitEof)
                    {
                        DrainHardwareRingBeforeStop();
                        break;
                    }
                    continue;
                }

                if (_isUsingEventSync)
                {
                    bool signaled = _frameEventWaitHandle?.WaitOne(eventWaitMs) ?? false;
                    if (IsExclusiveEventSync && !signaled)
                    {
                        continue;
                    }
                }
                else
                {
                    Thread.Sleep(pollSleepMs);
                }

                if (Volatile.Read(ref _playbackState) != (int)PlaybackState.Playing)
                {
                    continue;
                }

                int framesToFill = IsExclusiveEventSync
                    ? ActualBufferFrames
                    : Math.Max(0, ActualBufferFrames - _audioClient.CurrentPadding);

                if (framesToFill > 10)
                {
                    if (!FillBuffer(activeProvider, framesToFill, out bool hitEof))
                    {
                        DrainHardwareRingBeforeStop();
                        break;
                    }
                    if (hitEof)
                    {
                        DrainHardwareRingBeforeStop();
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            capturedException = ex;
        }
        finally
        {
            try { _audioClient.Stop(); } catch { }
            Volatile.Write(ref _playbackState, (int)PlaybackState.Stopped);
            try { _audioClient.Reset(); } catch { }
            _pauseAckEvent.Set();
            try { resampler?.Dispose(); } catch { }
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(capturedException));
        }
    }

    private bool StartStreamWithPrefill(IWaveProvider activeProvider, out bool hitEof)
    {
        hitEof = false;
        if (Volatile.Read(ref _playbackState) != (int)PlaybackState.Playing)
        {
            return false;
        }

        if (!FillBuffer(activeProvider, ActualBufferFrames, out hitEof))
        {
            return false;
        }

        try { _frameEventWaitHandle?.Reset(); } catch { }
        _audioClient.Start();
        return true;
    }

    private bool FillBuffer(IWaveProvider activeProvider, int frameCount, out bool hitEof)
    {
        hitEof = false;
        if (frameCount <= 0 || _renderClient is null)
        {
            return true;
        }

        int bytesNeeded = frameCount * _bytesPerFrame;
        if (_readBuffer.Length < bytesNeeded)
        {
            _readBuffer = new byte[bytesNeeded];
        }

        int bytesRead = activeProvider.Read(_readBuffer, 0, bytesNeeded);
        if (bytesRead <= 0)
        {
            hitEof = true;
            return false;
        }

        if (bytesRead < bytesNeeded)
        {
            if (activeProvider is DoPStreamProvider dopPad)
            {
                int framesDone = bytesRead / _bytesPerFrame;
                int partialOffset = framesDone * _bytesPerFrame;
                int framesRem = frameCount - framesDone;
                if (framesRem > 0)
                {
                    dopPad.FillDoPSilence(_readBuffer, partialOffset, framesRem);
                }
            }
            else
            {
                Array.Clear(_readBuffer, bytesRead, bytesNeeded - bytesRead);
            }
            hitEof = true;
        }

        IntPtr bufPtr = _renderClient.GetBuffer(frameCount);
        Marshal.Copy(_readBuffer, 0, bufPtr, bytesNeeded);

        if (IsExclusiveEventSync || !hitEof)
        {
            _renderClient.ReleaseBuffer(frameCount, AudioClientBufferFlags.None);
        }
        else
        {
            int validFrames = Math.Clamp((bytesRead + _bytesPerFrame - 1) / _bytesPerFrame, 1, frameCount);
            _renderClient.ReleaseBuffer(validFrames, AudioClientBufferFlags.None);
        }

        return true;
    }

    private void DrainHardwareRingBeforeStop()
    {
        if (Volatile.Read(ref _playbackState) != (int)PlaybackState.Playing || _renderClient is null)
        {
            return;
        }

        if (IsExclusiveEventSync)
        {
            int waitMs = Math.Max(3 * ActualBufferLatencyMs, 50);
            for (int i = 0; i < 2; i++)
            {
                if (_frameEventWaitHandle?.WaitOne(waitMs) != true) break;
                if (Volatile.Read(ref _playbackState) != (int)PlaybackState.Playing) return;

                try
                {
                    IntPtr ptr = _renderClient.GetBuffer(ActualBufferFrames);
                    if (_sourceProvider is DoPStreamProvider dopDrain)
                    {
                        int bytesTotal = ActualBufferFrames * _bytesPerFrame;
                        if (_readBuffer.Length < bytesTotal) _readBuffer = new byte[bytesTotal];
                        dopDrain.FillDoPSilence(_readBuffer, 0, ActualBufferFrames);
                        Marshal.Copy(_readBuffer, 0, ptr, bytesTotal);
                        _renderClient.ReleaseBuffer(ActualBufferFrames, AudioClientBufferFlags.None);
                    }
                    else
                    {
                        _renderClient.ReleaseBuffer(ActualBufferFrames, AudioClientBufferFlags.Silent);
                    }
                }
                catch
                {
                    break;
                }
            }

            if (Volatile.Read(ref _playbackState) == (int)PlaybackState.Playing)
            {
                _frameEventWaitHandle?.WaitOne(Math.Max(ActualBufferLatencyMs + 15, 25));
            }
        }
        else
        {
            int remainingMs = Math.Clamp(ActualBufferLatencyMs + 15, 20, 250);
            while (remainingMs > 0 && Volatile.Read(ref _playbackState) == (int)PlaybackState.Playing)
            {
                int slice = Math.Min(10, remainingMs);
                Thread.Sleep(slice);
                remainingMs -= slice;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        try { _renderClient?.Dispose(); } catch { }
        _renderClient = null;
        try { _audioClient.Dispose(); } catch { }
        try { _frameEventWaitHandle?.Dispose(); } catch { }
        _frameEventWaitHandle = null;
        _resumeEvent.Dispose();
        _pauseAckEvent.Dispose();
    }
}
