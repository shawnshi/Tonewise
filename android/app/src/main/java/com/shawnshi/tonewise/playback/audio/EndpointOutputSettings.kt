/*
 * Copyright (c) 2026 Tonewise Project
 * EndpointOutputSettings.kt is part of Tonewise.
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

package com.shawnshi.tonewise.playback.audio

import android.content.Context
import android.content.SharedPreferences
import androidx.core.content.edit
import com.shawnshi.tonewise.playback.PlaybackSettings
import dagger.hilt.android.qualifiers.ApplicationContext
import java.util.Locale
import javax.inject.Inject
import javax.inject.Singleton
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.oxycblt.musikr.core.TonewiseCore

/**
 * Per-audio-output-device snapshot of the 9 Tonewise Android audio output settings.
 * Mirrors Windows desktop `EndpointAudioSettings` semantics.
 */
data class EndpointOutputSettings(
    val friendlyName: String? = null,
    val floatOutput: Boolean = true,
    val usbBitPerfect: Boolean = true,
    val usbUac2Direct: Boolean = false,
    val internalResamplerEnabled: Boolean = true,
    val resamplerPhaseMode: Int = 0,
    val upsamplingMode: Int = 0,
    val sampleRateResyncDelayMs: Int = 0,
    val dsdLowPassCutoffKhz: Int = 30,
    val dsdTargetPcmRateHz: Int = 176_400,
) {
    companion object {
        fun defaultsFor(routeType: OutputRouteType, friendlyName: String?): EndpointOutputSettings =
            when (routeType) {
                OutputRouteType.AIRPLAY ->
                    EndpointOutputSettings(
                        friendlyName = friendlyName,
                        floatOutput = true,
                        usbBitPerfect = false,
                        usbUac2Direct = false,
                        internalResamplerEnabled = true,
                        resamplerPhaseMode = 0,
                        upsamplingMode = 0,
                        sampleRateResyncDelayMs = 0,
                        dsdLowPassCutoffKhz = 30,
                        dsdTargetPcmRateHz = 88_200,
                    )
                OutputRouteType.BLUETOOTH ->
                    EndpointOutputSettings(
                        friendlyName = friendlyName,
                        floatOutput = true,
                        usbBitPerfect = false,
                        usbUac2Direct = false,
                        internalResamplerEnabled = true,
                        resamplerPhaseMode = 0,
                        upsamplingMode = 0,
                        sampleRateResyncDelayMs = 0,
                        dsdLowPassCutoffKhz = 30,
                        dsdTargetPcmRateHz = 176_400,
                    )
                OutputRouteType.USB_DAC ->
                    EndpointOutputSettings(
                        friendlyName = friendlyName,
                        floatOutput = true,
                        usbBitPerfect = true,
                        usbUac2Direct = false,
                        internalResamplerEnabled = true,
                        resamplerPhaseMode = 0,
                        upsamplingMode = 0,
                        sampleRateResyncDelayMs = 0,
                        dsdLowPassCutoffKhz = 30,
                        dsdTargetPcmRateHz = 176_400,
                    )
                OutputRouteType.WIRED,
                OutputRouteType.SPEAKER,
                OutputRouteType.UNKNOWN ->
                    EndpointOutputSettings(
                        friendlyName = friendlyName,
                        floatOutput = true,
                        usbBitPerfect = false,
                        usbUac2Direct = false,
                        internalResamplerEnabled = true,
                        resamplerPhaseMode = 0,
                        upsamplingMode = 0,
                        sampleRateResyncDelayMs = 0,
                        dsdLowPassCutoffKhz = 30,
                        dsdTargetPcmRateHz = 176_400,
                    )
            }

        fun toJsonMap(map: Map<String, EndpointOutputSettings>): String {
            val out = LinkedHashMap<String, Any?>(map.size)
            for ((key, cfg) in map) {
                val cleanKey = key.trim()
                if (cleanKey.isEmpty()) continue
                out[cleanKey] =
                    linkedMapOf<String, Any?>(
                        "friendly_name" to cfg.friendlyName,
                        "float_output" to cfg.floatOutput,
                        "usb_bit_perfect" to cfg.usbBitPerfect,
                        "usb_uac2_direct" to cfg.usbUac2Direct,
                        "internal_resampler_enabled" to cfg.internalResamplerEnabled,
                        "resampler_phase_mode" to cfg.resamplerPhaseMode.coerceIn(0, 2),
                        "upsampling_mode" to cfg.upsamplingMode.coerceIn(0, 3),
                        "sample_rate_resync_delay_ms" to cfg.sampleRateResyncDelayMs.coerceIn(0, 500),
                        "dsd_lowpass_cutoff_khz" to (if (cfg.dsdLowPassCutoffKhz >= 45) 50 else 30),
                        "dsd_target_pcm_rate_hz" to normalizeDsdRate(cfg.dsdTargetPcmRateHz),
                    )
            }
            return TonewiseCore.stringifyJson(out)
        }

        fun fromJsonMap(raw: String?): MutableMap<String, EndpointOutputSettings> {
            val result = LinkedHashMap<String, EndpointOutputSettings>()
            if (raw.isNullOrBlank()) return result
            runCatching {
                @Suppress("UNCHECKED_CAST")
                val root = TonewiseCore.parseJson(raw) as? Map<String, Any?> ?: return result
                for ((k, v) in root) {
                    val cleanKey = k.trim()
                    if (cleanKey.isEmpty()) continue
                    @Suppress("UNCHECKED_CAST")
                    val obj = v as? Map<String, Any?> ?: continue
                    result[cleanKey] =
                        EndpointOutputSettings(
                            friendlyName =
                                obj["friendly_name"]?.toString()?.takeIf { it.isNotBlank() && it != "null" },
                            floatOutput = obj["float_output"] as? Boolean ?: true,
                            usbBitPerfect = obj["usb_bit_perfect"] as? Boolean ?: false,
                            usbUac2Direct = obj["usb_uac2_direct"] as? Boolean ?: false,
                            internalResamplerEnabled =
                                obj["internal_resampler_enabled"] as? Boolean ?: true,
                            resamplerPhaseMode =
                                ((obj["resampler_phase_mode"] as? Number)?.toInt() ?: 0).coerceIn(0, 2),
                            upsamplingMode =
                                ((obj["upsampling_mode"] as? Number)?.toInt() ?: 0).coerceIn(0, 3),
                            sampleRateResyncDelayMs =
                                ((obj["sample_rate_resync_delay_ms"] as? Number)?.toInt() ?: 0).coerceIn(0, 500),
                            dsdLowPassCutoffKhz =
                                if (((obj["dsd_lowpass_cutoff_khz"] as? Number)?.toInt() ?: 30) >= 45) 50 else 30,
                            dsdTargetPcmRateHz =
                                normalizeDsdRate(
                                    (obj["dsd_target_pcm_rate_hz"] as? Number)?.toInt() ?: 176_400
                                ),
                        )
                }
            }
            return result
        }

        private fun normalizeDsdRate(raw: Int): Int =
            when {
                raw >= 300_000 -> 352_800
                raw >= 120_000 -> 176_400
                else -> 88_200
            }
    }
}

