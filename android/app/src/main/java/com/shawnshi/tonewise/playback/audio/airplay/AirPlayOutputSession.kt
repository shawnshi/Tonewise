/*
 * Copyright (c) 2026 Tonewise Project
 * AirPlayOutputSession.kt is part of Tonewise.
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

package com.shawnshi.tonewise.playback.audio.airplay

import android.util.Log
import androidx.media3.common.C
import com.shawnshi.tonewise.playback.dsp.NoiseShapingMode
import com.shawnshi.tonewise.playback.dsp.TpdfDitherProcessor
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.concurrent.locks.ReentrantReadWriteLock
import kotlin.concurrent.withLock
import kotlin.math.roundToInt
import org.oxycblt.musikr.core.TonewiseCore
import timber.log.Timber as L

/**
 * Thread-safe wrapper over native Rust `AirPlaySession` via JNI (`TonewiseCore`).
 * Handles non-blocking PCM16 stereo conversion with 16-bit TPDF dither and tail buffering
 * so ExoPlayer audio callbacks never drop frames or stall on backpressure.
 */
class AirPlayOutputSession {
    sealed class WriteResult {
        data class Consumed(val framesWritten: Int) : WriteResult()

        data object Backpressure : WriteResult()

        data class Error(val message: String) : WriteResult()
    }

    private val sessionLock = Any()
    private val handleRwLock = ReentrantReadWriteLock()
    @Volatile private var nativeHandle: Long = 0L
    @Volatile private var activeDevice: AirPlayDevice? = null
    @Volatile private var currentVolumeDb: Float = -6f
    @Volatile private var pendingFramesSnapshot: Long = 0L

    private val dither =
        TpdfDitherProcessor().apply {
            targetBitDepth = 16
            sampleRateHz = WIRE_SAMPLE_RATE_HZ
            noiseShapingMode = NoiseShapingMode.ATH_5TH
        }

    private var directPcm16Buf: ByteBuffer? = null
    private var pendingBytes = ByteArray(0)
    private var pendingOffset = 0
    private var pendingLength = 0
    private var convertScratch = ByteArray(0)

    val isOpen: Boolean
        get() = nativeHandle != 0L

    val hasPendingBytes: Boolean
        get() = pendingFramesSnapshot > 0L

    val queuedFrames: Long
        get() =
            handleRwLock.readLock().withLock {
                val localFrames = pendingFramesSnapshot
                val handle = nativeHandle
                val nativeFrames =
                    if (handle != 0L) {
                        runCatching { TonewiseCore.airplayQueuedFrames(handle) }
                            .getOrDefault(0L)
                            .coerceAtLeast(0L)
                    } else {
                        0L
                    }
                localFrames + nativeFrames
            }

    val hasBufferedAudio: Boolean
        get() = queuedFrames > 0L

    val currentDevice: AirPlayDevice?
        get() = activeDevice

    fun drainPending(): WriteResult =
        synchronized(sessionLock) {
            val handle = nativeHandle
            if (handle == 0L) return@synchronized WriteResult.Error("AirPlay session closed")
            if (pendingLength <= 0) return@synchronized WriteResult.Consumed(0)
            flushPendingToNativeLocked(handle)
        }

    fun open(device: AirPlayDevice, latencyMs: Int = DEFAULT_LATENCY_MS): Result<AirPlaySessionStatus> =
        synchronized(sessionLock) {
            closeLocked()
            val handle =
                runCatching {
                        TonewiseCore.airplayOpen(
                            host = device.host,
                            port = device.port,
                            name = device.name,
                            latencyMs = latencyMs,
                        )
                    }
                    .getOrElse { err ->
                        return@synchronized Result.failure(
                            IllegalStateException(err.message ?: "Failed to load AirPlay native library", err)
                        )
                    }
            if (handle == 0L) {
                val msg =
                    runCatching { TonewiseCore.airplayLastError() }
                        .getOrDefault("")
                        .ifBlank { "Unable to connect to ${device.name} (${device.host}:${device.port})" }
                return@synchronized Result.failure(IllegalStateException(msg))
            }
            handleRwLock.writeLock().withLock {
                nativeHandle = handle
            }
            activeDevice = device
            pendingOffset = 0
            pendingLength = 0
            pendingFramesSnapshot = 0L
            dither.reset()
            runCatching { TonewiseCore.airplaySetVolumeDb(handle, currentVolumeDb) }
            runCatching { TonewiseCore.airplaySetPaused(handle, false) }
            val status =
                runCatching { AirPlaySessionStatus.fromJson(TonewiseCore.airplayGetStatusJson(handle)) }
                    .getOrNull()
                    ?: AirPlaySessionStatus(connected = true, timingProtocol = "NTP")
            L.i("AirPlay 2 session opened: %s (%s:%d) timing=%s", device.name, device.host, device.port, status.timingProtocol)
            Log.i(
                LOG_TAG,
                "open name=${device.name} host=${device.host}:${device.port} timing=${status.timingProtocol} ntp=${status.ntpPackets} latencyMs=$latencyMs",
            )
            Result.success(status)
        }

