/*
 * Copyright (c) 2023 Auxio Project
 * PlaybackSettings.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.playback

import android.content.Context
import androidx.core.content.edit
import dagger.hilt.android.qualifiers.ApplicationContext
import javax.inject.Inject
import com.shawnshi.tonewise.IntegerTable
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.playback.replaygain.ReplayGainMode
import com.shawnshi.tonewise.playback.replaygain.ReplayGainPreAmp
import com.shawnshi.tonewise.settings.Settings
import timber.log.Timber as L

/**
 * User configuration specific to the playback system.
 *
 * @author Alexander Capehart (OxygenCobalt)
 */
interface PlaybackSettings : Settings<PlaybackSettings.Listener> {
    /** The action to display on the playback bar. */
    val barAction: ActionMode
    /** Whether to start playback when a headset is plugged in. */
    val headsetAutoplay: Boolean
    /** The current ReplayGain configuration. */
    val replayGainMode: ReplayGainMode
    /** The current ReplayGain pre-amp configuration. */
    var replayGainPreAmp: ReplayGainPreAmp
    /** How to play a song from a general list of songs, specified by [PlaySong] */
    val playInListWith: PlaySong
    /**
     * How to play a song from a parent item, specified by [PlaySong]. Null if to delegate to the UI
     * context.
     */
    val inParentPlaybackMode: PlaySong?
    /** Whether to keep shuffle on when playing a new Song. */
    val keepShuffle: Boolean
    /** Whether to rewind when the skip previous button is pressed before skipping back. */
    val rewindWithPrev: Boolean
    /** Whether a song should pause after every repeat. */
    val pauseOnRepeat: Boolean
    /** Whether to maintain the play/pause state when skipping or editing the queue */
    val rememberPause: Boolean
    /** Whether to always exit when task is removed, even if playing. */
    val exitOnTaskRemoval: Boolean
    /** Whether to enable 32-bit float PCM output pipeline in Media3 AudioSink. */
    val floatOutput: Boolean
    /** Update whether 32-bit float PCM output pipeline is enabled. */
    fun setFloatOutput(enabled: Boolean) {}
    /** Whether to request Android 14+ MIXER_BEHAVIOR_BIT_PERFECT when a USB DAC is attached. */
    val usbBitPerfect: Boolean

    /** Update whether USB DAC hardware bit-perfect mode is requested. */
    fun setUsbBitPerfect(enabled: Boolean) {}

    /** Whether positive ReplayGain is clamped using REPLAYGAIN_*_PEAK tags to prevent clipping. */
    val replayGainPreventClipping: Boolean
        get() = true

    /** Update whether peak-aware ReplayGain anti-clipping is enabled. */
    fun setReplayGainPreventClipping(enabled: Boolean) {}

    /** Target integrated loudness in LUFS for ReplayGain playback (-18 LUFS Hi-Fi, -14 LUFS streaming). */
    val replayGainTargetLufs: Float
        get() = -18f

    /** Update target ReplayGain loudness preset in LUFS (clamped -23..-10). */
    fun setReplayGainTargetLufs(lufs: Float) {}

    /** Whether to run Rust high-precision resampling when AudioFlinger locks output rate (e.g. 48 kHz). */
    val internalResamplerEnabled: Boolean
        get() = true

    /** Update whether internal Rust resampling is enabled. */
    fun setInternalResamplerEnabled(enabled: Boolean) {}

    /** Whether to attempt Tier-1 user-space USB Audio Class 2.0 (UAC2) direct streaming. */
    val usbUac2Direct: Boolean
        get() = false

    /** Update whether Tier-1 user-space UAC2 direct streaming is enabled. */
    fun setUsbUac2Direct(enabled: Boolean) {}

    /** Resampler filter phase mode: 0 = LinearPhase, 1 = Apodizing, 2 = MinimumPhase. */
    val resamplerPhaseMode: Int
        get() = 0

    /** Update internal Rust resampler filter phase mode (clamped 0..2). */
    fun setResamplerPhaseMode(mode: Int) {}

    /** USB DAC integer-multiple upsampling mode: 0 = Off, 1 = 2x, 2 = 4x, 3 = Max. */
    val upsamplingMode: Int
        get() = 0

