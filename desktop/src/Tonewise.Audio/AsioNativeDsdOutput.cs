using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.Asio;

namespace Tonewise.Audio;

/// <summary>
/// Windows ASIO Native DSD output (<c>kASIODSDFormat = 1</c>) running all COM calls on a
/// dedicated STA actor thread. Automatically bit-reverses bytes when the driver reports
/// <see cref="AsioSampleType.DSDInt8LSB1"/> and emits <c>0x69</c> DSD silence on EOF/pause.
/// </summary>
internal sealed class AsioNativeDsdOutput : IWavePlayer
{
    private const int KAsioSetIoFormat = 0x23111961;
    private const int KAsioCanDoIoFormat = 0x23112004;
    private const long KAsioDsdFormat = 1;
    private const byte DsdSilenceByte = 0x69;

    private static readonly byte[] BitReverseLut = BuildBitReverseLut();

    [StructLayout(LayoutKind.Sequential)]
    private struct AsioIoFormat
    {
        public long FormatType;
        public long Future0;
        public long Future1;
        public long Future2;
        public long Future3;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AsioBufferInfoLocal
    {
        public bool IsInput;
        public int ChannelNum;
        public IntPtr PBuffer0;
        public IntPtr PBuffer1;
    }

    private readonly TonewiseAsioOutput.BlockingQueueActor _staActor;
    private readonly DsdStreamReader _reader;
    private readonly int _channels;
    private readonly int _dsdSampleRateHz;
    private AsioDriver? _driver;
    private AsioSampleType _outputSampleType = AsioSampleType.DSDInt8MSB1;
    private int _bufferSizeBytes;
    private IntPtr[] _outputBufferPtrs = [];
    private byte[] _rawScratch = [];
    private byte[] _chScratch = [];
    private GCHandle _bufferInfoHandle;
    private AsioBufferInfoLocal[] _bufferInfos = [];
    private AsioCallbacks _callbacks;
    private int _playing;
    private int _paused;
    private int _eof;
    private int _disposed;
    private float _volume = 1.0f;

    public AsioNativeDsdOutput(string driverName, DsdStreamReader reader)
    {
        if (string.IsNullOrWhiteSpace(driverName))
            throw new ArgumentException("ASIO driver name cannot be empty.", nameof(driverName));
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _channels = Math.Max(reader.Channels, 1);
        _dsdSampleRateHz = Math.Max(reader.DsdSampleRateHz, 2_822_400);
        OutputWaveFormat = new WaveFormat(_dsdSampleRateHz / 8, 8, _channels);

        _staActor = new TonewiseAsioOutput.BlockingQueueActor("Tonewise-AsioDsdSta");
        try
        {
            _staActor.Invoke(() =>
            {
                var driver = AsioDriver.GetAsioDriverByName(driverName)
                    ?? throw new InvalidOperationException($"Failed to load ASIO driver '{driverName}'.");
                _driver = driver;
                ProbeAndEnableDsdFormat(driver);
            });
        }
        catch
        {
            try { _staActor.Invoke(() => _driver?.ReleaseComAsioDriver()); } catch { }
            _staActor.Dispose();
            throw;
        }
    }

    public float Volume
    {
        get => _volume;
        set => _volume = value;
    }

