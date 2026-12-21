using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;

namespace Tonewise.Audio;

public enum DsdPlaybackMode
{
    PcmDxd,
    DoP,
    AsioNativeDsd,
}

/// <summary>
/// Streaming 1-bit DSD (.dsf / .dff) reader with a 255-tap Blackman-Harris windowed-sinc
/// low-pass decimation filter (selectable 30 / 50 kHz cutoff) producing 64-bit internal DXD (352.8 kHz) output,
/// plus MSB-normalized raw DSD byte stream extraction for DoP v1.1 passthrough.
/// </summary>
public sealed class DsdStreamReader : ISampleProvider, IDisposable
{
    public const int TargetDxdSampleRateHz = 352_800;
    private const int BaseFilterTaps = 255;
    private const int MaxDsfBlockSizeBytes = 1_048_576;
    private static readonly byte[] BitReverseLut = BuildBitReverseLut();

    private readonly Stream _stream;
    private readonly bool _isDsf;
    private readonly bool _lsbFirst;
    private readonly long _dataStartOffset;
    private readonly long _dataLengthBytes;
    private readonly int _blockSizePerChannel;
    private readonly int _dsdSampleRateHz;
    private readonly int _decimationFactor;
    private readonly int _filterTaps;
    private readonly long _totalDsdBitsPerChannel;
    private readonly double[] _firCoeffs;
    private readonly double[][] _bitHistories;
    private readonly int[] _histPos;
    private readonly byte[] _blockBuffer;

    private long _currentBitIndex;
    private long _blockBaseBitIndex = -1;
    private int _blockValidBytesPerChannel;
    private int _blockBytesRead;
    private bool _disposed;

    public WaveFormat WaveFormat { get; }
    public int DsdSampleRateHz => _dsdSampleRateHz;
    public int Channels { get; }
    public int LowPassCutoffKhz { get; }
    public bool IsLsbFirst => _lsbFirst;

    public TimeSpan TotalTime =>
        _dsdSampleRateHz > 0
            ? TimeSpan.FromSeconds(_totalDsdBitsPerChannel / (double)_dsdSampleRateHz)
            : TimeSpan.Zero;

    public TimeSpan CurrentTime
    {
        get => _dsdSampleRateHz > 0
            ? TimeSpan.FromSeconds(_currentBitIndex / (double)_dsdSampleRateHz)
            : TimeSpan.Zero;
        set
        {
            double frac = TotalTime.TotalSeconds > 0
                ? Math.Clamp(value.TotalSeconds / TotalTime.TotalSeconds, 0.0, 1.0)
                : 0.0;
            SeekFraction(frac);
        }
    }

