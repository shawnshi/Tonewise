/*
 * Copyright (c) 2026 Tonewise Project
 * FirImpulseLoader.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.dsp

import android.content.Context
import android.net.Uri
import android.provider.OpenableColumns
import java.io.File
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.min

data class FirImpulseData(
    val left: DoubleArray,
    val right: DoubleArray,
    val sampleRateHz: Int,
    val tapCount: Int,
    val label: String,
)

/**
 * Pure-Kotlin RIFF/WAVE FIR impulse response loader (PCM 16/24/32-bit, IEEE Float 32/64-bit,
 * and WAVE_FORMAT_EXTENSIBLE) for mono and stereo IR files capped at [MAX_FIR_TAPS].
 */
object FirImpulseLoader {
    const val MAX_FIR_TAPS = 65_536
    private const val MAX_FILE_BYTES = 32L * 1024L * 1024L

    private const val WAVE_FORMAT_PCM = 0x0001
    private const val WAVE_FORMAT_IEEE_FLOAT = 0x0003
    private const val WAVE_FORMAT_EXTENSIBLE = 0xFFFE

    fun loadFromFile(file: File): FirImpulseData? {
        if (!file.isFile || file.length() <= 12L || file.length() > MAX_FILE_BYTES) {
            return null
        }
        return runCatching { loadFromBytes(file.readBytes(), file.name) }.getOrNull()
    }

    fun loadFromBytes(bytes: ByteArray, label: String = "IR"): FirImpulseData? {
        if (bytes.size < 44) return null
        val buf = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN)

        if (!matchesAscii(bytes, 0, "RIFF") || !matchesAscii(bytes, 8, "WAVE")) {
            return null
        }

        var audioFormat = -1
        var channels = 0
        var sampleRateHz = 0
        var bitsPerSample = 0
        var dataOffset = -1
        var dataSize = 0

        var pos = 12
        while (pos + 8 <= bytes.size) {
            val chunkSizeU32 = buf.getInt(pos + 4).toLong() and 0xFFFF_FFFFL
            val payloadStart = pos + 8
            if (payloadStart + chunkSizeU32 > bytes.size.toLong()) {
                // Clamp truncated final data chunk gracefully
                if (matchesAscii(bytes, pos, "data") && bytes.size > payloadStart) {
                    dataOffset = payloadStart
                    dataSize = bytes.size - payloadStart
                }
                break
            }
            val chunkSize = chunkSizeU32.toInt()
            when {
                matchesAscii(bytes, pos, "fmt ") && chunkSize >= 16 -> {
                    val rawFormat = buf.getShort(payloadStart).toInt() and 0xFFFF
                    channels = buf.getShort(payloadStart + 2).toInt() and 0xFFFF
                    sampleRateHz = buf.getInt(payloadStart + 4)
                    bitsPerSample = buf.getShort(payloadStart + 14).toInt() and 0xFFFF
                    audioFormat =
                        if (rawFormat == WAVE_FORMAT_EXTENSIBLE && chunkSize >= 40) {
                            buf.getShort(payloadStart + 24).toInt() and 0xFFFF
                        } else {
                            rawFormat
                        }
                }
                matchesAscii(bytes, pos, "data") -> {
                    dataOffset = payloadStart
                    dataSize = chunkSize
                }
            }
            val padded = if ((chunkSize and 1) != 0) chunkSize + 1 else chunkSize
            pos = payloadStart + padded
        }

        if (dataOffset < 0 || dataSize <= 0) return null
        if (channels !in 1..2) return null
        if (sampleRateHz !in 8_000..768_000) return null

        val bytesPerSample =
            when {
                audioFormat == WAVE_FORMAT_PCM && bitsPerSample == 16 -> 2
                audioFormat == WAVE_FORMAT_PCM && bitsPerSample == 24 -> 3
                audioFormat == WAVE_FORMAT_PCM && bitsPerSample == 32 -> 4
                audioFormat == WAVE_FORMAT_IEEE_FLOAT && bitsPerSample == 32 -> 4
                audioFormat == WAVE_FORMAT_IEEE_FLOAT && bitsPerSample == 64 -> 8
                else -> return null
            }

