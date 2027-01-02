using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// Lock-free single-producer single-consumer (SPSC) read-ahead ring buffer decoupling synchronous
/// file decoding (FLAC/MP3/AAC/DSD) from real-time WASAPI/ASIO audio pulls and UI position queries.
/// The consumer <see cref="Read"/> method never acquires a mutex or blocks on <see cref="Monitor.Wait"/>.
/// </summary>
public sealed class DecodeReadAheadSampleProvider : ISampleProvider, IDisposable
{
    private readonly Lock _decoderLock = new();
    private readonly AutoResetEvent _spaceEvent = new(false);
    private readonly ManualResetEventSlim _dataReadyEvent = new(false);
    private readonly WaveStream? _waveStream;
    private readonly ISampleProvider _samples;
    private readonly IDisposable? _disposable;

    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly float[] _ringBuffer;
    private readonly int _capacity;
    private readonly float[] _decodeChunk;
    private readonly Thread _producerThread;

    private readonly int _concealFadeFrames;

    private TimeSpan _duration;
    // Monotonic 64-bit SPSC sample indices (never wrap in practice).
    private long _readTotal;
    private long _writeTotal;
    private long _partialFrameSamples;
    private long _consumedFrames;
    private long _underrunCount;
    private readonly float[] _lastFrame;
    private bool _inUnderrun;
    private int _recoveryFadeFramesRemaining;
    private volatile bool _isProAudioMmcssActive;
    private volatile bool _eof;
    private volatile bool _seekInProgress;
    private long _seekGeneration;
    private volatile bool _disposed;

    public DecodeReadAheadSampleProvider(
        WaveStream? waveStream,
        ISampleProvider samples,
        IDisposable? disposable,
        int bufferDurationMs = 800)
    {
        _waveStream = waveStream;
        _samples = samples ?? throw new ArgumentNullException(nameof(samples));
        _disposable = disposable;
        WaveFormat = samples.WaveFormat;

        _channels = Math.Max(WaveFormat.Channels, 1);
        _lastFrame = new float[_channels];
        _sampleRate = Math.Max(WaveFormat.SampleRate, 1);
        _concealFadeFrames = Math.Clamp((int)Math.Round(0.005 * _sampleRate), 64, 1024);
        int effectiveMs = _sampleRate >= 88_200 ? Math.Max(bufferDurationMs, 1500) : bufferDurationMs;
        int clampedMs = Math.Clamp(effectiveMs, 200, 2000);
        long desiredFloats = (long)_sampleRate * _channels * clampedMs / 1000L;
        int minFloats = 8192 * _channels;
        int maxFloats = (2_097_152 / _channels) * _channels;
        int rawCap = (int)Math.Clamp(desiredFloats, minFloats, Math.Max(minFloats, maxFloats));
        _capacity = Math.Max(_channels, (rawCap / _channels) * _channels);
        _ringBuffer = new float[_capacity];

        int maxChunkFrames = _sampleRate >= 88_200 ? 8192 : 4096;
        int chunkFloats = Math.Min(maxChunkFrames * _channels, Math.Max(_channels, _capacity / 4));
        chunkFloats = Math.Max(_channels, (chunkFloats / _channels) * _channels);
        _decodeChunk = new float[chunkFloats];

        _duration = ReadTotalDurationSafely();

        _producerThread = new Thread(ProducerLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "Tonewise-AudioDecode",
        };
        _producerThread.Start();
    }

    public WaveFormat WaveFormat { get; }

    public TimeSpan Position =>
        TimeSpan.FromSeconds(Interlocked.Read(ref _consumedFrames) / (double)_sampleRate);

    public TimeSpan Duration => _duration;

    public long UnderrunCount => Interlocked.Read(ref _underrunCount);

    public int BufferedMs
    {
        get
        {
            long avail = Math.Clamp(Volatile.Read(ref _writeTotal) - Volatile.Read(ref _readTotal), 0L, _capacity);
            return (int)Math.Round(avail / (double)(_channels * _sampleRate) * 1000.0);
        }
    }

    public double BufferFillRatio
    {
        get
        {
            long avail = Math.Clamp(Volatile.Read(ref _writeTotal) - Volatile.Read(ref _readTotal), 0L, _capacity);
            return _capacity > 0 ? Math.Clamp(avail / (double)_capacity, 0.0, 1.0) : 0.0;
        }
    }