    public DsdStreamReader(string filePath, int lowPassCutoffKhz = 30)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("DSD audio file not found", filePath);
        }

        LowPassCutoffKhz = lowPassCutoffKhz >= 45 ? 50 : 30;
        _stream = File.OpenRead(filePath);
        try
        {
            byte[] magic = new byte[4];
            if (_stream.Read(magic, 0, 4) < 4)
                throw new InvalidDataException("File too short to be DSD");

            if (Encoding.ASCII.GetString(magic) == "DSD ")
            {
                _isDsf = true;
                (Channels, _dsdSampleRateHz, _lsbFirst, _totalDsdBitsPerChannel, _blockSizePerChannel, _dataStartOffset, _dataLengthBytes) =
                    ParseDsfHeader(_stream);
            }
            else if (Encoding.ASCII.GetString(magic) == "FRM8")
            {
                _isDsf = false;
                (Channels, _dsdSampleRateHz, _totalDsdBitsPerChannel, _dataStartOffset, _dataLengthBytes) =
                    ParseDffHeader(_stream);
                _lsbFirst = false;
                _blockSizePerChannel = 1;
            }
            else if (TryParseSacdIsoHeader(_stream, out var isoParsed))
            {
                _isDsf = false;
                Channels = isoParsed.Channels;
                _dsdSampleRateHz = isoParsed.SampleRate;
                _totalDsdBitsPerChannel = isoParsed.BitsPerChannel;
                _dataStartOffset = isoParsed.DataOffset;
                _dataLengthBytes = isoParsed.DataLen;
                _lsbFirst = false;
                _blockSizePerChannel = 1;
            }
            else
            {
                throw new InvalidDataException("Unsupported DSD container header (expected .dsf 'DSD ', .dff 'FRM8', or Scarlet Book SACD ISO)");
            }

            _decimationFactor = Math.Max(1, (int)Math.Round(_dsdSampleRateHz / (double)TargetDxdSampleRateHz));
            int effectiveOutRate = Math.Max(44100, _dsdSampleRateHz / _decimationFactor);
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(effectiveOutRate, Channels);

            // Scale FIR tap count smoothly with decimation ratio: 257 @ DSD64, 513 @ DSD128, 1023 @ DSD256
            // (avoids 4x CPU burn from clamping DSD64 up to 1023 taps).
            _filterTaps = _decimationFactor <= 1
                ? BaseFilterTaps
                : Math.Clamp((32 * _decimationFactor) | 1, BaseFilterTaps, 1023);
            double cutoffNorm = Math.Clamp(
                (LowPassCutoffKhz * 1000.0) / _dsdSampleRateHz,
                0.001,
                0.45 / _decimationFactor);
            _firCoeffs = BuildBlackmanHarrisLowPass(_filterTaps, cutoffNorm);
            _bitHistories = new double[Channels][];
            _histPos = new int[Channels];
            for (int c = 0; c < Channels; c++)
            {
                _bitHistories[c] = new double[_filterTaps];
            }

            int bufLen = _isDsf ? Math.Max(Channels * _blockSizePerChannel, 4096) : Math.Max(Channels * 4096, 4096);
            _blockBuffer = new byte[bufLen];
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    private readonly object _ioLock = new();

    public void SeekFraction(double fraction)
    {
        lock (_ioLock)
        {
            if (_disposed) return;
            double clamped = Math.Clamp(fraction, 0.0, 1.0);
            long targetBit = (long)(_totalDsdBitsPerChannel * clamped);
            targetBit -= targetBit % _decimationFactor;
            _currentBitIndex = Math.Clamp(targetBit, 0, _totalDsdBitsPerChannel);
            _blockBaseBitIndex = -1;
            for (int c = 0; c < Channels; c++)
            {
                Array.Clear(_bitHistories[c]);
                _histPos[c] = 0;
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_ioLock)
        {
            if (_disposed) return 0;
            int framesRequested = count / Channels;
            int samplesWritten = 0;

            for (int f = 0; f < framesRequested; f++)
            {
                if (_currentBitIndex + _decimationFactor > _totalDsdBitsPerChannel)
                {
                    break;
                }

                for (int d = 0; d < _decimationFactor; d++)
                {
                    EnsureBlockLoadedForBit(_currentBitIndex);
                    for (int ch = 0; ch < Channels; ch++)
                    {
                        double bitSample = ReadChannelBitSample(_currentBitIndex, ch);
                        int p = _histPos[ch];
                        _bitHistories[ch][p] = bitSample;
                        _histPos[ch] = (p + 1) % _filterTaps;
                    }
                    _currentBitIndex++;
                }

                for (int ch = 0; ch < Channels; ch++)
                {
                    double sum = 0.0;
                    double[] hist = _bitHistories[ch];
                    int idx = _histPos[ch] - 1;
                    if (idx < 0) idx = _filterTaps - 1;

                    for (int k = 0; k < _filterTaps; k++)
                    {
                        sum += hist[idx] * _firCoeffs[k];
                        idx--;
                        if (idx < 0) idx = _filterTaps - 1;
                    }

                    // Scale with 6 dB ultrasonic headroom to match DXD mastering norms
                    buffer[offset + samplesWritten++] = (float)(sum * 0.5);
                }
            }

            return samplesWritten;
        }
    }

    /// <summary>
    /// Reads up to <paramref name="maxDopFrames"/> DoP frames (16 consecutive DSD bits = 2 MSB-first bytes per channel).
    /// Output layout per frame and channel: `[earlyMsbByte, lateMsbByte]`.
    /// </summary>
    public int ReadRawDsdMsbPairs(byte[] dest, int offset, int maxDopFrames)
    {
        ArgumentNullException.ThrowIfNull(dest);
        if (offset < 0 || maxDopFrames <= 0) return 0;

        lock (_ioLock)
        {
            if (_disposed) return 0;

            int framesRead = 0;
            int outCursor = offset;
            // Align to byte boundary if mid-byte from prior PCM read/seek
            long bitRem = _currentBitIndex & 7L;
            if (bitRem != 0)
            {
                _currentBitIndex += 8 - bitRem;
            }

            for (int f = 0; f < maxDopFrames; f++)
            {
                if (_currentBitIndex + 8 > _totalDsdBitsPerChannel)
                {
                    break;
                }

                bool hasSecondByte = _currentBitIndex + 16 <= _totalDsdBitsPerChannel;
                EnsureBlockLoadedForBit(_currentBitIndex);
                long byteBitStart0 = _currentBitIndex;
                for (int ch = 0; ch < Channels; ch++)
                {
                    byte b0 = ReadChannelRawByte(byteBitStart0, ch);
                    dest[outCursor + ch * 2] = _lsbFirst ? BitReverseLut[b0] : b0;
                }
                _currentBitIndex += 8;

                if (hasSecondByte)
                {
                    EnsureBlockLoadedForBit(_currentBitIndex);
                    long byteBitStart1 = _currentBitIndex;
                    for (int ch = 0; ch < Channels; ch++)
                    {
                        byte b1 = ReadChannelRawByte(byteBitStart1, ch);
                        dest[outCursor + ch * 2 + 1] = _lsbFirst ? BitReverseLut[b1] : b1;
                    }
                    _currentBitIndex += 8;
                }
                else
                {
                    // DSD silence byte 0x69 to complete odd terminal frame cleanly
                    for (int ch = 0; ch < Channels; ch++)
                    {
                        dest[outCursor + ch * 2 + 1] = 0x69;
                    }
                    _currentBitIndex = _totalDsdBitsPerChannel;
                }

                outCursor += Channels * 2;
                framesRead++;
            }

            return framesRead;
        }
    }

    /// <summary>
    /// Reads interleaved MSB-first raw 1-bit DSD bytes (1 byte = 8 bits per channel) for ASIO Native DSD output.
    /// </summary>
    public int ReadRawDsdBytes(byte[] dest, int offset, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(dest);
        if (offset < 0 || maxBytes < Channels) return 0;
        lock (_ioLock)
        {
            if (_disposed) return 0;
            long bitRem = _currentBitIndex & 7L;
            if (bitRem != 0) _currentBitIndex += 8 - bitRem;
            int frames = maxBytes / Channels;
            int outCursor = offset;
            int written = 0;
            for (int f = 0; f < frames; f++)
            {
                if (_currentBitIndex + 8 > _totalDsdBitsPerChannel) break;
                EnsureBlockLoadedForBit(_currentBitIndex);
                for (int ch = 0; ch < Channels; ch++)
                {
                    byte b = ReadChannelRawByte(_currentBitIndex, ch);
                    dest[outCursor++] = _lsbFirst ? BitReverseLut[b] : b;
                    written++;
                }
                _currentBitIndex += 8;
            }
            return written;
        }
    }

    private byte ReadChannelRawByte(long bitIndex, int channel)
    {
        long relBit = bitIndex - _blockBaseBitIndex;
        int byteInBlock = (int)(relBit >> 3);
        int bufferIdx = _isDsf
            ? channel * _blockSizePerChannel + byteInBlock
            : byteInBlock * Channels + channel;

        if (_isDsf)
        {
            if (byteInBlock < 0 || byteInBlock >= _blockSizePerChannel || bufferIdx < 0 || bufferIdx >= _blockBytesRead)
                return 0x69;
        }
        else
        {
            if (byteInBlock < 0 || byteInBlock >= _blockValidBytesPerChannel || bufferIdx < 0 || bufferIdx >= _blockBytesRead)
                return 0x69;
        }

        return _blockBuffer[bufferIdx];
    }

    private static byte[] BuildBitReverseLut()
    {
        var lut = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int r = 0;
            int v = i;
            for (int b = 0; b < 8; b++)
            {
                r = (r << 1) | (v & 1);
                v >>= 1;
            }
            lut[i] = (byte)r;
        }
        return lut;
    }

    private void EnsureBlockLoadedForBit(long bitIndex)
    {
        if (_isDsf)
        {
            long bitsPerBlock = (long)_blockSizePerChannel * 8L;
            long blockNumber = bitIndex / bitsPerBlock;
            long blockStartBit = blockNumber * bitsPerBlock;
            if (_blockBaseBitIndex == blockStartBit) return;

            long stride = (long)_blockSizePerChannel * Channels;
            long fileOffset = _dataStartOffset + blockNumber * stride;
            _stream.Seek(fileOffset, SeekOrigin.Begin);
            int toRead = (int)Math.Min(stride, Math.Max(0, _dataStartOffset + _dataLengthBytes - fileOffset));
            int read = ReadExactOrAvailable(_stream, _blockBuffer, toRead);
            // Pad truncated EOF blocks with 0x69 (DSD zero-energy silence) instead of 0x00 (-100% DC).
            if (read < _blockBuffer.Length) Array.Fill<byte>(_blockBuffer, 0x69, read, _blockBuffer.Length - read);
            _blockBaseBitIndex = blockStartBit;
            _blockBytesRead = read;
            _blockValidBytesPerChannel = Channels > 0 ? read / Channels : 0;
        }
        else
        {
            const int dffBytesPerCh = 4096;
            long bitsPerChunk = dffBytesPerCh * 8L;
            long blockNumber = bitIndex / bitsPerChunk;
            long blockStartBit = blockNumber * bitsPerChunk;
            if (_blockBaseBitIndex == blockStartBit) return;

            long stride = (long)dffBytesPerCh * Channels;
            long fileOffset = _dataStartOffset + blockNumber * stride;
            _stream.Seek(fileOffset, SeekOrigin.Begin);
            int toRead = (int)Math.Min(stride, Math.Max(0, _dataStartOffset + _dataLengthBytes - fileOffset));
            int read = ReadExactOrAvailable(_stream, _blockBuffer, toRead);
            if (read < _blockBuffer.Length) Array.Fill<byte>(_blockBuffer, 0x69, read, _blockBuffer.Length - read);
            _blockBaseBitIndex = blockStartBit;
            _blockBytesRead = read;
            _blockValidBytesPerChannel = Channels > 0 ? read / Channels : 0;
        }
    }

    private double ReadChannelBitSample(long bitIndex, int channel)
    {
        long relBit = bitIndex - _blockBaseBitIndex;
        int byteInBlock = (int)(relBit >> 3);
        int bitInByte = (int)(relBit & 7);
        int bufferIdx = _isDsf
            ? channel * _blockSizePerChannel + byteInBlock
            : byteInBlock * Channels + channel;

        if (_isDsf)
        {
            if (byteInBlock < 0 || byteInBlock >= _blockSizePerChannel || bufferIdx < 0 || bufferIdx >= _blockBytesRead)
                return 0.0;
        }
        else
        {
            if (byteInBlock < 0 || byteInBlock >= _blockValidBytesPerChannel || bufferIdx < 0 || bufferIdx >= _blockBytesRead)
                return 0.0;
        }

        byte b = _blockBuffer[bufferIdx];
        int bit = _lsbFirst
            ? ((b >> bitInByte) & 1)
            : ((b >> (7 - bitInByte)) & 1);
        return bit == 1 ? 1.0 : -1.0;
    }

    private static int ReadExactOrAvailable(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static (int Channels, int SampleRate, bool LsbFirst, long BitsPerChannel, int BlockSize, long DataOffset, long DataLen)
        ParseDsfHeader(Stream s)
    {
        Span<byte> dsdChunk = stackalloc byte[24];
        if (s.Read(dsdChunk) < 24) throw new InvalidDataException("Truncated DSF header");

        Span<byte> fmtHdr = stackalloc byte[52];
        if (s.Read(fmtHdr) < 52 || Encoding.ASCII.GetString(fmtHdr[0..4]) != "fmt ")
            throw new InvalidDataException("Missing DSF 'fmt ' chunk");

        int channels = Math.Clamp((int)BinaryPrimitives.ReadUInt32LittleEndian(fmtHdr.Slice(24, 4)), 1, 8);
        int sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmtHdr.Slice(28, 4));
        uint bps = BinaryPrimitives.ReadUInt32LittleEndian(fmtHdr.Slice(32, 4));
        bool lsbFirst = bps == 1;
        ulong rawSampleCount = BinaryPrimitives.ReadUInt64LittleEndian(fmtHdr.Slice(36, 8));
        int blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmtHdr.Slice(44, 4));
        if (blockSize <= 0 || blockSize > MaxDsfBlockSizeBytes)
            throw new InvalidDataException($"Invalid DSF block size: {blockSize}");

        Span<byte> dataHdr = stackalloc byte[12];
        if (s.Read(dataHdr) < 12 || Encoding.ASCII.GetString(dataHdr[0..4]) != "data")
            throw new InvalidDataException("Missing DSF 'data' chunk");

        ulong rawDataChunkSize = BinaryPrimitives.ReadUInt64LittleEndian(dataHdr.Slice(4, 8));
        long availableBytes = Math.Max(0L, s.Length - s.Position);
        long payloadBytes = rawDataChunkSize >= 12
            ? (long)Math.Min(rawDataChunkSize - 12, (ulong)availableBytes)
            : 0L;
        ulong maxBits = (ulong)(payloadBytes / channels) * 8UL;
        long sampleCount = (long)Math.Min(rawSampleCount, Math.Min((ulong)long.MaxValue, maxBits));
        return (channels, Math.Max(sampleRate, 2_822_400), lsbFirst, sampleCount, blockSize, s.Position, payloadBytes);
    }

    private static (int Channels, int SampleRate, long BitsPerChannel, long DataOffset, long DataLen)
        ParseDffHeader(Stream s)
    {
        Span<byte> frm = stackalloc byte[12];
        if (s.Read(frm) < 12 || Encoding.ASCII.GetString(frm.Slice(8, 4)) != "DSD ")
            throw new InvalidDataException("Invalid DFF 'FRM8/DSD ' header");

        int sampleRate = 2_822_400;
        int channels = 2;
        long dataOffset = 0;
        long dataLen = 0;

        Span<byte> ck = stackalloc byte[12];
        Span<byte> sub = stackalloc byte[12];
        Span<byte> fsB = stackalloc byte[4];
        Span<byte> chB = stackalloc byte[2];

        while (s.Position + 12 <= s.Length)
        {
            if (s.Read(ck) < 12) break;
            string id = Encoding.ASCII.GetString(ck[0..4]);
            ulong rawSize = BinaryPrimitives.ReadUInt64BigEndian(ck.Slice(4, 8));
            ulong remaining = (ulong)Math.Max(0L, s.Length - s.Position);
            if (rawSize > remaining)
                throw new InvalidDataException($"Malformed DFF chunk '{id}' size {rawSize} exceeds remaining stream {remaining}");

            long chunkPayloadStart = s.Position;
            long size = (long)rawSize;
            long padding = size & 1L;
            long nextPos = chunkPayloadStart + size + (chunkPayloadStart + size + padding <= s.Length ? padding : 0L);

            if (id == "PROP")
            {
                if (size < 4) throw new InvalidDataException("Truncated DFF 'PROP' chunk");
                long propEnd = chunkPayloadStart + size;
                s.Seek(4, SeekOrigin.Current); // 'SND '
                while (s.Position + 12 <= propEnd)
                {
                    if (s.Read(sub) < 12) break;
                    string subId = Encoding.ASCII.GetString(sub[0..4]);
                    ulong rawSubSz = BinaryPrimitives.ReadUInt64BigEndian(sub.Slice(4, 8));
                    ulong propRem = (ulong)Math.Max(0L, propEnd - s.Position);
                    if (rawSubSz > propRem)
                        throw new InvalidDataException($"Malformed DFF subchunk '{subId}' size {rawSubSz} exceeds PROP chunk");
                    long subPayloadStart = s.Position;
                    long subSz = (long)rawSubSz;
                    long subPad = subSz & 1L;
                    long subNext = subPayloadStart + subSz + (subPayloadStart + subSz + subPad <= propEnd ? subPad : 0L);
                    if (subId == "FS  " && subSz >= 4)
                    {
                        if (s.Read(fsB) == 4)
                        {
                            uint fsVal = BinaryPrimitives.ReadUInt32BigEndian(fsB);
                            if (fsVal == 0 || fsVal > int.MaxValue)
                                throw new InvalidDataException($"Invalid DFF sample rate: {fsVal}");
                            sampleRate = Math.Max((int)fsVal, 2_822_400);
                        }
                    }
                    else if (subId == "CHNL" && subSz >= 2)
                    {
                        if (s.Read(chB) == 2) channels = Math.Clamp((int)BinaryPrimitives.ReadUInt16BigEndian(chB), 1, 8);
                    }
                    if (subNext < subPayloadStart) break;
                    s.Position = subNext;
                }
            }
            else if (id == "DSD ")
            {
                dataOffset = s.Position;
                dataLen = size;
                break;
            }

            if (nextPos < chunkPayloadStart) break;
            s.Position = nextPos;
        }

        if (dataOffset == 0 || dataLen == 0)
            throw new InvalidDataException("Missing DFF 'DSD ' audio data chunk");

        long bitsPerCh = channels > 0 ? (dataLen * 8L) / channels : 0;
        return (channels, sampleRate, bitsPerCh, dataOffset, dataLen);
    }

    private static bool TryParseSacdIsoHeader(
        Stream s,
        out (int Channels, int SampleRate, long BitsPerChannel, long DataOffset, long DataLen) info)
    {
        info = default;
        const long masterTocLsn = 510;
        Span<byte> magic = stackalloc byte[8];
        int sectorSize = 0;
        int dataOffsetInSector = 0;
        foreach (var (sz, off) in new[] { (2048, 0), (2064, 12) })
        {
            long pos = masterTocLsn * sz + off;
            if (pos + 2048 > s.Length) continue;
            s.Seek(pos, SeekOrigin.Begin);
            if (s.Read(magic) == 8 && Encoding.ASCII.GetString(magic) == "SACDMTOC")
            {
                sectorSize = sz;
                dataOffsetInSector = off;
                break;
            }
        }
        if (sectorSize == 0) return false;

        byte[] mtoc = new byte[2048];
        s.Seek(masterTocLsn * sectorSize + dataOffsetInSector, SeekOrigin.Begin);
        if (ReadExactOrAvailable(s, mtoc, 2048) < 2048) return false;
        uint twoChLsn = BinaryPrimitives.ReadUInt32BigEndian(mtoc.AsSpan(64, 4));
        if (twoChLsn == 0) throw new InvalidDataException("SACD ISO has no 2-channel stereo area.");

        long atocPos = (long)twoChLsn * sectorSize + dataOffsetInSector;
        if (atocPos + 2048 > s.Length) throw new InvalidDataException("SACD ISO 2-channel TOC out of bounds.");
        byte[] atoc = new byte[2048];
        s.Seek(atocPos, SeekOrigin.Begin);
        if (ReadExactOrAvailable(s, atoc, 2048) < 2048 || Encoding.ASCII.GetString(atoc, 0, 8) != "TWOCHTOC")
            throw new InvalidDataException("Invalid SACD ISO TWOCHTOC header.");

        int frameFormat = atoc[0x40] & 0x0F;
        if (frameFormat == 0)
            throw new NotSupportedException("DST-compressed SACD ISO is not yet supported.");

        uint rawSf = BinaryPrimitives.ReadUInt32BigEndian(atoc.AsSpan(0x0C, 4));
        int sampleRate = rawSf is 2_822_400 or 5_644_800 or 11_289_600 ? (int)rawSf : 2_822_400;
        int channels = Math.Clamp((int)atoc[0x42], 2, 8);
        uint startLsn = BinaryPrimitives.ReadUInt32BigEndian(atoc.AsSpan(0x48, 4));
        uint endLsn = BinaryPrimitives.ReadUInt32BigEndian(atoc.AsSpan(0x4C, 4));
        long audioStartOffset = (long)startLsn * sectorSize + dataOffsetInSector;
        long audioEndOffset = Math.Min(s.Length, (long)endLsn * sectorSize + dataOffsetInSector);
        long dataLen = Math.Max(0L, audioEndOffset - audioStartOffset);
        long bitsPerCh = channels > 0 ? (dataLen * 8L) / channels : 0;
        info = (channels, sampleRate, bitsPerCh, audioStartOffset, dataLen);
        return true;
    }

    private static double[] BuildBlackmanHarrisLowPass(int taps, double cutoffNorm)
    {
        var coeffs = new double[taps];
        double center = (taps - 1) / 2.0;
        double sum = 0.0;
        for (int i = 0; i < taps; i++)
        {
            double n = i - center;
            double sinc = Math.Abs(n) < 1e-9 ? 2.0 * cutoffNorm : Math.Sin(2.0 * Math.PI * cutoffNorm * n) / (Math.PI * n);
            double wArg = 2.0 * Math.PI * i / (taps - 1);
            double window = 0.35875 - 0.48829 * Math.Cos(wArg) + 0.14128 * Math.Cos(2.0 * wArg) - 0.01168 * Math.Cos(3.0 * wArg);
            coeffs[i] = sinc * window;
            sum += coeffs[i];
        }
        if (Math.Abs(sum) > 1e-12)
        {
            for (int i = 0; i < taps; i++) coeffs[i] /= sum;
        }
        return coeffs;
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed) return;
            _disposed = true;
            _stream.Dispose();
        }
    }
}
