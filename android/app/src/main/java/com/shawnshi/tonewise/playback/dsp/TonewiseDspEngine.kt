/*
 * Copyright (c) 2026 Tonewise Project
 * TonewiseDspEngine.kt is part of Tonewise.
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

import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.DoubleBuffer
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.hypot
import kotlin.math.ln
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.sin
import kotlin.math.sqrt
import kotlin.math.tanh
import kotlinx.coroutines.flow.StateFlow
import org.json.JSONArray
import org.json.JSONObject
import org.oxycblt.musikr.core.TonewiseCore

internal fun softLimitSample(normalized: Double, ceiling: Double): Double {
    if (normalized.isNaN()) return 0.0
    val c = (if (ceiling.isFinite()) ceiling else 1.0).coerceIn(0.1, 1.0)
    if (!normalized.isFinite()) return if (normalized > 0.0) c else -c
    // Strictly linear & 0.000% THD below ceiling; only clamp samples exceeding ceiling.
    return normalized.coerceIn(-c, c)
}

data class DspTelemetrySnapshot(
    val peakTruePeakDb: Double = -120.0,
    val limiterGrDb: Double = 0.0,
    val truePeakClipCount: Long = 0L,
)

enum class CrossfeedModel {
    BAUER,
    BS2B_CMOY,
    BS2B_JMEIER,
    LINKWITZ,
}

enum class BiquadType {
    PEAKING,
    LOW_SHELF,
    HIGH_SHELF,
    LOW_PASS,
    HIGH_PASS,
    NOTCH,
}

data class BiquadBand(
    val type: BiquadType = BiquadType.PEAKING,
    val freqHz: Double,
    val gainDb: Double,
    val q: Double = 1.41,
    val enabled: Boolean = true,
    val channelMask: Int = CHANNEL_ALL,
) {
    companion object {
        const val CHANNEL_ALL = 0
        const val CHANNEL_LEFT = 1
        const val CHANNEL_RIGHT = 2
    }
}

enum class DspPresetId {
    FLAT,
    OPEN_EAR_BLUETOOTH,
    FOCUS_NIGHT,
    CLASSICAL_CROSSFEED,
    CUSTOM,
}

data class DspChainConfig(
    val presetId: DspPresetId = DspPresetId.FLAT,
    val enabled: Boolean = false,
    val externalBridgeMode: Boolean = false,
    val gainMatchedBypass: Boolean = false,
    val preampDb: Double = 0.0,
    val bands: List<BiquadBand> = defaultTenBands(),
    val crossfeedEnabled: Boolean = false,
    val crossfeedCutoffHz: Double = 700.0,
    val crossfeedFeedDb: Double = 4.5,
    val crossfeedDelayMs: Double = 0.28,
    val balanceDb: Double = 0.0,
    val invertLeftPhase: Boolean = false,
    val invertRightPhase: Boolean = false,
    val monoFold: Boolean = false,
    val limiterEnabled: Boolean = true,
    val limiterCeilingDb: Double = -0.2,
    val noiseShapingEnabled: Boolean = true,
    val headroomDb: Double = 0.0,
    val crossfeedModel: CrossfeedModel = CrossfeedModel.BAUER,
    val nightDrcStrength: Int = 0,
    val noiseShapingMode: NoiseShapingMode =
        if (noiseShapingEnabled) NoiseShapingMode.ATH_5TH else NoiseShapingMode.OFF,
    val iso226Enabled: Boolean = false,
    val iso226RefSplDb: Double = 80.0,
    val firWavPath: String? = null,
    val firDryWetMix: Double = 1.0,
) {
    fun resolvedNoiseShapingMode(): NoiseShapingMode =
        if (!noiseShapingEnabled) NoiseShapingMode.OFF else noiseShapingMode

    fun hasNonIdentityProcessing(): Boolean {
        if (externalBridgeMode) return false
        if (abs(headroomDb) > 1e-4 || nightDrcStrength > 0 || iso226Enabled) return true
        if (!firWavPath.isNullOrBlank()) return true
        if (!enabled) return false
        if (gainMatchedBypass) return true
        if (abs(preampDb) > 1e-4) return true
        if (bands.any {
                it.enabled &&
                    (abs(it.gainDb) > 1e-4 ||
                        it.type == BiquadType.LOW_PASS ||
                        it.type == BiquadType.HIGH_PASS ||
                        it.type == BiquadType.NOTCH)
            }
        ) {
            return true
        }
        if (crossfeedEnabled) return true
        if (abs(balanceDb) > 1e-4 || invertLeftPhase || invertRightPhase || monoFold) return true
        return false
    }

    fun toJsonString(): String {
        val effectiveMode = resolvedNoiseShapingMode()
        return TonewiseCore.stringifyJson(
            linkedMapOf(
                "preset_id" to presetId.name,
                "enabled" to enabled,
                "external_bridge_mode" to externalBridgeMode,
                "gain_matched_bypass" to gainMatchedBypass,
                "preamp_db" to preampDb,
                "crossfeed_enabled" to crossfeedEnabled,
                "crossfeed_model" to crossfeedModel.name,
                "crossfeed_cutoff_hz" to crossfeedCutoffHz,
                "crossfeed_feed_db" to crossfeedFeedDb,
                "crossfeed_delay_ms" to crossfeedDelayMs,
                "balance_db" to balanceDb,
                "invert_left_phase" to invertLeftPhase,
                "invert_right_phase" to invertRightPhase,
                "mono_fold" to monoFold,
                "limiter_enabled" to limiterEnabled,
                "limiter_ceiling_db" to limiterCeilingDb,
                "headroom_db" to headroomDb.coerceIn(-6.0, 0.0),
                "night_drc_strength" to nightDrcStrength.coerceIn(0, 3),
                "noise_shaping_mode" to effectiveMode.name,
                "noise_shaping_enabled" to (effectiveMode != NoiseShapingMode.OFF),
                "iso226_enabled" to iso226Enabled,
                "iso226_ref_spl_db" to iso226RefSplDb.coerceIn(70.0, 90.0),
                "fir_wav_path" to firWavPath,
                "fir_dry_wet_mix" to firDryWetMix.coerceIn(0.0, 1.0),
                "bands" to
                    bands.map { b ->
                        linkedMapOf(
                            "type" to b.type.name,
                            "freq_hz" to b.freqHz,
                            "gain_db" to b.gainDb,
                            "q" to b.q,
                            "enabled" to b.enabled,
                            "channel_mask" to b.channelMask,
                        )
                    },
            )
        )
    }

    fun toJson(): JSONObject {
        val effectiveMode = resolvedNoiseShapingMode()
        return JSONObject()
            .put("preset_id", presetId.name)
            .put("enabled", enabled)
            .put("external_bridge_mode", externalBridgeMode)
            .put("gain_matched_bypass", gainMatchedBypass)
            .put("preamp_db", preampDb)
            .put("crossfeed_enabled", crossfeedEnabled)
            .put("crossfeed_model", crossfeedModel.name)
            .put("crossfeed_cutoff_hz", crossfeedCutoffHz)
            .put("crossfeed_feed_db", crossfeedFeedDb)
            .put("crossfeed_delay_ms", crossfeedDelayMs)
            .put("balance_db", balanceDb)
            .put("invert_left_phase", invertLeftPhase)
            .put("invert_right_phase", invertRightPhase)
            .put("mono_fold", monoFold)
            .put("limiter_enabled", limiterEnabled)
            .put("limiter_ceiling_db", limiterCeilingDb)
            .put("headroom_db", headroomDb.coerceIn(-6.0, 0.0))
            .put("night_drc_strength", nightDrcStrength.coerceIn(0, 3))
            .put("noise_shaping_mode", effectiveMode.name)
            .put("noise_shaping_enabled", effectiveMode != NoiseShapingMode.OFF)
            .put("iso226_enabled", iso226Enabled)
            .put("iso226_ref_spl_db", iso226RefSplDb.coerceIn(70.0, 90.0))
            .put("fir_wav_path", firWavPath ?: JSONObject.NULL)
            .put("fir_dry_wet_mix", firDryWetMix.coerceIn(0.0, 1.0))
            .put(
                "bands",
                JSONArray().apply {
                    for (b in bands) {
                        put(
                            JSONObject()
                                .put("type", b.type.name)
                                .put("freq_hz", b.freqHz)
                                .put("gain_db", b.gainDb)
                                .put("q", b.q)
                                .put("enabled", b.enabled)
                                .put("channel_mask", b.channelMask)
                        )
                    }
                },
            )
    }

    companion object {
        fun defaultTenBands(): List<BiquadBand> =
            listOf(31.0, 62.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0)
                .map { BiquadBand(BiquadType.PEAKING, it, 0.0, 1.41, true) }

        fun preset(id: DspPresetId): DspChainConfig =
            when (id) {
                DspPresetId.FLAT ->
                    DspChainConfig(
                        presetId = DspPresetId.FLAT,
                        enabled = false,
                        bands = defaultTenBands(),
                    )
                DspPresetId.OPEN_EAR_BLUETOOTH ->
                    DspChainConfig(
                        presetId = DspPresetId.OPEN_EAR_BLUETOOTH,
                        enabled = true,
                        preampDb = -4.5,
                        bands =
                            listOf(
                                BiquadBand(BiquadType.PEAKING, 31.0, 2.5, 1.0, true),
                                BiquadBand(BiquadType.LOW_SHELF, 62.0, 4.0, 0.71, true),
                                BiquadBand(BiquadType.PEAKING, 125.0, 1.0, 1.2, true),
                                BiquadBand(BiquadType.PEAKING, 250.0, -1.0, 1.2, true),
                                BiquadBand(BiquadType.PEAKING, 500.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 1000.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 2000.0, 1.0, 1.4, true),
                                BiquadBand(BiquadType.PEAKING, 4000.0, 0.5, 1.41, true),
                                BiquadBand(BiquadType.HIGH_SHELF, 8000.0, 1.5, 0.71, true),
                                BiquadBand(BiquadType.PEAKING, 16000.0, 0.5, 1.41, true),
                            ),
                        limiterEnabled = true,
                    )
                DspPresetId.FOCUS_NIGHT ->
                    DspChainConfig(
                        presetId = DspPresetId.FOCUS_NIGHT,
                        enabled = true,
                        preampDb = -1.5,
                        bands =
                            listOf(
                                BiquadBand(BiquadType.PEAKING, 31.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.LOW_SHELF, 62.0, 1.5, 0.71, true),
                                BiquadBand(BiquadType.PEAKING, 125.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 250.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 500.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 1000.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 2000.0, 0.0, 1.41, true),
                                BiquadBand(BiquadType.PEAKING, 4000.0, -1.0, 1.41, true),
                                BiquadBand(BiquadType.HIGH_SHELF, 8000.0, -2.5, 0.71, true),
                                BiquadBand(BiquadType.PEAKING, 16000.0, -3.0, 1.41, true),
                            ),
                        crossfeedEnabled = true,
                        crossfeedCutoffHz = 700.0,
                        crossfeedFeedDb = 4.5,
                        limiterEnabled = true,
                    )
                DspPresetId.CLASSICAL_CROSSFEED ->
                    DspChainConfig(
                        presetId = DspPresetId.CLASSICAL_CROSSFEED,
                        enabled = true,
                        preampDb = 0.0,
                        bands = defaultTenBands(),
                        crossfeedEnabled = true,
                        crossfeedCutoffHz = 700.0,
                        crossfeedFeedDb = 4.5,
                        crossfeedDelayMs = 0.28,
                        limiterEnabled = true,
                    )
                DspPresetId.CUSTOM -> DspChainConfig(presetId = DspPresetId.CUSTOM, enabled = true)
            }

        fun fromJsonString(raw: String): DspChainConfig {
            @Suppress("UNCHECKED_CAST")
            val obj = TonewiseCore.parseJson(raw) as? Map<String, Any?> ?: return DspChainConfig()
            @Suppress("UNCHECKED_CAST")
            val bandsArr = obj["bands"] as? List<Any?>
            val parsedBands =
                if (!bandsArr.isNullOrEmpty()) {
                    bandsArr.mapNotNull { rawBand ->
                        @Suppress("UNCHECKED_CAST")
                        val b = rawBand as? Map<String, Any?> ?: return@mapNotNull null
                        BiquadBand(
                            type =
                                runCatching { BiquadType.valueOf(b["type"]?.toString() ?: "PEAKING") }
                                    .getOrDefault(BiquadType.PEAKING),
                            freqHz = (b["freq_hz"] as? Number)?.toDouble() ?: 1000.0,
                            gainDb = (b["gain_db"] as? Number)?.toDouble() ?: 0.0,
                            q = (b["q"] as? Number)?.toDouble() ?: 1.41,
                            enabled = b["enabled"] as? Boolean ?: true,
                            channelMask = (b["channel_mask"] as? Number)?.toInt() ?: BiquadBand.CHANNEL_ALL,
                        )
                    }.ifEmpty { defaultTenBands() }
                } else {
                    defaultTenBands()
                }
            val legacyNoiseShaping = obj["noise_shaping_enabled"] as? Boolean ?: true
            val rawMode = obj["noise_shaping_mode"]?.toString()
            val resolvedMode =
                if (rawMode != null) {
                    runCatching { NoiseShapingMode.valueOf(rawMode) }
                        .getOrDefault(if (legacyNoiseShaping) NoiseShapingMode.ATH_5TH else NoiseShapingMode.OFF)
                } else {
                    if (legacyNoiseShaping) NoiseShapingMode.ATH_5TH else NoiseShapingMode.OFF
                }
            return DspChainConfig(
                presetId =
                    runCatching { DspPresetId.valueOf(obj["preset_id"]?.toString() ?: "FLAT") }
                        .getOrDefault(DspPresetId.FLAT),
                enabled = obj["enabled"] as? Boolean ?: false,
                externalBridgeMode = obj["external_bridge_mode"] as? Boolean ?: false,
                gainMatchedBypass = obj["gain_matched_bypass"] as? Boolean ?: false,
                preampDb = (obj["preamp_db"] as? Number)?.toDouble() ?: 0.0,
                bands = parsedBands,
                crossfeedEnabled = obj["crossfeed_enabled"] as? Boolean ?: false,
                crossfeedCutoffHz = (obj["crossfeed_cutoff_hz"] as? Number)?.toDouble() ?: 700.0,
                crossfeedFeedDb = (obj["crossfeed_feed_db"] as? Number)?.toDouble() ?: 4.5,
                crossfeedDelayMs = (obj["crossfeed_delay_ms"] as? Number)?.toDouble() ?: 0.28,
                balanceDb = (obj["balance_db"] as? Number)?.toDouble() ?: 0.0,
                invertLeftPhase = obj["invert_left_phase"] as? Boolean ?: false,
                invertRightPhase = obj["invert_right_phase"] as? Boolean ?: false,
                monoFold = obj["mono_fold"] as? Boolean ?: false,
                limiterEnabled = obj["limiter_enabled"] as? Boolean ?: true,
                limiterCeilingDb = (obj["limiter_ceiling_db"] as? Number)?.toDouble() ?: -0.2,
                noiseShapingEnabled = resolvedMode != NoiseShapingMode.OFF,
                headroomDb = ((obj["headroom_db"] as? Number)?.toDouble() ?: 0.0).coerceIn(-6.0, 0.0),
                crossfeedModel =
                    runCatching { CrossfeedModel.valueOf(obj["crossfeed_model"]?.toString() ?: "BAUER") }
                        .getOrDefault(CrossfeedModel.BAUER),
                nightDrcStrength = ((obj["night_drc_strength"] as? Number)?.toInt() ?: 0).coerceIn(0, 3),
                noiseShapingMode = resolvedMode,
                iso226Enabled = obj["iso226_enabled"] as? Boolean ?: false,
                iso226RefSplDb = ((obj["iso226_ref_spl_db"] as? Number)?.toDouble() ?: 80.0).coerceIn(70.0, 90.0),
                firWavPath = obj["fir_wav_path"]?.toString()?.takeIf { it.isNotBlank() && it != "null" },
                firDryWetMix = ((obj["fir_dry_wet_mix"] as? Number)?.toDouble() ?: 1.0).coerceIn(0.0, 1.0),
            )
        }

        fun fromJson(obj: JSONObject): DspChainConfig {
            val bandsArr = obj.optJSONArray("bands")
            val parsedBands =
                if (bandsArr != null && bandsArr.length() > 0) {
                    List(bandsArr.length()) { idx ->
                        val b = bandsArr.getJSONObject(idx)
                        BiquadBand(
                            type =
                                runCatching { BiquadType.valueOf(b.optString("type", "PEAKING")) }
                                    .getOrDefault(BiquadType.PEAKING),
                            freqHz = b.optDouble("freq_hz", 1000.0),
                            gainDb = b.optDouble("gain_db", 0.0),
                            q = b.optDouble("q", 1.41),
                            enabled = b.optBoolean("enabled", true),
                            channelMask = b.optInt("channel_mask", BiquadBand.CHANNEL_ALL),
                        )
                    }
                } else {
                    defaultTenBands()
                }
            val legacyNoiseShaping = obj.optBoolean("noise_shaping_enabled", true)
            val resolvedMode =
                if (obj.has("noise_shaping_mode")) {
                    runCatching { NoiseShapingMode.valueOf(obj.optString("noise_shaping_mode", "ATH_5TH")) }
                        .getOrDefault(if (legacyNoiseShaping) NoiseShapingMode.ATH_5TH else NoiseShapingMode.OFF)
                } else {
                    if (legacyNoiseShaping) NoiseShapingMode.ATH_5TH else NoiseShapingMode.OFF
                }
            return DspChainConfig(
                presetId =
                    runCatching { DspPresetId.valueOf(obj.optString("preset_id", "FLAT")) }
                        .getOrDefault(DspPresetId.FLAT),
                enabled = obj.optBoolean("enabled", false),
                externalBridgeMode = obj.optBoolean("external_bridge_mode", false),
                gainMatchedBypass = obj.optBoolean("gain_matched_bypass", false),
                preampDb = obj.optDouble("preamp_db", 0.0),
                bands = parsedBands,
                crossfeedEnabled = obj.optBoolean("crossfeed_enabled", false),
                crossfeedCutoffHz = obj.optDouble("crossfeed_cutoff_hz", 700.0),
                crossfeedFeedDb = obj.optDouble("crossfeed_feed_db", 4.5),
                crossfeedDelayMs = obj.optDouble("crossfeed_delay_ms", 0.28),
                balanceDb = obj.optDouble("balance_db", 0.0),
                invertLeftPhase = obj.optBoolean("invert_left_phase", false),
                invertRightPhase = obj.optBoolean("invert_right_phase", false),
                monoFold = obj.optBoolean("mono_fold", false),
                limiterEnabled = obj.optBoolean("limiter_enabled", true),
                limiterCeilingDb = obj.optDouble("limiter_ceiling_db", -0.2),
                noiseShapingEnabled = resolvedMode != NoiseShapingMode.OFF,
                headroomDb = obj.optDouble("headroom_db", 0.0).coerceIn(-6.0, 0.0),
                crossfeedModel =
                    runCatching { CrossfeedModel.valueOf(obj.optString("crossfeed_model", "BAUER")) }
                        .getOrDefault(CrossfeedModel.BAUER),
                nightDrcStrength = obj.optInt("night_drc_strength", 0).coerceIn(0, 3),
                noiseShapingMode = resolvedMode,
                iso226Enabled = obj.optBoolean("iso226_enabled", false),
                iso226RefSplDb = obj.optDouble("iso226_ref_spl_db", 80.0).coerceIn(70.0, 90.0),
                firWavPath = obj.optString("fir_wav_path", "").takeIf { it.isNotBlank() && it != "null" },
                firDryWetMix = obj.optDouble("fir_dry_wet_mix", 1.0).coerceIn(0.0, 1.0),
            )
        }
    }
}

interface DspConfigSource {
    val config: StateFlow<DspChainConfig>
}

/**
 * 64-bit IEEE-754 double precision Direct Form II Transposed Biquad IIR filter matching
 * RBJ Audio EQ Cookbook and desktop `BiquadFilter64`.
 */
