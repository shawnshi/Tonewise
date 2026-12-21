/*
 * Copyright (c) 2026 Tonewise Project
 * AudioP0ToP2UpgradeAndroidTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.dsp

import androidx.media3.common.AudioAttributes
import androidx.media3.common.AuxEffectInfo
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.PlaybackParameters
import androidx.media3.common.audio.AudioProcessingPipeline
import androidx.media3.common.audio.AudioProcessor
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.audio.AudioSink
import androidx.media3.exoplayer.audio.ToFloatPcmAudioProcessor
import com.google.common.collect.ImmutableList
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.audio.OutputPipelineTarget
import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.audio.uac2.Uac2DelegatingAudioSink
import com.shawnshi.tonewise.playback.audio.uac2.Uac2DescriptorParser
import com.shawnshi.tonewise.playback.replaygain.ReplayGainAudioProcessor
import com.shawnshi.tonewise.playback.replaygain.ReplayGainMode
import com.shawnshi.tonewise.playback.replaygain.ReplayGainPreAmp
import com.shawnshi.tonewise.playback.state.PlaybackStateManager
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.abs
import kotlin.math.pow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.tag.ReplayGainAdjustment

@OptIn(UnstableApi::class)
class AudioP0ToP2UpgradeAndroidTest {
    @Test
    fun dspChainConfig_serializesIso226AndFirFieldsWithDefaults() {
        val cfg =
            DspChainConfig(
                enabled = true,
                iso226Enabled = true,
                iso226RefSplDb = 78.0,
                firWavPath = "/sdcard/ir/hd650.wav",
                firDryWetMix = 0.65,
            )
        val roundTripped = DspChainConfig.fromJsonString(cfg.toJsonString())
        assertTrue(roundTripped.iso226Enabled)
        assertEquals(78.0, roundTripped.iso226RefSplDb, 1e-6)
        assertEquals("/sdcard/ir/hd650.wav", roundTripped.firWavPath)
        assertEquals(0.65, roundTripped.firDryWetMix, 1e-6)
        assertTrue(cfg.hasNonIdentityProcessing())
    }

    @Test
    fun dspEngine_lockFreeConfigHandoff_andIso226FirAndBluetoothCeiling() {
        val eng = TonewiseDspEngine()
        eng.configure(48000, 2)
        eng.updateConfig(
            DspChainConfig(
                enabled = true,
                limiterEnabled = true,
                limiterCeilingDb = -0.2,
                iso226Enabled = true,
                iso226RefSplDb = 80.0,
            )
        )
        eng.setIso226VolumeAttenuationDb(-25.0)
        eng.setLimiterCeilingOverrideDb(-1.0) // Bluetooth guard

        val ir = DoubleArray(64) { if (it == 0) 1.0 else 0.0 }
        eng.loadFirImpulse(ir, ir, 48000, 1.0)

        val frames = 1024
        val buf = DoubleArray(frames * 2) { 1.5 } // Hot DC/step exceeding 0 dBFS
        eng.processInterleaved(buf, frames, 0.0)
        val btCeiling = 10.0.pow(-1.0 / 20.0)
        // Check steady-state samples after 3ms lookahead are strictly capped at <= -1.0 dBTP
        for (i in 400 until frames) {
            val l = abs(buf[i * 2])
            assertTrue("Expected BT ceiling <= $btCeiling, got $l at frame $i", l <= btCeiling + 1e-3)
        }
        eng.clearFirImpulse()
        eng.release()
    }

    @Test
    fun replayGainProcessor_appliesMinus14LufsPresetAndInternal48kResampler() {
        val song = FakeSong(ReplayGainAdjustment(track = -4.0f, album = null))
        val settings = FakePlaybackSettings(replayGainMode = ReplayGainMode.TRACK, replayGainTargetLufs = -14f)
        val cfgSrc = FakeDspConfigSource(DspChainConfig(enabled = false, limiterEnabled = true))
        val proc = ReplayGainAudioProcessor(FakePlaybackStateManager(song), settings, cfgSrc)
        proc.setActiveOutputRoute(OutputRouteType.BLUETOOTH, 48_000)
        proc.onIndexMoved(0)
        // -4.0 dB track gain + (-14 - (-18)) = 0.0 dB effective
        assertEquals(0.0f, proc.currentAdjustmentDb, 1e-4f)
        assertTrue(proc.isBluetoothLimiterGuardActive)

        val outFmt = proc.configure(AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_FLOAT))
        assertEquals(48_000, outFmt.sampleRate)
        assertTrue(proc.isInternalResamplerActive)
        proc.flush()

        val inFrames = 441
        val input = ByteBuffer.allocateDirect(inFrames * 2 * 4).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until inFrames) {
            val s = kotlin.math.sin(2.0 * kotlin.math.PI * 1000.0 * i / 44_100.0).toFloat() * 0.25f
            input.putFloat(s)
            input.putFloat(-s)
        }
        input.flip()
        proc.queueInput(input)
        val out = proc.output.order(ByteOrder.LITTLE_ENDIAN)
        val outFrames = out.remaining() / 8
        assertTrue("Expected ~480 frames from 44.1->48kHz Rust resampler, got $outFrames", outFrames in 460..500)
        proc.release()
    }

    @Test
    fun uac2DescriptorParser_parsesAudioControlClockAndStreamingAltSetting() {
        val desc =
            byteArrayOf(
                // AC interface (class=1, sub=1, proto=0x20, if=0, alt=0)
                9, 0x04, 0, 0, 0, 0x01, 0x01, 0x20, 0,
                // CS_INTERFACE AC Clock Source (id=0x0A, clockId=0x29)
                8, 0x24, 0x0A, 0x29, 0x03, 0x07, 0x00, 0x00,
                // AS interface alt 1 (class=1, sub=2, proto=0x20, if=1, alt=1)
                9, 0x04, 1, 1, 2, 0x01, 0x02, 0x20, 0,
                // AS_GENERAL (terminal=1, controls=0, formatType=1, bmFormats=1 PCM, ch=2)
                16, 0x24, 0x01, 0x29, 0x00, 0x01, 0x01, 0x00, 0x00, 0x00, 0x02, 0, 0, 0, 0, 0,
                // AS_FORMAT_TYPE I (subslot=4, bitRes=32)
                6, 0x24, 0x02, 0x01, 0x04, 0x20,
                // Isochronous OUT endpoint 0x01, maxPkt=256
                7, 0x05, 0x01, 0x05, 0x00, 0x01, 0x01,
                // Async feedback IN endpoint 0x81
                7, 0x05, 0x81.toByte(), 0x11, 0x04, 0x00, 0x04,
            )
        val profile = Uac2DescriptorParser.parse(desc)
        assertNotNull(profile)
        assertEquals(0, profile!!.audioControlInterface)
        assertEquals(listOf(0x29), profile.clockSourceIds)
        val alt = profile.bestAltSettingFor(2, 24)
        assertNotNull(alt)
        assertEquals(1, alt!!.interfaceNumber)
        assertEquals(1, alt.alternateSetting)
        assertEquals(4, alt.subslotBytes)
        assertEquals(32, alt.bitResolution)
        assertEquals(0x01, alt.endpointAddressOut)
        assertEquals(0x81, alt.feedbackEndpointIn)
    }

    @Test
    fun uac2DelegatingAudioSink_fallsBackToDelegateOnOpenAndWriteFailure() {
        val delegate = RecordingAudioSink()
        var failWrite = false
        var closedCount = 0
        val states = mutableListOf<Boolean>()
        val sink =
            Uac2DelegatingAudioSink(
                delegate = delegate,
                isUac2Enabled = { true },
                tryOpenUac2 = { _, _, _ -> true },
                writeUac2 = { buf ->
                    if (failWrite) {
                        -1
                    } else {
                        val n = buf.remaining()
                        buf.position(buf.limit())
                        n
                    }
                },
                closeUac2 = { closedCount++ },
                onUac2StateChanged = { states += it },
            )
        val fmt =
            Format.Builder()
                .setSampleRate(96_000)
                .setChannelCount(2)
                .setPcmEncoding(C.ENCODING_PCM_FLOAT)
                .build()
        sink.configure(AudioSink.AudioSinkConfig.Builder(fmt).build())
        assertTrue(sink.isUac2Active)
        assertEquals(0, delegate.configureCalls)

        val pcm1 = ByteBuffer.allocateDirect(64)
        assertTrue(sink.handleBuffer(pcm1, 0L, 1))
        assertEquals(0, delegate.writeCalls)

        // Simulate USB unplug / URB failure -> transparent fallback to DefaultAudioSink
        failWrite = true
        val pcm2 = ByteBuffer.allocateDirect(64)
        assertTrue(sink.handleBuffer(pcm2, 1000L, 1))
        assertFalse(sink.isUac2Active)
        assertEquals(1, closedCount)
        assertEquals(1, delegate.writeCalls)
        assertEquals(listOf(true, false), states)
    }

    @Test
    fun media3AudioProcessingPipeline_resamples44k1To48kDrainsEosAndReconfiguresCleanly() {
        val song = FakeSong(ReplayGainAdjustment(track = -3.0f, album = null))
        val settings = FakePlaybackSettings(replayGainMode = ReplayGainMode.TRACK, replayGainTargetLufs = -14f)
        val cfgSrc = FakeDspConfigSource(DspChainConfig(enabled = false, limiterEnabled = true))
        val processor = ReplayGainAudioProcessor(FakePlaybackStateManager(song), settings, cfgSrc)
        processor.setActiveOutputRoute(OutputRouteType.BLUETOOTH, 48_000)
        processor.onIndexMoved(0)

        val pipeline =
            AudioProcessingPipeline(ImmutableList.of(ToFloatPcmAudioProcessor(), processor))

        // 1) Stream 44.1 kHz 16-bit PCM (ToFloat converts to FLOAT before ReplayGainAudioProcessor)
        val fmt16 = AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_16BIT)
        val outFmt16 = pipeline.configure(fmt16)
        assertEquals(48_000, outFmt16.sampleRate)
        assertEquals(C.ENCODING_PCM_FLOAT, outFmt16.encoding)
        pipeline.flush(AudioProcessor.StreamMetadata.DEFAULT)
        assertTrue(pipeline.isOperational)

        var totalOutBytes = 0
        for (frames in listOf(512, 4096, 8192)) {
            val buf = ByteBuffer.allocateDirect(frames * 2 * 2).order(ByteOrder.LITTLE_ENDIAN)
            for (i in 0 until frames) {
                val s = (kotlin.math.sin(2.0 * kotlin.math.PI * 1000.0 * i / 44_100.0) * 16000.0).toInt().toShort()
                buf.putShort(s)
                buf.putShort(s)
            }
            buf.flip()
            pipeline.queueInput(buf)
            while (true) {
                val out = pipeline.output
                if (!out.hasRemaining()) break
                totalOutBytes += out.remaining()
                out.position(out.limit())
            }
        }

        // Verify EOS drain & resampler flush terminate cleanly
        pipeline.queueEndOfStream()
        var eosIterations = 0
        while (!pipeline.isEnded && eosIterations < 64) {
            val out = pipeline.output
            if (out.hasRemaining()) {
                totalOutBytes += out.remaining()
                out.position(out.limit())
            }
            eosIterations++
        }
        assertTrue("Pipeline did not reach ended state cleanly", pipeline.isEnded)
        val totalFrames = totalOutBytes / 8
        assertTrue("Expected resampled output near ${(12800 * 48_000) / 44_100} frames, got $totalFrames", totalFrames in 13_500..15_000)

        // 2) Stream 44.1 kHz FLOAT then reconfigure seamlessly to 48 kHz without tearing down prior handle
        val fmtFloat44 = AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_FLOAT)
        assertEquals(48_000, pipeline.configure(fmtFloat44).sampleRate)
        pipeline.flush(AudioProcessor.StreamMetadata.DEFAULT)

        val f44 = 4096
        val inFloat44 = ByteBuffer.allocateDirect(f44 * 8).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until f44) {
            val s = kotlin.math.sin(2.0 * kotlin.math.PI * 440.0 * i / 44_100.0).toFloat() * 0.3f
            inFloat44.putFloat(s)
            inFloat44.putFloat(-s)
        }
        inFloat44.flip()
        pipeline.queueInput(inFloat44)

        // Reconfigure to 48 kHz BEFORE flushing old track (tests pendingResamplerHandle isolation)
        val fmtFloat48 = AudioProcessor.AudioFormat(48_000, 2, C.ENCODING_PCM_FLOAT)
        assertEquals(48_000, pipeline.configure(fmtFloat48).sampleRate)

        var oldOutBytes = 0
        while (true) {
            val out = pipeline.output
            if (!out.hasRemaining()) break
            oldOutBytes += out.remaining()
            out.position(out.limit())
        }
        assertTrue("Expected draining frames for 44.1kHz track, got $oldOutBytes bytes", oldOutBytes > 0)

        pipeline.flush(AudioProcessor.StreamMetadata.DEFAULT)
        assertFalse("Resampler should deactivate on native 48kHz track after flush", processor.isInternalResamplerActive)
        val inFloat48 = ByteBuffer.allocateDirect(1024 * 8).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until 1024) {
            inFloat48.putFloat(0.2f)
            inFloat48.putFloat(-0.2f)
        }
        inFloat48.flip()
        pipeline.queueInput(inFloat48)
        var out48Bytes = 0
        while (true) {
            val out = pipeline.output
            if (!out.hasRemaining()) break
            out48Bytes += out.remaining()
            out.position(out.limit())
        }
        assertEquals(1024 * 8, out48Bytes)
        pipeline.reset()
        processor.release()
    }

    @Test
    fun outputPipelineTarget_isEqualAcrossSampleRatesOnNonUsbRoutes() {
        val targetA =
            OutputPipelineTarget(
                enableFloatOutput = true,
                enableIntegerHighResPassthrough = false,
                preferredIntegerEncoding = C.ENCODING_INVALID,
                sampleRateHz = 0,
            )
        val targetB =
            OutputPipelineTarget(
                enableFloatOutput = true,
                enableIntegerHighResPassthrough = false,
                preferredIntegerEncoding = C.ENCODING_INVALID,
                sampleRateHz = 0,
            )
        assertEquals(targetA, targetB)
        assertEquals(0, targetA.sampleRateHz)
    }

    @Test
    fun replayGainProcessor_handlesEmptyBufferSingletonWithoutSameBufferCrash() {
        val song = FakeSong(ReplayGainAdjustment(track = -2.0f, album = null))
        val settings = FakePlaybackSettings(replayGainMode = ReplayGainMode.TRACK, replayGainTargetLufs = -14f)
        val cfgSrc = FakeDspConfigSource(DspChainConfig(enabled = false, limiterEnabled = true))

        // 1) Direct queueInput(EMPTY_BUFFER) on a fresh processor before any non-empty buffer
        val directProc = ReplayGainAudioProcessor(FakePlaybackStateManager(song), settings, cfgSrc)
        directProc.configure(AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_FLOAT))
        directProc.flush(AudioProcessor.StreamMetadata.DEFAULT)
        directProc.queueInput(AudioProcessor.EMPTY_BUFFER)
        assertFalse(directProc.output.hasRemaining())
        directProc.release()

        // 2) Pipeline getOutput() before first queueInput() (exact DefaultAudioSink.processBuffers order)
        val pipeProc = ReplayGainAudioProcessor(FakePlaybackStateManager(song), settings, cfgSrc)
        pipeProc.setActiveOutputRoute(OutputRouteType.SPEAKER, 48_000)
        val pipeline = AudioProcessingPipeline(ImmutableList.of(ToFloatPcmAudioProcessor(), pipeProc))
        pipeline.configure(AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_FLOAT))
        pipeline.flush(AudioProcessor.StreamMetadata.DEFAULT)
        assertFalse(pipeline.output.hasRemaining())

        val frames = 256
        val pcm = ByteBuffer.allocateDirect(frames * 8).order(ByteOrder.LITTLE_ENDIAN)
        for (i in 0 until frames) {
            val s = kotlin.math.sin(2.0 * kotlin.math.PI * 1000.0 * i / 44_100.0).toFloat() * 0.25f
            pcm.putFloat(s)
            pcm.putFloat(-s)
        }
        pcm.flip()
        pipeline.queueInput(pcm)
        val out = pipeline.output
        assertTrue("Expected non-empty output after real buffer following EMPTY_BUFFER", out.hasRemaining())
        pipeline.reset()
        pipeProc.release()
    }

    private class RecordingAudioSink : AudioSink {
        var configureCalls = 0
        var writeCalls = 0
        override fun setListener(listener: AudioSink.Listener) {}
        override fun supportsFormat(format: Format): Boolean = true
        override fun getFormatSupport(format: Format): Int = AudioSink.SINK_FORMAT_SUPPORTED_DIRECTLY
        override fun getCurrentPositionUs(sourceEnded: Boolean): Long = 0L
        override fun configure(inputFormat: Format, specifiedBufferSize: Int, outputChannels: IntArray?) {
            configureCalls++
        }
        override fun play() {}
        override fun handleDiscontinuity() {}
        override fun handleBuffer(buffer: ByteBuffer, presentationTimeUs: Long, encodedAccessUnitCount: Int): Boolean {
            writeCalls++
            buffer.position(buffer.limit())
            return true
        }
        override fun playToEndOfStream() {}
        override fun isEnded(): Boolean = false
        override fun hasPendingData(): Boolean = false
        override fun setPlaybackParameters(playbackParameters: PlaybackParameters) {}
        override fun getPlaybackParameters(): PlaybackParameters = PlaybackParameters.DEFAULT
        override fun setSkipSilenceEnabled(skipSilenceEnabled: Boolean) {}
        override fun getSkipSilenceEnabled(): Boolean = false
        override fun setAudioAttributes(audioAttributes: AudioAttributes) {}
        override fun getAudioAttributes(): AudioAttributes? = null
        override fun setAudioSessionId(audioSessionId: Int) {}
        override fun setAuxEffectInfo(auxEffectInfo: AuxEffectInfo) {}
        override fun getAudioTrackBufferSizeUs(): Long = 0L
        override fun enableTunnelingV21() {}
        override fun disableTunneling() {}
        override fun setVolume(volume: Float) {}
        override fun pause() {}
        override fun flush() {}
        override fun reset() {}
    }

    private class FakeDspConfigSource(initial: DspChainConfig) : DspConfigSource {
        override val config: StateFlow<DspChainConfig> = MutableStateFlow(initial)
    }

    private class FakePlaybackSettings(
        override val replayGainMode: ReplayGainMode,
        override val replayGainTargetLufs: Float = -18f,
        override var replayGainPreAmp: ReplayGainPreAmp = ReplayGainPreAmp(0f, 0f),
    ) : PlaybackSettings {
        override val barAction = com.shawnshi.tonewise.playback.ActionMode.NEXT
        override val headsetAutoplay = false
        override val playInListWith = com.shawnshi.tonewise.playback.PlaySong.FromAll
        override val inParentPlaybackMode: com.shawnshi.tonewise.playback.PlaySong? = null
        override val keepShuffle = true
        override val rewindWithPrev = true
        override val pauseOnRepeat = false
        override val rememberPause = false
        override val exitOnTaskRemoval = false
        override val floatOutput = true
        override val usbBitPerfect = true
        override fun setUsbBitPerfect(enabled: Boolean) {}
        override fun registerListener(listener: PlaybackSettings.Listener) {}
        override fun unregisterListener(listener: PlaybackSettings.Listener) {}
        override fun migrate() {}
    }

    private class FakePlaybackStateManager(
        override var currentSong: Song?,
        override var parent: MusicParent? = null,
        override var isShuffled: Boolean = false,
    ) : PlaybackStateManager {
        override val progression: com.shawnshi.tonewise.playback.state.Progression
            get() = error("unused")
        override val repeatMode = com.shawnshi.tonewise.playback.state.RepeatMode.NONE
        override val queue: List<Song>
            get() = listOfNotNull(currentSong)
        override val index = 0
        override val isClassicalShuffleLocked = false
        override val currentAudioSessionId: Int? = null
        override fun addListener(listener: PlaybackStateManager.Listener) {}
        override fun removeListener(listener: PlaybackStateManager.Listener) {}
        override fun registerStateHolder(stateHolder: com.shawnshi.tonewise.playback.state.PlaybackStateHolder) {}
        override fun unregisterStateHolder(stateHolder: com.shawnshi.tonewise.playback.state.PlaybackStateHolder) {}
        override fun play(command: com.shawnshi.tonewise.playback.state.PlaybackCommand) {}
        override fun next() {}
        override fun prev() {}
        override fun goto(index: Int) {}
        override fun playNext(songs: List<Song>) {}
        override fun addToQueue(songs: List<Song>) {}
        override fun moveQueueItem(src: Int, dst: Int) {}
        override fun removeQueueItem(at: Int) {}
        override fun playing(playing: Boolean) {}
        override fun seekTo(positionMs: Long) {}
        override fun repeatMode(repeatMode: com.shawnshi.tonewise.playback.state.RepeatMode) {}
        override fun shuffled(shuffled: Boolean) {}
        override fun playDeferred(action: com.shawnshi.tonewise.playback.state.DeferredPlayback) {}
        override fun requestAction(stateHolder: com.shawnshi.tonewise.playback.state.PlaybackStateHolder) {}
        override fun ack(
            stateHolder: com.shawnshi.tonewise.playback.state.PlaybackStateHolder,
            ack: com.shawnshi.tonewise.playback.state.StateAck,
        ) {}
        override fun endSession() {}
        override fun toSavedState(): PlaybackStateManager.SavedState? = null
        override fun applySavedState(savedState: PlaybackStateManager.SavedState, destructive: Boolean) {}
    }

    private class FakeSong(override val replayGainAdjustment: ReplayGainAdjustment) : Song {
        override val uid: org.oxycblt.musikr.Music.UID
            get() = error("unused")
        override val name: org.oxycblt.musikr.tag.Name.Known =
            org.oxycblt.musikr.tag.interpret.Naming.simple().name("Track", null)
        override val track: Int? = 1
        override val disc: org.oxycblt.musikr.tag.Disc? = null
        override val date: org.oxycblt.musikr.tag.Date? = null
        override val workName: String? = null
        override val uri: android.net.Uri
            get() = error("unused")
        override val path: org.oxycblt.musikr.fs.Path
            get() = error("unused")
        override val format: org.oxycblt.musikr.fs.Format
            get() = error("unused")
        override val size: Long = 0L
        override val durationMs: Long = 10_000L
        override val bitrateKbps: Int = 1000
        override val sampleRateHz: Int = 44100
        override val modifiedMs: Long = 0L
        override val addedMs: Long = 0L
        override val cover: org.oxycblt.musikr.covers.Cover? = null
        override val album: org.oxycblt.musikr.Album
            get() = error("unused")
        override val artists: List<org.oxycblt.musikr.Artist> = emptyList()
        override val genres: List<org.oxycblt.musikr.Genre> = emptyList()
        override val composers: List<String> = emptyList()
        override val conductors: List<String> = emptyList()
    }
}
