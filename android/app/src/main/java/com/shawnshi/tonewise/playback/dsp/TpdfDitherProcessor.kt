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

enum class NoiseShapingMode {
    OFF,
    LIPSHITZ_2,
    ATH_5TH,
}

/**
 * ±1 LSB Triangular Probability Density Function (TPDF) dither with sample-rate-adaptive
 * 5th-order ATH or 2nd-order Lipshitz psychoacoustic noise shaping for 16-bit integer PCM
 * quantization. Eliminates deterministic harmonic truncation distortion when dropping from
 * 64-bit DSP float to 16/24-bit integer sinks, and pushes 16-bit quantization noise out of the
 * 2–5 kHz ear-sensitive band.
 */
class TpdfDitherProcessor(deterministicSeed: Int? = null) {
    private var rngState: Long =
        run {
            val seed =
                if (deterministicSeed != null) {
                    (deterministicSeed.toLong() and 0xFFFFFFFFL) xor SEED_MIX
                } else {
                    System.nanoTime() xor SEED_MIX
                }
            if (seed == 0L) SEED_MIX else seed
        }

    @Volatile var isEnabled: Boolean = true
    @Volatile var noiseShapingMode: NoiseShapingMode = NoiseShapingMode.ATH_5TH
    @Volatile var sampleRateHz: Int = 44100

    var noiseShapingEnabled: Boolean
        get() = noiseShapingMode != NoiseShapingMode.OFF
        set(value) {
            noiseShapingMode =
                if (value) {
                    if (noiseShapingMode == NoiseShapingMode.OFF) {
                        NoiseShapingMode.ATH_5TH
                    } else {
                        noiseShapingMode
                    }
                } else {
                    NoiseShapingMode.OFF
                }
        }

    private var _targetBitDepth: Int = 24
    var targetBitDepth: Int
        get() = _targetBitDepth
        set(value) {
            val clamped =
                when (value) {
                    16 -> 16
                    20 -> 20
                    32 -> 32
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
    private val err3 = DoubleArray(MAX_CHANNELS)
    private val err4 = DoubleArray(MAX_CHANNELS)
    private val err5 = DoubleArray(MAX_CHANNELS)

    val activeNoiseShapingMode: NoiseShapingMode
        get() = if (!isEnabled || _targetBitDepth != 16) NoiseShapingMode.OFF else noiseShapingMode

    val isNoiseShapingActive: Boolean
        get() = activeNoiseShapingMode != NoiseShapingMode.OFF

    fun reset() {
        err1.fill(0.0)
        err2.fill(0.0)
        err3.fill(0.0)
        err4.fill(0.0)
        err5.fill(0.0)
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

        val mode = noiseShapingMode
        if (mode != NoiseShapingMode.OFF && _targetBitDepth == 16 && channel in 0 until MAX_CHANNELS) {
            val feedback =
                when (mode) {
                    NoiseShapingMode.LIPSHITZ_2 -> {
                        val c =
                            when {
                                sampleRateHz <= 50_000 -> LIPSHITZ_44_48K
                                sampleRateHz <= 100_000 -> LIPSHITZ_88_96K
                                else -> LIPSHITZ_176_192K
                            }
                        c[0] * err1[channel] + c[1] * err2[channel]
                    }
                    NoiseShapingMode.ATH_5TH -> {
                        val c =
                            when {
                                sampleRateHz <= 50_000 -> ATH_44_48K
                                sampleRateHz <= 100_000 -> ATH_88_96K
                                else -> ATH_176_192K
                            }
                        c[0] * err1[channel] +
                            c[1] * err2[channel] +
                            c[2] * err3[channel] +
                            c[3] * err4[channel] +
                            c[4] * err5[channel]
                    }
                    NoiseShapingMode.OFF -> 0.0
                }
            val shaped = s + feedback
            val quantized = round((shaped + dither) * quantScale) * lsb
            val rawErr = shaped - quantized
            val maxErr = 2.5 * lsb
            val err =
                when {
                    !rawErr.isFinite() || abs(rawErr) < 1e-25 -> 0.0
                    rawErr > maxErr -> maxErr
                    rawErr < -maxErr -> -maxErr
                    else -> rawErr
                }
            err5[channel] = err4[channel]
            err4[channel] = err3[channel]
            err3[channel] = err2[channel]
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
        val LIPSHITZ_44_48K = doubleArrayOf(1.623, -0.982)
        val LIPSHITZ_88_96K = doubleArrayOf(1.28, -0.58)
        val LIPSHITZ_176_192K = doubleArrayOf(0.95, -0.28)
        // Wannamaker 5th-order E-weighted / ATH coefficients with sample-rate-adaptive pole pullback
        val ATH_44_48K = doubleArrayOf(2.033, -2.165, 1.959, -1.590, 0.6149)
        val ATH_88_96K = doubleArrayOf(1.55, -0.95, 0.32, -0.05, 0.0)
        val ATH_176_192K = doubleArrayOf(1.05, -0.35, 0.0, 0.0, 0.0)
        const val MAX_CHANNELS = 8
    }
}
