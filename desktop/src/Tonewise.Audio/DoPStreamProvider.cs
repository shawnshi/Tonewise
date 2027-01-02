using NAudio.Wave;

namespace Tonewise.Audio;

/// <summary>
/// DSD over PCM (DoP v1.1) lossless encapsulation stream packing 16 raw MSB-first DSD bits
/// into 24-bit PCM containers (or 24-in-32) with alternating 0x05 / 0xFA MSB markers
/// at <c>dsdRate / 16</c> Hz (e.g. DSD64 -> 176.4 kHz, DSD128 -> 352.8 kHz).
/// Tracks accurate playback position, natural EOF, DoP 0x69 silence priming, and pause silence drain.
/// </summary>
public sealed class DoPStreamProvider : IWaveProvider
{
    private readonly DsdStreamReader _reader;
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly int _bytesPerFrame;
    private readonly Lock _stateLock = new();
    private byte _marker = 0x05;
    private byte[] _pairScratch = [];
    private int _primingSilenceFramesRemaining;
    private int _eofSilenceFramesRemaining;
    private bool _eofSilenceArmed;
    private bool _holdingSilence;
    private long _silenceEmittedFrames;
    private bool _reachedEndOfStream;

    public DoPStreamProvider(DsdStreamReader reader, WaveFormat targetPcmFormat)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        WaveFormat = targetPcmFormat ?? throw new ArgumentNullException(nameof(targetPcmFormat));

        int expectedPcmRate = Math.Max(44100, reader.DsdSampleRateHz / 16);
        if (targetPcmFormat.SampleRate != expectedPcmRate || targetPcmFormat.Channels != reader.Channels)
        {
            throw new ArgumentException(
                $"DoP format mismatch: expected {expectedPcmRate} Hz/{reader.Channels}ch, got {targetPcmFormat.SampleRate} Hz/{targetPcmFormat.Channels}ch.");
        }
        if (ZeroAllocPcmSampleToWaveProvider.IsIeeeFloatFormat(targetPcmFormat)
            || targetPcmFormat.BitsPerSample is not (24 or 32)
            || ZeroAllocPcmSampleToWaveProvider.ResolveValidBitsPerSample(targetPcmFormat) < 24)
        {
            throw new NotSupportedException("DoP v1.1 requires 24-bit integer PCM (packed 24-bit or 24-in-32).");
        }