        val frameSize = bytesPerSample * channels
        if (frameSize <= 0) return null
        val availableFrames = dataSize / frameSize
        if (availableFrames <= 0) return null
        val tapCount = min(availableFrames, MAX_FIR_TAPS)

        val left = DoubleArray(tapCount)
        val right = DoubleArray(tapCount)
        var cursor = dataOffset

        for (i in 0 until tapCount) {
            val l = readSample(buf, cursor, audioFormat, bitsPerSample)
            cursor += bytesPerSample
            val r =
                if (channels == 2) {
                    val v = readSample(buf, cursor, audioFormat, bitsPerSample)
                    cursor += bytesPerSample
                    v
                } else {
                    l
                }
            left[i] = if (l.isFinite()) l else 0.0
            right[i] = if (r.isFinite()) r else 0.0
        }

        return FirImpulseData(
            left = left,
            right = right,
            sampleRateHz = sampleRateHz,
            tapCount = tapCount,
            label = label,
        )
    }

    fun importFromUri(context: Context, uri: Uri, displayName: String? = null): File? {
        return runCatching {
            val resolvedName =
                (displayName ?: queryDisplayName(context, uri) ?: "impulse.wav")
                    .replace(Regex("[^a-zA-Z0-9._\\-\\u4e00-\\u9fff]"), "_")
                    .trim('_', '.')
                    .ifEmpty { "impulse.wav" }
            val safeName =
                if (resolvedName.endsWith(".wav", ignoreCase = true)) {
                    resolvedName
                } else {
                    "$resolvedName.wav"
                }

            val firDir = File(context.filesDir, ".tonewise/fir")
            if (!firDir.exists() && !firDir.mkdirs()) return null
            val bytes =
                context.contentResolver.openInputStream(uri)?.use { input ->
                    val out = java.io.ByteArrayOutputStream()
                    val chunk = ByteArray(8192)
                    var total = 0L
                    while (true) {
                        val read = input.read(chunk)
                        if (read <= 0) break
                        total += read
                        if (total > MAX_FILE_BYTES) return null
                        out.write(chunk, 0, read)
                    }
                    out.toByteArray()
                } ?: return null

            // Validate before persisting
            loadFromBytes(bytes, safeName) ?: return null

            val target = File(firDir, safeName)
            val tmp = File(firDir, "$safeName.tmp")
            tmp.writeBytes(bytes)
            if (target.exists()) target.delete()
            if (!tmp.renameTo(target)) {
                tmp.copyTo(target, overwrite = true)
                tmp.delete()
            }
            target
        }.getOrNull()
    }

    private fun readSample(
        buf: ByteBuffer,
        offset: Int,
        audioFormat: Int,
        bitsPerSample: Int,
    ): Double =
        when {
            audioFormat == WAVE_FORMAT_PCM && bitsPerSample == 16 ->
                buf.getShort(offset) / 32768.0
            audioFormat == WAVE_FORMAT_PCM && bitsPerSample == 24 -> {
                val b0 = buf.get(offset).toInt() and 0xFF
                val b1 = buf.get(offset + 1).toInt() and 0xFF
                val b2 = buf.get(offset + 2).toInt()
                ((b2 shl 16) or (b1 shl 8) or b0) / 8388608.0
            }
            audioFormat == WAVE_FORMAT_PCM && bitsPerSample == 32 ->
                buf.getInt(offset) / 2147483648.0
            audioFormat == WAVE_FORMAT_IEEE_FLOAT && bitsPerSample == 32 ->
                buf.getFloat(offset).toDouble()
            audioFormat == WAVE_FORMAT_IEEE_FLOAT && bitsPerSample == 64 ->
                buf.getDouble(offset)
            else -> 0.0
        }

    private fun matchesAscii(bytes: ByteArray, offset: Int, tag: String): Boolean {
        if (offset + tag.length > bytes.size) return false
        for (i in tag.indices) {
            if (bytes[offset + i].toInt().toChar() != tag[i]) return false
        }
        return true
    }

    private fun queryDisplayName(context: Context, uri: Uri): String? =
        runCatching {
            context.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)
                ?.use { c ->
                    if (c.moveToFirst()) c.getString(0) else null
                }
        }.getOrNull()
}
