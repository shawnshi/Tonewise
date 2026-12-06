/*
 * Copyright (c) 2026 Tonewise Project
 * TpdfDitherProcessor.kt is part of Tonewise.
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

package com.shawnshi.tonewise.playback.dsp

import kotlin.math.abs
import kotlin.math.round

/**
 * ±1 LSB Triangular Probability Density Function (TPDF) dither with optional 2nd-order
 * psychoacoustic noise shaping for 16-bit integer PCM quantization. Eliminates deterministic
 * harmonic truncation distortion when dropping from 64-bit DSP float to 16/24-bit integer sinks,
 * and pushes 16-bit quantization noise out of the 2–5 kHz ear-sensitive band.
 */
class TpdfDitherProcessor(deterministicSeed: Int? = null) {
    private var rngState: Long =
        run {
            val seed =
                if (deterministicSeed != null) {
                    (deterministicSeed.toLong() and 0xFFFFFFFFL) or SEED_MIX
                } else {
                    System.nanoTime() xor SEED_MIX
                }
            if (seed == 0L) SEED_MIX else seed
        }

    @Volatile var isEnabled: Boolean = true
    @Volatile var noiseShapingEnabled: Boolean = true

    private var _targetBitDepth: Int = 24
    var targetBitDepth: Int
        get() = _targetBitDepth
        set(value) {
            val clamped =
                when (value) {
                    16 -> 16
                    20 -> 20
                    else -> 24
                }
            _targetBitDepth = clamped
            quantScale = (1L shl (clamped - 1)).toDouble()
            lsb = 1.0 / quantScale
        }

    private var quantScale: Double = (1L shl 23).toDouble()
    private var lsb: Double = 1.0 / quantScale
    private val err1 = DoubleArray(MAX_CHANNELS)
    private val err2 = DoubleArray(MAX_CHANNELS)

    val isNoiseShapingActive: Boolean
        get() = isEnabled && noiseShapingEnabled && _targetBitDepth == 16

    fun reset() {
        err1.fill(0.0)
        err2.fill(0.0)
    }

    fun processSample(sample: Double): Double = processSample(sample, 0)

    fun processSample(sample: Double, channel: Int): Double {
        val s = if (sample.isFinite()) sample else 0.0
        if (!isEnabled) {
            return s.coerceIn(-1.0, 1.0 - lsb)
        }

        val u1 = ((nextLong() ushr 11) * INV_2_POW_53) - 0.5
        val u2 = ((nextLong() ushr 11) * INV_2_POW_53) - 0.5
        val dither = (u1 + u2) * lsb

        if (noiseShapingEnabled && _targetBitDepth == 16 && channel in 0 until MAX_CHANNELS) {
            val shaped = s + SHAPE_C1 * err1[channel] + SHAPE_C2 * err2[channel]
            val quantized = round((shaped + dither) * quantScale) * lsb
            val rawErr = shaped - quantized
            val maxErr = 2.0 * lsb
            val err =
                when {
                    !rawErr.isFinite() || abs(rawErr) < 1e-25 -> 0.0
                    rawErr > maxErr -> maxErr
                    rawErr < -maxErr -> -maxErr
                    else -> rawErr
                }
            err2[channel] = err1[channel]
            err1[channel] = err
            return quantized.coerceIn(-1.0, 1.0 - lsb)
        }

        return (s + dither).coerceIn(-1.0, 1.0 - lsb)
    }

    private fun nextLong(): Long {
        var x = rngState
        x = x xor (x ushr 12)
        x = x xor (x shl 25)
        x = x xor (x ushr 27)
        rngState = x
        return x * RNG_MULT
    }

    private companion object {
        const val SEED_MIX = -0x61c8864680b583ebL // 0x9E3779B97F4A7C15L
        const val RNG_MULT = 0x2545F4914F6CDD1DL
        const val INV_2_POW_53 = 1.0 / (1L shl 53).toDouble()
        const val SHAPE_C1 = 1.623
        const val SHAPE_C2 = -0.982
        const val MAX_CHANNELS = 8
    }
}