    fun writePcm(src: ByteBuffer, encoding: Int, channels: Int): WriteResult =
        synchronized(sessionLock) {
            val handle = nativeHandle
            if (handle == 0L) return@synchronized WriteResult.Error("AirPlay session closed")

            // 1. Drain any previously buffered converted PCM16 bytes before consuming new input.
            if (pendingLength > 0) {
                val drainRes = flushPendingToNativeLocked(handle)
                if (drainRes is WriteResult.Error) return@synchronized drainRes
                if (pendingLength > 0) return@synchronized WriteResult.Backpressure
            }

            if (!src.hasRemaining()) {
                return@synchronized WriteResult.Consumed(0)
            }

            val bytesPerSample = bytesPerSampleFor(encoding)
            if (bytesPerSample <= 0 || channels <= 0) {
                src.position(src.limit())
                return@synchronized WriteResult.Consumed(0)
            }
            val inFrames = src.remaining() / (bytesPerSample * channels)
            if (inFrames <= 0) {
                return@synchronized WriteResult.Consumed(0)
            }

            // Bound conversion slice so backpressure stays responsive and memory stays flat.
            val sliceFrames = minOf(inFrames, MAX_CONVERT_FRAMES)
            val neededOutBytes = sliceFrames * WIRE_FRAME_BYTES
            if (convertScratch.size < neededOutBytes) {
                convertScratch = ByteArray(maxOf(neededOutBytes, 16_384))
            }
            val origLimit = src.limit()
            val sliceInBytes = sliceFrames * bytesPerSample * channels
            if (src.remaining() > sliceInBytes) {
                src.limit(src.position() + sliceInBytes)
            }
            val convertedFrames =
                try {
                    convertPcmToStereo16(
                        src = src,
                        encoding = encoding,
                        channels = channels,
                        dither = dither,
                        dst = convertScratch,
                    )
                } finally {
                    src.limit(origLimit)
                }
            if (convertedFrames <= 0) {
                return@synchronized WriteResult.Consumed(0)
            }

            val writtenFrames = writeDirectLocked(handle, convertScratch, 0, convertedFrames * WIRE_FRAME_BYTES)
            if (writtenFrames < 0) {
                val msg = readErrorLocked(handle)
                return@synchronized WriteResult.Error(msg)
            }
            val remainingFrames = convertedFrames - writtenFrames
            if (remainingFrames > 0) {
                val tailBytes = remainingFrames * WIRE_FRAME_BYTES
                if (pendingBytes.size < tailBytes) {
                    pendingBytes = ByteArray(maxOf(tailBytes, 16_384))
                }
                System.arraycopy(convertScratch, writtenFrames * WIRE_FRAME_BYTES, pendingBytes, 0, tailBytes)
                pendingOffset = 0
                pendingLength = tailBytes
                pendingFramesSnapshot = (tailBytes / WIRE_FRAME_BYTES).toLong()
            }
            WriteResult.Consumed(writtenFrames)
        }

    fun setPaused(paused: Boolean) {
        handleRwLock.readLock().withLock {
            val handle = nativeHandle
            if (handle != 0L) {
                runCatching { TonewiseCore.airplaySetPaused(handle, paused) }
            }
        }
    }

    fun flush() =
        synchronized(sessionLock) {
            pendingOffset = 0
            pendingLength = 0
            pendingFramesSnapshot = 0L
            dither.reset()
            handleRwLock.readLock().withLock {
                val handle = nativeHandle
                if (handle != 0L) {
                    runCatching { TonewiseCore.airplayFlush(handle) }
                }
            }
        }

