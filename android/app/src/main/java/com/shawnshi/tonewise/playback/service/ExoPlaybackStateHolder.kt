/*
 * Copyright (c) 2024 Auxio Project
 * ExoPlaybackStateHolder.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.playback.service

import android.content.Context
import android.content.Intent
import android.media.audiofx.AudioEffect
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.OpenableColumns
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.decoder.ffmpeg.FfmpegAudioRenderer
import androidx.media3.exoplayer.BaseRenderer
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.RenderersFactory
import androidx.media3.exoplayer.analytics.AnalyticsListener
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.DefaultAudioSink
import androidx.media3.exoplayer.audio.MediaCodecAudioRenderer
import androidx.media3.exoplayer.mediacodec.MediaCodecSelector
import androidx.media3.exoplayer.source.MediaSource
import dagger.hilt.android.qualifiers.ApplicationContext
import java.util.concurrent.atomic.AtomicLong
import javax.inject.Inject
import javax.inject.Provider
import kotlin.math.abs
import kotlin.time.Duration.Companion.milliseconds
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.coroutines.yield
import com.shawnshi.tonewise.image.ImageSettings
import com.shawnshi.tonewise.music.ClassicalWorkKey
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.audio.AudioOutputManager
import com.shawnshi.tonewise.playback.audio.EndpointSettingsRepository
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayConnectionState
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayDelegatingAudioSink
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayDiscoveryManager
import com.shawnshi.tonewise.playback.audio.uac2.Uac2DelegatingAudioSink
import com.shawnshi.tonewise.playback.audio.uac2.Uac2UsbSession
import com.shawnshi.tonewise.playback.audio.OutputPipelineTarget
import com.shawnshi.tonewise.playback.dsp.DspRepository
import com.shawnshi.tonewise.playback.persist.PersistenceRepository
import com.shawnshi.tonewise.playback.persist.PlayCountRepository
import com.shawnshi.tonewise.playback.replaygain.ReplayGainAudioProcessor
import com.shawnshi.tonewise.playback.sleep.SleepTimerController
import com.shawnshi.tonewise.playback.sleep.SleepTimerMode
import com.shawnshi.tonewise.playback.state.ClassicalSessionShuffleLock
import com.shawnshi.tonewise.playback.state.DeferredPlayback
import com.shawnshi.tonewise.playback.state.PlaybackCommand
import com.shawnshi.tonewise.playback.state.PlaybackStateHolder
import com.shawnshi.tonewise.playback.state.PlaybackStateManager
import com.shawnshi.tonewise.playback.state.Progression
import com.shawnshi.tonewise.playback.state.RawQueue
import com.shawnshi.tonewise.playback.state.RepeatMode
import com.shawnshi.tonewise.playback.state.ShuffleMode
import com.shawnshi.tonewise.playback.state.StateAck
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.sync.LastFmRepository
import org.oxycblt.musikr.Music
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Song
import timber.log.Timber as L

@OptIn(UnstableApi::class)
class ExoPlaybackStateHolder(
    private val context: Context,
    private val player: ExoPlayer,
    private val playbackManager: PlaybackStateManager,
    private val persistenceRepository: PersistenceRepository,
    private val playCountRepository: PlayCountRepository,
    private val playbackSettings: PlaybackSettings,
    private val commandFactory: PlaybackCommand.Factory,
    private val ffmpegReplayGainProcessor: ReplayGainAudioProcessor,
    private val mediaCodecReplayGainProcessor: ReplayGainAudioProcessor,
    private val audioOutputManager: AudioOutputManager,
    private val dspRepository: DspRepository,
    private val musicRepository: MusicRepository,
    private val imageSettings: ImageSettings,
    private val lastFmRepository: LastFmRepository,
    private val sleepTimerController: SleepTimerController,
    private val lanSyncRepository: LanSyncRepository,
    private val ffmpegSink: DefaultAudioSink? = null,
    private val mediaCodecSink: DefaultAudioSink? = null,
    private val uac2Session: Uac2UsbSession? = null,
    private val airPlayDiscoveryManager: AirPlayDiscoveryManager? = null,
    private val endpointSettingsRepository: EndpointSettingsRepository? = null,
) :
    PlaybackStateHolder,
    Player.Listener,
    MusicRepository.UpdateListener,
    PlaybackSettings.Listener,
    ImageSettings.Listener {
    private val saveJob = SupervisorJob()
    private val SYNC_WORK_SHUFFLE_THRESHOLD = 2048
    private val saveScope = CoroutineScope(Dispatchers.IO + saveJob)
    private val restoreScope = CoroutineScope(Dispatchers.IO + saveJob)
    private val mainScope = CoroutineScope(Dispatchers.Main.immediate + saveJob)
    private var currentSaveJob: Job? = null
    private var shuffleBuildJob: Job? = null
    private val shuffleGen = AtomicLong(0L)
    private val audioUnderrunCount = AtomicLong(0L)
    private val telemetryPlayingFlow = MutableStateFlow(false)
    @Volatile private var released = false
    private var openAudioEffectSession = false
    private var activePlaySong: Song? = null
    private var accumulatedPlayMs = 0L
    private var playStartElapsedMs: Long? = null
    private var activePlayStartEpochSec: Long? = null
    private var lastNowPlayingUid: Music.UID? = null
    private var countedCurrentPlay = false
    private var currentDecoderName: String? = null
    private var lastAppliedPipelineTarget: OutputPipelineTarget? = null
    private var consecutiveErrorCount = 0
    private var lastMediaItemIndex: Int = C.INDEX_UNSET
    private val transportOpGen = AtomicLong(0L)
    private var pendingTransportJob: Job? = null
    private var usbPermissionReceiverRegistered: Boolean = false
    private val classicalShuffleLock = ClassicalSessionShuffleLock()
    private val usbPermissionReceiver =
        object : android.content.BroadcastReceiver() {
            override fun onReceive(context: Context?, intent: Intent?) {
                if (intent?.action == Uac2UsbSession.ACTION_USB_PERMISSION) {
                    val granted = intent.getBooleanExtra(android.hardware.usb.UsbManager.EXTRA_PERMISSION_GRANTED, false)
                    if (granted) {
                        audioOutputManager.refreshRoute()
                    }
                }
            }
        }
    private val analyticsListener =
        object : AnalyticsListener {
            override fun onAudioDecoderInitialized(
                eventTime: AnalyticsListener.EventTime,
                decoderName: String,
                initializedTimestampMs: Long,
                initializationDurationMs: Long,
            ) {
                currentDecoderName = decoderName
                syncSignalPath(player.currentMediaItem?.song)
            }

            override fun onAudioInputFormatChanged(
                eventTime: AnalyticsListener.EventTime,
                format: androidx.media3.common.Format,
                decoderReuseEvaluation: androidx.media3.exoplayer.DecoderReuseEvaluation?,
            ) {
                syncSignalPath(player.currentMediaItem?.song)
            }

            override fun onAudioTrackInitialized(
                eventTime: AnalyticsListener.EventTime,
                audioTrackConfig: AudioSink.AudioTrackConfig,
            ) {
                audioOutputManager.updateAudioTrackConfig(
                    encoding = audioTrackConfig.encoding,
                    sampleRateHz = audioTrackConfig.sampleRate,
                    channelCount = Integer.bitCount(audioTrackConfig.channelConfig),
                )
                syncSignalPath(player.currentMediaItem?.song)
            }

            override fun onAudioUnderrun(
                eventTime: AnalyticsListener.EventTime,
                bufferSize: Int,
                bufferSizeMs: Long,
                elapsedSinceLastFeedMs: Long,
            ) {
                val count = audioUnderrunCount.incrementAndGet()
                val snap = audioOutputManager.signalPath.value
                audioOutputManager.updateAudioHealth(
                    snap.peakTruePeakDb,
                    snap.limiterGrDb,
                    count,
                    snap.truePeakClipCount,
                )
            }
        }

    var sessionOngoing = false
        private set

    val wantsPlayback: Boolean
        get() = player.playWhenReady

    override val isClassicalShuffleLocked: Boolean
        get() = classicalShuffleLock.isLocked

    fun attach() {
        playbackManager.registerStateHolder(this)
        musicRepository.addUpdateListener(this)
        player.addListener(this)
        player.addAnalyticsListener(analyticsListener)
        ffmpegReplayGainProcessor.attach()
        mediaCodecReplayGainProcessor.attach()
        ffmpegReplayGainProcessor.setResamplerStateListener {
            syncInternalResamplerBadge()
        }
        mediaCodecReplayGainProcessor.setResamplerStateListener {
            syncInternalResamplerBadge()
        }
        audioOutputManager.registerVolumeAttenuationListener { attenDb ->
            ffmpegReplayGainProcessor.setIso226VolumeAttenuationDb(attenDb)
            mediaCodecReplayGainProcessor.setIso226VolumeAttenuationDb(attenDb)
            if (uac2Session?.isOpen == true) {
                uac2Session.setHardwareVolumeDb(attenDb)
            }
            if (airPlayDiscoveryManager?.activeDevice?.value != null) {
                airPlayDiscoveryManager.setVolumeAttenuationDb(attenDb)
            }
        }
        if (airPlayDiscoveryManager != null) {
            mainScope.launch {
                airPlayDiscoveryManager.connectionState.collect { st ->
                    when (st) {
                        is AirPlayConnectionState.Connected -> {
                            audioOutputManager.setActiveAirPlayDevice(st.device, st.timingProtocol)
                        }
                        is AirPlayConnectionState.Disconnected,
                        is AirPlayConnectionState.Error -> {
                            audioOutputManager.setActiveAirPlayDevice(null, null)
                        }
                        is AirPlayConnectionState.Connecting -> {}
                    }
                }
            }
        }
        if (!usbPermissionReceiverRegistered) {
            runCatching {
                androidx.core.content.ContextCompat.registerReceiver(
                    context,
                    usbPermissionReceiver,
                    android.content.IntentFilter(Uac2UsbSession.ACTION_USB_PERMISSION),
                    androidx.core.content.ContextCompat.RECEIVER_NOT_EXPORTED,
                )
                usbPermissionReceiverRegistered = true
            }
        }
        audioOutputManager.registerRouteDetailListener { routeType, targetResampleRate ->
            ffmpegReplayGainProcessor.setActiveOutputRoute(routeType, targetResampleRate)
            mediaCodecReplayGainProcessor.setActiveOutputRoute(routeType, targetResampleRate)
        }
        audioOutputManager.registerPipelineTargetListener { target ->
            ffmpegSink?.setEnableFloatOutput(target.enableFloatOutput)
            ffmpegSink?.setEnableIntegerHighResPassthrough(
                target.enableIntegerHighResPassthrough,
                target.preferredIntegerEncoding,
            )
            mediaCodecSink?.setEnableFloatOutput(target.enableFloatOutput)
            mediaCodecSink?.setEnableIntegerHighResPassthrough(
                target.enableIntegerHighResPassthrough,
                target.preferredIntegerEncoding,
            )
            val prev = lastAppliedPipelineTarget
            lastAppliedPipelineTarget = target
            if (prev != null && prev != target) {
                mainScope.launch {
                    if (!released && player.playbackState != Player.STATE_IDLE && player.currentMediaItem != null) {
                        val resumePos = player.currentPosition.coerceAtLeast(0L)
                        val resumeIndex = player.currentMediaItemIndex
                        val resumePlay = player.playWhenReady
                        player.stop()
                        player.prepare()
                        if (resumeIndex != C.INDEX_UNSET) {
                            player.seekTo(resumeIndex, resumePos)
                        }
                        player.playWhenReady = resumePlay
                    }
                }
            }
        }
        audioOutputManager.registerClipResetCallback {
            ffmpegReplayGainProcessor.resetTruePeakClipCount()
            mediaCodecReplayGainProcessor.resetTruePeakClipCount()
        }
        audioOutputManager.start { bitPerfect ->
            ffmpegReplayGainProcessor.setBypassed(bitPerfect)
            mediaCodecReplayGainProcessor.setBypassed(bitPerfect)
            reconcileAudioEffectSession(bitPerfect)
        }
        mainScope.launch {
            dspRepository.config
                .map {
                    listOf(
                        it.enabled,
                        it.externalBridgeMode,
                        it.crossfeedEnabled,
                        it.crossfeedModel,
                        it.headroomDb,
                        it.nightDrcStrength,
                        it.resolvedNoiseShapingMode(),
                        it.limiterEnabled,
                        it.iso226Enabled,
                        it.iso226RefSplDb,
                        it.firWavPath,
                        it.firDryWetMix,
                    )
                }
                .distinctUntilChanged()
                .drop(1)
                .collect { audioOutputManager.refreshRoute() }
        }
        mainScope.launch {
            var lastLoadedFirPath: String? = null
            dspRepository.config
                .map { it.firWavPath to it.firDryWetMix }
                .distinctUntilChanged()
                .collect { (path, mix) ->
                    if (path.isNullOrBlank()) {
                        if (lastLoadedFirPath != null) {
                            lastLoadedFirPath = null
                            ffmpegReplayGainProcessor.clearFirImpulse()
                            mediaCodecReplayGainProcessor.clearFirImpulse()
                        }
                    } else if (path != lastLoadedFirPath) {
                        lastLoadedFirPath = path
                        val ir =
                            withContext(Dispatchers.IO) {
                                com.shawnshi.tonewise.playback.dsp.FirImpulseLoader.loadFromFile(java.io.File(path))
                            }
                        if (!released && dspRepository.config.value.firWavPath == path) {
                            if (ir != null) {
                                ffmpegReplayGainProcessor.loadFirImpulse(ir.left, ir.right, ir.sampleRateHz, mix)
                                mediaCodecReplayGainProcessor.loadFirImpulse(ir.left, ir.right, ir.sampleRateHz, mix)
                            } else {
                                ffmpegReplayGainProcessor.clearFirImpulse()
                                mediaCodecReplayGainProcessor.clearFirImpulse()
                            }
                        }
                    } else {
                        ffmpegReplayGainProcessor.setFirDryWetMix(mix)
                        mediaCodecReplayGainProcessor.setFirDryWetMix(mix)
                    }
                }
        }
        mainScope.launch {
            dspRepository.activeContentResolution
                .drop(1)
                .collect { audioOutputManager.refreshRoute() }
        }
        mainScope.launch {
            var lastHandledSleepExpiryMs = sleepTimerController.state.value.expiredEpochMs
            sleepTimerController.state.collect { st ->
                player.volume = if (st.mode == SleepTimerMode.OFF) 1f else st.fadeGain.coerceIn(0f, 1f)
                updatePauseAtEndOfMediaItems()
                if (st.expiredEpochMs > lastHandledSleepExpiryMs) {
                    lastHandledSleepExpiryMs = st.expiredEpochMs
                    player.playWhenReady = false
                    player.volume = 1f
                    deferSave()
                }
            }
        }
        mainScope.launch {
            while (!released) {
                if (!player.isPlaying) {
                    telemetryPlayingFlow.first { it || released }
                    if (released) break
                }
                delay(900L)
                if (!released && player.isPlaying) {
                    val fSnap = ffmpegReplayGainProcessor.readAndResetTelemetry()
                    val mSnap = mediaCodecReplayGainProcessor.readAndResetTelemetry()
                    val peakDb = maxOf(fSnap.peakTruePeakDb, mSnap.peakTruePeakDb)
                    val grDb = minOf(fSnap.limiterGrDb, mSnap.limiterGrDb)
                    val clipCount = fSnap.truePeakClipCount + mSnap.truePeakClipCount
                    audioOutputManager.updateAudioHealth(
                        peakDb,
                        grDb,
                        audioUnderrunCount.get(),
                        clipCount,
                    )
                }
            }
        }
        playbackSettings.registerListener(this)
        imageSettings.registerListener(this)
    }

    fun release() {
        released = true
        telemetryPlayingFlow.value = false
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()
        flushActivePlayTime()
        commitPlayCountIfQualified(completedNaturally = false)
        if (sessionOngoing) {
            val state = playbackManager.toSavedState()
            runCatching {
                runBlocking(Dispatchers.IO) {
                    withTimeoutOrNull(500L) {
                        persistenceRepository.saveState(state)
                    }
                }
            }
        }
        saveJob.cancel()
        pendingTransportJob?.cancel()
        transportOpGen.incrementAndGet()
        if (usbPermissionReceiverRegistered) {
            runCatching { context.unregisterReceiver(usbPermissionReceiver) }
            usbPermissionReceiverRegistered = false
        }
        playbackManager.unregisterStateHolder(this)
        musicRepository.removeUpdateListener(this)
        player.removeListener(this)
        player.removeAnalyticsListener(analyticsListener)
        player.release()
        audioOutputManager.stop()
        uac2Session?.close()
        airPlayDiscoveryManager?.disconnect()
        ffmpegReplayGainProcessor.setResamplerStateListener(null)
        mediaCodecReplayGainProcessor.setResamplerStateListener(null)
        ffmpegReplayGainProcessor.release()
        mediaCodecReplayGainProcessor.release()
        imageSettings.unregisterListener(this)
        playbackSettings.unregisterListener(this)
    }

    override var parent: MusicParent? = null
        private set

    override val progression: Progression
        get() {
            val mediaItem = player.currentMediaItem ?: return Progression.nil()
            val duration = mediaItem.mediaMetadata.extras?.getLong("durationMs") ?: Long.MAX_VALUE
            val clampedPosition = player.currentPosition.coerceAtLeast(0).coerceAtMost(duration)
            val effectivePlayWhenReady =
                player.playWhenReady &&
                    player.playbackSuppressionReason != Player.PLAYBACK_SUPPRESSION_REASON_TRANSIENT_AUDIO_FOCUS_LOSS
            return Progression.from(effectivePlayWhenReady, player.isPlaying, clampedPosition)
        }

    override val repeatMode
        get() =
            when (val repeatMode = player.repeatMode) {
                Player.REPEAT_MODE_OFF -> RepeatMode.NONE
                Player.REPEAT_MODE_ONE -> RepeatMode.TRACK
                Player.REPEAT_MODE_ALL -> RepeatMode.ALL
                else -> throw IllegalStateException("Unknown repeat mode: $repeatMode")
            }

    override val audioSessionId: Int
        get() = player.audioSessionId

    override fun resolveCurrentHeapIndex(): Int = player.currentMediaItemIndex

    override fun resolveQueue(): RawQueue {
        if (musicRepository.library == null) {
            // No library, cannot do anything.
            return RawQueue(emptyList(), emptyList(), 0)
        }
        val heap = (0 until player.mediaItemCount).map { player.getMediaItemAt(it) }
        val shuffledMapping =
            if (player.shuffleModeEnabled) {
                player.unscrambleQueueIndices()
            } else {
                emptyList()
            }
        return RawQueue(heap.mapNotNull { it.song }, shuffledMapping, player.currentMediaItemIndex)
    }

    override fun handleDeferred(action: DeferredPlayback): Boolean {
        val library =
            musicRepository.library?.takeIf { !it.empty() }
                // No library, cannot do anything.
                ?: return false

        when (action) {
            // Restore state -> Start a new restoreState job
            is DeferredPlayback.RestoreState -> {
                L.d("Restoring playback state")
                restoreScope.launch {
                    val state = persistenceRepository.readState()
                    withContext(Dispatchers.Main) {
                        if (state != null) {
                            // Apply the saved state on the main thread to prevent code expecting
                            // state updates on the main thread from crashing.
                            playbackManager.applySavedState(state, false)
                            if (action.play) {
                                playbackManager.playing(true)
                            }
                        } else if (action.fallback != null) {
                            playbackManager.playDeferred(action.fallback)
                        }
                    }
                }
            }
            // Shuffle all -> Start new playback from all songs
            is DeferredPlayback.ShuffleAll -> {
                L.d("Shuffling all tracks")
                playbackManager.play(
                    requireNotNull(commandFactory.all(ShuffleMode.ON)) {
                        "Invalid playback parameters"
                    }
                )
            }
            // Open -> Try to find the Song for the given file and then play it from all songs
            is DeferredPlayback.Open -> {
                L.d("Opening specified file")
                context.applicationContext.contentResolver
                    .query(
                        action.uri,
                        arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                        null,
                        null,
                        null,
                    )
                    ?.use { cursor ->
                        val displayNameIndex =
                            cursor.getColumnIndexOrThrow(OpenableColumns.DISPLAY_NAME)
                        val sizeIndex = cursor.getColumnIndexOrThrow(OpenableColumns.SIZE)
                        if (cursor.moveToFirst()) {
                            val displayName = cursor.getString(displayNameIndex)
                            val size = cursor.getLong(sizeIndex)
                            val song =
                                library.songs.find {
                                    it.path.name == displayName && it.size == size
                                }
                            if (song != null) {
                                val command =
                                    requireNotNull(
                                        commandFactory.songFromAll(song, ShuffleMode.IMPLICIT)
                                    ) {
                                        "Invalid playback command"
                                    }
                                playbackManager.play(command)
                            }
                        }
                    }
            }
        }

        return true
    }

    override fun playing(playing: Boolean) {
        val gen = transportOpGen.incrementAndGet()
        pendingTransportJob?.cancel()
        pendingTransportJob = null
        if (playing) {
            consecutiveErrorCount = 0
            sessionOngoing = true
            if (player.playbackState == Player.STATE_IDLE && player.mediaItemCount > 0) {
                player.prepare()
            }
            if (!player.isPlaying && !audioOutputManager.signalPath.value.dspBypassed) {
                ffmpegReplayGainProcessor.requestSmoothFadeIn(12.0)
                mediaCodecReplayGainProcessor.requestSmoothFadeIn(12.0)
            }
            player.playWhenReady = true
        } else {
            val shouldFadeOut =
                player.isPlaying && !audioOutputManager.signalPath.value.dspBypassed
            if (shouldFadeOut) {
                ffmpegReplayGainProcessor.requestSmoothFadeOut(15.0)
                mediaCodecReplayGainProcessor.requestSmoothFadeOut(15.0)
                pendingTransportJob =
                    mainScope.launch {
                        delay(24L)
                        if (!released && gen == transportOpGen.get()) {
                            player.playWhenReady = false
                            ffmpegReplayGainProcessor.resetTransportFadeFull()
                            mediaCodecReplayGainProcessor.resetTransportFadeFull()
                            deferSave()
                        }
                    }
            } else {
                player.playWhenReady = false
                deferSave()
            }
        }
    }

    override fun seekTo(positionMs: Long) {
        consecutiveErrorCount = 0
        runWithTransportMicroFade {
            player.seekTo(positionMs)
            deferSave()
        }
        // Ack handled w/ExoPlayer events
    }

    private fun runWithTransportMicroFade(action: () -> Unit) {
        val gen = transportOpGen.incrementAndGet()
        pendingTransportJob?.cancel()
        pendingTransportJob = null
        if (player.isPlaying && !audioOutputManager.signalPath.value.dspBypassed) {
            ffmpegReplayGainProcessor.requestSmoothFadeOut(10.0)
            mediaCodecReplayGainProcessor.requestSmoothFadeOut(10.0)
            pendingTransportJob =
                mainScope.launch {
                    delay(16L)
                    if (!released && gen == transportOpGen.get()) {
                        action()
                        ffmpegReplayGainProcessor.requestSmoothFadeIn(12.0)
                        mediaCodecReplayGainProcessor.requestSmoothFadeIn(12.0)
                    }
                }
        } else {
            action()
        }
    }

    override fun repeatMode(repeatMode: RepeatMode) {
        player.repeatMode =
            when (repeatMode) {
                RepeatMode.NONE -> Player.REPEAT_MODE_OFF
                RepeatMode.ALL -> Player.REPEAT_MODE_ALL
                RepeatMode.TRACK -> Player.REPEAT_MODE_ONE
            }
        updatePauseOnRepeat()
        playbackManager.ack(this, StateAck.RepeatModeChanged)
        deferSave()
    }

    override fun newPlayback(command: PlaybackCommand) {
        consecutiveErrorCount = 0
        parent = command.parent
        val effectiveShuffled =
            classicalShuffleLock.resolveForNewPlayback(
                currentShuffleEnabled = player.shuffleModeEnabled,
                commandShuffled = command.shuffled,
                suppressGlobalShuffle = command.suppressGlobalShuffle,
                restoreGlobalShuffleOnUnlock = command.restoreGlobalShuffleOnUnlock,
            )
        player.shuffleModeEnabled = effectiveShuffled
        player.setMediaItems(command.queue.map { it.buildMediaItem() })
        val startIndex =
            command.song
                ?.let { command.queue.indexOf(it) }
                .also { check(it != -1) { "Start song not in queue" } }
        if (effectiveShuffled) {
            applyShuffleOrderForSongs(command.queue, startIndex ?: -1)
        } else {
            shuffleBuildJob?.cancel()
            shuffleGen.incrementAndGet()
        }
        val target = startIndex ?: player.currentTimeline.getFirstWindowIndex(effectiveShuffled)
        sessionOngoing = true
        if (player.isPlaying) {
            ffmpegReplayGainProcessor.requestSmoothFadeIn()
            mediaCodecReplayGainProcessor.requestSmoothFadeIn()
        }
        player.seekTo(target, C.TIME_UNSET)
        lastMediaItemIndex = target
        updatePauseAtEndOfMediaItems()
        player.prepare()
        player.play()
        playbackManager.ack(this, StateAck.NewPlayback)
        deferSave()
    }

    private fun applyShuffleOrderForSongs(songs: List<Song>, anchorIndex: Int) {
        shuffleBuildJob?.cancel()
        val gen = shuffleGen.incrementAndGet()
        if (songs.size <= SYNC_WORK_SHUFFLE_THRESHOLD) {
            player.setShuffleOrder(WorkShuffleOrder.fromSongs(songs, anchorIndex))
            return
        }
        // For very large queues, ensure the initial anchor starts on movement 1 of its work block
        // before upgrading asynchronously to the full work-grouped ShuffleOrder.
        val effectiveAnchor =
            if (anchorIndex in songs.indices) {
                anchorIndex
            } else {
                val seedIdx = kotlin.random.Random.nextInt(songs.size)
                val seedWorkKey = ClassicalWorkKey.workBlockKey(songs[seedIdx])
                if (seedWorkKey != null) {
                    val cmp = ClassicalWorkKey.movementComparator()
                    songs.indices
                        .filter { ClassicalWorkKey.workBlockKey(songs[it]) == seedWorkKey }
                        .minWithOrNull { a, b -> cmp.compare(songs[a], songs[b]) }
                        ?: seedIdx
                } else {
                    seedIdx
                }
            }
        player.setShuffleOrder(BetterShuffleOrder(songs.size, effectiveAnchor))
        val snapshot = songs.toList()
        shuffleBuildJob =
            mainScope.launch {
                val order =
                    withContext(Dispatchers.Default) {
                        WorkShuffleOrder.fromSongs(snapshot, effectiveAnchor)
                    }
                if (gen == shuffleGen.get() &&
                    player.shuffleModeEnabled &&
                    player.mediaItemCount == snapshot.size
                ) {
                    player.setShuffleOrder(order)
                    playbackManager.ack(this@ExoPlaybackStateHolder, StateAck.QueueReordered)
                    deferSave()
                }
            }
    }

    private fun reschedulePendingWorkShuffleIfNeeded(wasPending: Boolean) {
        if (!wasPending || !player.shuffleModeEnabled || player.mediaItemCount <= 1) return
        val queueSongs = (0 until player.mediaItemCount).mapNotNull { player.getMediaItemAt(it).song }
        if (queueSongs.size == player.mediaItemCount) {
            applyShuffleOrderForSongs(queueSongs, player.currentMediaItemIndex)
        }
    }

    override fun shuffled(shuffled: Boolean) {
        classicalShuffleLock.clearOnUserToggle()
        player.setShuffleModeEnabled(shuffled)
        if (player.shuffleModeEnabled) {
            // Have to manually refresh the shuffle seed and anchor it to the new current songs
            val queueSongs = (0 until player.mediaItemCount).mapNotNull { player.getMediaItemAt(it).song }
            if (queueSongs.size == player.mediaItemCount) {
                applyShuffleOrderForSongs(queueSongs, player.currentMediaItemIndex)
            } else {
                shuffleBuildJob?.cancel()
                shuffleGen.incrementAndGet()
                player.setShuffleOrder(
                    BetterShuffleOrder(player.mediaItemCount, player.currentMediaItemIndex)
                )
            }
        } else {
            shuffleBuildJob?.cancel()
            shuffleGen.incrementAndGet()
        }
        updatePauseAtEndOfMediaItems()
        playbackManager.ack(this, StateAck.QueueReordered)
        deferSave()
    }

    override fun next() {
        val hadPendingShuffle = shuffleBuildJob?.isActive == true
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()
        runWithTransportMicroFade {
            // Replicate the old pseudo-circular queue behavior when no repeat option is implemented.
            // Basically, you can't skip back and wrap around the queue, but you can skip forward and
            // wrap around the queue, albeit playback will be paused.
            if (player.repeatMode == Player.REPEAT_MODE_ALL || player.hasNextMediaItem()) {
                player.seekToNext()
                if (!playbackSettings.rememberPause) {
                    player.play()
                }
            } else {
                player.seekTo(
                    player.currentTimeline.getFirstWindowIndex(player.shuffleModeEnabled),
                    C.TIME_UNSET,
                )
                // TODO: Dislike the UX implications of this, I feel should I bite the bullet
                //  and switch to dynamic skip enable/disable?
                if (!playbackSettings.rememberPause) {
                    player.pause()
                }
            }
            playbackManager.ack(this, StateAck.IndexMoved)
            reschedulePendingWorkShuffleIfNeeded(hadPendingShuffle)
            deferSave()
        }
    }

    override fun prev() {
        runWithTransportMicroFade {
            if (playbackSettings.rewindWithPrev) {
                player.seekToPrevious()
            } else if (player.hasPreviousMediaItem()) {
                player.seekToPreviousMediaItem()
            } else {
                player.seekTo(0)
            }
            if (!playbackSettings.rememberPause) {
                player.play()
            }
            playbackManager.ack(this, StateAck.IndexMoved)
            deferSave()
        }
    }

    override fun goto(index: Int) {
        val indices = player.unscrambleQueueIndices()
        if (index !in indices.indices) {
            return
        }
        val hadPendingShuffle = shuffleBuildJob?.isActive == true
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()

        consecutiveErrorCount = 0
        val trueIndex = indices[index]
        runWithTransportMicroFade {
            player.seekTo(trueIndex, C.TIME_UNSET) // Handles remaining custom logic
            if (!playbackSettings.rememberPause) {
                player.play()
            }
            playbackManager.ack(this, StateAck.IndexMoved)
            reschedulePendingWorkShuffleIfNeeded(hadPendingShuffle)
            deferSave()
        }
    }

    override fun playNext(songs: List<Song>, ack: StateAck.PlayNext) {
        val hadPendingShuffle = shuffleBuildJob?.isActive == true
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()
        val (insertAt, skippedWorkMovements) = computeWorkSafeInsertIndex()
        if (insertAt == C.INDEX_UNSET) {
            player.addMediaItems(songs.map { it.buildMediaItem() })
        } else {
            player.addMediaItems(insertAt, songs.map { it.buildMediaItem() })
        }
        updatePauseAtEndOfMediaItems()
        playbackManager.ack(this, StateAck.PlayNext(ack.at + skippedWorkMovements, ack.size))
        reschedulePendingWorkShuffleIfNeeded(hadPendingShuffle)
        deferSave()
    }

    private fun computeWorkSafeInsertIndex(): Pair<Int, Int> {
        val currTimeline = player.currentTimeline
        val curIdx = player.currentMediaItemIndex
        if (currTimeline.isEmpty || curIdx !in 0 until player.mediaItemCount) {
            return C.INDEX_UNSET to 0
        }
        val curWorkKey = player.getMediaItemAt(curIdx).song?.let(ClassicalWorkKey::workBlockKey)
        var cursor = curIdx
        var skipped = 0
        for (step in 0 until player.mediaItemCount) {
            val candNext =
                currTimeline.getNextWindowIndex(
                    cursor,
                    Player.REPEAT_MODE_OFF,
                    player.shuffleModeEnabled,
                )
            if (candNext == C.INDEX_UNSET) {
                return C.INDEX_UNSET to skipped
            }
            val candSong = player.getMediaItemAt(candNext).song
            if (curWorkKey != null && candSong != null && ClassicalWorkKey.workBlockKey(candSong) == curWorkKey) {
                cursor = candNext
                skipped++
                continue
            }
            return candNext to skipped
        }
        return C.INDEX_UNSET to skipped
    }

    override fun addToQueue(songs: List<Song>, ack: StateAck.AddToQueue) {
        player.addMediaItems(songs.map { it.buildMediaItem() })
        updatePauseAtEndOfMediaItems()
        playbackManager.ack(this, ack)
        deferSave()
    }

    override fun move(from: Int, to: Int, ack: StateAck.Move) {
        val indices = player.unscrambleQueueIndices()
        if (from !in indices.indices || to !in indices.indices) {
            return
        }
        val hadPendingShuffle = shuffleBuildJob?.isActive == true
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()
        if (from == to) {
            playbackManager.ack(this, ack)
            return
        }
        if (player.shuffleModeEnabled) {
            val reordered = indices.toMutableList()
            val movedItem = reordered.removeAt(from)
            reordered.add(to, movedItem)
            player.setShuffleOrder(BetterShuffleOrder(reordered.toIntArray()))
        } else {
            player.moveMediaItem(indices[from], indices[to])
        }
        playbackManager.ack(this, ack)
        updatePauseAtEndOfMediaItems()
        if (!player.shuffleModeEnabled) {
            reschedulePendingWorkShuffleIfNeeded(hadPendingShuffle)
        }
        deferSave()
    }

    override fun remove(at: Int, ack: StateAck.Remove) {
        val indices = player.unscrambleQueueIndices()
        if (at !in indices.indices) {
            return
        }
        val hadPendingShuffle = shuffleBuildJob?.isActive == true
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()

        val trueIndex = indices[at]
        val songWillChange = player.currentMediaItemIndex == trueIndex
        player.removeMediaItem(trueIndex)
        if (songWillChange && !playbackSettings.rememberPause) {
            player.play()
        }
        updatePauseAtEndOfMediaItems()
        playbackManager.ack(this, ack)
        reschedulePendingWorkShuffleIfNeeded(hadPendingShuffle)
        deferSave()
    }

    override fun clearUpcoming() {
        val rawQueue = resolveQueue()
        val curIdx = rawQueue.resolveIndex()
        val indices = player.unscrambleQueueIndices()
        if (curIdx < 0 || curIdx >= indices.lastIndex) {
            return
        }
        val toRemoveDescending =
            (curIdx + 1 until indices.size).map { indices[it] }.sortedDescending()
        var idx = 0
        while (idx < toRemoveDescending.size) {
            val high = toRemoveDescending[idx]
            var low = high
            while (idx + 1 < toRemoveDescending.size && toRemoveDescending[idx + 1] == low - 1) {
                low = toRemoveDescending[++idx]
            }
            if (low == high) {
                player.removeMediaItem(low)
            } else {
                player.removeMediaItems(low, high + 1)
            }
            idx++
        }
        updatePauseAtEndOfMediaItems()
        playbackManager.ack(this, StateAck.QueueReordered)
        deferSave()
    }

    override fun applySavedState(
        parent: MusicParent?,
        rawQueue: RawQueue,
        positionMs: Long,
        repeatMode: RepeatMode,
        ack: StateAck.NewPlayback?,
    ) {
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()
        var sendNewPlaybackEvent = false
        var shouldSeek = false
        if (this.parent != parent) {
            this.parent = parent
            sendNewPlaybackEvent = true
        }
        if (rawQueue != resolveQueue()) {
            val wasPlaying =
                player.playWhenReady &&
                    player.playbackState != Player.STATE_IDLE &&
                    player.playbackState != Player.STATE_ENDED
            player.setMediaItems(rawQueue.heap.map { it.buildMediaItem() })
            if (rawQueue.isShuffled) {
                player.shuffleModeEnabled = true
                player.setShuffleOrder(BetterShuffleOrder(rawQueue.shuffledMapping.toIntArray()))
            } else {
                player.shuffleModeEnabled = false
            }
            player.seekTo(rawQueue.heapIndex, C.TIME_UNSET)
            lastMediaItemIndex = rawQueue.heapIndex
            val initialSong = rawQueue.heap.getOrNull(rawQueue.heapIndex)
            activePlaySong = initialSong
            updateAutoEqForSong(initialSong)
            player.prepare()
            if (wasPlaying) {
                sessionOngoing = true
                player.play()
            } else {
                player.pause()
            }
            sendNewPlaybackEvent = true
            shouldSeek = true
        }

        repeatMode(repeatMode)
        updatePauseAtEndOfMediaItems()
        // See if we differ by more than a second. This allows us to avoid a meaningless seek
        // in the case of a "tight restore" (i.e music was reloaded).
        // In the case that this is a false positive, it's not very percievable (at least compared
        // to skipping when updating the library).
        // TODO: Introduce a better state management system rather than do something finicky like
        // this.
        if (shouldSeek || abs(player.currentPosition - positionMs) > 1000L) {
            player.seekTo(positionMs)
        }

        if (sendNewPlaybackEvent) {
            ack?.let { playbackManager.ack(this, it) }
        }
    }

    override fun endSession() {
        // This session has ended, so we need to reset this flag for when the next
        // session starts.
        playbackManager.playing(false)
        save {
            // User could feasibly start playing again if they were fast enough, so
            // we need to avoid stopping the foreground state if that's the case.
            if (!playbackManager.progression.isPlaying) {
                sessionOngoing = false
                playbackManager.ack(this, StateAck.SessionEnded)
            }
        }
    }

    override fun reset(ack: StateAck.NewPlayback) {
        shuffleBuildJob?.cancel()
        shuffleGen.incrementAndGet()
        player.setMediaItems(listOf())
        lastMediaItemIndex = C.INDEX_UNSET
        updatePauseAtEndOfMediaItems()
        playbackManager.ack(this, ack)
        deferSave()
    }

    // --- PLAYER OVERRIDES ---

    override fun onPlayWhenReadyChanged(playWhenReady: Boolean, reason: Int) {
        super.onPlayWhenReadyChanged(playWhenReady, reason)

        if (!playWhenReady && reason == Player.PLAY_WHEN_READY_CHANGE_REASON_END_OF_MEDIA_ITEM) {
            val mode = sleepTimerController.state.value.mode
            if ((mode == SleepTimerMode.END_OF_TRACK || mode == SleepTimerMode.END_OF_WORK) &&
                sleepTimerController.consumeEndOfItemStop()
            ) {
                updatePauseAtEndOfMediaItems()
                val curIdx = player.currentMediaItemIndex
                if (player.repeatMode == Player.REPEAT_MODE_ONE) {
                    player.seekTo(0L)
                } else if (curIdx in 0 until player.mediaItemCount) {
                    val nextIdx =
                        player.currentTimeline.getNextWindowIndex(
                            curIdx,
                            player.repeatMode,
                            player.shuffleModeEnabled,
                        )
                    if (nextIdx != C.INDEX_UNSET) {
                        player.seekTo(nextIdx, 0L)
                        playbackManager.ack(this, StateAck.IndexMoved)
                    }
                }
                deferSave()
            }
        }

        if (player.playWhenReady) {
            // Mark that we have started playing so that the notification can now be posted.
            L.d("Player has started playing")
            sessionOngoing = true
            reconcileAudioEffectSession(audioOutputManager.signalPath.value.dspBypassed)
        } else if (openAudioEffectSession) {
            // Make sure to close the audio session when we stop playback.
            L.d("Closing audio effect session")
            broadcastAudioEffectAction(AudioEffect.ACTION_CLOSE_AUDIO_EFFECT_CONTROL_SESSION)
            openAudioEffectSession = false
        }
    }

    override fun onIsPlayingChanged(isPlaying: Boolean) {
        super.onIsPlayingChanged(isPlaying)
        telemetryPlayingFlow.value = isPlaying
        if (isPlaying) {
            consecutiveErrorCount = 0
            val song = player.currentMediaItem?.song
            if (song != null && activePlaySong != song) {
                activePlaySong = song
                accumulatedPlayMs = 0L
                countedCurrentPlay = false
                activePlayStartEpochSec = System.currentTimeMillis() / 1000L
            }
            if (activePlayStartEpochSec == null) {
                activePlayStartEpochSec = System.currentTimeMillis() / 1000L
            }
            if (playStartElapsedMs == null) {
                playStartElapsedMs = SystemClock.elapsedRealtime()
            }
            if (song != null && lastNowPlayingUid != song.uid) {
                lastNowPlayingUid = song.uid
                lastFmRepository.onNowPlaying(song)
            }
            lastFmRepository.triggerBackgroundFlushIfNeeded()
        } else {
            flushActivePlayTime()
            commitPlayCountIfQualified(completedNaturally = false)
        }
    }

    override fun onPlaybackStateChanged(playbackState: Int) {
        super.onPlaybackStateChanged(playbackState)

        if (playbackState == Player.STATE_ENDED) {
            flushActivePlayTime()
            commitPlayCountIfQualified(completedNaturally = true)
            if (player.repeatMode == Player.REPEAT_MODE_OFF) {
                val firstIndex = player.currentTimeline.getFirstWindowIndex(player.shuffleModeEnabled)
                if (firstIndex != C.INDEX_UNSET) {
                    player.seekTo(firstIndex, C.TIME_UNSET)
                }
                player.pause()
                playbackManager.ack(this, StateAck.IndexMoved)
                deferSave()
            }
        }
    }

    override fun onMediaItemTransition(mediaItem: MediaItem?, reason: Int) {
        flushActivePlayTime()
        val completedNaturally =
            reason == Player.MEDIA_ITEM_TRANSITION_REASON_AUTO ||
                reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT
        commitPlayCountIfQualified(completedNaturally = completedNaturally)

        val previousSong = activePlaySong
        val prevMediaIdx = lastMediaItemIndex
        val nextMediaIdx = player.currentMediaItemIndex
        lastMediaItemIndex = nextMediaIdx
        val nextSong = mediaItem?.song
        activePlaySong = nextSong
        accumulatedPlayMs = 0L
        countedCurrentPlay = false
        playStartElapsedMs = if (player.isPlaying) SystemClock.elapsedRealtime() else null
        activePlayStartEpochSec = if (player.isPlaying) System.currentTimeMillis() / 1000L else null
        lastNowPlayingUid = null

        super.onMediaItemTransition(mediaItem, reason)

        updateAutoEqForSong(nextSong)
        syncSignalPath(nextSong)

        val isAutoOrRepeat =
            reason == Player.MEDIA_ITEM_TRANSITION_REASON_AUTO ||
                reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT
        if (isAutoOrRepeat) {
            val isQueueWrapAround =
                reason == Player.MEDIA_ITEM_TRANSITION_REASON_REPEAT ||
                    (prevMediaIdx in 0 until player.mediaItemCount &&
                        player.currentTimeline.getNextWindowIndex(
                            prevMediaIdx,
                            Player.REPEAT_MODE_OFF,
                            player.shuffleModeEnabled,
                        ) == C.INDEX_UNSET)
            if (sleepTimerController.onAutoTrackTransition(previousSong, nextSong, isQueueWrapAround)) {
                player.playWhenReady = false
                player.seekTo(0L)
                updatePauseAtEndOfMediaItems()
                playbackManager.ack(this, StateAck.IndexMoved)
                deferSave()
                return
            }
        }

        updatePauseAtEndOfMediaItems()
        if (nextSong != null && (player.isPlaying || player.playWhenReady)) {
            lastNowPlayingUid = nextSong.uid
            lastFmRepository.onNowPlaying(nextSong)
        }

        if (reason == Player.MEDIA_ITEM_TRANSITION_REASON_AUTO) {
            playbackManager.ack(this, StateAck.IndexMoved)
            deferSave()
        }
    }

    private fun activeReplayGainProcessor(): ReplayGainAudioProcessor {
        val decoder = currentDecoderName
        return when {
            decoder != null && decoder.contains("ffmpeg", ignoreCase = true) ->
                ffmpegReplayGainProcessor
            mediaCodecReplayGainProcessor.configuredEncoding != C.ENCODING_INVALID ->
                mediaCodecReplayGainProcessor
            else -> ffmpegReplayGainProcessor
        }
    }

    private fun updateAutoEqForSong(song: Song?) {
        if (song == null) {
            dspRepository.onTrackChanged(emptyList(), null, null, null)
            return
        }
        val genreNames = song.genres.map { it.name.resolve(context) }
        val effectiveVocals = lanSyncRepository.getEffectiveDjVocals(song)
        val workKey = com.shawnshi.tonewise.music.ClassicalWorkKey.workBlockKey(song)
        dspRepository.onTrackChanged(
            genres = genreNames,
            djVocals = effectiveVocals,
            workName = song.workName,
            workKey = workKey,
        )
    }

    private fun syncInternalResamplerBadge() {
        val active =
            ffmpegReplayGainProcessor.isInternalResamplerActive ||
                mediaCodecReplayGainProcessor.isInternalResamplerActive
        audioOutputManager.setInternalResamplerActive(active)
    }

    private fun syncSignalPath(song: Song?) {
        val activeProcessor = activeReplayGainProcessor()
        syncInternalResamplerBadge()
        val bitPerfect =
            audioOutputManager.updatePlaybackMetadata(
                song = song,
                decoderName = currentDecoderName,
                pcmEncoding = activeProcessor.configuredEncoding,
                replayGainDb = activeProcessor.currentAdjustmentDb,
            )
        ffmpegReplayGainProcessor.setBypassed(bitPerfect)
        mediaCodecReplayGainProcessor.setBypassed(bitPerfect)
        reconcileAudioEffectSession(bitPerfect)
    }

    private fun reconcileAudioEffectSession(bitPerfect: Boolean) {
        if (released) return
        if (Looper.myLooper() != player.applicationLooper) {
            Handler(player.applicationLooper).post {
                if (!released) reconcileAudioEffectSession(bitPerfect)
            }
            return
        }
        val shouldOpen =
            player.playWhenReady && !bitPerfect && dspRepository.config.value.externalBridgeMode
        if (shouldOpen && !openAudioEffectSession) {
            L.d("Opening external audio effect session")
            broadcastAudioEffectAction(AudioEffect.ACTION_OPEN_AUDIO_EFFECT_CONTROL_SESSION)
            openAudioEffectSession = true
        } else if (!shouldOpen && openAudioEffectSession) {
            L.d("Closing external audio effect session")
            broadcastAudioEffectAction(AudioEffect.ACTION_CLOSE_AUDIO_EFFECT_CONTROL_SESSION)
            openAudioEffectSession = false
        }
    }

    private fun flushActivePlayTime() {
        val startedAt = playStartElapsedMs ?: return
        val delta = (SystemClock.elapsedRealtime() - startedAt).coerceAtLeast(0L)
        accumulatedPlayMs += delta
        playStartElapsedMs = if (player.isPlaying) SystemClock.elapsedRealtime() else null
    }

    private fun commitPlayCountIfQualified(completedNaturally: Boolean) {
        val song = activePlaySong ?: return
        if (countedCurrentPlay) return
        val effectiveDurationMs = if (song.durationMs > 0L) song.durationMs else player.duration.coerceAtLeast(0L)
        if (isPlayQualified(effectiveDurationMs, accumulatedPlayMs)) {
            playCountRepository.incrementPlayCount(song)
            lastFmRepository.onSongPlayed(
                song = song,
                timestampSec = activePlayStartEpochSec ?: (System.currentTimeMillis() / 1000L),
            )
            countedCurrentPlay = true
        }
    }

    override fun onEvents(player: Player, events: Player.Events) {
        super.onEvents(player, events)

        // So many actions trigger progression changes that it becomes easier just to handle it
        // in an ExoPlayer callback anyway. This doesn't really cause issues anywhere.
        if (
            events.containsAny(
                Player.EVENT_PLAY_WHEN_READY_CHANGED,
                Player.EVENT_IS_PLAYING_CHANGED,
                Player.EVENT_PLAYBACK_SUPPRESSION_REASON_CHANGED,
                Player.EVENT_POSITION_DISCONTINUITY,
            )
        ) {
            L.d("Player state changed, must synchronize state")
            playbackManager.ack(this, StateAck.ProgressionChanged)
        }
    }

    override fun onPlayerError(error: PlaybackException) {
        L.e("Player error occurred")
        L.e(error.stackTraceToString())
        val failedTitle =
            player.currentMediaItem?.mediaMetadata?.title?.toString()?.takeIf { it.isNotBlank() }
                ?: "当前曲目"
        android.util.Log.e(
            "TonewisePlayback",
            "Player error [${error.errorCodeName}] track=$failedTitle: ${error.message}",
            error,
        )
        consecutiveErrorCount++
        if (consecutiveErrorCount >= MAX_CONSECUTIVE_ERRORS || player.mediaItemCount <= 1) {
            L.w("Halting playback after $consecutiveErrorCount consecutive errors")
            player.pause()
            playbackManager.ack(this, StateAck.ProgressionChanged)
            playbackManager.emitPlaybackError("播放出错（$failedTitle · ${error.errorCodeName}），已暂停播放")
            return
        }
        playbackManager.emitPlaybackError("无法播放「$failedTitle」，已自动跳过")
        player.prepare()
        playbackManager.next()
    }

    private fun broadcastAudioEffectAction(event: String) {
        L.d("Broadcasting AudioEffect event: $event")
        context.sendBroadcast(
            Intent(event)
                .putExtra(AudioEffect.EXTRA_PACKAGE_NAME, context.packageName)
                .putExtra(AudioEffect.EXTRA_AUDIO_SESSION, audioSessionId)
                .putExtra(AudioEffect.EXTRA_CONTENT_TYPE, AudioEffect.CONTENT_TYPE_MUSIC)
        )
    }

    // --- MUSICREPOSITORY METHODS ---

    override fun onMusicChanges(changes: MusicRepository.Changes) {
        if (changes.deviceLibrary && musicRepository.library?.takeIf { !it.empty() } != null) {
            // We now have a library, see if we have anything we need to do.
            L.d("Library obtained, requesting action")
            playbackManager.requestAction(this)
        }
    }

    // --- PLAYBACKSETTINGS OVERRIDES ---

    override fun onPauseOnRepeatChanged() {
        super.onPauseOnRepeatChanged()
        updatePauseOnRepeat()
    }

    override fun onReplayGainSettingsChanged() {
        syncSignalPath(player.currentMediaItem?.song)
    }

    override fun onAudioOutputSettingsChanged() {
        if (endpointSettingsRepository?.isRestoring != true) {
            endpointSettingsRepository?.saveFromPlaybackSettings(playbackSettings)
        }
        if (playbackSettings.usbUac2Direct) {
            uac2Session?.requestPermissionIfNeeded(context)
        } else if (uac2Session?.isOpen == true) {
            uac2Session.close()
            audioOutputManager.setUac2DirectActive(false)
        }
        audioOutputManager.refreshRoute()
        syncSignalPath(player.currentMediaItem?.song)
    }

    private fun updatePauseOnRepeat() {
        updatePauseAtEndOfMediaItems()
    }

    private fun updatePauseAtEndOfMediaItems() {
        val repeatPause =
            player.repeatMode == Player.REPEAT_MODE_ONE && playbackSettings.pauseOnRepeat
        val mode = sleepTimerController.state.value.mode
        val sleepStopAtEnd =
            if (mode == SleepTimerMode.END_OF_TRACK || mode == SleepTimerMode.END_OF_WORK) {
                val timeline = player.currentTimeline
                val curIdx = player.currentMediaItemIndex
                if (timeline.isEmpty || curIdx !in 0 until player.mediaItemCount) {
                    false
                } else if (player.repeatMode == Player.REPEAT_MODE_ONE) {
                    true
                } else {
                    val nextNoWrap =
                        timeline.getNextWindowIndex(
                            curIdx,
                            Player.REPEAT_MODE_OFF,
                            player.shuffleModeEnabled,
                        )
                    val isWrap = nextNoWrap == C.INDEX_UNSET
                    val nextIdx =
                        if (isWrap && player.repeatMode == Player.REPEAT_MODE_ALL) {
                            timeline.getFirstWindowIndex(player.shuffleModeEnabled)
                        } else {
                            nextNoWrap
                        }
                    val nextSong =
                        if (nextIdx != C.INDEX_UNSET && nextIdx in 0 until player.mediaItemCount) {
                            player.getMediaItemAt(nextIdx).song
                        } else {
                            null
                        }
                    sleepTimerController.willStopAtTransition(
                        currentSong = player.currentMediaItem?.song,
                        nextSong = nextSong,
                        isQueueWrapAround = isWrap,
                    )
                }
            } else {
                false
            }
        player.pauseAtEndOfMediaItems = repeatPause || sleepStopAtEnd
    }

    private fun save(cb: () -> Unit) {
        saveJob {
            if (sessionOngoing) {
                persistenceRepository.saveState(playbackManager.toSavedState())
            }
            withContext(Dispatchers.Main) { cb() }
        }
    }

    private fun deferSave() {
        saveJob {
            L.d("Waiting for save buffer")
            delay(SAVE_BUFFER.milliseconds)
            yield()
            L.d("Committing saved state")
            if (sessionOngoing) {
                persistenceRepository.saveState(playbackManager.toSavedState())
            }
        }
    }

    private fun saveJob(block: suspend () -> Unit) {
        currentSaveJob?.let {
            L.d("Discarding prior save job")
            it.cancel()
        }
        currentSaveJob = saveScope.launch { block() }
    }

    private fun Song.buildMediaItem(): MediaItem {
        val cueBounds =
            if (cueStartMs > 0L || cueEndMs != null) {
                cueStartMs to cueEndMs
            } else {
                com.shawnshi.tonewise.playback.audio.cue.CueSheetParser.parseVirtualCueFragment(uri.fragment)
            }
        return if (cueBounds != null) {
            com.shawnshi.tonewise.playback.audio.cue.CueSheetParser.buildCueMediaItem(
                uri = uri,
                startMs = cueBounds.first,
                endMs = cueBounds.second,
                tag = this,
            )
        } else {
            MediaItem.Builder().setUri(uri).setTag(this).build()
        }
    }

    private val MediaItem.song: Song?
        get() = this.localConfiguration?.tag as? Song?

    private fun Player.unscrambleQueueIndices(): List<Int> {
        val timeline = currentTimeline
        if (timeline.isEmpty) {
            return emptyList()
        }
        val queue = java.util.ArrayDeque<Int>(timeline.windowCount.coerceAtLeast(16))

        // Add the active queue item.
        val currentMediaItemIndex = currentMediaItemIndex
        queue.addLast(currentMediaItemIndex)

        // Fill queue alternating with next and/or previous queue items.
        var firstMediaItemIndex = currentMediaItemIndex
        var lastMediaItemIndex = currentMediaItemIndex
        val shuffleModeEnabled = shuffleModeEnabled
        while ((firstMediaItemIndex != C.INDEX_UNSET || lastMediaItemIndex != C.INDEX_UNSET)) {
            // Begin with next to have a longer tail than head if an even sized queue needs to be
            // trimmed.
            if (lastMediaItemIndex != C.INDEX_UNSET) {
                lastMediaItemIndex =
                    timeline.getNextWindowIndex(
                        lastMediaItemIndex,
                        Player.REPEAT_MODE_OFF,
                        shuffleModeEnabled,
                    )
                if (lastMediaItemIndex != C.INDEX_UNSET) {
                    queue.addLast(lastMediaItemIndex)
                }
            }
            if (firstMediaItemIndex != C.INDEX_UNSET) {
                firstMediaItemIndex =
                    timeline.getPreviousWindowIndex(
                        firstMediaItemIndex,
                        Player.REPEAT_MODE_OFF,
                        shuffleModeEnabled,
                    )
                if (firstMediaItemIndex != C.INDEX_UNSET) {
                    queue.addFirst(firstMediaItemIndex)
                }
            }
        }

        return queue.toList()
    }

    class Factory
    @Inject
    constructor(
        @ApplicationContext private val context: Context,
        private val playbackManager: PlaybackStateManager,
        private val persistenceRepository: PersistenceRepository,
        private val playCountRepository: PlayCountRepository,
        private val playbackSettings: PlaybackSettings,
        private val commandFactory: PlaybackCommand.Factory,
        private val mediaSourceFactory: MediaSource.Factory,
        private val replayGainProcessorProvider: Provider<ReplayGainAudioProcessor>,
        private val audioOutputManager: AudioOutputManager,
        private val dspRepository: DspRepository,
        private val musicRepository: MusicRepository,
        private val imageSettings: ImageSettings,
        private val lastFmRepository: LastFmRepository,
        private val sleepTimerController: SleepTimerController,
        private val lanSyncRepository: LanSyncRepository,
        private val airPlayDiscoveryManager: AirPlayDiscoveryManager,
        private val endpointSettingsRepository: EndpointSettingsRepository,
    ) {
        fun create(): ExoPlaybackStateHolder {
            val target = audioOutputManager.resolveCurrentPipelineTarget()
            audioOutputManager.setActiveFloatPipeline(target.enableFloatOutput)
            val ffmpegProcessor = replayGainProcessorProvider.get()
            val mediaCodecProcessor = replayGainProcessorProvider.get()
            val ffmpegSink =
                DefaultAudioSink.Builder(context)
                    .setEnableFloatOutput(target.enableFloatOutput)
                    .setEnableIntegerHighResPassthrough(target.enableIntegerHighResPassthrough)
                    .setAudioProcessors(arrayOf(ffmpegProcessor))
                    .build()
            ffmpegSink.setEnableIntegerHighResPassthrough(
                target.enableIntegerHighResPassthrough,
                target.preferredIntegerEncoding,
            )
            val mediaCodecSink =
                DefaultAudioSink.Builder(context)
                    .setEnableFloatOutput(target.enableFloatOutput)
                    .setEnableIntegerHighResPassthrough(target.enableIntegerHighResPassthrough)
                    .setAudioProcessors(arrayOf(mediaCodecProcessor))
                    .build()
            mediaCodecSink.setEnableIntegerHighResPassthrough(
                target.enableIntegerHighResPassthrough,
                target.preferredIntegerEncoding,
            )
            // Always wrap with Uac2DelegatingAudioSink so toggling usbUac2Direct takes effect without restart.
            val uac2Session = Uac2UsbSession(context)
            val uac2FfmpegSink: AudioSink =
                Uac2DelegatingAudioSink(
                    delegate = ffmpegSink,
                    isUac2Enabled = { playbackSettings.usbUac2Direct },
                    tryOpenUac2 = { sr, ch, enc ->
                        val minBits = if (enc == C.ENCODING_PCM_16BIT) 16 else 24
                        uac2Session.open(sr, ch, minBits)
                    },
                    writeUac2 = { buf -> uac2Session.writePcmBytes(buf) },
                    closeUac2 = { uac2Session.close() },
                    onUac2StateChanged = { active -> audioOutputManager.setUac2DirectActive(active) },
                )
            val uac2MediaCodecSink: AudioSink =
                Uac2DelegatingAudioSink(
                    delegate = mediaCodecSink,
                    isUac2Enabled = { playbackSettings.usbUac2Direct },
                    tryOpenUac2 = { sr, ch, enc ->
                        val minBits = if (enc == C.ENCODING_PCM_16BIT) 16 else 24
                        uac2Session.open(sr, ch, minBits)
                    },
                    writeUac2 = { buf -> uac2Session.writePcmBytes(buf) },
                    closeUac2 = { uac2Session.close() },
                    onUac2StateChanged = { active -> audioOutputManager.setUac2DirectActive(active) },
                )
            val ffmpegAudioSink: AudioSink =
                AirPlayDelegatingAudioSink(
                    delegate = uac2FfmpegSink,
                    processor = ffmpegProcessor,
                    isAirPlaySelected = { airPlayDiscoveryManager.activeDevice.value != null },
                    session = airPlayDiscoveryManager.session,
                    onAirPlayError = { msg -> airPlayDiscoveryManager.onSessionError(msg) },
                )
            val mediaCodecAudioSink: AudioSink =
                AirPlayDelegatingAudioSink(
                    delegate = uac2MediaCodecSink,
                    processor = mediaCodecProcessor,
                    isAirPlaySelected = { airPlayDiscoveryManager.activeDevice.value != null },
                    session = airPlayDiscoveryManager.session,
                    onAirPlayError = { msg -> airPlayDiscoveryManager.onSessionError(msg) },
                )
            // Since Auxio is a music player, only specify an audio renderer to save
            // battery/apk size/cache size]
            val audioRenderer = RenderersFactory { handler, _, audioListener, _, _ ->
                arrayOf<BaseRenderer>(
                    FfmpegAudioRenderer(handler, audioListener, ffmpegAudioSink),
                    MediaCodecAudioRenderer(
                        context,
                        MediaCodecSelector.DEFAULT,
                        handler,
                        audioListener,
                        mediaCodecAudioSink,
                    ),
                )
            }

            val exoPlayer =
                ExoPlayer.Builder(context, audioRenderer)
                    .setMediaSourceFactory(mediaSourceFactory)
                    // Enable automatic WakeLock + WifiLock support (prevents HyperOS Wi-Fi sleep jitter on AirPlay 2)
                    .setWakeMode(C.WAKE_MODE_NETWORK)
                    .setAudioAttributes(
                        // Signal that we are a music player without Android Spatial Audio coloration.
                        AudioAttributes.Builder()
                            .setUsage(C.USAGE_MEDIA)
                            .setContentType(C.AUDIO_CONTENT_TYPE_MUSIC)
                            .setSpatializationBehavior(C.SPATIALIZATION_BEHAVIOR_NEVER)
                            .build(),
                        true,
                    )
                    .build()

            return ExoPlaybackStateHolder(
                context,
                exoPlayer,
                playbackManager,
                persistenceRepository,
                playCountRepository,
                playbackSettings,
                commandFactory,
                ffmpegProcessor,
                mediaCodecProcessor,
                audioOutputManager,
                dspRepository,
                musicRepository,
                imageSettings,
                lastFmRepository,
                sleepTimerController,
                lanSyncRepository,
                ffmpegSink,
                mediaCodecSink,
                uac2Session,
                airPlayDiscoveryManager,
                endpointSettingsRepository,
            )
        }
    }

    internal companion object {
        const val SAVE_BUFFER = 5000L
        const val MAX_CONSECUTIVE_ERRORS = 5

        internal fun isPlayQualified(durationMs: Long, accumulatedPlayMs: Long): Boolean {
            val minThresholdMs =
                if (durationMs < 30_000L) {
                    maxOf(1_000L, durationMs / 2L)
                } else {
                    minOf(240_000L, maxOf(30_000L, durationMs / 2L))
                }
            return accumulatedPlayMs >= minThresholdMs
        }
    }
}