    public PlaybackState PlaybackState
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0) return PlaybackState.Stopped;
            if (Volatile.Read(ref _playing) == 0) return PlaybackState.Stopped;
            return Volatile.Read(ref _paused) != 0 ? PlaybackState.Paused : PlaybackState.Playing;
        }
    }

    public WaveFormat OutputWaveFormat { get; }

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    private static void ProbeAndEnableDsdFormat(AsioDriver driver)
    {
        var req = new AsioIoFormat { FormatType = KAsioDsdFormat };
        int sz = Marshal.SizeOf<AsioIoFormat>();
        IntPtr ptr = Marshal.AllocHGlobal(sz);
        try
        {
            Marshal.StructureToPtr(req, ptr, false);
            try
            {
                driver.Future(KAsioCanDoIoFormat, ptr);
            }
            catch (Exception ex)
            {
                throw new NotSupportedException($"ASIO driver does not support Native DSD ioFormat query: {ex.Message}", ex);
            }
            Marshal.StructureToPtr(req, ptr, false);
            try
            {
                driver.Future(KAsioSetIoFormat, ptr);
            }
            catch (Exception ex)
            {
                throw new NotSupportedException($"ASIO driver rejected Native DSD format switch: {ex.Message}", ex);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>
    /// Deterministic helper converting MSB-first 1-bit DSD bytes into an ASIO DSD channel buffer.
    /// </summary>
    public static void PackDsdChannelBuffer(ReadOnlySpan<byte> msbBytes, Span<byte> dst, AsioSampleType sampleType)
    {
        bool reverseBits = sampleType == AsioSampleType.DSDInt8LSB1;
        int copyLen = Math.Min(msbBytes.Length, dst.Length);
        if (reverseBits)
        {
            for (int i = 0; i < copyLen; i++)
            {
                dst[i] = BitReverseLut[msbBytes[i]];
            }
            if (copyLen < dst.Length)
            {
                byte sil = BitReverseLut[DsdSilenceByte];
                dst[copyLen..].Fill(sil);
            }
        }
        else
        {
            msbBytes[..copyLen].CopyTo(dst);
            if (copyLen < dst.Length)
            {
                dst[copyLen..].Fill(DsdSilenceByte);
            }
        }
    }

    public void Init(IWaveProvider waveProvider)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _staActor.Invoke(() =>
        {
            var driver = _driver ?? throw new ObjectDisposedException(nameof(AsioNativeDsdOutput));
            if (!driver.CanSampleRate(_dsdSampleRateHz))
            {
                throw new NotSupportedException($"ASIO DSD driver does not support {_dsdSampleRateHz} Hz.");
            }
            driver.SetSampleRate(_dsdSampleRateHz);
            driver.GetChannels(out _, out int outChannels);
            if (outChannels < _channels)
            {
                throw new NotSupportedException($"ASIO driver exposes only {outChannels} output channels (need {_channels}).");
            }
            var info = driver.GetChannelInfo(0, false);
            if (info.type is not (AsioSampleType.DSDInt8LSB1 or AsioSampleType.DSDInt8MSB1 or AsioSampleType.DSDInt8NER8))
            {
                throw new NotSupportedException($"ASIO driver channel sample type {info.type} is not native DSD.");
            }
            _outputSampleType = info.type;

            driver.GetBufferSize(out int minSz, out int maxSz, out int prefSz, out _);
            int bytesPerChannel = Math.Clamp(prefSz / 8, Math.Max(16, minSz / 8), Math.Max(16, maxSz / 8));
            _bufferSizeBytes = bytesPerChannel;
            _rawScratch = new byte[bytesPerChannel * _channels];
            _chScratch = new byte[bytesPerChannel];

            _bufferInfos = new AsioBufferInfoLocal[_channels];
            for (int c = 0; c < _channels; c++)
            {
                _bufferInfos[c] = new AsioBufferInfoLocal
                {
                    IsInput = false,
                    ChannelNum = c,
                    PBuffer0 = IntPtr.Zero,
                    PBuffer1 = IntPtr.Zero,
                };
            }
            _bufferInfoHandle = GCHandle.Alloc(_bufferInfos, GCHandleType.Pinned);
            _callbacks = new AsioCallbacks
            {
                pasioMessage = OnAsioMessage,
                pbufferSwitch = OnBufferSwitch,
                pbufferSwitchTimeInfo = OnBufferSwitchTimeInfo,
                psampleRateDidChange = OnSampleRateDidChange,
            };
            driver.CreateBuffers(_bufferInfoHandle.AddrOfPinnedObject(), _channels, prefSz, ref _callbacks);
            _outputBufferPtrs = new IntPtr[_channels * 2];
            for (int c = 0; c < _channels; c++)
            {
                _outputBufferPtrs[c * 2] = _bufferInfos[c].PBuffer0;
                _outputBufferPtrs[c * 2 + 1] = _bufferInfos[c].PBuffer1;
            }
        });
    }

    private IntPtr OnBufferSwitchTimeInfo(IntPtr asioTimeParam, int doubleBufferIndex, bool directProcess)
    {
        OnBufferSwitch(doubleBufferIndex, directProcess);
        return IntPtr.Zero;
    }

    private int _inFlightCallbacks;

    private static readonly WaitCallback NotifyStoppedCallback = static state =>
    {
        if (state is AsioNativeDsdOutput self)
        {
            self.PlaybackStopped?.Invoke(self, new StoppedEventArgs());
        }
    };

    private void OnBufferSwitch(int doubleBufferIndex, bool directProcess)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Interlocked.Increment(ref _inFlightCallbacks);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            int len = _bufferSizeBytes;
            bool emitSilence = Volatile.Read(ref _paused) != 0 || Volatile.Read(ref _eof) != 0;
            int readBytes = 0;
            if (!emitSilence)
            {
                try
                {
                    readBytes = _reader.ReadRawDsdBytes(_rawScratch, 0, _rawScratch.Length);
                    if (readBytes <= 0)
                    {
                        Volatile.Write(ref _eof, 1);
                        emitSilence = true;
                    }
                }
                catch
                {
                    Volatile.Write(ref _eof, 1);
                    emitSilence = true;
                    readBytes = 0;
                }
            }

            int bufSlot = doubleBufferIndex & 1;
            for (int c = 0; c < _channels; c++)
            {
                IntPtr dstPtr = _outputBufferPtrs[c * 2 + bufSlot];
                if (dstPtr == IntPtr.Zero) continue;
                int chBytes = Math.Min(len, Math.Max(0, readBytes / _channels));
                if (!emitSilence && chBytes > 0)
                {
                    for (int i = 0; i < chBytes; i++)
                    {
                        _chScratch[i] = _rawScratch[i * _channels + c];
                    }
                    unsafe
                    {
                        var dstSpan = new Span<byte>((void*)dstPtr, len);
                        PackDsdChannelBuffer(_chScratch.AsSpan(0, chBytes), dstSpan, _outputSampleType);
                    }
                }
                else
                {
                    unsafe
                    {
                        var dstSpan = new Span<byte>((void*)dstPtr, len);
                        PackDsdChannelBuffer(ReadOnlySpan<byte>.Empty, dstSpan, _outputSampleType);
                    }
                }
            }

            if (Volatile.Read(ref _eof) != 0 && Interlocked.Exchange(ref _playing, 0) != 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(NotifyStoppedCallback, this);
            }
        }
        catch
        {
            // Never allow managed exceptions to escape into unmanaged ASIO driver callback frames.
            Volatile.Write(ref _eof, 1);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightCallbacks);
        }
    }

    private int OnAsioMessage(AsioMessageSelector selector, int value, IntPtr message, IntPtr opt) => 0;

    private void OnSampleRateDidChange(double sRate) { }

    public void Play()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Volatile.Write(ref _paused, 0);
        Volatile.Write(ref _eof, 0);
        Volatile.Write(ref _playing, 1);
        _staActor.Invoke(() => _driver?.Start());
    }

    public void Pause()
    {
        Volatile.Write(ref _paused, 1);
    }

    public void Stop()
    {
        Volatile.Write(ref _playing, 0);
        Volatile.Write(ref _paused, 0);
        if (Volatile.Read(ref _disposed) != 0) return;
        _staActor.Invoke(() =>
        {
            try { _driver?.Stop(); } catch { }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Volatile.Write(ref _playing, 0);
        try
        {
            _staActor.Invoke(() =>
            {
                try { _driver?.Stop(); } catch { }
            });
        }
        catch { }
        // Fence against any in-flight unmanaged ASIO callback before freeing DMA buffers.
        long deadline = Environment.TickCount64 + 500;
        while (Volatile.Read(ref _inFlightCallbacks) > 0 && Environment.TickCount64 < deadline)
        {
            Thread.SpinWait(64);
        }
        try
        {
            _staActor.Invoke(() =>
            {
                try { _driver?.DisposeBuffers(); } catch { }
                try { _driver?.ReleaseComAsioDriver(); } catch { }
                _driver = null;
            });
        }
        catch { }
        if (_bufferInfoHandle.IsAllocated)
        {
            _bufferInfoHandle.Free();
        }
        _staActor.Dispose();
    }

    private static byte[] BuildBitReverseLut()
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int x = i;
            int r = 0;
            for (int b = 0; b < 8; b++)
            {
                r = (r << 1) | (x & 1);
                x >>= 1;
            }
            lut[i] = (byte)r;
        }
        return lut;
    }
}