    fun setVolumeAttenuationDb(attenDb: Double) {
        val mapped =
            if (!attenDb.isFinite() || attenDb <= -59.0) {
                -144.0f
            } else {
                (attenDb * 0.5).coerceIn(-30.0, 0.0).toFloat()
            }
        setDirectVolumeDb(mapped)
    }

    fun setDirectVolumeDb(db: Float) {
        val clamped =
            if (!db.isFinite() || db <= -100f) {
                -144f
            } else {
                db.coerceIn(-30f, 0f)
            }
        currentVolumeDb = clamped
        handleRwLock.readLock().withLock {
            val handle = nativeHandle
            if (handle != 0L) {
                runCatching { TonewiseCore.airplaySetVolumeDb(handle, clamped) }
            }
        }
    }

    fun getVolumeDb(): Float = currentVolumeDb

    fun status(): AirPlaySessionStatus? =
        handleRwLock.readLock().withLock {
            val handle = nativeHandle
            if (handle == 0L) return@withLock null
            runCatching { AirPlaySessionStatus.fromJson(TonewiseCore.airplayGetStatusJson(handle)) }
                .getOrNull()
        }

    fun close() = synchronized(sessionLock) { closeLocked() }

    private fun closeLocked() {
        val prevDev = activeDevice
        val handle =
            handleRwLock.writeLock().withLock {
                val h = nativeHandle
                nativeHandle = 0L
                h
            }
        activeDevice = null
        pendingOffset = 0
        pendingLength = 0
        pendingFramesSnapshot = 0L
        if (handle != 0L) {
            Log.i(LOG_TAG, "close name=${prevDev?.name ?: "unknown"}")
            runCatching { TonewiseCore.airplayClose(handle) }
        }
    }

    private fun flushPendingToNativeLocked(handle: Long): WriteResult {
        val written = writeDirectLocked(handle, pendingBytes, pendingOffset, pendingLength)
        if (written < 0) {
            return WriteResult.Error(readErrorLocked(handle))
        }
        if (written == 0) {
            return WriteResult.Backpressure
        }
        val bytesWritten = written * WIRE_FRAME_BYTES
        pendingOffset += bytesWritten
        pendingLength -= bytesWritten
        if (pendingLength <= 0) {
            pendingOffset = 0
            pendingLength = 0
        }
        pendingFramesSnapshot = (pendingLength / WIRE_FRAME_BYTES).toLong()
        return WriteResult.Consumed(written)
    }

    private fun writeDirectLocked(handle: Long, data: ByteArray, offset: Int, byteLen: Int): Int {
        val frames = byteLen / WIRE_FRAME_BYTES
        if (frames <= 0) return 0
        val alignedBytes = frames * WIRE_FRAME_BYTES
        var direct = directPcm16Buf
        if (direct == null || direct.capacity() < alignedBytes) {
            direct = ByteBuffer.allocateDirect(maxOf(alignedBytes, 16_384)).order(ByteOrder.LITTLE_ENDIAN)
            directPcm16Buf = direct
        }
        direct.clear()
        direct.put(data, offset, alignedBytes)
        direct.flip()
        return runCatching { TonewiseCore.airplayWritePcm16Direct(handle, direct, frames) }
            .getOrDefault(-3)
    }

    private fun readErrorLocked(handle: Long): String {
        val status =
            runCatching { AirPlaySessionStatus.fromJson(TonewiseCore.airplayGetStatusJson(handle)) }
                .getOrNull()
        val msg = status?.lastError?.takeIf { it.isNotBlank() } ?: "AirPlay stream disconnected"
        Log.w(LOG_TAG, "error msg=$msg")
        return msg
    }