class BiquadFilter64(band: BiquadBand, sampleRateHz: Int, channels: Int) {
    private val channelCount: Int = max(channels, 1)
    private var channelMask: Int = band.channelMask
    private var b0: Double = 1.0
    private var b1: Double = 0.0
    private var b2: Double = 0.0
    private var a1: Double = 0.0
    private var a2: Double = 0.0
    private var tb0: Double = 1.0
    private var tb1: Double = 0.0
    private var tb2: Double = 0.0
    private var ta1: Double = 0.0
    private var ta2: Double = 0.0
    private var db0: Double = 0.0
    private var db1: Double = 0.0
    private var db2: Double = 0.0
    private var da1: Double = 0.0
    private var da2: Double = 0.0
    private var rampRemaining: Int = 0
    private var initialized: Boolean = false
    private val z1 = DoubleArray(channelCount)
    private val z2 = DoubleArray(channelCount)

    init {
        updateCoefficients(band, sampleRateHz)
    }

    fun updateCoefficients(band: BiquadBand, sampleRateHz: Int) {
        channelMask = band.channelMask
        var nextB0 = 1.0
        var nextB1 = 0.0
        var nextB2 = 0.0
        var nextA1 = 0.0
        var nextA2 = 0.0
        if (band.enabled &&
            band.freqHz.isFinite() &&
            band.q.isFinite() &&
            band.gainDb.isFinite() &&
            (band.type == BiquadType.LOW_PASS ||
                band.type == BiquadType.HIGH_PASS ||
                band.type == BiquadType.NOTCH ||
                abs(band.gainDb) > 1e-4)
        ) {
            val fs = max(sampleRateHz, 8000).toDouble()
            val fc = band.freqHz.coerceIn(10.0, fs * 0.49)
            val w0 = 2.0 * PI * fc / fs
            val cosW0 = cos(w0)
            val sinW0 = sin(w0)
            val q = band.q.coerceIn(0.05, 30.0)
            val alpha = sinW0 / (2.0 * q)
            val a = 10.0.pow(band.gainDb.coerceIn(-24.0, 24.0) / 40.0)

            var rb0 = 1.0
            var rb1 = 0.0
            var rb2 = 0.0
            var ra0 = 1.0
            var ra1 = 0.0
            var ra2 = 0.0

            when (band.type) {
                BiquadType.PEAKING -> {
                    rb0 = 1.0 + alpha * a
                    rb1 = -2.0 * cosW0
                    rb2 = 1.0 - alpha * a
                    ra0 = 1.0 + alpha / a
                    ra1 = -2.0 * cosW0
                    ra2 = 1.0 - alpha / a
                }
                BiquadType.LOW_SHELF -> {
                    val twoSqrtAAlpha = 2.0 * sqrt(a) * alpha
                    rb0 = a * ((a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha)
                    rb1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cosW0)
                    rb2 = a * ((a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha)
                    ra0 = (a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha
                    ra1 = -2.0 * ((a - 1.0) + (a + 1.0) * cosW0)
                    ra2 = (a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha
                }
                BiquadType.HIGH_SHELF -> {
                    val twoSqrtAAlpha = 2.0 * sqrt(a) * alpha
                    rb0 = a * ((a + 1.0) + (a - 1.0) * cosW0 + twoSqrtAAlpha)
                    rb1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cosW0)
                    rb2 = a * ((a + 1.0) + (a - 1.0) * cosW0 - twoSqrtAAlpha)
                    ra0 = (a + 1.0) - (a - 1.0) * cosW0 + twoSqrtAAlpha
                    ra1 = 2.0 * ((a - 1.0) - (a + 1.0) * cosW0)
                    ra2 = (a + 1.0) - (a - 1.0) * cosW0 - twoSqrtAAlpha
                }
                BiquadType.LOW_PASS -> {
                    rb0 = (1.0 - cosW0) / 2.0
                    rb1 = 1.0 - cosW0
                    rb2 = (1.0 - cosW0) / 2.0
                    ra0 = 1.0 + alpha
                    ra1 = -2.0 * cosW0
                    ra2 = 1.0 - alpha
                }
                BiquadType.HIGH_PASS -> {
                    rb0 = (1.0 + cosW0) / 2.0
                    rb1 = -(1.0 + cosW0)
                    rb2 = (1.0 + cosW0) / 2.0
                    ra0 = 1.0 + alpha
                    ra1 = -2.0 * cosW0
                    ra2 = 1.0 - alpha
                }
                BiquadType.NOTCH -> {
                    rb0 = 1.0
                    rb1 = -2.0 * cosW0
                    rb2 = 1.0
                    ra0 = 1.0 + alpha
                    ra1 = -2.0 * cosW0
                    ra2 = 1.0 - alpha
                }
            }

            if (ra0.isFinite() && abs(ra0) > 1e-18) {
                val cb0 = rb0 / ra0
                val cb1 = rb1 / ra0
                val cb2 = rb2 / ra0
                val ca1 = ra1 / ra0
                val ca2 = ra2 / ra0
                if (cb0.isFinite() && cb1.isFinite() && cb2.isFinite() && ca1.isFinite() && ca2.isFinite()) {
                    nextB0 = cb0
                    nextB1 = cb1
                    nextB2 = cb2
                    nextA1 = ca1
                    nextA2 = ca2
                }
            }
        }

        tb0 = nextB0
        tb1 = nextB1
        tb2 = nextB2
        ta1 = nextA1
        ta2 = nextA2

        if (!initialized) {
            b0 = tb0
            b1 = tb1
            b2 = tb2
            a1 = ta1
            a2 = ta2
            rampRemaining = 0
            initialized = true
            return
        }

        val maxDiff = max(
            abs(tb0 - b0),
            max(abs(tb1 - b1), max(abs(tb2 - b2), max(abs(ta1 - a1), abs(ta2 - a2)))),
        )
        if (maxDiff < 1e-10) {
            b0 = tb0
            b1 = tb1
            b2 = tb2
            a1 = ta1
            a2 = ta2
            rampRemaining = 0
            return
        }

        val rampSamples = (0.015 * max(sampleRateHz, 8000)).roundToInt().coerceAtLeast(1)
        rampRemaining = rampSamples
        db0 = (tb0 - b0) / rampSamples
        db1 = (tb1 - b1) / rampSamples
        db2 = (tb2 - b2) / rampSamples
        da1 = (ta1 - a1) / rampSamples
        da2 = (ta2 - a2) / rampSamples
    }

    fun processSample(x: Double, channel: Int): Double {
        if ((channelMask == BiquadBand.CHANNEL_LEFT && channel != 0) ||
            (channelMask == BiquadBand.CHANNEL_RIGHT && channel != 1)
        ) {
            if (channelCount == 1 && channelMask == BiquadBand.CHANNEL_RIGHT && rampRemaining > 0) {
                if (--rampRemaining == 0) {
                    b0 = tb0
                    b1 = tb1
                    b2 = tb2
                    a1 = ta1
                    a2 = ta2
                } else {
                    b0 += db0
                    b1 += db1
                    b2 += db2
                    a1 += da1
                    a2 += da2
                }
            }
            return x
        }
        if (rampRemaining > 0) {
            val stepChannel = if (channelCount > 1 && channelMask == BiquadBand.CHANNEL_RIGHT) 1 else 0
            if (channel == stepChannel || channelCount == 1) {
                if (--rampRemaining == 0) {
                    b0 = tb0
                    b1 = tb1
                    b2 = tb2
                    a1 = ta1
                    a2 = ta2
                } else {
                    b0 += db0
                    b1 += db1
                    b2 += db2
                    a1 += da1
                    a2 += da2
                }
            }
        }
        val cleanX = if (x.isFinite()) x else 0.0
        val y = b0 * cleanX + z1[channel]
        val nextZ1 = b1 * cleanX - a1 * y + z2[channel]
        val nextZ2 = b2 * cleanX - a2 * y
        if (!nextZ1.isFinite() || !nextZ2.isFinite() || (abs(nextZ1) < 1e-25 && abs(nextZ2) < 1e-25)) {
            z1[channel] = 0.0
            z2[channel] = 0.0
        } else {
            z1[channel] = nextZ1
            z2[channel] = nextZ2
        }
        return if (y.isFinite()) y else 0.0
    }

    val isSteadyIdentity: Boolean
        get() =
            rampRemaining == 0 &&
                abs(tb0 - 1.0) < 1e-12 &&
                abs(tb1) < 1e-12 &&
                abs(tb2) < 1e-12 &&
                abs(ta1) < 1e-12 &&
                abs(ta2) < 1e-12 &&
                abs(b0 - 1.0) < 1e-12 &&
                abs(b1) < 1e-12 &&
                abs(b2) < 1e-12 &&
                abs(a1) < 1e-12 &&
                abs(a2) < 1e-12

    fun magnitudeAtHz(freqHz: Double, sampleRateHz: Int): Double {
        val w = 2.0 * PI * freqHz / max(sampleRateHz, 8000).toDouble()
        val cw = cos(w)
        val sw = sin(w)
        val c2w = cos(2.0 * w)
        val s2w = sin(2.0 * w)
        val numRe = tb0 + tb1 * cw + tb2 * c2w
        val numIm = -(tb1 * sw + tb2 * s2w)
        val denRe = 1.0 + ta1 * cw + ta2 * c2w
        val denIm = -(ta1 * sw + ta2 * s2w)
        val den = hypot(denRe, denIm)
        return if (den > 1e-12) hypot(numRe, numIm) / den else 1.0
    }

    fun reset() {
        b0 = tb0
        b1 = tb1
        b2 = tb2
        a1 = ta1
        a2 = ta2
        rampRemaining = 0
        z1.fill(0.0)
        z2.fill(0.0)
    }

    fun rampToIdentity(sampleRateHz: Int) {
        updateCoefficients(
            BiquadBand(BiquadType.PEAKING, 1000.0, 0.0, 1.0, true, channelMask),
            sampleRateHz,
        )
    }

    companion object {
        fun createIdentity(channelMask: Int, channels: Int): BiquadFilter64 =
            BiquadFilter64(
                BiquadBand(BiquadType.PEAKING, 1000.0, 0.0, 1.0, true, channelMask),
                48000,
                channels,
            )
    }
}

/**
 * 5-stage 64-bit (`Double`) serial audio processor engine:
 * 1. Preamp + ReplayGain safe envelope (with Gain-Matched A/B compensation)
 * 2. Up to 64 cascaded 64-bit RBJ Biquad PEQ filters
 * 3. Stereo Bauer Crossfeed network
 * 4. L/R Balance, 180-deg phase inversion & mono fold
 * 5. Lookahead -0.2 dBFS soft-knee limiter
 */
class TonewiseDspEngine : AutoCloseable {
    private val stateLock = Any()
    private var sampleRateHz: Int = 48000
    private var channels: Int = 2
    private var config: DspChainConfig = DspChainConfig()
    private val pendingConfig = java.util.concurrent.atomic.AtomicReference<DspChainConfig?>(null)
    @Volatile private var limiterCeilingOverrideDb: Double? = null
    @Volatile private var appliedLimiterCeilingOverrideDb: Double? = null
    @Volatile private var iso226VolumeAttenDb: Double = 0.0
    @Volatile private var appliedIso226VolumeAttenDb: Double = 0.0

    // Cached FIR impulse state so nativeHandle recreation (on sample-rate/channel change) preserves FIR.
    private var cachedFirLeft: DoubleArray? = null
    private var cachedFirRight: DoubleArray? = null
    private var cachedFirSampleRateHz: Int = 48_000
    private var cachedFirDryWetMix: Double = 1.0

    private var nativeHandle: Long = 0L
    private var nativeSampleRateHz: Int = -1
    private var nativeChannels: Int = -1
    private var nativeLimiterBufferedFrames: Int = 0
    private var directByteBuffer: ByteBuffer? = null
    private var directDoubleView: DoubleBuffer? = null
    private val nativeBandTypes = IntArray(64)
    private val nativeBandChannels = IntArray(64)
    private val nativeBandEnabled = BooleanArray(64)
    private val nativeBandFreqs = DoubleArray(64)
    private val nativeBandGains = DoubleArray(64)
    private val nativeBandQs = DoubleArray(64)
    @Volatile private var latestTelemetry = DspTelemetrySnapshot()
    private val pendingTelemetryReset = java.util.concurrent.atomic.AtomicBoolean(false)
    private val nativeScalars = DoubleArray(9)
    private val telemetryDoubles = DoubleArray(2)
    private val telemetryLongs = LongArray(1)

    private var filters: List<BiquadFilter64> = emptyList()
    private var activeFilters: Array<BiquadFilter64> = emptyArray()
    private var prevFilterSampleRateHz: Int = -1
    private var prevFilterChannels: Int = -1
    private var frameWork = DoubleArray(2)
    private var dryWork = DoubleArray(2)
    private var cachedRmsShiftDb: Double = 0.0
    private var cachedMaxPositiveBoostDb: Double = 0.0
    private var cachedLeftGain: Double = 1.0
    private var cachedRightGain: Double = 1.0
    private var currentLeftGain: Double = 1.0
    private var currentRightGain: Double = 1.0
    private var cachedInvertLeft: Boolean = false
    private var cachedInvertRight: Boolean = false
    private var cachedRunBalancePhase: Boolean = false
    private var lastStage1ReplayGainDb: Double = Double.NaN
    private var cachedStage1LinearGain: Double = 1.0
    private var currentStage1LinearGain: Double = 1.0
    private var hasProcessedSamples: Boolean = false
    private var stage1RampCoeff: Double = 0.0017

    // Stage 3: Bauer / BS2B / Linkwitz Crossfeed states (stereo only)
    private var crossLpL = 0.0
    private var crossLpR = 0.0
    private var crossLpL2 = 0.0
    private var crossLpR2 = 0.0
    private var crossTwoPole = false
    private var crossAlphaLp = 0.0
    private var crossDirectGain = 1.0
    private var crossFeedGain = 0.0
    private var crossDelaySamples = 12
    private var prevCrossDelaySamples = -1
    private var crossDelayBufL = DoubleArray(64)
    private var crossDelayBufR = DoubleArray(64)
    private var crossDelayPos = 0
    private var currentCrossfeedMix = 0.0
    private var currentMonoMix = 0.0
    private var currentLimiterMix = 0.0

    // Stage 4.5: Classical Night DRC states (30 ms attack / 400 ms release, -24 dBFS soft-knee)
    private var drcEnvelope = 0.0
    private var drcAttackCoeff = 0.001
    private var drcReleaseCoeff = 0.0001
    private var drcRatio = 1.0
    private var drcMakeupDb = 0.0

    // Stage 5: 3ms Lookahead True Peak Limiter states (O(1) amortized monotonic peak deque)
    private var limiterDelaySamples = 144
    private var prevLimiterDelaySamples = -1
    private var prevLimiterChannels = -1
    private var limiterDelayBuf = Array(2) { DoubleArray(160) }
    private var limiterDelayPos = 0
    private var limiterBufferedFrames = 0
    private var limiterFrameSeq = 0L
    private var limiterDequeCap = 256
    private var limiterDequeMask = 255
    private var limiterDequeSeq = LongArray(256)
    private var limiterDequePeak = DoubleArray(256)
    private var limiterDequeHead = 0
    private var limiterDequeTail = 0
    private var limiterAvgBuf = DoubleArray(160) { 1.0 }
    private var limiterAvgPos = 0
    private var limiterAvgSum = 144.0
    private var limiterReleaseEnv = 1.0
    private var limiterAttackCoeff = 0.98
    private var limiterReleaseCoeff = 0.999
    private var limiterCeiling = 10.0.pow(-0.2 / 20.0)
    private var tpHistory = Array(2) { DoubleArray(TRUE_PEAK_TAPS) }
    private var tpPos = 0
    private val peakTruePeakBits = AtomicLong(0L)
    private val minLimiterGainBits = AtomicLong(java.lang.Double.doubleToRawLongBits(1.0))
    private val truePeakClipCount = AtomicLong(0L)

    fun resetTruePeakClipCount() {
        synchronized(stateLock) {
            if (nativeHandle != 0L) {
                TonewiseCore.dspResetClipCount(nativeHandle)
            }
            truePeakClipCount.set(0L)
        }
    }

    fun release() {
        synchronized(stateLock) {
            if (nativeHandle != 0L) {
                TonewiseCore.dspDestroy(nativeHandle)
                nativeHandle = 0L
                nativeSampleRateHz = -1
                nativeChannels = -1
            }
        }
    }

    override fun close() = release()

    private fun ensureNativeEngineLocked(): Long {
        // Rust RT engine supports up to RT_MAX_CHANNELS = 8; bypass native for >8ch tracks
        // instead of scrambling interleaved surround frames.
        if (channels > 8) {
            if (nativeHandle != 0L) {
                TonewiseCore.dspDestroy(nativeHandle)
                nativeHandle = 0L
                nativeSampleRateHz = -1
                nativeChannels = -1
            }
            return 0L
        }
        if (nativeHandle != 0L && nativeSampleRateHz == sampleRateHz && nativeChannels == channels) {
            return nativeHandle
        }
        if (nativeHandle != 0L) {
            TonewiseCore.dspDestroy(nativeHandle)
            nativeHandle = 0L
        }
        val created = runCatching { TonewiseCore.dspCreate(sampleRateHz, channels) }.getOrDefault(0L)
        if (created != 0L) {
            nativeHandle = created
            nativeSampleRateHz = sampleRateHz
            nativeChannels = channels
            pushNativeConfigLocked(created)
            val firL = cachedFirLeft
            val firR = cachedFirRight
            if (firL != null && firR != null) {
                runCatching {
                    TonewiseCore.dspLoadFirIr(created, firL, firR, cachedFirSampleRateHz, cachedFirDryWetMix)
                }
            }
        }
        return created
    }

    private fun ensureDirectDoubleBufferLocked(neededDoubles: Int): DoubleBuffer {
        val neededBytes = neededDoubles * 8
        var bb = directByteBuffer
        var dv = directDoubleView
        if (bb == null || dv == null || bb.capacity() < neededBytes) {
            val allocBytes = max(neededBytes, 4096 * 8)
            bb = ByteBuffer.allocateDirect(allocBytes).order(ByteOrder.nativeOrder())
            dv = bb.asDoubleBuffer()
            directByteBuffer = bb
            directDoubleView = dv
        }
        return dv
    }

    private fun pushNativeConfigLocked(handle: Long = nativeHandle) {
        if (handle == 0L) return
        val bands = config.bands
        val count = min(bands.size, 64)
        for (i in 0 until count) {
            val b = bands[i]
            nativeBandTypes[i] =
                when (b.type) {
                    BiquadType.PEAKING -> 0
                    BiquadType.LOW_SHELF -> 1
                    BiquadType.HIGH_SHELF -> 2
                    BiquadType.LOW_PASS -> 3
                    BiquadType.HIGH_PASS -> 4
                    BiquadType.NOTCH -> 5
                }
            nativeBandChannels[i] = b.channelMask.coerceIn(0, 2)
            nativeBandEnabled[i] = b.enabled
            nativeBandFreqs[i] = b.freqHz
            nativeBandGains[i] = b.gainDb
            nativeBandQs[i] = b.q
        }
        val types = if (count == 64) nativeBandTypes else nativeBandTypes.copyOf(count)
        val chans = if (count == 64) nativeBandChannels else nativeBandChannels.copyOf(count)
        val enabled = if (count == 64) nativeBandEnabled else nativeBandEnabled.copyOf(count)
        val freqs = if (count == 64) nativeBandFreqs else nativeBandFreqs.copyOf(count)
        val gains = if (count == 64) nativeBandGains else nativeBandGains.copyOf(count)
        val qs = if (count == 64) nativeBandQs else nativeBandQs.copyOf(count)
        var flags = 0
        if (config.enabled) flags = flags or (1 shl 0)
        if (config.externalBridgeMode) flags = flags or (1 shl 1)
        if (config.gainMatchedBypass) flags = flags or (1 shl 2)
        if (config.crossfeedEnabled) flags = flags or (1 shl 3)
        if (config.invertLeftPhase) flags = flags or (1 shl 4)
        if (config.invertRightPhase) flags = flags or (1 shl 5)
        if (config.monoFold) flags = flags or (1 shl 6)
        if (config.limiterEnabled) flags = flags or (1 shl 7)
        val cfModel =
            when (config.crossfeedModel) {
                CrossfeedModel.BAUER -> 0
                CrossfeedModel.BS2B_CMOY -> 1
                CrossfeedModel.BS2B_JMEIER -> 2
                CrossfeedModel.LINKWITZ -> 3
            }
        nativeScalars[0] = config.preampDb
        nativeScalars[1] = config.headroomDb
        nativeScalars[2] = config.crossfeedCutoffHz
        nativeScalars[3] = config.crossfeedFeedDb
        nativeScalars[4] = config.crossfeedDelayMs
        nativeScalars[5] = config.balanceDb
        nativeScalars[6] = limiterCeilingOverrideDb?.let { min(config.limiterCeilingDb, it) } ?: config.limiterCeilingDb
        // Pass sentinel -1.0 / NaN so Rust computes exact L/R-separated peak boost
        // and ITU-R BS.1770 K-weighted 128-point A/B RMS shift at native sampleRateHz.
        nativeScalars[7] = -1.0
        nativeScalars[8] = Double.NaN
        TonewiseCore.dspConfigure(
            handle = handle,
            flags = flags,
            crossfeedModel = cfModel,
            nightDrcStrength = config.nightDrcStrength.coerceIn(0, 3),
            scalars = nativeScalars,
            bandTypes = types,
            bandChannels = chans,
            bandEnabled = enabled,
            bandFreqs = freqs,
            bandGains = gains,
            bandQs = qs,
        )
        runCatching {
            TonewiseCore.dspSetIso226(handle, config.iso226Enabled, config.iso226RefSplDb, iso226VolumeAttenDb)
        }
        appliedLimiterCeilingOverrideDb = limiterCeilingOverrideDb
        appliedIso226VolumeAttenDb = iso226VolumeAttenDb
    }

    fun configure(sampleRateHz: Int, channels: Int) =
        synchronized(stateLock) {
            this.sampleRateHz = max(sampleRateHz, 8000)
            this.channels = max(channels, 1)
            this.stage1RampCoeff = 1.0 - exp(-1.0 / (0.012 * this.sampleRateHz))
            if (frameWork.size < this.channels) {
                frameWork = DoubleArray(this.channels)
            }
            if (dryWork.size < this.channels) {
                dryWork = DoubleArray(this.channels)
            }
            val handle = ensureNativeEngineLocked()
            if (handle == 0L) {
                rebuildStages()
            } else {
                limiterDelaySamples = ((0.003) * this.sampleRateHz).roundToInt().coerceIn(8, 2048) + 6
            }
            resetState()
        }

    /**
     * Lock-free config handoff: UI/control threads never block on [stateLock] while the RT thread renders.
     * The audio thread atomically drains [pendingConfig] at block boundaries.
     */
    fun updateConfig(newConfig: DspChainConfig) {
        pendingConfig.set(newConfig)
    }

    fun setLimiterCeilingOverrideDb(ceilingDb: Double?) {
        limiterCeilingOverrideDb = ceilingDb?.takeIf { it.isFinite() }?.coerceIn(-6.0, -0.05)
    }

    fun setIso226VolumeAttenuationDb(attenDb: Double) {
        iso226VolumeAttenDb = if (attenDb.isFinite()) attenDb.coerceIn(-60.0, 0.0) else 0.0
    }

    fun loadFirImpulse(left: DoubleArray, right: DoubleArray, irSampleRateHz: Int, dryWetMix: Double = 1.0): Boolean =
        synchronized(stateLock) {
            val safeMix = if (dryWetMix.isFinite()) dryWetMix.coerceIn(0.0, 1.0) else 1.0
            val safeRate = irSampleRateHz.coerceIn(8_000, 768_000)
            cachedFirLeft = left.copyOf()
            cachedFirRight = right.copyOf()
            cachedFirSampleRateHz = safeRate
            cachedFirDryWetMix = safeMix
            val handle = ensureNativeEngineLocked()
            if (handle == 0L) return@synchronized false
            TonewiseCore.dspLoadFirIr(handle, cachedFirLeft!!, cachedFirRight!!, safeRate, safeMix) == 0
        }

    fun clearFirImpulse() =
        synchronized(stateLock) {
            cachedFirLeft = null
            cachedFirRight = null
            if (nativeHandle != 0L) TonewiseCore.dspClearFirIr(nativeHandle)
        }

    fun setFirDryWetMix(mix: Double) =
        synchronized(stateLock) {
            val safeMix = if (mix.isFinite()) mix.coerceIn(0.0, 1.0) else 1.0
            cachedFirDryWetMix = safeMix
            if (nativeHandle != 0L) TonewiseCore.dspSetFirMix(nativeHandle, safeMix)
        }

    val hasLoadedFirImpulse: Boolean
        get() = synchronized(stateLock) { cachedFirLeft != null && cachedFirRight != null }

    private fun applyPendingConfigLocked() {
        val next = pendingConfig.getAndSet(null)
        val ceilingChanged = appliedLimiterCeilingOverrideDb != limiterCeilingOverrideDb
        val isoChanged = abs(appliedIso226VolumeAttenDb - iso226VolumeAttenDb) > 0.01
        if (next != null && next != this.config) {
            this.config = next
            lastStage1ReplayGainDb = Double.NaN
            if (nativeHandle != 0L) {
                // Never call dspReset() on EQ/Limiter OFF so Rust executes its clickless crossfade.
                pushNativeConfigLocked(nativeHandle)
            } else {
                rebuildStages()
            }
        } else if (ceilingChanged || isoChanged) {
            if (nativeHandle != 0L) {
                if (ceilingChanged) {
                    pushNativeConfigLocked(nativeHandle)
                } else {
                    runCatching {
                        TonewiseCore.dspSetIso226(nativeHandle, config.iso226Enabled, config.iso226RefSplDb, iso226VolumeAttenDb)
                    }
                    appliedIso226VolumeAttenDb = iso226VolumeAttenDb
                }
            } else {
                val eff = limiterCeilingOverrideDb?.let { min(config.limiterCeilingDb, it) } ?: config.limiterCeilingDb
                limiterCeiling = 10.0.pow(eff.coerceIn(-6.0, -0.05) / 20.0)
                appliedLimiterCeilingOverrideDb = limiterCeilingOverrideDb
                appliedIso226VolumeAttenDb = iso226VolumeAttenDb
            }
        }
    }

    fun hasSettlingState(): Boolean =
        synchronized(stateLock) {
            applyPendingConfigLocked()
            if (nativeHandle != 0L) {
                return@synchronized TonewiseCore.dspIsSettling(nativeHandle)
            }
            if (!hasProcessedSamples) return@synchronized false
            val activeInternal = config.enabled && !config.externalBridgeMode && !config.gainMatchedBypass
            val filtersSettling = activeInternal && activeFilters.any { !it.isSteadyIdentity }
            val limiterSettling = !config.limiterEnabled && currentLimiterMix > 1e-6
            filtersSettling ||
                currentCrossfeedMix > 1e-6 ||
                abs(currentLeftGain - 1.0) > 1e-6 ||
                abs(currentRightGain - 1.0) > 1e-6 ||
                currentMonoMix > 1e-6 ||
                limiterSettling
        }

    private fun resetLimiterStateLocked() {
        for (buf in limiterDelayBuf) buf.fill(0.0)
        limiterFrameSeq = 0L
        limiterDequeHead = 0
        limiterDequeTail = 0
        limiterDelayPos = 0
        limiterBufferedFrames = 0
        if (limiterAvgBuf.size >= limiterDelaySamples) {
            limiterAvgBuf.fill(1.0, 0, limiterDelaySamples)
        }
        limiterAvgPos = 0
        limiterAvgSum = limiterDelaySamples.toDouble()
        limiterReleaseEnv = 1.0
    }

    fun shouldProcessStages(replayGainLinear: Double): Boolean =
        synchronized(stateLock) {
            applyPendingConfigLocked()
            if (config.hasNonIdentityProcessing()) return@synchronized true
            abs(replayGainLinear - 1.0) > 1e-6
        }

    fun computeStage1LinearGain(replayGainDb: Double): Double {
        applyPendingConfigLocked()
        if (replayGainDb == lastStage1ReplayGainDb) {
            return cachedStage1LinearGain
        }
        if (lastStage1ReplayGainDb.isNaN() && nativeHandle != 0L) {
            cachedMaxPositiveBoostDb = computeCascadedPeakBoostDb(config.bands, sampleRateHz)
            cachedRmsShiftDb =
                if (config.gainMatchedBypass) {
                    estimateRmsLoudnessShiftDb(config, sampleRateHz)
                } else {
                    0.0
                }
        }
        val headroom = if (config.externalBridgeMode) 0.0 else config.headroomDb.coerceIn(-6.0, 0.0)
        val gain =
            when {
                !config.enabled || config.externalBridgeMode ->
                    10.0.pow((replayGainDb + headroom).coerceIn(-36.0, 24.0) / 20.0)
                config.gainMatchedBypass ->
                    10.0.pow((replayGainDb + headroom + cachedRmsShiftDb).coerceIn(-36.0, 24.0) / 20.0)
                else -> {
                    val effectiveDb =
                        min(replayGainDb - cachedMaxPositiveBoostDb, replayGainDb + config.preampDb) +
                            headroom
                    10.0.pow(effectiveDb.coerceIn(-36.0, 24.0) / 20.0)
                }
            }
        lastStage1ReplayGainDb = replayGainDb
        cachedStage1LinearGain = gain
        return gain
    }

    fun processInterleaved(samples: DoubleArray, frameCount: Int, replayGainDb: Double) =
        synchronized(stateLock) {
            applyPendingConfigLocked()
            val usedSamples = frameCount * channels
            if (frameCount <= 0 || usedSamples > samples.size) return@synchronized
            val handle = ensureNativeEngineLocked()
            if (handle != 0L) {
                val dv = ensureDirectDoubleBufferLocked(usedSamples)
                val bb = directByteBuffer ?: return@synchronized
                dv.clear()
                dv.put(samples, 0, usedSamples)
                val status = TonewiseCore.dspProcessFullDirect(handle, bb, frameCount, replayGainDb)
                if (status == 0) {
                    dv.clear()
                    dv.get(samples, 0, usedSamples)
                    hasProcessedSamples = true
                    val activeLim =
                        config.limiterEnabled &&
                            (!config.externalBridgeMode ||
                                config.enabled ||
                                abs(replayGainDb) > 1e-4 ||
                                abs(config.headroomDb) > 1e-4 ||
                                config.nightDrcStrength in 1..3)
                    nativeLimiterBufferedFrames =
                        if (activeLim) min(limiterDelaySamples, nativeLimiterBufferedFrames + frameCount) else 0
                    // Refresh volatile snapshot lock-free for UI telemetry readers
                    val resetPeak = pendingTelemetryReset.getAndSet(false)
                    if (TonewiseCore.dspGetTelemetry(handle, telemetryDoubles, telemetryLongs, resetPeak) == 0) {
                        latestTelemetry =
                            DspTelemetrySnapshot(
                                peakTruePeakDb = telemetryDoubles[0],
                                limiterGrDb = telemetryDoubles[1],
                                truePeakClipCount = telemetryLongs[0],
                            )
                    }
                    return@synchronized
                }
            }
            if (channels > 8) {
                return@synchronized
            }
            processInterleavedLocked(samples, frameCount, replayGainDb)
        }

    private fun processInterleavedLocked(samples: DoubleArray, frameCount: Int, replayGainDb: Double) {
        val stage1Gain = computeStage1LinearGain(replayGainDb)
        val chCount = channels
        val activeInternal =
            config.enabled && !config.externalBridgeMode && !config.gainMatchedBypass

        val af = activeFilters
        val runFilters = activeInternal && af.isNotEmpty()
        val runCrossfeed = activeInternal && config.crossfeedEnabled && chCount == 2
        val targetCrossMix = if (runCrossfeed) 1.0 else 0.0
        val leftGain = if (activeInternal) cachedLeftGain else 1.0
        val rightGain = if (activeInternal) cachedRightGain else 1.0
        val targetMonoMix = if (activeInternal && config.monoFold) 1.0 else 0.0
        val balanceSettling =
            abs(currentLeftGain - leftGain) > 1e-6 ||
                abs(currentRightGain - rightGain) > 1e-6 ||
                abs(currentMonoMix - targetMonoMix) > 1e-6 ||
                currentMonoMix > 1e-6
        val runBalancePhase = (activeInternal && cachedRunBalancePhase) || balanceSettling
        val runNightDrc =
            !config.externalBridgeMode && !config.gainMatchedBypass && config.nightDrcStrength in 1..3
        val runLimiter =
            config.limiterEnabled &&
                (!config.externalBridgeMode ||
                    config.enabled ||
                    abs(replayGainDb) > 1e-4 ||
                    abs(config.headroomDb) > 1e-4 ||
                    runNightDrc)

        if (frameWork.size < chCount) {
            frameWork = DoubleArray(chCount)
        }
        if (dryWork.size < chCount) {
            dryWork = DoubleArray(chCount)
        }
        val frameWork = this.frameWork
        val dryWork = this.dryWork
        val snapGain = !hasProcessedSamples
        if (snapGain) {
            currentStage1LinearGain = stage1Gain
            currentLeftGain = leftGain
            currentRightGain = rightGain
            currentCrossfeedMix = targetCrossMix
            currentMonoMix = targetMonoMix
            currentLimiterMix = if (runLimiter) 1.0 else 0.0
            hasProcessedSamples = frameCount > 0
        }
        val needLimiterLoop = runLimiter || currentLimiterMix > 1e-6
        val ramp = stage1RampCoeff
        for (frame in 0 until frameCount) {
            val base = frame * chCount
            currentStage1LinearGain += (stage1Gain - currentStage1LinearGain) * ramp
            val appliedGain = if (abs(stage1Gain - currentStage1LinearGain) < 1e-7) stage1Gain else currentStage1LinearGain
            // Stage 1 + Stage 2: Preamp + ReplayGain + 64-bit Biquad PEQ
            for (c in 0 until chCount) {
                val raw = samples[base + c]
                var x = (if (raw.isFinite()) raw else 0.0) * appliedGain
                if (runFilters) {
                    for (idx in af.indices) {
                        x = af[idx].processSample(x, c)
                    }
                }
                frameWork[c] = x
            }

            // Stage 3: Bauer / BS2B / Linkwitz Stereo-to-Binaural Crossfeed (with smooth wet/dry ramp)
            if ((runCrossfeed || currentCrossfeedMix > 1e-6) && chCount == 2) {
                currentCrossfeedMix += (targetCrossMix - currentCrossfeedMix) * ramp
                if (currentCrossfeedMix < 1e-6 && targetCrossMix == 0.0) {
                    currentCrossfeedMix = 0.0
                }
                val inL = frameWork[0]
                val inR = frameWork[1]
                val nextLpL = crossLpL + crossAlphaLp * (inL - crossLpL)
                val nextLpR = crossLpR + crossAlphaLp * (inR - crossLpR)
                crossLpL = if (abs(nextLpL) < 1e-25) 0.0 else nextLpL
                crossLpR = if (abs(nextLpR) < 1e-25) 0.0 else nextLpR
                val filteredL: Double
                val filteredR: Double
                if (crossTwoPole) {
                    val nextLpL2 = crossLpL2 + crossAlphaLp * (crossLpL - crossLpL2)
                    val nextLpR2 = crossLpR2 + crossAlphaLp * (crossLpR - crossLpR2)
                    crossLpL2 = if (abs(nextLpL2) < 1e-25) 0.0 else nextLpL2
                    crossLpR2 = if (abs(nextLpR2) < 1e-25) 0.0 else nextLpR2
                    filteredL = crossLpL2
                    filteredR = crossLpR2
                } else {
                    crossLpL2 = crossLpL
                    crossLpR2 = crossLpR
                    filteredL = crossLpL
                    filteredR = crossLpR
                }
                val delayedR: Double
                val delayedL: Double
                if (crossDelaySamples <= 0) {
                    delayedL = filteredL
                    delayedR = filteredR
                } else {
                    if (crossDelayPos >= crossDelaySamples) crossDelayPos = 0
                    delayedR = crossDelayBufR[crossDelayPos]
                    delayedL = crossDelayBufL[crossDelayPos]
                    crossDelayBufL[crossDelayPos] = filteredL
                    crossDelayBufR[crossDelayPos] = filteredR
                    crossDelayPos = (crossDelayPos + 1) % crossDelaySamples
                }
                val dirL = crossDirectGain * filteredL + (inL - filteredL)
                val dirR = crossDirectGain * filteredR + (inR - filteredR)
                val wetL = dirL + delayedR * crossFeedGain
                val wetR = dirR + delayedL * crossFeedGain
                val mix = currentCrossfeedMix
                frameWork[0] = inL + (wetL - inL) * mix
                frameWork[1] = inR + (wetR - inR) * mix
            }

            // Stage 4: Smooth L/R Balance, Polarity Invert & Mono Fold
            if (runBalancePhase) {
                currentLeftGain += (leftGain - currentLeftGain) * ramp
                currentRightGain += (rightGain - currentRightGain) * ramp
                if (abs(currentLeftGain - leftGain) < 1e-7) currentLeftGain = leftGain
                if (abs(currentRightGain - rightGain) < 1e-7) currentRightGain = rightGain

                currentMonoMix += (targetMonoMix - currentMonoMix) * ramp
                if (abs(currentMonoMix - targetMonoMix) < 1e-7) currentMonoMix = targetMonoMix

                if (chCount >= 2) {
                    var l = frameWork[0] * currentLeftGain
                    var r = frameWork[1] * currentRightGain
                    if (currentMonoMix > 1e-7) {
                        val m = 0.5 * (l + r)
                        l += (m - l) * currentMonoMix
                        r += (m - r) * currentMonoMix
                    }
                    frameWork[0] = l
                    frameWork[1] = r
                } else {
                    frameWork[0] *= currentLeftGain
                }
            }

            // Stage 4.5: Classical Night DRC (-24 dBFS threshold, 12 dB soft-knee, 30ms/400ms envelope)
            if (runNightDrc) {
                var framePeak = 0.0
                for (c in 0 until chCount) {
                    val a = abs(frameWork[c])
                    if (a > framePeak) framePeak = a
                }
                val coeff = if (framePeak > drcEnvelope) drcAttackCoeff else drcReleaseCoeff
                drcEnvelope += (framePeak - drcEnvelope) * coeff
                if (drcEnvelope < 1e-25) drcEnvelope = 0.0
                val envDb = if (drcEnvelope > 1e-6) 20.0 * log10(drcEnvelope) else -120.0
                val slope = 1.0 - 1.0 / drcRatio
                val overDb = envDb - (-24.0)
                val grDb =
                    when {
                        overDb <= -6.0 -> 0.0
                        overDb >= 6.0 -> -slope * overDb
                        else -> {
                            val x = overDb + 6.0
                            -slope * (x * x) / 24.0
                        }
                    }
                val drcGain = 10.0.pow((grDb + drcMakeupDb) / 20.0)
                for (c in 0 until chCount) {
                    frameWork[c] *= drcGain
                }
            }

            // Stage 5: 3ms Sliding-Window 4x Oversampled True Peak Lookahead Soft-Knee Limiter
            if (needLimiterLoop) {
                var futurePeak = 0.0
                val writePos = tpPos
                for (c in 0 until chCount) {
                    val sample = frameWork[c]
                    dryWork[c] = sample
                    val delayed = limiterDelayBuf[c][limiterDelayPos]
                    limiterDelayBuf[c][limiterDelayPos] = sample
                    val tp = estimateTruePeak(sample, c, writePos)
                    futurePeak = max(futurePeak, max(abs(sample), tp))
                    frameWork[c] = delayed
                }
                if (futurePeak > 1.0) {
                    truePeakClipCount.incrementAndGet()
                }
                tpPos = (writePos + 1) % TRUE_PEAK_TAPS
                limiterDelayPos = (limiterDelayPos + 1) % limiterDelaySamples
                if (limiterBufferedFrames < limiterDelaySamples) {
                    limiterBufferedFrames++
                }

                val windowPeak = pushLimiterPeak(futurePeak)

                var delayedPeak = 0.0
                for (c in 0 until chCount) {
                    delayedPeak = max(delayedPeak, abs(frameWork[c]))
                }
                val maxPeak = max(windowPeak, delayedPeak)
                val rawGain = if (maxPeak > limiterCeiling) limiterCeiling / maxPeak else 1.0
                limiterReleaseEnv =
                    if (rawGain < limiterReleaseEnv) {
                        rawGain
                    } else {
                        limiterReleaseEnv * limiterReleaseCoeff + rawGain * (1.0 - limiterReleaseCoeff)
                    }

                limiterAvgSum -= limiterAvgBuf[limiterAvgPos]
                limiterAvgBuf[limiterAvgPos] = limiterReleaseEnv
                limiterAvgSum += limiterReleaseEnv
                limiterAvgPos = (limiterAvgPos + 1) % limiterDelaySamples
                if (limiterAvgPos == 0) {
                    var exact = 0.0
                    for (k in 0 until limiterDelaySamples) exact += limiterAvgBuf[k]
                    limiterAvgSum = exact
                }
                val smoothGain = (limiterAvgSum / limiterDelaySamples).coerceIn(0.0, 1.0)

                if (runLimiter) {
                    if (limiterBufferedFrames >= limiterDelaySamples && currentLimiterMix < 1.0) {
                        currentLimiterMix += (1.0 - currentLimiterMix) * ramp
                        if (1.0 - currentLimiterMix < 1e-6) currentLimiterMix = 1.0
                    }
                } else {
                    currentLimiterMix += (0.0 - currentLimiterMix) * ramp
                    if (currentLimiterMix <= 1e-6) currentLimiterMix = 0.0
                }

                if (smoothGain < 1.0 && currentLimiterMix > 1e-6) {
                    recordMinLimiterGain(smoothGain)
                }
                val postTp = min(maxPeak * smoothGain, limiterCeiling)
                if (currentLimiterMix > 1e-6) {
                    recordTruePeak(postTp)
                }
                for (c in 0 until chCount) {
                    val limited = softLimitSample(frameWork[c] * smoothGain, limiterCeiling)
                    samples[base + c] =
                        when {
                            currentLimiterMix >= 1.0 - 1e-7 -> limited
                            currentLimiterMix <= 1e-7 -> {
                                val d = dryWork[c]
                                if (abs(d) > 0.965) softLimitSample(d, limiterCeiling) else d
                            }
                            else -> {
                                val d = dryWork[c]
                                val safeDry = if (abs(d) > 0.965) softLimitSample(d, limiterCeiling) else d
                                safeDry + (limited - safeDry) * currentLimiterMix
                            }
                        }
                }
            } else {
                var frameTruePeak = 0.0
                val writePos = tpPos
                for (c in 0 until chCount) {
                    val v = frameWork[c]
                    val tp = estimateTruePeak(v, c, writePos)
                    val combinedPeak = max(abs(v), tp)
                    if (combinedPeak > frameTruePeak) frameTruePeak = combinedPeak
                    samples[base + c] = v
                }
                tpPos = (writePos + 1) % TRUE_PEAK_TAPS
                if (frameTruePeak > 1.0) {
                    truePeakClipCount.incrementAndGet()
                }
                recordTruePeak(frameTruePeak)
            }
        }
        if (!runLimiter && currentLimiterMix <= 1e-6 && limiterBufferedFrames > 0) {
            resetLimiterStateLocked()
            currentLimiterMix = 0.0
        }
        val targetCap = config.bands.take(64).size
        if (filters.size > targetCap) {
            val trimmed = filters.toMutableList()
            for (i in trimmed.lastIndex downTo targetCap) {
                if (trimmed[i].isSteadyIdentity) {
                    trimmed.removeAt(i)
                }
            }
            if (trimmed.size != filters.size) {
                filters = trimmed
            }
        }
        if (runFilters) {
            var hasSettledIdentity = false
            for (idx in af.indices) {
                if (af[idx].isSteadyIdentity) {
                    hasSettledIdentity = true
                    break
                }
            }
            if (hasSettledIdentity) {
                activeFilters = filters.filter { !it.isSteadyIdentity }.toTypedArray()
            }
        }
    }

    private fun pushLimiterPeak(peak: Double): Double {
        val seq = limiterFrameSeq++
        val minValidSeq = seq - limiterDelaySamples + 1L
        var head = limiterDequeHead
        val tail = limiterDequeTail
        val mask = limiterDequeMask
        while (head != tail && limiterDequeSeq[head] < minValidSeq) {
            head = (head + 1) and mask
        }
        var newTail = tail
        while (newTail != head) {
            val prevIdx = (newTail - 1) and mask
            if (limiterDequePeak[prevIdx] <= peak) {
                newTail = prevIdx
            } else {
                break
            }
        }
        limiterDequeSeq[newTail] = seq
        limiterDequePeak[newTail] = peak
        limiterDequeHead = head
        limiterDequeTail = (newTail + 1) and mask
        return limiterDequePeak[head]
    }

    fun pendingLimiterFrames(): Int =
        synchronized(stateLock) {
            applyPendingConfigLocked()
            if (nativeHandle != 0L) {
                nativeLimiterBufferedFrames
            } else {
                limiterBufferedFrames
            }
        }

    fun drainLimiterTail(outSamples: DoubleArray): Int =
        synchronized(stateLock) {
            applyPendingConfigLocked()
            val handle = nativeHandle
            if (handle != 0L) {
                val maxFrames = outSamples.size / max(channels, 1)
                if (maxFrames <= 0) return@synchronized 0
                val dv = ensureDirectDoubleBufferLocked(maxFrames * channels)
                val bb = directByteBuffer ?: return@synchronized 0
                val drained = TonewiseCore.dspDrainLimiterDirect(handle, bb, maxFrames)
                if (drained > 0) {
                    val used = min(drained * channels, outSamples.size)
                    dv.clear()
                    dv.get(outSamples, 0, used)
                    nativeLimiterBufferedFrames = max(0, nativeLimiterBufferedFrames - drained)
                } else {
                    nativeLimiterBufferedFrames = 0
                }
                return@synchronized drained
            }
            drainLimiterTailLocked(outSamples)
        }

    private fun drainLimiterTailLocked(outSamples: DoubleArray): Int {
        val framesToDrain = limiterBufferedFrames
        if (framesToDrain <= 0) return 0
        val chCount = channels
        val maxCapFrames = outSamples.size / max(chCount, 1)
        val count = min(framesToDrain, maxCapFrames)
        for (frame in 0 until count) {
            val base = frame * chCount
            var delayedPeak = 0.0
            for (c in 0 until chCount) {
                val delayed = limiterDelayBuf[c][limiterDelayPos]
                limiterDelayBuf[c][limiterDelayPos] = 0.0
                delayedPeak = max(delayedPeak, abs(delayed))
                frameWork[c] = delayed
            }
            limiterDelayPos = (limiterDelayPos + 1) % limiterDelaySamples
            val windowPeak = pushLimiterPeak(0.0)
            val maxPeak = max(windowPeak, delayedPeak)
            val rawGain = if (maxPeak > limiterCeiling) limiterCeiling / maxPeak else 1.0
            limiterReleaseEnv =
                if (rawGain < limiterReleaseEnv) {
                    rawGain
                } else {
                    limiterReleaseEnv * limiterReleaseCoeff + rawGain * (1.0 - limiterReleaseCoeff)
                }
            limiterAvgSum -= limiterAvgBuf[limiterAvgPos]
            limiterAvgBuf[limiterAvgPos] = limiterReleaseEnv
            limiterAvgSum += limiterReleaseEnv
            limiterAvgPos = (limiterAvgPos + 1) % limiterDelaySamples
            if (limiterAvgPos == 0) {
                var exact = 0.0
                for (k in 0 until limiterDelaySamples) exact += limiterAvgBuf[k]
                limiterAvgSum = exact
            }
            val smoothGain = (limiterAvgSum / limiterDelaySamples).coerceIn(0.0, 1.0)
            for (c in 0 until chCount) {
                outSamples[base + c] = softLimitSample(frameWork[c] * smoothGain, limiterCeiling)
            }
        }
        limiterBufferedFrames -= count
        return count
    }

    fun resetState() =
        synchronized(stateLock) {
            nativeLimiterBufferedFrames = 0
            if (nativeHandle != 0L) {
                TonewiseCore.dspReset(nativeHandle)
            }
            for (f in filters) f.reset()
            crossLpL = 0.0
            crossLpR = 0.0
            crossLpL2 = 0.0
            crossLpR2 = 0.0
            drcEnvelope = 0.0
            crossDelayBufL.fill(0.0)
            crossDelayBufR.fill(0.0)
            crossDelayPos = 0
            currentCrossfeedMix = if (config.enabled && !config.externalBridgeMode && !config.gainMatchedBypass && config.crossfeedEnabled) 1.0 else 0.0
            for (buf in limiterDelayBuf) buf.fill(0.0)
            limiterDelayPos = 0
            limiterBufferedFrames = 0
            limiterFrameSeq = 0L
            limiterDequeHead = 0
            limiterDequeTail = 0
            if (limiterAvgBuf.size >= limiterDelaySamples) {
                limiterAvgBuf.fill(1.0, 0, limiterDelaySamples)
            }
            limiterAvgPos = 0
            limiterAvgSum = limiterDelaySamples.toDouble()
            limiterReleaseEnv = 1.0
            for (buf in tpHistory) buf.fill(0.0)
            tpPos = 0
            peakTruePeakBits.set(0L)
            minLimiterGainBits.set(ONE_DOUBLE_BITS)
            currentLeftGain = cachedLeftGain
            currentRightGain = cachedRightGain
            currentMonoMix = if (config.enabled && !config.externalBridgeMode && !config.gainMatchedBypass && config.monoFold) 1.0 else 0.0
            currentLimiterMix = if (config.limiterEnabled && (!config.externalBridgeMode || config.enabled)) 1.0 else 0.0
            hasProcessedSamples = false
            lastStage1ReplayGainDb = Double.NaN
        }

    private fun recordTruePeak(peak: Double) {
        if (!peak.isFinite() || peak <= 0.0) return
        val newBits = java.lang.Double.doubleToRawLongBits(peak)
        while (true) {
            val curBits = peakTruePeakBits.get()
            if (peak <= java.lang.Double.longBitsToDouble(curBits)) return
            if (peakTruePeakBits.compareAndSet(curBits, newBits)) return
        }
    }

    private fun recordMinLimiterGain(gain: Double) {
        if (!gain.isFinite() || gain >= 1.0) return
        val newBits = java.lang.Double.doubleToRawLongBits(gain)
        while (true) {
            val curBits = minLimiterGainBits.get()
            if (gain >= java.lang.Double.longBitsToDouble(curBits)) return
            if (minLimiterGainBits.compareAndSet(curBits, newBits)) return
        }
    }

    fun readAndResetTelemetry(): DspTelemetrySnapshot {
        if (nativeHandle != 0L) {
            val snap = latestTelemetry
            pendingTelemetryReset.set(true)
            latestTelemetry = DspTelemetrySnapshot(truePeakClipCount = snap.truePeakClipCount)
            return snap
        }
        val peak = java.lang.Double.longBitsToDouble(peakTruePeakBits.getAndSet(0L))
        val minGain = java.lang.Double.longBitsToDouble(minLimiterGainBits.getAndSet(ONE_DOUBLE_BITS))
        return DspTelemetrySnapshot(
            peakTruePeakDb = if (peak > 1e-6) 20.0 * log10(peak) else -120.0,
            limiterGrDb = if (minGain < 0.9999) 20.0 * log10(minGain) else 0.0,
            truePeakClipCount = truePeakClipCount.get(),
        )
    }

    private fun estimateTruePeak(sample: Double, channel: Int, writePos: Int): Double {
        if (channel >= tpHistory.size) return abs(sample)
        val hist = tpHistory[channel]
        hist[writePos] = sample
        var maxAbs = abs(sample)
        for (p in 0 until 3) {
            val taps = TRUE_PEAK_SUB_PHASES[p]
            var acc = 0.0
            var idx = writePos
            for (k in 0 until TRUE_PEAK_TAPS) {
                acc += hist[idx] * taps[k]
                if (--idx < 0) idx = TRUE_PEAK_TAPS - 1
            }
            val a = abs(acc)
            if (a > maxAbs) maxAbs = a
        }
        return maxAbs
    }

    private fun rebuildStages() {
        val targetBands = config.bands.take(64)
        if (targetBands.size == filters.size &&
            prevFilterSampleRateHz == sampleRateHz &&
            prevFilterChannels == channels
        ) {
            for (i in targetBands.indices) {
                filters[i].updateCoefficients(targetBands[i], sampleRateHz)
            }
        } else if (hasProcessedSamples &&
            prevFilterSampleRateHz == sampleRateHz &&
            prevFilterChannels == channels
        ) {
            val common = min(filters.size, targetBands.size)
            val reconciled = ArrayList<BiquadFilter64>(max(filters.size, targetBands.size))
            for (i in 0 until common) {
                filters[i].updateCoefficients(targetBands[i], sampleRateHz)
                reconciled.add(filters[i])
            }
            for (i in common until targetBands.size) {
                val added = BiquadFilter64.createIdentity(targetBands[i].channelMask, channels)
                added.updateCoefficients(targetBands[i], sampleRateHz)
                reconciled.add(added)
            }
            for (i in common until filters.size) {
                filters[i].rampToIdentity(sampleRateHz)
                reconciled.add(filters[i])
            }
            filters = reconciled
        } else {
            filters = targetBands.map { BiquadFilter64(it, sampleRateHz, channels) }
            prevFilterSampleRateHz = sampleRateHz
            prevFilterChannels = channels
        }
        activeFilters = filters.filter { !it.isSteadyIdentity }.toTypedArray()

        val (effCutoff, effFeedDb, effDelayMs, isTwoPole) =
            when (config.crossfeedModel) {
                CrossfeedModel.BAUER ->
                    CrossfeedModelParams(
                        cutoffHz = config.crossfeedCutoffHz.coerceIn(300.0, 1500.0),
                        feedDb = config.crossfeedFeedDb.coerceIn(1.0, 12.0),
                        delayMs = config.crossfeedDelayMs.coerceIn(0.05, 0.50),
                        twoPole = false,
                    )
                CrossfeedModel.BS2B_CMOY -> CrossfeedModelParams(700.0, 4.5, 0.0, false)
                CrossfeedModel.BS2B_JMEIER -> CrossfeedModelParams(650.0, 9.5, 0.0, false)
                CrossfeedModel.LINKWITZ -> CrossfeedModelParams(700.0, 4.5, 0.30, true)
            }
        crossTwoPole = isTwoPole
        val cornerHz = if (isTwoPole) effCutoff * 1.553773974 else effCutoff
        crossAlphaLp = (1.0 - exp(-2.0 * PI * cornerHz / sampleRateHz)).coerceIn(0.001, 0.999)
        val rawFeed = 10.0.pow(-effFeedDb / 20.0)
        // Exact complementary DC normalization: direct_dc = 1/(1+r), feed = r/(1+r)
        val norm = 1.0 / (1.0 + rawFeed)
        crossDirectGain = norm
        crossFeedGain = rawFeed * norm
        val lpGdSamples = if (isTwoPole) 2.0 * (1.0 - crossAlphaLp) / crossAlphaLp else (1.0 - crossAlphaLp) / crossAlphaLp
        val newCrossDelaySamples =
            if (effDelayMs <= 1e-6) {
                0
            } else {
                ((effDelayMs / 1000.0) * sampleRateHz - lpGdSamples)
                    .roundToInt()
                    .coerceIn(0, 256)
            }
        crossDelaySamples = newCrossDelaySamples
        if (crossDelayBufL.size < crossDelaySamples) {
            crossDelayBufL = DoubleArray(crossDelaySamples)
            crossDelayBufR = DoubleArray(crossDelaySamples)
            crossDelayPos = 0
            crossLpL = 0.0
            crossLpR = 0.0
            crossLpL2 = 0.0
            crossLpR2 = 0.0
        } else if (prevCrossDelaySamples != newCrossDelaySamples) {
            crossDelayBufL.fill(0.0)
            crossDelayBufR.fill(0.0)
            crossDelayPos = 0
            crossLpL = 0.0
            crossLpR = 0.0
            crossLpL2 = 0.0
            crossLpR2 = 0.0
        }
        prevCrossDelaySamples = newCrossDelaySamples

        drcAttackCoeff = 1.0 - exp(-1.0 / (0.030 * sampleRateHz))
        drcReleaseCoeff = 1.0 - exp(-1.0 / (0.400 * sampleRateHz))
        when (config.nightDrcStrength.coerceIn(0, 3)) {
            1 -> {
                drcRatio = 1.3
                drcMakeupDb = 2.0
            }
            2 -> {
                drcRatio = 1.6
                drcMakeupDb = 3.5
            }
            3 -> {
                drcRatio = 2.0
                drcMakeupDb = 5.0
            }
            else -> {
                drcRatio = 1.0
                drcMakeupDb = 0.0
            }
        }

        val newLimiterDelaySamples = ((0.003) * sampleRateHz).roundToInt().coerceIn(8, 2048)
        limiterDelaySamples = newLimiterDelaySamples
        if (limiterDelayBuf.size != channels || limiterDelayBuf[0].size < limiterDelaySamples) {
            limiterDelayBuf = Array(channels) { DoubleArray(limiterDelaySamples) }
            limiterAvgBuf = DoubleArray(limiterDelaySamples) { 1.0 }
            limiterAvgPos = 0
            limiterAvgSum = limiterDelaySamples.toDouble()
            limiterReleaseEnv = 1.0
            var cap = 16
            while (cap <= limiterDelaySamples) cap = cap shl 1
            limiterDequeCap = cap
            limiterDequeMask = cap - 1
            limiterDequeSeq = LongArray(cap)
            limiterDequePeak = DoubleArray(cap)
            limiterFrameSeq = 0L
            limiterDequeHead = 0
            limiterDequeTail = 0
            limiterDelayPos = 0
            limiterBufferedFrames = 0
        } else if (prevLimiterDelaySamples != newLimiterDelaySamples || prevLimiterChannels != channels) {
            for (buf in limiterDelayBuf) buf.fill(0.0)
            if (limiterAvgBuf.size < limiterDelaySamples) {
                limiterAvgBuf = DoubleArray(limiterDelaySamples) { 1.0 }
            } else {
                limiterAvgBuf.fill(1.0, 0, limiterDelaySamples)
            }
            limiterAvgPos = 0
            limiterAvgSum = limiterDelaySamples.toDouble()
            limiterReleaseEnv = 1.0
            limiterFrameSeq = 0L
            limiterDequeHead = 0
            limiterDequeTail = 0
            limiterDelayPos = 0
            limiterBufferedFrames = 0
        }
        if (tpHistory.size != channels) {
            tpHistory = Array(channels) { DoubleArray(TRUE_PEAK_TAPS) }
            tpPos = 0
        }
        prevLimiterDelaySamples = newLimiterDelaySamples
        prevLimiterChannels = channels
        limiterAttackCoeff = exp(-ln(20.0) / max(limiterDelaySamples, 1))
        limiterReleaseCoeff = exp(-1.0 / (0.08 * sampleRateHz))
        limiterCeiling = 10.0.pow(config.limiterCeilingDb.coerceIn(-3.0, -0.05) / 20.0)

        cachedMaxPositiveBoostDb = computeCascadedPeakBoostDb(config.bands, sampleRateHz)
        cachedRmsShiftDb =
            if (config.gainMatchedBypass) {
                estimateRmsLoudnessShiftDb(config, sampleRateHz)
            } else {
                0.0
            }
        val balanceDb = config.balanceDb.coerceIn(-6.0, 6.0)
        val newLeft =
            (if (balanceDb > 0.0) 10.0.pow(-balanceDb / 20.0) else 1.0) *
                (if (config.invertLeftPhase) -1.0 else 1.0)
        val newRight =
            (if (balanceDb < 0.0) 10.0.pow(balanceDb / 20.0) else 1.0) *
                (if (config.invertRightPhase) -1.0 else 1.0)
        if (!hasProcessedSamples || cachedInvertLeft != config.invertLeftPhase || cachedInvertRight != config.invertRightPhase) {
            currentLeftGain = newLeft
            currentRightGain = newRight
        }
        cachedInvertLeft = config.invertLeftPhase
        cachedInvertRight = config.invertRightPhase
        cachedLeftGain = newLeft
        cachedRightGain = newRight
        cachedRunBalancePhase =
            abs(balanceDb) > 1e-4 ||
                config.invertLeftPhase ||
                config.invertRightPhase ||
                config.monoFold
        lastStage1ReplayGainDb = Double.NaN
    }

    companion object {
        fun computeCascadedPeakBoostDb(bands: List<BiquadBand>, sampleRateHz: Int = 48000): Double {
            val active =
                bands.filter {
                    it.enabled &&
                        it.freqHz.isFinite() &&
                        it.q.isFinite() &&
                        it.gainDb.isFinite() &&
                        (it.type == BiquadType.LOW_PASS ||
                            it.type == BiquadType.HIGH_PASS ||
                            it.type == BiquadType.NOTCH ||
                            abs(it.gainDb) > 1e-4)
                }
            if (active.isEmpty()) return 0.0
            val fs = max(sampleRateHz, 8000)
            val leftFilters = active.filter { it.channelMask != BiquadBand.CHANNEL_RIGHT }.map { BiquadFilter64(it, fs, 1) }
            val rightFilters = active.filter { it.channelMask != BiquadBand.CHANNEL_LEFT }.map { BiquadFilter64(it, fs, 1) }
            val freqGrid = ArrayList<Double>(128 + active.size)
            val fMin = ln(20.0)
            val fMax = ln(min(20000.0, fs * 0.45))
            for (i in 0 until 128) {
                freqGrid.add(exp(fMin + (fMax - fMin) * i / 127.0))
            }
            for (b in active) {
                freqGrid.add(b.freqHz.coerceIn(20.0, min(20000.0, fs * 0.49)))
            }
            var maxBoostDb = 0.0
            fun evalChannel(filters: List<BiquadFilter64>) {
                if (filters.isEmpty()) return
                for (freq in freqGrid) {
                    var mag = 1.0
                    for (f in filters) {
                        mag *= f.magnitudeAtHz(freq, fs)
                    }
                    if (mag > 1.0 && mag.isFinite()) {
                        val db = 20.0 * log10(mag)
                        if (db > maxBoostDb) maxBoostDb = db
                    }
                }
            }
            evalChannel(leftFilters)
            evalChannel(rightFilters)
            return maxBoostDb
        }

        fun computeEffectivePreampDb(config: DspChainConfig, replayGainDb: Double): Double {
            val maxBoost = computeCascadedPeakBoostDb(config.bands, 48000)
            val rgEnvelope = replayGainDb - maxBoost
            return min(rgEnvelope, replayGainDb + config.preampDb)
        }

        fun estimateRmsLoudnessShiftDb(config: DspChainConfig, sampleRateHz: Int = 48000): Double {
            val activeFilters =
                config.bands
                    .filter {
                        it.enabled &&
                            (abs(it.gainDb) > 1e-4 ||
                                it.type == BiquadType.LOW_PASS ||
                                it.type == BiquadType.HIGH_PASS ||
                                it.type == BiquadType.NOTCH)
                    }
                    .map { BiquadFilter64(it, sampleRateHz, 1) }
            if (activeFilters.isEmpty()) {
                return computeEffectivePreampDb(config, 0.0).coerceIn(-15.0, 6.0)
            }
            // Log-spaced 24-point perceptual power average from 40 Hz to 14 kHz
            val steps = 24
            val fMin = ln(40.0)
            val fMax = ln(min(14000.0, sampleRateHz * 0.45))
            var powerSum = 0.0
            for (i in 0 until steps) {
                val freq = exp(fMin + (fMax - fMin) * i / (steps - 1))
                var mag = 1.0
                for (f in activeFilters) {
                    mag *= f.magnitudeAtHz(freq, sampleRateHz)
                }
                powerSum += mag * mag
            }
            val rmsGainDb = 10.0 * log10(max(powerSum / steps, 1e-6))
            val preAmpShift = computeEffectivePreampDb(config, 0.0)
            return (preAmpShift + rmsGainDb).coerceIn(-15.0, 6.0)
        }

        private data class CrossfeedModelParams(
            val cutoffHz: Double,
            val feedDb: Double,
            val delayMs: Double,
            val twoPole: Boolean,
        )

        data class ExtendedApoDirectives(
            val boundDeviceName: String? = null,
            val firImpulsePath: String? = null,
            val iso226Enabled: Boolean? = null,
            val iso226RefSplDb: Double? = null,
        )

        fun parseExtendedApoDirectives(text: String): ExtendedApoDirectives {
            var deviceName: String? = null
            var firPath: String? = null
            var isoEnabled: Boolean? = null
            var isoRefSpl: Double? = null
            for (rawLine in text.lines()) {
                val line = rawLine.trim().trimStart('\uFEFF')
                if (line.isEmpty()) continue
                val stripped = line.trimStart('#', ';', '/').trim()
                when {
                    stripped.startsWith("Device:", ignoreCase = true) -> {
                        val v = stripped.substringAfter(':').trim()
                        if (v.isNotEmpty() && !v.equals("all", ignoreCase = true)) {
                            deviceName = v
                        }
                    }
                    stripped.startsWith("Convolution:", ignoreCase = true) ||
                        stripped.startsWith("Conv:", ignoreCase = true) ||
                        stripped.startsWith("FIR:", ignoreCase = true) -> {
                        val v = stripped.substringAfter(':').trim().trim('"')
                        if (v.isNotEmpty()) firPath = v
                    }
                    stripped.startsWith("ISO226:", ignoreCase = true) ||
                        stripped.startsWith("ISO 226:", ignoreCase = true) -> {
                        val v = stripped.substringAfter(':').trim()
                        val tokens = v.split(Regex("[\\s,;]+")).filter { it.isNotEmpty() }
                        if (tokens.isNotEmpty()) {
                            isoEnabled =
                                tokens[0].equals("on", true) ||
                                    tokens[0].equals("true", true) ||
                                    tokens[0] == "1"
                            tokens.getOrNull(1)
                                ?.replace(Regex("db$", RegexOption.IGNORE_CASE), "")
                                ?.toDoubleOrNull()
                                ?.takeIf { it.isFinite() }
                                ?.let { isoRefSpl = it.coerceIn(70.0, 90.0) }
                        }
                    }
                }
            }
            return ExtendedApoDirectives(
                boundDeviceName = deviceName,
                firImpulsePath = firPath,
                iso226Enabled = isoEnabled,
                iso226RefSplDb = isoRefSpl,
            )
        }

        private fun parseApoNumericToken(token: String, suffixRegex: Regex): Double? =
            token.replace(suffixRegex, "").trim().toDoubleOrNull()

        @Suppress("UNCHECKED_CAST")
        fun parseEqualizerApo(text: String): DspChainConfig {
            val nativeParsed =
                runCatching {
                    val json = TonewiseCore.parseApoJson(text)
                    val root = TonewiseCore.parseJson(json) as? Map<String, Any?> ?: return@runCatching null
                    val preampDb =
                        ((root["preamp_db"] as? Number)?.toDouble() ?: 0.0)
                            .let { if (it.isFinite()) it.coerceIn(-24.0, 24.0) else 0.0 }
                    val rawFilters = root["filters"] as? List<Any?> ?: emptyList()
                    val bands =
                        rawFilters.mapNotNull { entry ->
                            val item = entry as? Map<String, Any?> ?: return@mapNotNull null
                            val kind =
                                when (item["kind"]?.toString()?.lowercase()) {
                                    "lowshelf" -> BiquadType.LOW_SHELF
                                    "highshelf" -> BiquadType.HIGH_SHELF
                                    "lowpass" -> BiquadType.LOW_PASS
                                    "highpass" -> BiquadType.HIGH_PASS
                                    "notch" -> BiquadType.NOTCH
                                    else -> BiquadType.PEAKING
                                }
                            val chMask =
                                when (item["channel"]?.toString()?.lowercase()) {
                                    "left" -> BiquadBand.CHANNEL_LEFT
                                    "right" -> BiquadBand.CHANNEL_RIGHT
                                    else -> BiquadBand.CHANNEL_ALL
                                }
                            val freq = (item["freq_hz"] as? Number)?.toDouble() ?: 1000.0
                            val gain = (item["gain_db"] as? Number)?.toDouble() ?: 0.0
                            val q = (item["q"] as? Number)?.toDouble() ?: 0.707
                            if (!freq.isFinite() || freq <= 0.0 || !gain.isFinite() || !q.isFinite()) {
                                return@mapNotNull null
                            }
                            BiquadBand(
                                type = kind,
                                freqHz = freq.coerceIn(10.0, 24000.0),
                                gainDb = gain.coerceIn(-24.0, 24.0),
                                q = q.coerceIn(0.05, 30.0),
                                enabled = true,
                                channelMask = chMask,
                            )
                        }
                    DspChainConfig(
                        presetId = DspPresetId.CUSTOM,
                        enabled = true,
                        preampDb = preampDb,
                        bands = bands.ifEmpty { DspChainConfig.defaultTenBands() },
                        limiterEnabled = true,
                    )
                }.getOrNull()
            if (nativeParsed != null) {
                return nativeParsed
            }
            var preampDb = 0.0
            var currentChannelMask = BiquadBand.CHANNEL_ALL
            val parsedBands = mutableListOf<BiquadBand>()
            for (rawLine in text.lines()) {
                val line = rawLine.trim().trimStart('\uFEFF')
                if (line.isEmpty() ||
                    line.startsWith('#') ||
                    line.startsWith(';') ||
                    line.startsWith("//") ||
                    line.startsWith('*')
                ) {
                    continue
                }
                if (line.startsWith("Channel:", ignoreCase = true)) {
                    val chTokens =
                        line.substringAfter(':')
                            .trim()
                            .uppercase()
                            .split(Regex("[\\s,]+"))
                            .filter { it.isNotEmpty() }
                    val hasAll = chTokens.any { it == "ALL" }
                    val hasLeft = chTokens.any { it == "L" || it == "FL" || it == "LEFT" || it == "1" }
                    val hasRight = chTokens.any { it == "R" || it == "FR" || it == "RIGHT" || it == "2" }
                    currentChannelMask =
                        when {
                            hasAll || (hasLeft && hasRight) -> BiquadBand.CHANNEL_ALL
                            hasLeft -> BiquadBand.CHANNEL_LEFT
                            hasRight -> BiquadBand.CHANNEL_RIGHT
                            else -> BiquadBand.CHANNEL_ALL
                        }
                } else if (line.startsWith("Preamp:", ignoreCase = true)) {
                    val value =
                        line.substringAfter(':')
                            .replace("dB", "", ignoreCase = true)
                            .trim()
                            .toDoubleOrNull()
                    if (value != null && value.isFinite()) {
                        preampDb = value.coerceIn(-24.0, 24.0)
                    }
                } else {
                    val filterPayload =
                        APO_FILTER_LINE_REGEX.matchEntire(line)?.groupValues?.getOrNull(1)
                            ?: continue
                    val tokens = filterPayload.trim().split(Regex("\\s+"))
                    if (tokens.size < 4 || !tokens[0].equals("ON", ignoreCase = true)) continue
                    val typeToken = tokens[1].uppercase()
                    if (typeToken == "NONE" || typeToken == "OFF") continue
                    val kind =
                        when (typeToken) {
                            "PK",
                            "PEQ",
                            "PKQ" -> BiquadType.PEAKING
                            "LSC",
                            "LSQ",
                            "LS" -> BiquadType.LOW_SHELF
                            "HSC",
                            "HSQ",
                            "HS" -> BiquadType.HIGH_SHELF
                            "LP",
                            "LPQ" -> BiquadType.LOW_PASS
                            "HP",
                            "HPQ" -> BiquadType.HIGH_PASS
                            "NO",
                            "NOTCH" -> BiquadType.NOTCH
                            else -> null
                        } ?: continue
                    var fc: Double? = null
                    var gain = 0.0
                    var q = if (kind == BiquadType.NOTCH) 4.0 else 0.707
                    var i = 2
                    while (i < tokens.size) {
                        val key = tokens[i].uppercase()
                        when {
                            key == "FC" && i + 1 < tokens.size -> {
                                fc = parseApoNumericToken(tokens[i + 1], HZ_SUFFIX_REGEX)
                                i += 2
                            }
                            key == "GAIN" && i + 1 < tokens.size -> {
                                gain = parseApoNumericToken(tokens[i + 1], DB_SUFFIX_REGEX) ?: gain
                                i += 2
                            }
                            key == "Q" && i + 1 < tokens.size -> {
                                q = tokens[i + 1].toDoubleOrNull() ?: q
                                i += 2
                            }
                            else -> i++
                        }
                    }
                    if (fc != null && fc.isFinite() && fc > 0.0 && gain.isFinite() && q.isFinite()) {
                        parsedBands.add(
                            BiquadBand(
                                type = kind,
                                freqHz = fc.coerceIn(10.0, 24000.0),
                                gainDb = gain.coerceIn(-24.0, 24.0),
                                q = q.coerceIn(0.05, 30.0),
                                enabled = true,
                                channelMask = currentChannelMask,
                            )
                        )
                    }
                }
            }
            return DspChainConfig(
                presetId = DspPresetId.CUSTOM,
                enabled = true,
                preampDb = preampDb,
                bands = parsedBands.ifEmpty { DspChainConfig.defaultTenBands() },
                limiterEnabled = true,
            )
        }

        private val HZ_SUFFIX_REGEX = Regex("hz$", RegexOption.IGNORE_CASE)
        private val DB_SUFFIX_REGEX = Regex("db$", RegexOption.IGNORE_CASE)

        private val APO_FILTER_LINE_REGEX =
            Regex("^Filter(?:\\s+\\d+)?:\\s*(.*)$", RegexOption.IGNORE_CASE)

        private const val TRUE_PEAK_TAPS = 12
        private val ONE_DOUBLE_BITS = java.lang.Double.doubleToRawLongBits(1.0)
        private val TRUE_PEAK_SUB_PHASES: Array<DoubleArray> = buildTruePeakPolyphaseTable()

        private fun buildTruePeakPolyphaseTable(): Array<DoubleArray> {
            val beta = 6.5
            val half = TRUE_PEAK_TAPS / 2
            val invI0 = 1.0 / besselI0(beta)
            return Array(3) { p ->
                val mu = (p + 1) * 0.25
                val taps = DoubleArray(TRUE_PEAK_TAPS)
                var sum = 0.0
                for (k in 0 until TRUE_PEAK_TAPS) {
                    val x = (k - (half - 1)) - mu
                    val sinc = if (abs(x) < 1e-12) 1.0 else sin(PI * x) / (PI * x)
                    val norm = (x + half) / TRUE_PEAK_TAPS * 2.0 - 1.0
                    val arg = 1.0 - norm * norm
                    val win = if (arg > 0.0) besselI0(beta * sqrt(arg)) * invI0 else 0.0
                    val w = sinc * win
                    taps[k] = w
                    sum += w
                }
                val invSum = if (abs(sum) > 1e-12) 1.0 / sum else 1.0
                for (k in 0 until TRUE_PEAK_TAPS) taps[k] *= invSum
                taps
            }
        }

        private fun besselI0(x: Double): Double {
            var sum = 1.0
            var term = 1.0
            val halfX = 0.5 * x
            for (k in 1..24) {
                val ratio = halfX / k
                term *= ratio * ratio
                sum += term
                if (term < 1e-15 * sum) break
            }
            return sum
        }
    }
}
