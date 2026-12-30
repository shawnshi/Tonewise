/*
 * Copyright (c) 2026 Tonewise Project
 * DsdPcmExtractor.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.audio.dsd

import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.Extractor
import androidx.media3.extractor.ExtractorInput
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.PositionHolder
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.SeekPoint
import androidx.media3.extractor.TrackOutput
import com.shawnshi.tonewise.playback.PlaybackSettings
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.min
import kotlin.math.roundToInt
import kotlin.math.sin

/**
 * Media3 [Extractor] for uncompressed 1-bit DSD containers (`.dsf` and `.dff`).
 * Decimates DSD64/128/256 to 32-bit float PCM (88.2 / 176.4 / 352.8 kHz) via a
 * byte-LUT Blackman-Harris windowed-sinc low-pass filter (30 or 50 kHz cutoff)
 * with -6 dB DXD ultrasonic headroom matching PC `DsdStreamReader`.
 */
@OptIn(markerClass = [UnstableApi::class])
class DsdPcmExtractor(
    private val playbackSettings: PlaybackSettings? = null,
) : Extractor {
    private var output: ExtractorOutput? = null
    private var trackOutput: TrackOutput? = null
    private var header: DsdHeader? = null
    private var decimator: DsdByteLutDecimator? = null
    private var dataOffset: Long = 0L
    private var currentByteOffset: Long = 0L
    private var emittedFrames: Long = 0L
    private var readScratch = ByteArray(0)
    private var pcmOutBytes = ByteArray(0)
    private var pcmOutBuffer: ByteBuffer? = null
    private var frameScratch = FloatArray(0)
    private var channelRawBytes = Array(0) { ByteArray(0) }
    private var pendingSeekByteOffset: Long = -1L

    override fun sniff(input: ExtractorInput): Boolean {
        val scratch = ByteArray(16)
        if (!input.peekFully(scratch, 0, 16, true)) return false
        val isDsf =
            scratch[0] == 'D'.code.toByte() &&
                scratch[1] == 'S'.code.toByte() &&
                scratch[2] == 'D'.code.toByte() &&
                scratch[3] == ' '.code.toByte()
        val isDff =
            scratch[0] == 'F'.code.toByte() &&
                scratch[1] == 'R'.code.toByte() &&
                scratch[2] == 'M'.code.toByte() &&
                scratch[3] == '8'.code.toByte() &&
                scratch[12] == 'D'.code.toByte() &&
                scratch[13] == 'S'.code.toByte() &&
                scratch[14] == 'D'.code.toByte() &&
                scratch[15] == ' '.code.toByte()
        return isDsf || isDff
    }

    override fun init(output: ExtractorOutput) {
        this.output = output
        this.trackOutput = output.track(0, C.TRACK_TYPE_AUDIO)
        output.endTracks()
    }

    override fun read(input: ExtractorInput, seekPosition: PositionHolder): Int {
        val out = output ?: return Extractor.RESULT_END_OF_INPUT
        val track = trackOutput ?: return Extractor.RESULT_END_OF_INPUT

        val hdr = header ?: run {
            val parsed = parseHeader(input) ?: return Extractor.RESULT_END_OF_INPUT
            header = parsed
            dataOffset = parsed.dataStartOffset
            currentByteOffset = 0L
            emittedFrames = 0L

            val cutoffKhz = playbackSettings?.dsdLowPassCutoffKhz ?: 30
            val preferredRateHz = playbackSettings?.dsdTargetPcmRateHz ?: 176_400
            val dec = DsdByteLutDecimator.create(parsed, preferredRateHz, cutoffKhz)
            decimator = dec

            val format =
                Format.Builder()
                    .setSampleMimeType(MimeTypes.AUDIO_RAW)
                    .setChannelCount(parsed.channels)
                    .setSampleRate(dec.outSampleRateHz)
                    .setPcmEncoding(C.ENCODING_PCM_FLOAT)
                    .build()
            track.format(format)

            val durationUs =
                if (parsed.dsdSampleRateHz > 0) {
                    (parsed.totalSamplesPerChannel * 1_000_000L) / parsed.dsdSampleRateHz
                } else {
                    C.TIME_UNSET
                }
            out.seekMap(DsdSeekMap(parsed, dec.bytesPerOutFramePerChannel, durationUs))

            val targetPos = parsed.dataStartOffset
            if (input.position != targetPos) {
                seekPosition.position = targetPos
                return Extractor.RESULT_SEEK
            }
            parsed
        }

        val dec = decimator ?: return Extractor.RESULT_END_OF_INPUT

        if (pendingSeekByteOffset >= 0L) {
            val target = dataOffset + pendingSeekByteOffset
            pendingSeekByteOffset = -1L
            if (input.position != target) {
                seekPosition.position = target
                return Extractor.RESULT_SEEK
            }
        }

        val remainingBytes = hdr.dataLengthBytes - currentByteOffset
        if (remainingBytes <= 0L) return Extractor.RESULT_END_OF_INPUT

        val chunkBytes =
            if (hdr.isDsf) {
                val blockFrameBytes = hdr.blockSizePerChannel * hdr.channels
                val maxRead = min(remainingBytes, blockFrameBytes.toLong()).toInt()
                val aligned = (maxRead / blockFrameBytes) * blockFrameBytes
                if (aligned > 0) aligned else min(remainingBytes, blockFrameBytes.toLong()).toInt()
            } else {
                val unit = hdr.channels * dec.bytesPerOutFramePerChannel
                val want = unit * 128
                val maxRead = min(remainingBytes, want.toLong()).toInt()
                (maxRead / unit) * unit
            }

        if (chunkBytes <= 0) return Extractor.RESULT_END_OF_INPUT
        if (readScratch.size < chunkBytes) readScratch = ByteArray(chunkBytes)

        val ok = input.readFully(readScratch, 0, chunkBytes, true)
        if (!ok) return Extractor.RESULT_END_OF_INPUT

        val ch = hdr.channels
        val bytesPerCh =
            if (hdr.isDsf) {
                if (chunkBytes >= hdr.blockSizePerChannel * ch) {
                    hdr.blockSizePerChannel
                } else {
                    chunkBytes / ch
                }
            } else {
                chunkBytes / ch
            }
        val outFrames = bytesPerCh / dec.bytesPerOutFramePerChannel
        if (outFrames <= 0) {
            currentByteOffset += chunkBytes
            return Extractor.RESULT_CONTINUE
        }

        if (channelRawBytes.size != ch || channelRawBytes[0].size < bytesPerCh) {
            channelRawBytes = Array(ch) { ByteArray(bytesPerCh) }
        }
        if (hdr.isDsf) {
            for (c in 0 until ch) {
                val srcOff = c * hdr.blockSizePerChannel
                val copyLen = min(bytesPerCh, maxOf(0, chunkBytes - srcOff))
                System.arraycopy(readScratch, srcOff, channelRawBytes[c], 0, copyLen)
            }
        } else {
            var srcIdx = 0
            for (i in 0 until bytesPerCh) {
                for (c in 0 until ch) {
                    channelRawBytes[c][i] = readScratch[srcIdx++]
                }
            }
        }

        val totalFloats = outFrames * ch
        if (frameScratch.size < totalFloats) frameScratch = FloatArray(totalFloats)
        dec.processBlock(channelRawBytes, bytesPerCh, frameScratch)

        val outBytesLen = totalFloats * 4
        if (pcmOutBytes.size < outBytesLen) {
            pcmOutBytes = ByteArray(outBytesLen)
            pcmOutBuffer = ByteBuffer.wrap(pcmOutBytes).order(ByteOrder.LITTLE_ENDIAN)
        }
        val bb = pcmOutBuffer!!
        bb.clear()
        for (i in 0 until totalFloats) {
            bb.putFloat(frameScratch[i])
        }
        bb.flip()

        val timeUs = (emittedFrames * 1_000_000L) / dec.outSampleRateHz
        track.sampleData(androidx.media3.common.util.ParsableByteArray(pcmOutBytes, outBytesLen), outBytesLen)
        track.sampleMetadata(timeUs, C.BUFFER_FLAG_KEY_FRAME, outBytesLen, 0, null)

        currentByteOffset += chunkBytes
        emittedFrames += outFrames
        return Extractor.RESULT_CONTINUE
    }

    override fun seek(position: Long, timeUs: Long) {
        val hdr = header ?: return
        val dec = decimator ?: return
        dec.reset()
        val targetOutFrame = ((timeUs.coerceAtLeast(0L) * dec.outSampleRateHz) / 1_000_000L)
        val rawBytePerCh = targetOutFrame * dec.bytesPerOutFramePerChannel
        val alignedRelOffset =
            if (hdr.isDsf) {
                val blockIdx = rawBytePerCh / hdr.blockSizePerChannel.coerceAtLeast(1)
                (blockIdx * hdr.blockSizePerChannel.toLong() * hdr.channels.toLong())
                    .coerceIn(0L, hdr.dataLengthBytes)
            } else {
                (rawBytePerCh * hdr.channels.toLong()).coerceIn(0L, hdr.dataLengthBytes)
            }
        currentByteOffset = alignedRelOffset
        emittedFrames =
            if (hdr.isDsf) {
                val bytePerCh = alignedRelOffset / hdr.channels.coerceAtLeast(1)
                bytePerCh / dec.bytesPerOutFramePerChannel
            } else {
                targetOutFrame
            }
        pendingSeekByteOffset = alignedRelOffset
    }

    override fun release() {
        decimator?.reset()
    }

    internal data class DsdHeader(
        val isDsf: Boolean,
        val channels: Int,
        val dsdSampleRateHz: Int,
        val totalSamplesPerChannel: Long,
        val lsbFirst: Boolean,
        val blockSizePerChannel: Int,
        val dataStartOffset: Long,
        val dataLengthBytes: Long,
    )

    internal class DsdSeekMap(
        private val header: DsdHeader,
        private val bytesPerOutFramePerChannel: Int,
        private val durationUs: Long,
    ) : SeekMap {
        override fun isSeekable(): Boolean = durationUs > 0L

        override fun getDurationUs(): Long = durationUs

        override fun getSeekPoints(timeUs: Long): SeekMap.SeekPoints {
            if (durationUs <= 0L) return SeekMap.SeekPoints(SeekPoint.START)
            val clampedUs = timeUs.coerceIn(0L, durationUs)
            val frac = clampedUs.toDouble() / durationUs.toDouble()
            val totalPerCh = header.dataLengthBytes / header.channels.coerceAtLeast(1)
            val approxBytePerCh = (totalPerCh * frac).toLong()
            val alignedRelOffset =
                if (header.isDsf) {
                    val blk = header.blockSizePerChannel.coerceAtLeast(1).toLong()
                    (approxBytePerCh / blk) * blk * header.channels.toLong()
                } else {
                    val unit = bytesPerOutFramePerChannel.coerceAtLeast(1).toLong()
                    (approxBytePerCh / unit) * unit * header.channels.toLong()
                }.coerceIn(0L, header.dataLengthBytes)
            val pos = header.dataStartOffset + alignedRelOffset
            return SeekMap.SeekPoints(SeekPoint(clampedUs, pos))
        }
    }

    /**
     * Byte-LUT Blackman-Harris windowed-sinc decimator.
     * Precomputes `numByteTaps x 256` contributions so each output PCM sample requires only
     * `numByteTaps` table lookups + additions per channel.
     */
    internal class DsdByteLutDecimator private constructor(
        private val channels: Int,
        val outSampleRateHz: Int,
        val bytesPerOutFramePerChannel: Int,
        private val byteLut: Array<DoubleArray>,
    ) {
        private val numByteTaps = byteLut.size
        private val histories = Array(channels) { IntArray(numByteTaps) }
        private val histPos = IntArray(channels)

        fun reset() {
            for (h in histories) h.fill(0x55) // neutral alternating 1-bit DSD silence pattern
            histPos.fill(0)
        }

        fun processBlock(channelBytes: Array<ByteArray>, bytesPerCh: Int, outInterleaved: FloatArray): Int {
            val outFrames = bytesPerCh / bytesPerOutFramePerChannel
            var outIdx = 0
            for (f in 0 until outFrames) {
                val baseByte = f * bytesPerOutFramePerChannel
                for (b in 0 until bytesPerOutFramePerChannel) {
                    for (c in 0 until channels) {
                        val p = histPos[c]
                        histories[c][p] = channelBytes[c][baseByte + b].toInt() and 0xFF
                        val next = p + 1
                        histPos[c] = if (next >= numByteTaps) 0 else next
                    }
                }
                for (c in 0 until channels) {
                    val hist = histories[c]
                    var idx = histPos[c] - 1
                    if (idx < 0) idx = numByteTaps - 1
                    var acc = 0.0
                    for (t in 0 until numByteTaps) {
                        acc += byteLut[t][hist[idx]]
                        idx--
                        if (idx < 0) idx = numByteTaps - 1
                    }
                    outInterleaved[outIdx++] = acc.toFloat()
                }
            }
            return outFrames
        }

        companion object {
            fun create(header: DsdHeader, preferredOutRateHz: Int, lowPassCutoffKhz: Int): DsdByteLutDecimator {
                val dsdRate = header.dsdSampleRateHz.coerceAtLeast(2_822_400)
                val safeTarget = preferredOutRateHz.coerceIn(88_200, 352_800)
                // Choose integer decimation factor divisible by 8 (1/2/4/8 bytes per output sample)
                val rawBytesPerOut = (dsdRate.toDouble() / (safeTarget * 8.0)).roundToInt().coerceIn(1, 16)
                val decimationBits = rawBytesPerOut * 8
                val outRate = (dsdRate / decimationBits).coerceAtLeast(44_100)

                val totalBitTaps = (min(256, maxOf(128, decimationBits * 16)) and 0xFFF8)
                val numByteTaps = totalBitTaps / 8
                val cutoffNorm =
                    ((if (lowPassCutoffKhz >= 45) 50_000.0 else 30_000.0) / dsdRate.toDouble())
                        .coerceIn(0.001, 0.45 / decimationBits.toDouble())

                val bitCoeffs = buildBlackmanHarrisLowPass(totalBitTaps, cutoffNorm)
                // Apply -6 dB ultrasonic headroom (0.5) matching PC DXD mastering norm
                for (i in bitCoeffs.indices) bitCoeffs[i] *= 0.5

                val lut = Array(numByteTaps) { bt ->
                    val table = DoubleArray(256)
                    val base = bt * 8
                    for (byteVal in 0 until 256) {
                        var sum = 0.0
                        for (bit in 0 until 8) {
                            // Most recent bit corresponds to index 0 of bitCoeffs
                            val bitIsOne =
                                if (header.lsbFirst) {
                                    ((byteVal ushr (7 - bit)) and 1) != 0
                                } else {
                                    ((byteVal ushr bit) and 1) != 0
                                }
                            sum += if (bitIsOne) bitCoeffs[base + bit] else -bitCoeffs[base + bit]
                        }
                        table[byteVal] = sum
                    }
                    table
                }
                return DsdByteLutDecimator(
                    channels = header.channels,
                    outSampleRateHz = outRate,
                    bytesPerOutFramePerChannel = rawBytesPerOut,
                    byteLut = lut,
                ).apply { reset() }
            }

            private fun buildBlackmanHarrisLowPass(taps: Int, cutoffNorm: Double): DoubleArray {
                val coeffs = DoubleArray(taps)
                val m = (taps - 1).toDouble()
                var sum = 0.0
                for (i in 0 until taps) {
                    val x = i - m * 0.5
                    val sinc =
                        if (abs(x) < 1e-12) 2.0 * cutoffNorm else sin(2.0 * PI * cutoffNorm * x) / (PI * x)
                    val r = i / m
                    val win =
                        0.35875 -
                            0.48829 * cos(2.0 * PI * r) +
                            0.14128 * cos(4.0 * PI * r) -
                            0.01168 * cos(6.0 * PI * r)
                    val v = sinc * win
                    coeffs[i] = v
                    sum += v
                }
                if (abs(sum) > 1e-15) {
                    val inv = 1.0 / sum
                    for (i in coeffs.indices) coeffs[i] *= inv
                }
                return coeffs
            }
        }
    }

    internal companion object {
        internal fun parseHeader(input: ExtractorInput): DsdHeader? {
            input.resetPeekPosition()
            val first16 = ByteArray(16)
            if (!input.peekFully(first16, 0, 16, true)) return null
            return when {
                matchesAscii(first16, 0, "DSD ") -> parseDsfHeader(input)
                matchesAscii(first16, 0, "FRM8") && matchesAscii(first16, 12, "DSD ") -> parseDffHeader(input)
                else -> null
            }
        }

        private fun parseDsfHeader(input: ExtractorInput): DsdHeader? {
            val hdrBuf = ByteArray(92)
            if (!input.readFully(hdrBuf, 0, 92, true)) return null
            val bb = ByteBuffer.wrap(hdrBuf).order(ByteOrder.LITTLE_ENDIAN)
            if (!matchesAscii(hdrBuf, 0, "DSD ")) return null
            // DSD chunk: 28 bytes (0..27)
            // fmt  chunk: starts at 28
            if (!matchesAscii(hdrBuf, 28, "fmt ")) return null
            val fmtSize = bb.getLong(32)
            if (fmtSize < 52L) return null
            val formatId = bb.getInt(44)
            if (formatId != 0) return null // uncompressed DSD raw only
            val channels = bb.getInt(52)
            val sampleRateHz = bb.getInt(56)
            val bitsPerSample = bb.getInt(60)
            val sampleCount = bb.getLong(64)
            val blockSizePerCh = bb.getInt(72)
            if (channels !in 1..8 || sampleRateHz < 1_000_000 || blockSizePerCh <= 0 || blockSizePerCh > 1_048_576) {
                return null
            }
            if (!matchesAscii(hdrBuf, 80, "data")) return null
            val dataChunkSize = bb.getLong(84)
            val dataLen = (dataChunkSize - 12L).coerceAtLeast(0L)
            return DsdHeader(
                isDsf = true,
                channels = channels,
                dsdSampleRateHz = sampleRateHz,
                totalSamplesPerChannel = sampleCount.coerceAtLeast(0L),
                lsbFirst = bitsPerSample == 1,
                blockSizePerChannel = blockSizePerCh,
                dataStartOffset = 92L,
                dataLengthBytes = dataLen,
            )
        }

        private fun parseDffHeader(input: ExtractorInput): DsdHeader? {
            val frm8 = ByteArray(16)
            if (!input.readFully(frm8, 0, 16, true)) return null
            if (!matchesAscii(frm8, 0, "FRM8") || !matchesAscii(frm8, 12, "DSD ")) return null
            val frm8Size = ByteBuffer.wrap(frm8, 4, 8).order(ByteOrder.BIG_ENDIAN).long
            val maxEnd = (12L + frm8Size).coerceAtLeast(16L)

            var channels = 0
            var sampleRateHz = 0
            var isUncompressed = true
            var dataStartOffset = -1L
            var dataLen = 0L

            val chunkHdr = ByteArray(12)
            var offset = 16L
            while (offset + 12L <= maxEnd) {
                if (!input.readFully(chunkHdr, 0, 12, true)) break
                val chunkSize = ByteBuffer.wrap(chunkHdr, 4, 8).order(ByteOrder.BIG_ENDIAN).long
                if (chunkSize < 0L) break
                val payloadStart = offset + 12L
                when {
                    matchesAscii(chunkHdr, 0, "PROP") -> {
                        val propBytes = ByteArray(chunkSize.coerceAtMost(4096L).toInt())
                        if (!input.readFully(propBytes, 0, propBytes.size, true)) return null
                        if (propBytes.size >= 4 && matchesAscii(propBytes, 0, "SND ")) {
                            var p = 4
                            while (p + 12 <= propBytes.size) {
                                val subSize =
                                    ByteBuffer.wrap(propBytes, p + 4, 8).order(ByteOrder.BIG_ENDIAN).long.toInt()
                                val subStart = p + 12
                                if (subSize < 0 || subStart + subSize > propBytes.size) break
                                when {
                                    matchesAscii(propBytes, p, "FS  ") && subSize >= 4 -> {
                                        sampleRateHz =
                                            ByteBuffer.wrap(propBytes, subStart, 4).order(ByteOrder.BIG_ENDIAN).int
                                    }
                                    matchesAscii(propBytes, p, "CHNL") && subSize >= 2 -> {
                                        channels =
                                            ByteBuffer.wrap(propBytes, subStart, 2).order(ByteOrder.BIG_ENDIAN).short.toInt() and 0xFFFF
                                    }
                                    matchesAscii(propBytes, p, "CMPR") && subSize >= 4 -> {
                                        isUncompressed = matchesAscii(propBytes, subStart, "DSD ")
                                    }
                                }
                                p = subStart + subSize + (subSize and 1)
                            }
                        }
                        val remaining = chunkSize - propBytes.size
                        if (remaining > 0L) input.skipFully(remaining.toInt())
                    }
                    matchesAscii(chunkHdr, 0, "DSD ") -> {
                        dataStartOffset = payloadStart
                        dataLen = chunkSize
                        break
                    }
                    else -> {
                        val skip = chunkSize + (chunkSize and 1L)
                        if (skip > Int.MAX_VALUE) break
                        input.skipFully(skip.toInt())
                    }
                }
                offset = payloadStart + chunkSize + (chunkSize and 1L)
            }

            if (!isUncompressed || channels !in 1..8 || sampleRateHz < 1_000_000 || dataStartOffset < 0L || dataLen <= 0L) {
                return null
            }
            val totalSamplesPerCh = (dataLen / channels) * 8L
            return DsdHeader(
                isDsf = false,
                channels = channels,
                dsdSampleRateHz = sampleRateHz,
                totalSamplesPerChannel = totalSamplesPerCh,
                lsbFirst = false,
                blockSizePerChannel = 1,
                dataStartOffset = dataStartOffset,
                dataLengthBytes = dataLen,
            )
        }

        private fun matchesAscii(bytes: ByteArray, offset: Int, tag: String): Boolean {
            if (offset + tag.length > bytes.size) return false
            for (i in tag.indices) {
                if (bytes[offset + i].toInt().toChar() != tag[i]) return false
            }
            return true
        }
    }
}