        _channels = reader.Channels;
        _bytesPerSample = targetPcmFormat.BitsPerSample / 8;
        _bytesPerFrame = _channels * _bytesPerSample;
    }

    public WaveFormat WaveFormat { get; }

    public TimeSpan TotalTime => _reader.TotalTime;

    public TimeSpan CurrentTime => _reader.CurrentTime;

    public bool ReachedEndOfStream => Volatile.Read(ref _reachedEndOfStream);

    public void BeginSilencePriming(double durationMs)
    {
        if (durationMs <= 0.0) return;
        int frames = Math.Max(1, (int)Math.Round(Math.Clamp(durationMs, 1.0, 2000.0) / 1000.0 * WaveFormat.SampleRate));
        lock (_stateLock)
        {
            _primingSilenceFramesRemaining = Math.Max(_primingSilenceFramesRemaining, frames);
        }
    }

    public void BeginPauseFadeOut()
    {
        lock (_stateLock)
        {
            _holdingSilence = true;
            _silenceEmittedFrames = 0;
        }
    }

    public bool HasDrainedPauseSilence(int requiredSilenceFrames)
    {
        int threshold = Math.Max(1, requiredSilenceFrames);
        lock (_stateLock)
        {
            return _holdingSilence && _silenceEmittedFrames >= threshold;
        }
    }

    public void ResetTransportFadeFull()
    {
        lock (_stateLock)
        {
            _holdingSilence = false;
            _silenceEmittedFrames = 0;
        }
    }

    public void Seek(TimeSpan position)
    {
        TimeSpan total = _reader.TotalTime;
        double frac = total.TotalSeconds > 0
            ? Math.Clamp(position.TotalSeconds / total.TotalSeconds, 0.0, 1.0)
            : 0.0;
        Volatile.Write(ref _reachedEndOfStream, false);
        lock (_stateLock)
        {
            _eofSilenceArmed = false;
            _eofSilenceFramesRemaining = 0;
            _reader.SeekFraction(frac);
        }
    }

    internal void FillDoPSilence(byte[] buffer, int offset, int frameCount)
    {
        int outIdx = offset;
        for (int f = 0; f < frameCount; f++)
        {
            byte m = _marker;
            for (int ch = 0; ch < _channels; ch++)
            {
                if (_bytesPerSample == 4)
                {
                    buffer[outIdx++] = 0x00;
                    buffer[outIdx++] = 0x69;
                    buffer[outIdx++] = 0x69;
                    buffer[outIdx++] = m;
                }
                else
                {
                    buffer[outIdx++] = 0x69;
                    buffer[outIdx++] = 0x69;
                    buffer[outIdx++] = m;
                }
            }
            _marker = m == 0x05 ? (byte)0xFA : (byte)0x05;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        int requestedFrames = count / _bytesPerFrame;
        if (requestedFrames <= 0) return 0;

        bool holding;
        int primeFrames;
        lock (_stateLock)
        {
            holding = _holdingSilence;
            primeFrames = holding ? 0 : Math.Min(requestedFrames, _primingSilenceFramesRemaining);
            if (primeFrames > 0)
            {
                _primingSilenceFramesRemaining -= primeFrames;
            }
        }

        if (holding)
        {
            int outIdx = offset;
            for (int f = 0; f < requestedFrames; f++)
            {
                byte m = _marker;
                for (int ch = 0; ch < _channels; ch++)
                {
                    if (_bytesPerSample == 4)
                    {
                        buffer[outIdx++] = 0x00;
                        buffer[outIdx++] = 0x69;
                        buffer[outIdx++] = 0x69;
                        buffer[outIdx++] = m;
                    }
                    else
                    {
                        buffer[outIdx++] = 0x69;
                        buffer[outIdx++] = 0x69;
                        buffer[outIdx++] = m;
                    }
                }
                _marker = m == 0x05 ? (byte)0xFA : (byte)0x05;
            }
            lock (_stateLock)
            {
                _silenceEmittedFrames += requestedFrames;
            }
            return requestedFrames * _bytesPerFrame;
        }

        int writtenFrames = 0;
        int cursor = offset;
        if (primeFrames > 0)
        {
            for (int f = 0; f < primeFrames; f++)
            {
                byte m = _marker;
                for (int ch = 0; ch < _channels; ch++)
                {
                    if (_bytesPerSample == 4)
                    {
                        buffer[cursor++] = 0x00;
                        buffer[cursor++] = 0x69;
                        buffer[cursor++] = 0x69;
                        buffer[cursor++] = m;
                    }
                    else
                    {
                        buffer[cursor++] = 0x69;
                        buffer[cursor++] = 0x69;
                        buffer[cursor++] = m;
                    }
                }
                _marker = m == 0x05 ? (byte)0xFA : (byte)0x05;
            }
            writtenFrames += primeFrames;
        }

        int dataFramesWanted = requestedFrames - writtenFrames;
        if (dataFramesWanted > 0)
        {
            int neededPairsBytes = dataFramesWanted * _channels * 2;
            if (_pairScratch.Length < neededPairsBytes)
            {
                _pairScratch = new byte[neededPairsBytes];
            }

            int framesRead = _reader.ReadRawDsdMsbPairs(_pairScratch, 0, dataFramesWanted);
            if (framesRead <= 0)
            {
                // Pad EOF with alternating 0x05/0xFA + 0x6969 DSD zero-energy silence instead of
                // letting the transport emit 0x00 (-100% DC rail slam) into the DAC.
                int remainingTail;
                lock (_stateLock)
                {
                    if (!_eofSilenceArmed)
                    {
                        _eofSilenceArmed = true;
                        _eofSilenceFramesRemaining = Math.Max(256, WaveFormat.SampleRate / 50); // ~20 ms tail
                    }
                    remainingTail = Math.Min(dataFramesWanted, _eofSilenceFramesRemaining);
                    _eofSilenceFramesRemaining -= remainingTail;
                }
                if (remainingTail > 0)
                {
                    FillDoPSilence(buffer, cursor, remainingTail);
                    writtenFrames += remainingTail;
                    return writtenFrames * _bytesPerFrame;
                }
                if (writtenFrames == 0)
                {
                    Volatile.Write(ref _reachedEndOfStream, true);
                    return 0;
                }
                return writtenFrames * _bytesPerFrame;
            }

            int inIdx = 0;
            for (int f = 0; f < framesRead; f++)
            {
                byte m = _marker;
                for (int ch = 0; ch < _channels; ch++)
                {
                    byte earlyMsb = _pairScratch[inIdx++];
                    byte lateMsb = _pairScratch[inIdx++];
                    if (_bytesPerSample == 4)
                    {
                        buffer[cursor++] = 0x00;
                        buffer[cursor++] = lateMsb;
                        buffer[cursor++] = earlyMsb;
                        buffer[cursor++] = m;
                    }
                    else
                    {
                        buffer[cursor++] = lateMsb;
                        buffer[cursor++] = earlyMsb;
                        buffer[cursor++] = m;
                    }
                }
                _marker = m == 0x05 ? (byte)0xFA : (byte)0x05;
            }
            writtenFrames += framesRead;
            if (framesRead < dataFramesWanted)
            {
                int gap = dataFramesWanted - framesRead;
                int padFrames;
                lock (_stateLock)
                {
                    if (!_eofSilenceArmed)
                    {
                        _eofSilenceArmed = true;
                        _eofSilenceFramesRemaining = Math.Max(256, WaveFormat.SampleRate / 50);
                    }
                    padFrames = Math.Min(gap, _eofSilenceFramesRemaining);
                    _eofSilenceFramesRemaining -= padFrames;
                }
                if (padFrames > 0)
                {
                    FillDoPSilence(buffer, cursor, padFrames);
                    writtenFrames += padFrames;
                }
            }
        }

        return writtenFrames * _bytesPerFrame;
    }
}