    public bool IsProAudioMmcssActive => _isProAudioMmcssActive;

    internal int ConcealFadeFrameCount => _concealFadeFrames;

    /// <summary>
    /// Waits briefly (control thread only, never RT callback) for the background decoder thread to
    /// pre-populate the ring buffer before starting WASAPI/ASIO output.
    /// </summary>
    public void PrewarmInitialBuffer(int targetMs = 80, int maxWaitMs = 120)
    {
        if (_disposed) return;
        int targetSamples = Math.Min(
            _capacity / 2,
            Math.Max(_channels * 256, (int)((long)_sampleRate * _channels * Math.Clamp(targetMs, 10, 400) / 1000L)));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!_disposed && !_eof && !_seekInProgress)
        {
            long avail = Volatile.Read(ref _writeTotal) - Volatile.Read(ref _readTotal);
            if (avail >= targetSamples) break;
            int remaining = maxWaitMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0) break;
            _dataReadyEvent.Wait(Math.Min(remaining, 10));
            _dataReadyEvent.Reset();
        }
    }

    public void Seek(double fraction)
    {
        if (_disposed) return;
        double clamped = Math.Clamp(fraction, 0.0, 1.0);

        _seekInProgress = true;
        Interlocked.Increment(ref _seekGeneration);
        _spaceEvent.Set();

        try
        {
            lock (_decoderLock)
            {
                if (_disposed) return;

                long targetFrame = 0;
                if (_waveStream is not null && _waveStream.TotalTime.TotalSeconds > 0)
                {
                    TimeSpan targetTime = TimeSpan.FromSeconds(_waveStream.TotalTime.TotalSeconds * clamped);
                    _waveStream.CurrentTime = targetTime;
                    targetFrame = (long)Math.Round(targetTime.TotalSeconds * _sampleRate);
                    _duration = _waveStream.TotalTime;
                }
                else if (_samples is AudioFileReader afr && afr.TotalTime.TotalSeconds > 0)
                {
                    TimeSpan targetTime = TimeSpan.FromSeconds(afr.TotalTime.TotalSeconds * clamped);
                    afr.CurrentTime = targetTime;
                    targetFrame = (long)Math.Round(targetTime.TotalSeconds * _sampleRate);
                    _duration = afr.TotalTime;
                }
                else if (_samples is DsdStreamReader dsd)
                {
                    dsd.SeekFraction(clamped);
                    targetFrame = (long)Math.Round(dsd.CurrentTime.TotalSeconds * _sampleRate);
                    _duration = dsd.TotalTime;
                }

                // Reset SPSC indices cleanly while consumer is emitting concealment silence.
                long curRead = Volatile.Read(ref _readTotal);
                Volatile.Write(ref _writeTotal, curRead);
                _partialFrameSamples = 0;
                _inUnderrun = false;
                _recoveryFadeFramesRemaining = 0;
                Array.Clear(_lastFrame);
                _eof = false;
                Interlocked.Exchange(ref _consumedFrames, Math.Max(0L, targetFrame));
            }
        }
        finally
        {
            _seekInProgress = false;
            _spaceEvent.Set();
        }
    }

    /// <summary>
    /// Lock-free real-time consumer read: never takes a mutex and never calls Monitor.Wait.
    /// Emits a clickless cosine concealment fade-out if a seek or transient underrun occurs.
    /// </summary>
    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        int totalRead = 0;

        while (totalRead < count)
        {
            if (_disposed) break;

            if (_seekInProgress)
            {
                int remaining = count - totalRead;
                EmitConcealmentFadeOut(buffer, offset + totalRead, remaining);
                totalRead += remaining;
                break;
            }

            long seekGenBefore = Volatile.Read(ref _seekGeneration);
            long r = Volatile.Read(ref _readTotal);
            long w = Volatile.Read(ref _writeTotal);
            long availLong = w - r;

            if (availLong > 0)
            {
                int avail = (int)Math.Min(availLong, _capacity);
                int toCopy = Math.Min(count - totalRead, avail);
                int readIdx = (int)(r % _capacity);
                if (readIdx < 0) readIdx += _capacity;
                int first = Math.Min(toCopy, _capacity - readIdx);
                CopyFloatSamples(_ringBuffer, readIdx, buffer, offset + totalRead, first);
                int second = toCopy - first;
                if (second > 0)
                {
                    CopyFloatSamples(_ringBuffer, 0, buffer, offset + totalRead + first, second);
                }
                // Guard against concurrent Seek resetting writeTotal mid-copy (including full Seek completion!).
                if (_seekInProgress || Volatile.Read(ref _seekGeneration) != seekGenBefore)
                {
                    EmitConcealmentFadeOut(buffer, offset + totalRead, toCopy);
                    totalRead += toCopy;
                    break;
                }
                Volatile.Write(ref _readTotal, r + toCopy);

                if (_inUnderrun)
                {
                    _inUnderrun = false;
                    _recoveryFadeFramesRemaining = _concealFadeFrames;
                }
                if (_recoveryFadeFramesRemaining > 0)
                {
                    int copiedFrames = toCopy / _channels;
                    int fadeFrames = Math.Min(copiedFrames, _recoveryFadeFramesRemaining);
                    int doneBefore = _concealFadeFrames - _recoveryFadeFramesRemaining;
                    for (int f = 0; f < fadeFrames; f++)
                    {
                        double t = (doneBefore + f + 1) / (double)_concealFadeFrames;
                        float gain = (float)(0.5 * (1.0 - Math.Cos(Math.PI * t)));
                        int frameBase = offset + totalRead + f * _channels;
                        for (int c = 0; c < _channels; c++)
                        {
                            buffer[frameBase + c] *= gain;
                        }
                    }
                    _recoveryFadeFramesRemaining -= fadeFrames;
                }

                if (toCopy >= _channels)
                {
                    int lastBase = offset + totalRead + toCopy - _channels;
                    for (int c = 0; c < _channels; c++)
                    {
                        _lastFrame[c] = buffer[lastBase + c];
                    }
                }

                totalRead += toCopy;

                _partialFrameSamples += toCopy;
                long wholeFrames = _partialFrameSamples / _channels;
                if (wholeFrames > 0)
                {
                    _partialFrameSamples %= _channels;
                    Interlocked.Add(ref _consumedFrames, wholeFrames);
                }

                // Signal producer only when buffer drops below 75% watermark to avoid a syscall every audio block.
                if (availLong - toCopy < (_capacity * 3) / 4)
                {
                    try { _spaceEvent.Set(); } catch (ObjectDisposedException) { }
                }
                continue;
            }

            if (_eof)
            {
                break;
            }

            // Lock-free underrun concealment: emit clickless cosine fade-out without blocking RT thread.
            Interlocked.Increment(ref _underrunCount);
            int rem = count - totalRead;
            int silence = totalRead == 0 ? Math.Min(rem, _channels * 256) : rem;
            EmitConcealmentFadeOut(buffer, offset + totalRead, silence);
            totalRead += silence;
            _spaceEvent.Set();
            break;
        }

        return totalRead;
    }

    private void EmitConcealmentFadeOut(float[] buffer, int dstOffset, int sampleCount)
    {
        if (sampleCount <= 0) return;
        int frames = sampleCount / _channels;
        if (!_inUnderrun && frames > 0)
        {
            int fadeFrames = Math.Min(frames, _concealFadeFrames);
            for (int f = 0; f < fadeFrames; f++)
            {
                double t = (f + 1) / (double)fadeFrames;
                float gain = (float)(0.5 * (1.0 + Math.Cos(Math.PI * t)));
                int frameBase = dstOffset + f * _channels;
                for (int c = 0; c < _channels; c++)
                {
                    buffer[frameBase + c] = _lastFrame[c] * gain;
                }
            }
            int fadedSamples = fadeFrames * _channels;
            if (sampleCount > fadedSamples)
            {
                ClearFloatSamples(buffer, dstOffset + fadedSamples, sampleCount - fadedSamples);
            }
            Array.Clear(_lastFrame);
            _inUnderrun = true;
            _recoveryFadeFramesRemaining = _concealFadeFrames;
        }
        else
        {
            ClearFloatSamples(buffer, dstOffset, sampleCount);
        }
    }

    private static void CopyFloatSamples(float[] src, int srcOffset, float[] dst, int dstOffset, int count)
    {
        // Avoid Array.Copy/AsSpan on dst: NAudio's WaveBuffer aliases a byte[] as float[]
        // inside SampleToWaveProvider, causing ArrayTypeMismatchException in Array.Copy.
        for (int i = 0; i < count; i++)
        {
            dst[dstOffset + i] = src[srcOffset + i];
        }
    }

    private static void ClearFloatSamples(float[] dst, int dstOffset, int count)
    {
        // Avoid Array.Clear on dst: on a WaveBuffer-aliased byte[], Array.Clear interprets
        // offset/count in bytes instead of 32-bit floats, leaving 75% of samples uncleared.
        for (int i = 0; i < count; i++)
        {
            dst[dstOffset + i] = 0f;
        }
    }

    private void ProducerLoop()
    {
        using var mmcss = MmcssThreadGuard.RegisterProAudio();
        _isProAudioMmcssActive = mmcss.IsRegistered;
        try
        {
            while (!_disposed)
            {
                if (_seekInProgress || _eof)
                {
                    _spaceEvent.WaitOne(20);
                    continue;
                }

                long r = Volatile.Read(ref _readTotal);
                long w = Volatile.Read(ref _writeTotal);
                long freeLong = _capacity - (w - r);
                if (freeLong < _channels)
                {
                    _spaceEvent.WaitOne(20);
                    continue;
                }
                int alignedFree = ((int)Math.Min(freeLong, _capacity) / _channels) * _channels;
                int toDecode = Math.Min(_decodeChunk.Length, alignedFree);
                long capturedSeekGen = Interlocked.Read(ref _seekGeneration);

                int decoded;
                lock (_decoderLock)
                {
                    if (_disposed) return;
                    if (_seekInProgress || Interlocked.Read(ref _seekGeneration) != capturedSeekGen) continue;

                    try
                    {
                        decoded = _samples.Read(_decodeChunk, 0, toDecode);
                    }
                    catch
                    {
                        _eof = true;
                        _dataReadyEvent.Set();
                        return;
                    }

                    if (_disposed) return;
                    if (_seekInProgress || Interlocked.Read(ref _seekGeneration) != capturedSeekGen) continue;

                    if (decoded <= 0)
                    {
                        _eof = true;
                        _dataReadyEvent.Set();
                        continue;
                    }

                    long curR = Volatile.Read(ref _readTotal);
                    long curW = Volatile.Read(ref _writeTotal);
                    long curFree = _capacity - (curW - curR);
                    int writable = (int)Math.Min(decoded, Math.Max(0L, curFree));
                    if (writable > 0)
                    {
                        int writeIdx = (int)(curW % _capacity);
                        if (writeIdx < 0) writeIdx += _capacity;
                        int first = Math.Min(writable, _capacity - writeIdx);
                        Array.Copy(_decodeChunk, 0, _ringBuffer, writeIdx, first);
                        int second = writable - first;
                        if (second > 0)
                        {
                            Array.Copy(_decodeChunk, first, _ringBuffer, 0, second);
                        }
                        Volatile.Write(ref _writeTotal, curW + writable);
                        _dataReadyEvent.Set();
                    }
                }
            }
        }
        catch
        {
            _eof = true;
            try { _dataReadyEvent.Set(); } catch (ObjectDisposedException) { }
        }
        finally
        {
            _isProAudioMmcssActive = false;
        }
    }

    private TimeSpan ReadTotalDurationSafely()
    {
        try
        {
            if (_waveStream is not null) return _waveStream.TotalTime;
            if (_samples is AudioFileReader afr) return afr.TotalTime;
            if (_samples is DsdStreamReader dsd) return dsd.TotalTime;
        }
        catch
        {
            // Ignore stream duration query failure
        }
        return TimeSpan.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _spaceEvent.Set();
        _dataReadyEvent.Set();

        if (_producerThread.IsAlive && Thread.CurrentThread != _producerThread)
        {
            _producerThread.Join(1500);
        }

        lock (_decoderLock)
        {
            try { _disposable?.Dispose(); } catch { }
        }
        _spaceEvent.Dispose();
        _dataReadyEvent.Dispose();
    }
}
