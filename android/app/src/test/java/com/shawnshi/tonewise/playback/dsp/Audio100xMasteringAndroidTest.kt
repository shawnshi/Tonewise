package com.shawnshi.tonewise.playback.dsp

import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.sin
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class Audio100xMasteringAndroidTest {
    @Test
    fun tpdfDither_supports32BitDepth_andRateAdaptiveNoiseShaping() {
        val d32 = TpdfDitherProcessor(deterministicSeed = 7).apply {
            isEnabled = true
            targetBitDepth = 32
            sampleRateHz = 48000
            noiseShapingMode = NoiseShapingMode.OFF
        }
        assertEquals(32, d32.targetBitDepth)
        var maxErr = 0.0
        for (i in 0 until 4096) {
            val x = 0.5 * sin(2.0 * PI * 1000.0 * i / 48000.0)
            val y = d32.processSample(x, 0)
            val err = abs(y - x)
            if (err > maxErr) maxErr = err
        }
        assertTrue("32-bit dither unexpectedly truncated to 24-bit: maxErr=$maxErr", maxErr < 2.0e-9)

        for (sr in intArrayOf(44100, 48000, 96000, 192000)) {
            val lip = TpdfDitherProcessor(deterministicSeed = 13).apply {
                isEnabled = true
                targetBitDepth = 16
                sampleRateHz = sr
                noiseShapingMode = NoiseShapingMode.LIPSHITZ_2
            }
            val ath = TpdfDitherProcessor(deterministicSeed = 13).apply {
                isEnabled = true
                targetBitDepth = 16
                sampleRateHz = sr
                noiseShapingMode = NoiseShapingMode.ATH_5TH
            }
            for (i in 0 until 4096) {
                val s = 0.7 * sin(2.0 * PI * 997.0 * i / sr)
                val yl = lip.processSample(s, 0)
                val ya = ath.processSample(s, 0)
                assertTrue(yl.isFinite() && abs(yl) <= 1.0)
                assertTrue(ya.isFinite() && abs(ya) <= 1.0)
            }
        }
    }

    @Test
    fun softLimitSample_isStrictlyLinearBelowCeiling() {
        val ceiling = 0.9772372209558107 // -0.2 dBFS
        for (x in doubleArrayOf(-0.977, -0.97, -0.95, -0.5, 0.0, 0.5, 0.95, 0.97, 0.977)) {
            assertEquals(x, softLimitSample(x, ceiling), 0.0)
        }
        assertEquals(ceiling, softLimitSample(1.25, ceiling), 1e-12)
        assertEquals(-ceiling, softLimitSample(-1.25, ceiling), 1e-12)
    }

    @Test
    fun dspEngine_handlesOver8ChannelsSafelyWithoutCrashOrScramble() {
        val engine = TonewiseDspEngine()
        engine.configure(48000, 10)
        val buf = DoubleArray(10 * 64) { i -> (i % 10) * 0.05 }
        val expected = buf.copyOf()
        engine.processInterleaved(buf, 64, 0.0)
        for (i in buf.indices) {
            assertEquals(expected[i], buf[i], 1e-12)
        }
        engine.release()
    }

    @Test
    fun autoEqPolicy_serializesChannelScopeAsStringEnum() {
        val rule = AutoEqRuleOverride(
            preampDb = -3.0,
            bands = listOf(
                BiquadBand(BiquadType.PEAKING, 1000.0, 3.0, 1.0, enabled = true, channelMask = BiquadBand.CHANNEL_LEFT),
                BiquadBand(BiquadType.PEAKING, 2000.0, -2.0, 1.2, enabled = true, channelMask = BiquadBand.CHANNEL_RIGHT),
            ),
        )
        val map = rule.toMap()
        @Suppress("UNCHECKED_CAST")
        val filters = map["filters"] as List<Map<String, Any?>>
        assertEquals("Left", filters[0]["channel"])
        assertEquals("Right", filters[1]["channel"])
        val roundTrip = AutoEqRuleOverride.fromMap(map)
        assertEquals(BiquadBand.CHANNEL_LEFT, roundTrip.bands[0].channelMask)
        assertEquals(BiquadBand.CHANNEL_RIGHT, roundTrip.bands[1].channelMask)
    }
}