    /** Update USB DAC integer-multiple upsampling mode (clamped 0..3). */
    fun setUpsamplingMode(mode: Int) {}

    /** Leading silence delay (ms) inserted when output sample rate changes (0..500). */
    val sampleRateResyncDelayMs: Int
        get() = 0

    /** Update leading silence delay (ms) on sample-rate switch (clamped 0..500). */
    fun setSampleRateResyncDelayMs(ms: Int) {}

    /** DSD-to-PCM low-pass decimation filter cutoff in kHz (30 or 50). */
    val dsdLowPassCutoffKhz: Int
        get() = 30

    /** Update DSD low-pass cutoff (30 or 50 kHz). */
    fun setDsdLowPassCutoffKhz(khz: Int) {}

    /** DSD-to-PCM target output sample rate in Hz (88200, 176400, or 352800). */
    val dsdTargetPcmRateHz: Int
        get() = 176_400

    /** Update DSD-to-PCM target output sample rate in Hz. */
    fun setDsdTargetPcmRateHz(rateHz: Int) {}

    /** Snapshot the 9 audio-output settings for per-device memory persistence. */
    fun snapshotEndpointOutputSettings(friendlyName: String?):
        com.shawnshi.tonewise.playback.audio.EndpointOutputSettings =
        com.shawnshi.tonewise.playback.audio.EndpointOutputSettings(
            friendlyName = friendlyName,
            floatOutput = floatOutput,
            usbBitPerfect = usbBitPerfect,
            usbUac2Direct = usbUac2Direct,
            internalResamplerEnabled = internalResamplerEnabled,
            resamplerPhaseMode = resamplerPhaseMode,
            upsamplingMode = upsamplingMode,
            sampleRateResyncDelayMs = sampleRateResyncDelayMs,
            dsdLowPassCutoffKhz = dsdLowPassCutoffKhz,
            dsdTargetPcmRateHz = dsdTargetPcmRateHz,
        )

    /** Atomically apply a restored per-device audio-output settings snapshot. */
    fun applyEndpointOutputSettings(
        settings: com.shawnshi.tonewise.playback.audio.EndpointOutputSettings
    ) {
        setFloatOutput(settings.floatOutput)
        setUsbBitPerfect(settings.usbBitPerfect)
        setUsbUac2Direct(settings.usbUac2Direct)
        setInternalResamplerEnabled(settings.internalResamplerEnabled)
        setResamplerPhaseMode(settings.resamplerPhaseMode)
        setUpsamplingMode(settings.upsamplingMode)
        setSampleRateResyncDelayMs(settings.sampleRateResyncDelayMs)
        setDsdLowPassCutoffKhz(settings.dsdLowPassCutoffKhz)
        setDsdTargetPcmRateHz(settings.dsdTargetPcmRateHz)
    }

    interface Listener {
        /** Called when one of the ReplayGain configurations have changed. */
        fun onReplayGainSettingsChanged() {}

        /** Called when [barAction] has changed. */
        fun onBarActionChanged() {}

        /** Called when [pauseOnRepeat] has changed. */
        fun onPauseOnRepeatChanged() {}

        /** Called when audio output preferences ([floatOutput] / [usbBitPerfect]) have changed. */
        fun onAudioOutputSettingsChanged() {}
    }
}