    companion object {
        private const val LOG_TAG = "TonewiseAirPlay"
        const val WIRE_SAMPLE_RATE_HZ = 44_100
        const val WIRE_CHANNELS = 2
        const val WIRE_FRAME_BYTES = WIRE_CHANNELS * 2
        const val DEFAULT_LATENCY_MS = 250
        private const val MAX_CONVERT_FRAMES = 1_408

        private fun bytesPerSampleFor(encoding: Int): Int =
            when (encoding) {
                C.ENCODING_PCM_16BIT -> 2
                C.ENCODING_PCM_24BIT -> 3
                C.ENCODING_PCM_32BIT, C.ENCODING_PCM_FLOAT -> 4
                else -> 0
            }

        /**
         * Converts little-endian interleaved PCM ([src]) into 16-bit stereo little-endian PCM ([dst]).
         * Advances [src.position] by exactly the bytes consumed. Returns the number of stereo frames written.
         */
        internal fun convertPcmToStereo16(
            src: ByteBuffer,
            encoding: Int,
            channels: Int,
            dither: TpdfDitherProcessor,
            dst: ByteArray,
        ): Int {
            val bps = bytesPerSampleFor(encoding)
            if (bps <= 0 || channels <= 0) return 0
            val inFrameBytes = bps * channels
            val availableFrames = src.remaining() / inFrameBytes
            val maxDstFrames = dst.size / WIRE_FRAME_BYTES
            val frames = minOf(availableFrames, maxDstFrames)
            if (frames <= 0) return 0

            val prevOrder = src.order()
            src.order(ByteOrder.LITTLE_ENDIAN)
            var readPos = src.position()
            var writePos = 0
            try {
                for (f in 0 until frames) {
                    val leftNorm: Double
                    val rightNorm: Double
                    if (channels == 1) {
                        val s = readNormalizedSample(src, readPos, encoding)
                        leftNorm = s
                        rightNorm = s
                    } else if (channels == 2) {
                        leftNorm = readNormalizedSample(src, readPos, encoding)
                        rightNorm = readNormalizedSample(src, readPos + bps, encoding)
                    } else {
                        // Standard ITU stereo downmix: L + 0.707*C + 0.707*Ls, R + 0.707*C + 0.707*Rs
                        val fl = readNormalizedSample(src, readPos, encoding)
                        val fr = readNormalizedSample(src, readPos + bps, encoding)
                        val fc = readNormalizedSample(src, readPos + 2 * bps, encoding)
                        val sl = if (channels >= 5) readNormalizedSample(src, readPos + 4 * bps, encoding) else 0.0
                        val sr = if (channels >= 6) readNormalizedSample(src, readPos + 5 * bps, encoding) else 0.0
                        leftNorm = (fl + 0.70710678 * fc + 0.70710678 * sl).coerceIn(-1.0, 1.0)
                        rightNorm = (fr + 0.70710678 * fc + 0.70710678 * sr).coerceIn(-1.0, 1.0)
                    }

                    val l16: Int
                    val r16: Int
                    if (encoding == C.ENCODING_PCM_16BIT && channels == 2) {
                        l16 = src.getShort(readPos).toInt()
                        r16 = src.getShort(readPos + 2).toInt()
                    } else {
                        l16 =
                            (dither.processSample(leftNorm, 0) * 32768.0)
                                .roundToInt()
                                .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                        r16 =
                            (dither.processSample(rightNorm, 1) * 32768.0)
                                .roundToInt()
                                .coerceIn(Short.MIN_VALUE.toInt(), Short.MAX_VALUE.toInt())
                    }
                    dst[writePos] = (l16 and 0xFF).toByte()
                    dst[writePos + 1] = ((l16 ushr 8) and 0xFF).toByte()
                    dst[writePos + 2] = (r16 and 0xFF).toByte()
                    dst[writePos + 3] = ((r16 ushr 8) and 0xFF).toByte()

                    readPos += inFrameBytes
                    writePos += WIRE_FRAME_BYTES
                }
                src.position(readPos)
            } finally {
                src.order(prevOrder)
            }
            return frames
        }

        private fun readNormalizedSample(buf: ByteBuffer, at: Int, encoding: Int): Double =
            when (encoding) {
                C.ENCODING_PCM_16BIT -> buf.getShort(at) / 32768.0
                C.ENCODING_PCM_24BIT -> {
                    val b0 = buf.get(at).toInt() and 0xFF
                    val b1 = buf.get(at + 1).toInt() and 0xFF
                    val b2 = buf.get(at + 2).toInt()
                    ((b2 shl 16) or (b1 shl 8) or b0) / 8388608.0
                }
                C.ENCODING_PCM_32BIT -> buf.getInt(at) / 2147483648.0
                C.ENCODING_PCM_FLOAT -> {
                    val raw = Float.fromBits(buf.getInt(at)).toDouble()
                    if (raw.isFinite()) raw else 0.0
                }
                else -> 0.0
            }
    }
}