/**
 * Persists and auto-restores [EndpointOutputSettings] per audio output endpoint.
 */
@Singleton
class EndpointSettingsRepository
internal constructor(
    private val prefs: SharedPreferences,
) {
    @Inject
    constructor(
        @ApplicationContext context: Context,
    ) : this(context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE))

    private val mapLock = Any()
    private val settingsByKey: MutableMap<String, EndpointOutputSettings> =
        EndpointOutputSettings.fromJsonMap(prefs.getString(KEY_MAP, null))

    @Volatile var isRestoring: Boolean = false
        private set
    private var lastRestoredSnapshot: EndpointOutputSettings? = null

    private var initialized: Boolean = false

    private val _activeEndpointKey = MutableStateFlow("")
    val activeEndpointKey: StateFlow<String> = _activeEndpointKey

    private val _activeEndpointName = MutableStateFlow("System Output")
    val activeEndpointName: StateFlow<String> = _activeEndpointName

    private val _activeRouteType = MutableStateFlow(OutputRouteType.UNKNOWN)
    val activeRouteType: StateFlow<OutputRouteType> = _activeRouteType

    private val _savedEndpointCount = MutableStateFlow(settingsByKey.size)
    val savedEndpointCount: StateFlow<Int> = _savedEndpointCount

    fun resolveForEndpoint(
        endpointKey: String,
        routeType: OutputRouteType,
        friendlyName: String,
    ): EndpointOutputSettings {
        val cleanKey = endpointKey.trim()
        val cleanName = friendlyName.trim()
        synchronized(mapLock) {
            // 1. Exact key match (case-insensitive)
            val exactKey = settingsByKey.keys.firstOrNull { it.equals(cleanKey, ignoreCase = true) }
            if (exactKey != null) {
                return settingsByKey[exactKey]!!.copy(
                    friendlyName = cleanName.ifEmpty { settingsByKey[exactKey]!!.friendlyName }
                )
            }
            // 2. Fallback match by friendly name (re-key if found so future lookups are O(1))
            if (cleanName.isNotEmpty()) {
                val nameMatchKey =
                    settingsByKey.entries
                        .firstOrNull { (_, v) ->
                            !v.friendlyName.isNullOrBlank() &&
                                v.friendlyName.equals(cleanName, ignoreCase = true)
                        }
                        ?.key
                if (nameMatchKey != null) {
                    val existing = settingsByKey[nameMatchKey]!!
                    val rekeyed = existing.copy(friendlyName = cleanName)
                    if (cleanKey.isNotEmpty() && !nameMatchKey.equals(cleanKey, ignoreCase = true)) {
                        settingsByKey[cleanKey] = rekeyed
                        persistLocked()
                    }
                    return rekeyed
                }
            }
        }
        return EndpointOutputSettings.defaultsFor(routeType, cleanName.ifEmpty { null })
    }

    fun switchActiveEndpoint(
        endpointKey: String,
        routeType: OutputRouteType,
        friendlyName: String,
        playbackSettings: PlaybackSettings,
    ): Boolean {
        val normalizedKey =
            endpointKey.trim().ifEmpty { "${routeType.name}:${friendlyName.trim().lowercase(Locale.ROOT)}" }
        if (initialized && normalizedKey.equals(_activeEndpointKey.value, ignoreCase = true)) {
            return false
        }
        initialized = true
        val resolved = resolveForEndpoint(normalizedKey, routeType, friendlyName)
        isRestoring = true
        try {
            playbackSettings.applyEndpointOutputSettings(resolved)
        } finally {
            isRestoring = false
        }
        val effectiveName = friendlyName.trim().ifEmpty { "System Output" }
        _activeEndpointKey.value = normalizedKey
        _activeEndpointName.value = effectiveName
        _activeRouteType.value = routeType
        synchronized(mapLock) {
            lastRestoredSnapshot = playbackSettings.snapshotEndpointOutputSettings(effectiveName)
            _savedEndpointCount.value = settingsByKey.size
        }
        return true
    }

    fun saveFromPlaybackSettings(playbackSettings: PlaybackSettings) {
        if (isRestoring) return
        val key = _activeEndpointKey.value
        if (key.isBlank()) return
        val snapshot = playbackSettings.snapshotEndpointOutputSettings(_activeEndpointName.value)
        synchronized(mapLock) {
            if (snapshot == lastRestoredSnapshot) return
            lastRestoredSnapshot = null
            val existingKey = settingsByKey.keys.firstOrNull { it.equals(key, ignoreCase = true) }
            if (existingKey != null && existingKey != key) {
                settingsByKey.remove(existingKey)
            }
            settingsByKey[key] = snapshot
            persistLocked()
        }
    }

    fun resetActiveEndpointToDefaults(playbackSettings: PlaybackSettings): EndpointOutputSettings {
        val key = _activeEndpointKey.value
        val name = _activeEndpointName.value
        val route = _activeRouteType.value
        val defaults = EndpointOutputSettings.defaultsFor(route, name.ifEmpty { null })
        synchronized(mapLock) {
            if (key.isNotBlank()) {
                val existingKey = settingsByKey.keys.firstOrNull { it.equals(key, ignoreCase = true) }
                if (existingKey != null) {
                    settingsByKey.remove(existingKey)
                    persistLocked()
                }
            }
        }
        isRestoring = true
        try {
            playbackSettings.applyEndpointOutputSettings(defaults)
        } finally {
            isRestoring = false
        }
        synchronized(mapLock) {
            lastRestoredSnapshot = playbackSettings.snapshotEndpointOutputSettings(name)
        }
        return defaults
    }

    private fun persistLocked() {
        val json = EndpointOutputSettings.toJsonMap(settingsByKey)
        prefs.edit { putString(KEY_MAP, json) }
        _savedEndpointCount.value = settingsByKey.size
    }

    companion object {
        private const val PREFS_NAME = "tonewise_endpoint_output_settings"
        private const val KEY_MAP = "endpoint_output_map_v1"
    }
}