class PlaybackSettingsImpl @Inject constructor(@ApplicationContext context: Context) :
    Settings.Impl<PlaybackSettings.Listener>(context), PlaybackSettings {
    override val playInListWith: PlaySong
        get() =
            PlaySong.fromIntCode(
                sharedPreferences.getInt(
                    getString(R.string.set_key_play_in_list_with),
                    Int.MIN_VALUE,
                )
            ) ?: PlaySong.FromAll

    override val inParentPlaybackMode: PlaySong?
        get() =
            PlaySong.fromIntCode(
                sharedPreferences.getInt(
                    getString(R.string.set_key_play_in_parent_with),
                    Int.MIN_VALUE,
                )
            )

    override val barAction: ActionMode
        get() =
            ActionMode.fromIntCode(
                sharedPreferences.getInt(getString(R.string.set_key_bar_action), Int.MIN_VALUE)
            ) ?: ActionMode.NEXT

    override val headsetAutoplay: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_headset_autoplay), false)

    override val replayGainMode: ReplayGainMode
        get() =
            ReplayGainMode.fromIntCode(
                sharedPreferences.getInt(getString(R.string.set_key_replay_gain), Int.MIN_VALUE)
            ) ?: ReplayGainMode.DYNAMIC

    override var replayGainPreAmp: ReplayGainPreAmp
        get() =
            ReplayGainPreAmp(
                sharedPreferences.getFloat(getString(R.string.set_key_pre_amp_with), 0f),
                sharedPreferences.getFloat(getString(R.string.set_key_pre_amp_without), 0f),
            )
        set(value) {
            sharedPreferences.edit {
                putFloat(getString(R.string.set_key_pre_amp_with), value.with)
                putFloat(getString(R.string.set_key_pre_amp_without), value.without)
                apply()
            }
        }

    override val keepShuffle: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_keep_shuffle), true)

    override val rewindWithPrev: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_rewind_prev), true)

    override val pauseOnRepeat: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_repeat_pause), false)

    override val rememberPause: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_remember_pause), false)

    override val exitOnTaskRemoval: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_task_exit), false)

    override val floatOutput: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_float_output), true)

    override fun setFloatOutput(enabled: Boolean) {
        sharedPreferences.edit {
            putBoolean(getString(R.string.set_key_float_output), enabled)
        }
    }

    override val usbBitPerfect: Boolean
        get() = sharedPreferences.getBoolean(getString(R.string.set_key_usb_bit_perfect), true)

    override fun setUsbBitPerfect(enabled: Boolean) {
        sharedPreferences.edit {
            putBoolean(getString(R.string.set_key_usb_bit_perfect), enabled)
        }
    }

    override val replayGainPreventClipping: Boolean
        get() = sharedPreferences.getBoolean(KEY_REPLAY_GAIN_PREVENT_CLIPPING, true)

    override fun setReplayGainPreventClipping(enabled: Boolean) {
        sharedPreferences.edit {
            putBoolean(KEY_REPLAY_GAIN_PREVENT_CLIPPING, enabled)
        }
    }

    override val replayGainTargetLufs: Float
        get() {
            val raw = sharedPreferences.all[KEY_REPLAY_GAIN_TARGET_LUFS]
            val f =
                when (raw) {
                    is Float -> raw
                    is Number -> raw.toFloat()
                    is String -> raw.toFloatOrNull() ?: -18f
                    else -> -18f
                }
            return (if (f.isFinite()) f else -18f).coerceIn(-23f, -10f)
        }

    override fun setReplayGainTargetLufs(lufs: Float) {
        val safe = if (lufs.isFinite()) lufs.coerceIn(-23f, -10f) else -18f
        sharedPreferences.edit {
            putFloat(KEY_REPLAY_GAIN_TARGET_LUFS, safe)
        }
    }

    override val internalResamplerEnabled: Boolean
        get() = sharedPreferences.getBoolean(KEY_INTERNAL_RESAMPLER_ENABLED, true)

    override fun setInternalResamplerEnabled(enabled: Boolean) {
        sharedPreferences.edit {
            putBoolean(KEY_INTERNAL_RESAMPLER_ENABLED, enabled)
        }
    }

    override val usbUac2Direct: Boolean
        get() = sharedPreferences.getBoolean(KEY_USB_UAC2_DIRECT, false)

    override fun setUsbUac2Direct(enabled: Boolean) {
        sharedPreferences.edit {
            putBoolean(KEY_USB_UAC2_DIRECT, enabled)
        }
    }

    override val resamplerPhaseMode: Int
        get() = readIntPrefCompat(KEY_RESAMPLER_PHASE_MODE, 0).coerceIn(0, 2)

    override fun setResamplerPhaseMode(mode: Int) {
        sharedPreferences.edit {
            putInt(KEY_RESAMPLER_PHASE_MODE, mode.coerceIn(0, 2))
        }
    }

    override val upsamplingMode: Int
        get() = readIntPrefCompat(KEY_UPSAMPLING_MODE, 0).coerceIn(0, 3)

    override fun setUpsamplingMode(mode: Int) {
        sharedPreferences.edit {
            putInt(KEY_UPSAMPLING_MODE, mode.coerceIn(0, 3))
        }
    }

    override val sampleRateResyncDelayMs: Int
        get() = readIntPrefCompat(KEY_SAMPLE_RATE_RESYNC_DELAY_MS, 0).coerceIn(0, 500)

    override fun setSampleRateResyncDelayMs(ms: Int) {
        sharedPreferences.edit {
            putInt(KEY_SAMPLE_RATE_RESYNC_DELAY_MS, ms.coerceIn(0, 500))
        }
    }

    override val dsdLowPassCutoffKhz: Int
        get() {
            val raw = readIntPrefCompat(KEY_DSD_LOWPASS_CUTOFF_KHZ, 30)
            return if (raw >= 45) 50 else 30
        }

    override fun setDsdLowPassCutoffKhz(khz: Int) {
        sharedPreferences.edit {
            putInt(KEY_DSD_LOWPASS_CUTOFF_KHZ, if (khz >= 45) 50 else 30)
        }
    }

    override val dsdTargetPcmRateHz: Int
        get() {
            val raw = readIntPrefCompat(KEY_DSD_TARGET_PCM_RATE_HZ, 176_400)
            return when {
                raw >= 300_000 -> 352_800
                raw >= 120_000 -> 176_400
                else -> 88_200
            }
        }

    override fun setDsdTargetPcmRateHz(rateHz: Int) {
        val safe =
            when {
                rateHz >= 300_000 -> 352_800
                rateHz >= 120_000 -> 176_400
                else -> 88_200
            }
        sharedPreferences.edit {
            putInt(KEY_DSD_TARGET_PCM_RATE_HZ, safe)
        }
    }

    override fun applyEndpointOutputSettings(
        settings: com.shawnshi.tonewise.playback.audio.EndpointOutputSettings
    ) {
        val safeDsdRate =
            when {
                settings.dsdTargetPcmRateHz >= 300_000 -> 352_800
                settings.dsdTargetPcmRateHz >= 120_000 -> 176_400
                else -> 88_200
            }
        sharedPreferences.edit {
            putBoolean(getString(R.string.set_key_float_output), settings.floatOutput)
            putBoolean(getString(R.string.set_key_usb_bit_perfect), settings.usbBitPerfect)
            putBoolean(KEY_USB_UAC2_DIRECT, settings.usbUac2Direct)
            putBoolean(KEY_INTERNAL_RESAMPLER_ENABLED, settings.internalResamplerEnabled)
            putInt(KEY_RESAMPLER_PHASE_MODE, settings.resamplerPhaseMode.coerceIn(0, 2))
            putInt(KEY_UPSAMPLING_MODE, settings.upsamplingMode.coerceIn(0, 3))
            putInt(KEY_SAMPLE_RATE_RESYNC_DELAY_MS, settings.sampleRateResyncDelayMs.coerceIn(0, 500))
            putInt(KEY_DSD_LOWPASS_CUTOFF_KHZ, if (settings.dsdLowPassCutoffKhz >= 45) 50 else 30)
            putInt(KEY_DSD_TARGET_PCM_RATE_HZ, safeDsdRate)
        }
    }

    private fun readIntPrefCompat(key: String, defaultValue: Int): Int {
        return when (val raw = sharedPreferences.all[key]) {
            is Int -> raw
            is Number -> raw.toInt()
            is String -> raw.toIntOrNull() ?: defaultValue
            else -> defaultValue
        }
    }

    override fun migrate() {
        // MusicMode was converted to PlaySong in 3.2.0
        fun Int.migrateMusicMode() =
            when (this) {
                IntegerTable.MUSIC_MODE_SONGS -> PlaySong.FromAll
                IntegerTable.MUSIC_MODE_ALBUMS -> PlaySong.FromAlbum
                IntegerTable.MUSIC_MODE_ARTISTS -> PlaySong.FromArtist(null)
                IntegerTable.MUSIC_MODE_GENRES -> PlaySong.FromGenre(null)
                else -> null
            }

        if (sharedPreferences.contains(OLD_KEY_LIB_MUSIC_PLAYBACK_MODE)) {
            L.d("Migrating $OLD_KEY_LIB_MUSIC_PLAYBACK_MODE")

            val mode =
                sharedPreferences
                    .getInt(OLD_KEY_LIB_MUSIC_PLAYBACK_MODE, Int.MIN_VALUE)
                    .migrateMusicMode()

            sharedPreferences.edit {
                putInt(
                    getString(R.string.set_key_play_in_list_with),
                    mode?.intCode ?: Int.MIN_VALUE,
                )
                remove(OLD_KEY_LIB_MUSIC_PLAYBACK_MODE)
                apply()
            }
        }

        if (sharedPreferences.contains(OLD_KEY_DETAIL_MUSIC_PLAYBACK_MODE)) {
            L.d("Migrating $OLD_KEY_DETAIL_MUSIC_PLAYBACK_MODE")

            val mode =
                sharedPreferences
                    .getInt(OLD_KEY_DETAIL_MUSIC_PLAYBACK_MODE, Int.MIN_VALUE)
                    .migrateMusicMode()

            sharedPreferences.edit {
                putInt(
                    getString(R.string.set_key_play_in_parent_with),
                    mode?.intCode ?: Int.MIN_VALUE,
                )
                remove(OLD_KEY_DETAIL_MUSIC_PLAYBACK_MODE)
                apply()
            }
        }
    }

    override fun onSettingChanged(key: String, listener: PlaybackSettings.Listener) {
        when (key) {
            getString(R.string.set_key_replay_gain),
            getString(R.string.set_key_pre_amp_with),
            getString(R.string.set_key_pre_amp_without),
            KEY_REPLAY_GAIN_PREVENT_CLIPPING,
            KEY_REPLAY_GAIN_TARGET_LUFS -> {
                L.d("Dispatching ReplayGain setting change")
                listener.onReplayGainSettingsChanged()
            }
            getString(R.string.set_key_bar_action) -> {
                L.d("Dispatching bar action change")
                listener.onBarActionChanged()
            }
            getString(R.string.set_key_repeat_pause) -> {
                L.d("Dispatching pause on repeat change")
                listener.onPauseOnRepeatChanged()
            }
            getString(R.string.set_key_float_output),
            getString(R.string.set_key_usb_bit_perfect),
            KEY_INTERNAL_RESAMPLER_ENABLED,
            KEY_RESAMPLER_PHASE_MODE,
            KEY_UPSAMPLING_MODE,
            KEY_SAMPLE_RATE_RESYNC_DELAY_MS,
            KEY_USB_UAC2_DIRECT,
            KEY_DSD_LOWPASS_CUTOFF_KHZ,
            KEY_DSD_TARGET_PCM_RATE_HZ -> {
                L.d("Dispatching audio output setting change")
                listener.onAudioOutputSettingsChanged()
            }
        }
    }

    private companion object {
        const val KEY_REPLAY_GAIN_PREVENT_CLIPPING = "tonewise_replay_gain_prevent_clipping"
        const val KEY_REPLAY_GAIN_TARGET_LUFS = "tonewise_replay_gain_target_lufs"
        const val KEY_INTERNAL_RESAMPLER_ENABLED = "tonewise_internal_resampler_enabled"
        const val KEY_RESAMPLER_PHASE_MODE = "tonewise_resampler_phase_mode"
        const val KEY_UPSAMPLING_MODE = "tonewise_upsampling_mode"
        const val KEY_SAMPLE_RATE_RESYNC_DELAY_MS = "tonewise_sample_rate_resync_delay_ms"
        const val KEY_USB_UAC2_DIRECT = "tonewise_usb_uac2_direct"
        const val KEY_DSD_LOWPASS_CUTOFF_KHZ = "tonewise_dsd_lowpass_cutoff_khz"
        const val KEY_DSD_TARGET_PCM_RATE_HZ = "tonewise_dsd_target_pcm_rate_hz"
        const val OLD_KEY_LIB_MUSIC_PLAYBACK_MODE = "auxio_library_playback_mode"
        const val OLD_KEY_DETAIL_MUSIC_PLAYBACK_MODE = "auxio_detail_playback_mode"
    }
}
