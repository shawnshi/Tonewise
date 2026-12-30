/*
 * Copyright (c) 2026 Tonewise Project
 * AudioP0P1ParityAndroidTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.dsp

import android.content.SharedPreferences
import androidx.media3.common.C
import androidx.media3.common.audio.AudioProcessor
import androidx.media3.common.util.UnstableApi
import androidx.media3.extractor.ExtractorInput
import androidx.media3.extractor.ExtractorOutput
import androidx.media3.extractor.PositionHolder
import androidx.media3.extractor.SeekMap
import androidx.media3.extractor.TrackOutput
import com.shawnshi.tonewise.playback.PlaybackSettings
import com.shawnshi.tonewise.playback.audio.AudioOutputManager
import com.shawnshi.tonewise.playback.audio.OutputRouteType
import com.shawnshi.tonewise.playback.audio.cue.CueSheetParser
import com.shawnshi.tonewise.playback.audio.dsd.DsdPcmExtractor
import com.shawnshi.tonewise.playback.audio.uac2.Uac2DescriptorParser
import com.shawnshi.tonewise.playback.replaygain.ReplayGainAudioProcessor
import com.shawnshi.tonewise.playback.replaygain.ReplayGainMode
import com.shawnshi.tonewise.playback.replaygain.ReplayGainPreAmp
import com.shawnshi.tonewise.playback.state.PlaybackStateManager
import java.io.File
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.file.Files
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.sin
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.tag.ReplayGainAdjustment

@OptIn(UnstableApi::class)
class AudioP0P1ParityAndroidTest {
    @Test
    fun firImpulseLoader_parses16Bit24Bit32BitFloatAndMonoAndCapsTaps() {
        val wav16 = buildWavBytes(formatTag = 1, channels = 1, sampleRate = 48_000, bitsPerSample = 16, samples = doubleArrayOf(0.5, -0.25, 0.0))
        val parsed16 = FirImpulseLoader.loadFromBytes(wav16, "mono16.wav")
        assertNotNull(parsed16)
        assertEquals(3, parsed16!!.tapCount)
        assertEquals(48_000, parsed16.sampleRateHz)
        assertEquals(0.5, parsed16.left[0], 1e-3)
        assertEquals(parsed16.left[0], parsed16.right[0], 1e-9)

        val wav24 = buildWavBytes(formatTag = 1, channels = 2, sampleRate = 44_100, bitsPerSample = 24, samples = doubleArrayOf(0.75, -0.5, 0.25, -0.25))
        val parsed24 = FirImpulseLoader.loadFromBytes(wav24, "stereo24.wav")
        assertNotNull(parsed24)
        assertEquals(2, parsed24!!.tapCount)
        assertEquals(44_100, parsed24.sampleRateHz)
        assertEquals(0.75, parsed24.left[0], 1e-4)
        assertEquals(-0.5, parsed24.right[0], 1e-4)

        val wavFloat = buildWavBytes(formatTag = 3, channels = 2, sampleRate = 96_000, bitsPerSample = 32, samples = doubleArrayOf(0.9, -0.8, 0.1, 0.2))
        val parsedFloat = FirImpulseLoader.loadFromBytes(wavFloat, "stereo32f.wav")
        assertNotNull(parsedFloat)
        assertEquals(2, parsedFloat!!.tapCount)
        assertEquals(96_000, parsedFloat.sampleRateHz)
        assertEquals(0.9, parsedFloat.left[0], 1e-5)
        assertEquals(-0.8, parsedFloat.right[0], 1e-5)

        val big = DoubleArray(FirImpulseLoader.MAX_FIR_TAPS + 500) { if (it == 0) 1.0 else 0.0 }
        val bigWav = buildWavBytes(formatTag = 3, channels = 1, sampleRate = 48_000, bitsPerSample = 32, samples = big)
        val parsedBig = FirImpulseLoader.loadFromBytes(bigWav, "big.wav")
        assertNotNull(parsedBig)
        assertEquals(FirImpulseLoader.MAX_FIR_TAPS, parsedBig!!.tapCount)
    }

    @Test
    fun dspEngine_preservesFirImpulseAcrossSampleRateReconfigure() {
        val eng = TonewiseDspEngine()
        eng.configure(44_100, 2)
        val ir = DoubleArray(64) { if (it == 0) 0.5 else 0.0 }
        val loaded = eng.loadFirImpulse(ir, ir, 44_100, 1.0)
        assertTrue(loaded)
        assertTrue(eng.hasLoadedFirImpulse)

        // Reconfigure to 96 kHz -> native handle recreated; FIR must remain cached & active.
        eng.configure(96_000, 2)
        assertTrue(eng.hasLoadedFirImpulse)
        val buf = DoubleArray(512 * 2) { 0.8 }
        eng.processInterleaved(buf, 512, 0.0)
        for (v in buf) assertTrue(v.isFinite())

        eng.clearFirImpulse()
        assertFalse(eng.hasLoadedFirImpulse)
        eng.release()
    }

    @Test
    fun replayGainProcessor_resamplerPhaseMode_andStateListener_andResyncSilence_andBidirectionalFade() {
        val settings =
            FakePlaybackSettings(
                replayGainMode = ReplayGainMode.OFF,
                internalResamplerEnabled = true,
                resamplerPhaseMode = 2, // MinimumPhase
                sampleRateResyncDelayMs = 50,
            )
        val proc = ReplayGainAudioProcessor(FakePlaybackStateManager(), settings, FakeDspConfigSource(DspChainConfig(enabled = false, limiterEnabled = false)))
        val states = mutableListOf<Boolean>()
        proc.setResamplerStateListener { states += it }
        proc.setActiveOutputRoute(OutputRouteType.WIRED, 48_000)

        // First track 44.1 kHz -> 48 kHz resampled
        val fmt1 = proc.configure(AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_FLOAT))
        assertEquals(48_000, fmt1.sampleRate)
        assertTrue(proc.isInternalResamplerActive)
        assertTrue(states.last())
        proc.flush()

        // Switch to 96 kHz -> 48 kHz with resync delay 50 ms -> 2400 leading zero frames prepended
        val fmt2 = proc.configure(AudioProcessor.AudioFormat(96_000, 2, C.ENCODING_PCM_FLOAT))
        assertEquals(48_000, fmt2.sampleRate)
        proc.flush()

        // Direct rate change test with bypass enabled (bit-perfect keeps real audio untouched while prepending zeros)
        val bpSettings = FakePlaybackSettings(replayGainMode = ReplayGainMode.OFF, sampleRateResyncDelayMs = 10)
        val bpProc = ReplayGainAudioProcessor(FakePlaybackStateManager(), bpSettings, FakeDspConfigSource(DspChainConfig(enabled = false, limiterEnabled = false)))
        bpProc.setBypassed(true)
        bpProc.configure(AudioProcessor.AudioFormat(44_100, 2, C.ENCODING_PCM_FLOAT))
        bpProc.flush()
        bpProc.configure(AudioProcessor.AudioFormat(48_000, 2, C.ENCODING_PCM_FLOAT)) // 10ms @ 48kHz = 480 silent frames
        bpProc.flush()
        val inFrames = 64
        val inBuf = ByteBuffer.allocateDirect(inFrames * 2 * 4).order(ByteOrder.LITTLE_ENDIAN)
        repeat(inFrames * 2) { inBuf.putFloat(0.5f) }
        inBuf.flip()
        bpProc.queueInput(inBuf)
        val outBuf = bpProc.output.order(ByteOrder.LITTLE_ENDIAN)
        assertEquals((480 + inFrames) * 2 * 4, outBuf.remaining())
        for (i in 0 until 480 * 2) assertEquals(0f, outBuf.getFloat(), 0f)
        for (i in 0 until inFrames * 2) assertEquals(0.5f, outBuf.getFloat(), 0f)
        bpProc.release()

        // Bidirectional micro-fade test
        val fadeSettings = FakePlaybackSettings(replayGainMode = ReplayGainMode.OFF, internalResamplerEnabled = false)
        val fadeProc = ReplayGainAudioProcessor(FakePlaybackStateManager(), fadeSettings, FakeDspConfigSource(DspChainConfig(enabled = false, limiterEnabled = false)))
        fadeProc.configure(AudioProcessor.AudioFormat(48_000, 2, C.ENCODING_PCM_FLOAT))
        fadeProc.flush()
        fadeProc.requestSmoothFadeOut(10.0) // 480 frames
        val fadeIn = ByteBuffer.allocateDirect(640 * 2 * 4).order(ByteOrder.LITTLE_ENDIAN)
        repeat(640 * 2) { fadeIn.putFloat(1.0f) }
        fadeIn.flip()
        fadeProc.queueInput(fadeIn)
        val fadedOut = fadeProc.output.order(ByteOrder.LITTLE_ENDIAN)
        val firstL = fadedOut.getFloat(0)
        val lastL = fadedOut.getFloat((639 * 2) * 4)
        assertTrue("Expected fade-out start near 1.0, got $firstL", firstL > 0.95f)
        assertEquals(0f, lastL, 1e-5f)
        assertTrue(fadeProc.isHoldingSilence)

        // Now fade back in from silence
        fadeProc.requestSmoothFadeIn(10.0)
        val fadeIn2 = ByteBuffer.allocateDirect(640 * 2 * 4).order(ByteOrder.LITTLE_ENDIAN)
        repeat(640 * 2) { fadeIn2.putFloat(1.0f) }
        fadeIn2.flip()
        fadeProc.queueInput(fadeIn2)
        val fadedIn = fadeProc.output.order(ByteOrder.LITTLE_ENDIAN)
        val startL = fadedIn.getFloat(0)
        val endL = fadedIn.getFloat((639 * 2) * 4)
        assertTrue("Expected fade-in start near 0.0, got $startL", startL < 0.05f)
        assertEquals(1.0f, endL, 1e-4f)
        assertFalse(fadeProc.isHoldingSilence)

        fadeProc.release()
        proc.release()
        assertFalse(states.last())
    }

    @Test
    fun audioOutputManager_integerUpsampling_keepsClockFamiliesIsolated() {
        val rates = intArrayOf(44_100, 48_000, 88_200, 96_000, 176_400, 192_000, 352_800, 384_000)
        assertEquals(44_100, AudioOutputManager.resolveIntegerUpsampleTargetRate(44_100, 0, rates))
        assertEquals(88_200, AudioOutputManager.resolveIntegerUpsampleTargetRate(44_100, 1, rates))
        assertEquals(176_400, AudioOutputManager.resolveIntegerUpsampleTargetRate(44_100, 2, rates))
        assertEquals(352_800, AudioOutputManager.resolveIntegerUpsampleTargetRate(44_100, 3, rates))
        assertEquals(96_000, AudioOutputManager.resolveIntegerUpsampleTargetRate(48_000, 1, rates))
        assertEquals(192_000, AudioOutputManager.resolveIntegerUpsampleTargetRate(48_000, 2, rates))
        assertEquals(384_000, AudioOutputManager.resolveIntegerUpsampleTargetRate(48_000, 3, rates))
        // When only 48k family rates are available, 44.1k must stay untouched (never cross-family).
        assertEquals(44_100, AudioOutputManager.resolveIntegerUpsampleTargetRate(44_100, 3, intArrayOf(48_000, 96_000, 192_000)))
    }

    @Test
    fun uac2DescriptorParser_parsesFeatureUnitHardwareVolumeAndMute() {
        val desc =
            byteArrayOf(
                9, 0x04, 0, 0, 0, 0x01, 0x01, 0x20, 0,
                8, 0x24, 0x0A, 0x29, 0x03, 0x07, 0x00, 0x00,
                // AC_FEATURE_UNIT: len=10, type=0x24, subType=0x06, bUnitID=0x0B, bSourceID=0x01, bmaControls(0)=0x0F (RW mute + RW vol)
                10, 0x24, 0x06, 0x0B, 0x01, 0x0F, 0x00, 0x00, 0x00, 0x00,
                9, 0x04, 1, 1, 1, 0x01, 0x02, 0x20, 0,
                16, 0x24, 0x01, 0x29, 0x00, 0x01, 0x01, 0x00, 0x00, 0x00, 0x02, 0, 0, 0, 0, 0,
                6, 0x24, 0x02, 0x01, 0x03, 0x18,
                7, 0x05, 0x01, 0x05, 0x00, 0x01, 0x01,
            )
        val profile = Uac2DescriptorParser.parse(desc)
        assertNotNull(profile)
        assertEquals(0x0B, profile!!.featureUnitId)
        assertTrue(profile.hasHardwareVolume)
        assertTrue(profile.hasHardwareMute)
    }

    @Test
    fun dsdPcmExtractor_sniffsAndDecodesSyntheticDsfAndDff() {
        val dsfBytes = buildSyntheticDsf(channels = 2, dsdRate = 2_822_400, blocksPerChannel = 2, blockSize = 4096)
        val dsfInput = ByteArrayExtractorInput(dsfBytes)
        val dsfExtractor = DsdPcmExtractor(FakePlaybackSettings(ReplayGainMode.OFF, dsdLowPassCutoffKhz = 30, dsdTargetPcmRateHz = 176_400))
        assertTrue(dsfExtractor.sniff(dsfInput))
        dsfInput.resetPeekPosition()
        val dsfOut = RecordingExtractorOutput()
        dsfExtractor.init(dsfOut)
        val pos = PositionHolder()
        var steps = 0
        while (steps < 10) {
            val res = dsfExtractor.read(dsfInput, pos)
            if (res == androidx.media3.extractor.Extractor.RESULT_SEEK) {
                dsfInput.seekToPosition(pos.position)
            } else if (res == androidx.media3.extractor.Extractor.RESULT_END_OF_INPUT) {
                break
            }
            steps++
        }
        assertNotNull(dsfOut.seekMap)
        assertTrue(dsfOut.seekMap!!.isSeekable)
        assertTrue(dsfOut.trackOutput.totalBytes > 0)
        assertEquals(176_400, dsfOut.trackOutput.lastFormat?.sampleRate)
        assertEquals(C.ENCODING_PCM_FLOAT, dsfOut.trackOutput.lastFormat?.pcmEncoding)
        dsfExtractor.seek(0L, 0L)
        assertTrue(dsfInput.position >= 0L)

        val dffBytes = buildSyntheticDff(channels = 2, dsdRate = 2_822_400, dataBytes = 4096)
        val dffInput = ByteArrayExtractorInput(dffBytes)
        val dffExtractor = DsdPcmExtractor(FakePlaybackSettings(ReplayGainMode.OFF, dsdLowPassCutoffKhz = 50, dsdTargetPcmRateHz = 352_800))
        assertTrue(dffExtractor.sniff(dffInput))
        dffInput.resetPeekPosition()
        val dffOut = RecordingExtractorOutput()
        dffExtractor.init(dffOut)
        var dffSteps = 0
        while (dffSteps < 10) {
            val res = dffExtractor.read(dffInput, pos)
            if (res == androidx.media3.extractor.Extractor.RESULT_SEEK) {
                dffInput.seekToPosition(pos.position)
            } else if (res == androidx.media3.extractor.Extractor.RESULT_END_OF_INPUT) {
                break
            }
            dffSteps++
        }
        assertTrue(dffOut.trackOutput.totalBytes > 0)
        assertEquals(352_800, dffOut.trackOutput.lastFormat?.sampleRate)
    }

    @Test
    fun cueSheetParser_parsesMultiTrackTimingAndChainedEndMs() {
        val cue =
            """
            REM GENRE Classical
            REM DATE 1977
            REM REPLAYGAIN_ALBUM_GAIN -5.20 dB
            PERFORMER "Berliner Philharmoniker"
            TITLE "Beethoven Symphony No. 9"
            FILE "disc1.flac" WAVE
              TRACK 01 AUDIO
                TITLE "I. Allegro ma non troppo"
                REM COMPOSER "Ludwig van Beethoven"
                REM REPLAYGAIN_TRACK_GAIN -4.10 dB
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                TITLE "II. Molto vivace"
                INDEX 01 15:32:38
              TRACK 03 AUDIO
                TITLE "III. Adagio molto e cantabile"
                INDEX 01 26:45:00
            """.trimIndent()

        val parsed = CueSheetParser.parse(cue)
        assertEquals("Classical", parsed.genre)
        assertEquals(1977, parsed.year)
        assertEquals(-5.20f, parsed.replayGainAlbumDb!!, 1e-3f)
        assertEquals(3, parsed.tracks.size)
        assertEquals(0L, parsed.tracks[0].startMs)
        // 15*60 + 32 = 932s; 38/75s = 507ms
        assertEquals(932_507L, parsed.tracks[0].endMs)
        assertEquals(932_507L, parsed.tracks[1].startMs)
        assertEquals(1_605_000L, parsed.tracks[1].endMs)
        assertNull(parsed.tracks[2].endMs)
        assertEquals("Ludwig van Beethoven", parsed.tracks[0].composer)
        assertEquals(-4.10f, parsed.tracks[0].replayGainTrackDb!!, 1e-3f)

        val frag = CueSheetParser.buildVirtualCueFragment(2, 932_507L, 1_605_000L)
        val round = CueSheetParser.parseVirtualCueFragment(frag)
        assertNotNull(round)
        assertEquals(932_507L, round!!.first)
        assertEquals(1_605_000L, round.second)
    }

    @Test
    fun dspRepository_autoLoadsSyncedProfileWithoutOverwritingUserEdits() {
        val tempDir = Files.createTempDirectory("tonewise_dsp_profiles_test").toFile()
        try {
            val irFile = File(tempDir, "hd650.wav")
            irFile.writeBytes(buildWavBytes(3, 1, 48_000, 32, doubleArrayOf(1.0, 0.0)))
            val txtFile = File(tempDir, "hd650_profile.txt")
            txtFile.writeText(
                """
                # Device: HD 650
                # ISO226: ON 78 dB
                Convolution: hd650.wav
                Preamp: -3.5 dB
                Filter: ON PK Fc 100 Hz Gain 2.5 dB Q 1.0
                """.trimIndent()
            )
            val prefs = InMemorySharedPreferences()
            val repo = DspRepository(context = null, prefs = prefs, checkRomConflict = false)
            val loaded = repo.tryAutoLoadSyncedProfileForDevice("Sennheiser HD 650", tempDir)
            assertNotNull(loaded)
            assertEquals(-3.5, loaded!!.preampDb, 1e-4)
            assertEquals(true, loaded.iso226Enabled)
            assertEquals(78.0, loaded.iso226RefSplDb, 1e-4)
            assertEquals(irFile.absolutePath, loaded.firWavPath)

            // No match returns null
            assertNull(repo.tryAutoLoadSyncedProfileForDevice("Unknown BT Speaker", tempDir))
        } finally {
            tempDir.deleteRecursively()
        }
    }

    // --- Helpers ---

    private fun buildWavBytes(
        formatTag: Int,
        channels: Int,
        sampleRate: Int,
        bitsPerSample: Int,
        samples: DoubleArray,
    ): ByteArray {
        val bps = bitsPerSample / 8
        val dataBytes = samples.size * bps
        val totalSize = 44 + dataBytes
        val bb = ByteBuffer.allocate(totalSize).order(ByteOrder.LITTLE_ENDIAN)
        bb.put("RIFF".toByteArray(Charsets.US_ASCII))
        bb.putInt(totalSize - 8)
        bb.put("WAVE".toByteArray(Charsets.US_ASCII))
        bb.put("fmt ".toByteArray(Charsets.US_ASCII))
        bb.putInt(16)
        bb.putShort(formatTag.toShort())
        bb.putShort(channels.toShort())
        bb.putInt(sampleRate)
        bb.putInt(sampleRate * channels * bps)
        bb.putShort((channels * bps).toShort())
        bb.putShort(bitsPerSample.toShort())
        bb.put("data".toByteArray(Charsets.US_ASCII))
        bb.putInt(dataBytes)
        for (s in samples) {
            when {
                formatTag == 1 && bitsPerSample == 16 -> bb.putShort((s * 32767.0).toInt().toShort())
                formatTag == 1 && bitsPerSample == 24 -> {
                    val v = (s * 8388607.0).toInt()
                    bb.put((v and 0xFF).toByte())
                    bb.put(((v shr 8) and 0xFF).toByte())
                    bb.put(((v shr 16) and 0xFF).toByte())
                }
                formatTag == 1 && bitsPerSample == 32 -> bb.putInt((s * 2147483647.0).toInt())
                formatTag == 3 && bitsPerSample == 32 -> bb.putFloat(s.toFloat())
            }
        }
        return bb.array()
    }

    private fun buildSyntheticDsf(channels: Int, dsdRate: Int, blocksPerChannel: Int, blockSize: Int): ByteArray {
        val dataLen = channels.toLong() * blocksPerChannel * blockSize
        val totalLen = 92 + dataLen.toInt()
        val bb = ByteBuffer.allocate(totalLen).order(ByteOrder.LITTLE_ENDIAN)
        // DSD chunk (28 bytes)
        bb.put("DSD ".toByteArray(Charsets.US_ASCII))
        bb.putLong(28L)
        bb.putLong(totalLen.toLong())
        bb.putLong(0L)
        // fmt chunk (52 bytes)
        bb.put("fmt ".toByteArray(Charsets.US_ASCII))
        bb.putLong(52L)
        bb.putInt(1) // version
        bb.putInt(0) // formatId raw
        bb.putInt(2) // channelType stereo
        bb.putInt(channels)
        bb.putInt(dsdRate)
        bb.putInt(1) // bitsPerSample LSB-first
        bb.putLong(blocksPerChannel.toLong() * blockSize * 8L)
        bb.putInt(blockSize)
        bb.putInt(0)
        // data chunk header (12 bytes)
        bb.put("data".toByteArray(Charsets.US_ASCII))
        bb.putLong(12L + dataLen)
        val out = bb.array()
        for (i in 92 until totalLen) out[i] = 0x55.toByte()
        return out
    }

    private fun buildSyntheticDff(channels: Int, dsdRate: Int, dataBytes: Int): ByteArray {
        // Build PROP/SND subchunks: FS(16) + CHNL(14+2*ch) + CMPR(16)
        val chnlSize = 2 + 4 * channels
        val propPayload = 4 + 16 + (12 + chnlSize) + 16
        val totalAfterFrm8 = 4 + (12 + propPayload) + (12 + dataBytes)
        val bb = ByteBuffer.allocate(12 + totalAfterFrm8).order(ByteOrder.BIG_ENDIAN)
        bb.put("FRM8".toByteArray(Charsets.US_ASCII))
        bb.putLong(totalAfterFrm8.toLong())
        bb.put("DSD ".toByteArray(Charsets.US_ASCII))
        bb.put("PROP".toByteArray(Charsets.US_ASCII))
        bb.putLong(propPayload.toLong())
        bb.put("SND ".toByteArray(Charsets.US_ASCII))
        bb.put("FS  ".toByteArray(Charsets.US_ASCII))
        bb.putLong(4L)
        bb.putInt(dsdRate)
        bb.put("CHNL".toByteArray(Charsets.US_ASCII))
        bb.putLong(chnlSize.toLong())
        bb.putShort(channels.toShort())
        repeat(channels) { bb.put("SLFT".toByteArray(Charsets.US_ASCII)) }
        bb.put("CMPR".toByteArray(Charsets.US_ASCII))
        bb.putLong(4L)
        bb.put("DSD ".toByteArray(Charsets.US_ASCII))
        bb.put("DSD ".toByteArray(Charsets.US_ASCII))
        bb.putLong(dataBytes.toLong())
        repeat(dataBytes) { bb.put(0x55.toByte()) }
        return bb.array()
    }

    private class ByteArrayExtractorInput(private val data: ByteArray) : ExtractorInput {
        private var pos = 0
        private var peekPos = 0

        override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
            val avail = data.size - pos
            if (avail <= 0) return C.RESULT_END_OF_INPUT
            val n = minOf(avail, length)
            System.arraycopy(data, pos, buffer, offset, n)
            pos += n
            peekPos = pos
            return n
        }

        override fun readFully(target: ByteArray, offset: Int, length: Int, allowEndOfInput: Boolean): Boolean {
            if (pos + length > data.size) return false
            System.arraycopy(data, pos, target, offset, length)
            pos += length
            peekPos = pos
            return true
        }

        override fun readFully(target: ByteArray, offset: Int, length: Int) {
            check(readFully(target, offset, length, false))
        }

        override fun skip(length: Int): Int {
            val n = minOf(data.size - pos, length)
            pos += n
            peekPos = pos
            return n
        }

        override fun skipFully(length: Int, allowEndOfInput: Boolean): Boolean {
            if (pos + length > data.size) return false
            pos += length
            peekPos = pos
            return true
        }

        override fun skipFully(length: Int) {
            check(skipFully(length, false))
        }

        override fun peek(target: ByteArray, offset: Int, length: Int): Int {
            val avail = data.size - peekPos
            if (avail <= 0) return C.RESULT_END_OF_INPUT
            val n = minOf(avail, length)
            System.arraycopy(data, peekPos, target, offset, n)
            peekPos += n
            return n
        }

        override fun peekFully(target: ByteArray, offset: Int, length: Int, allowEndOfInput: Boolean): Boolean {
            if (peekPos + length > data.size) return false
            System.arraycopy(data, peekPos, target, offset, length)
            peekPos += length
            return true
        }

        override fun peekFully(target: ByteArray, offset: Int, length: Int) {
            check(peekFully(target, offset, length, false))
        }

        override fun advancePeekPosition(length: Int, allowEndOfInput: Boolean): Boolean {
            if (peekPos + length > data.size) return false
            peekPos += length
            return true
        }

        override fun advancePeekPosition(length: Int) {
            check(advancePeekPosition(length, false))
        }

        override fun resetPeekPosition() {
            peekPos = pos
        }

        override fun getPeekPosition(): Long = peekPos.toLong()

        override fun getPosition(): Long = pos.toLong()

        fun seekToPosition(value: Long) {
            pos = value.toInt().coerceIn(0, data.size)
            peekPos = pos
        }

        override fun getLength(): Long = data.size.toLong()

        override fun <E : Throwable?> setRetryPosition(position: Long, e: E) {
            throw e!!
        }
    }

    private class RecordingTrackOutput : TrackOutput {
        var lastFormat: androidx.media3.common.Format? = null
        var totalBytes: Int = 0
        override fun format(format: androidx.media3.common.Format) {
            lastFormat = format
        }
        override fun sampleData(
            input: androidx.media3.common.DataReader,
            length: Int,
            allowEndOfInput: Boolean,
            sampleDataPart: Int,
        ): Int = length
        override fun sampleData(data: androidx.media3.common.util.ParsableByteArray, length: Int, sampleDataPart: Int) {
            totalBytes += length
        }
        override fun sampleMetadata(
            timeUs: Long,
            flags: Int,
            size: Int,
            offset: Int,
            cryptoData: TrackOutput.CryptoData?,
        ) {}
    }

    private class RecordingExtractorOutput : ExtractorOutput {
        val trackOutput = RecordingTrackOutput()
        var seekMap: SeekMap? = null
        override fun track(id: Int, type: Int): TrackOutput = trackOutput
        override fun endTracks() {}
        override fun seekMap(seekMap: SeekMap) {
            this.seekMap = seekMap
        }
    }

    private class FakeDspConfigSource(initial: DspChainConfig) : DspConfigSource {
        override val config: StateFlow<DspChainConfig> = MutableStateFlow(initial)
    }

    private class FakePlaybackSettings(
        override val replayGainMode: ReplayGainMode,
        override val internalResamplerEnabled: Boolean = true,
        override val resamplerPhaseMode: Int = 0,
        override val sampleRateResyncDelayMs: Int = 0,
        override val dsdLowPassCutoffKhz: Int = 30,
        override val dsdTargetPcmRateHz: Int = 176_400,
    ) : PlaybackSettings {
        override var replayGainPreAmp: ReplayGainPreAmp = ReplayGainPreAmp(0f, 0f)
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
        override val usbBitPerfect = false
        override fun registerListener(listener: PlaybackSettings.Listener) {}
        override fun unregisterListener(listener: PlaybackSettings.Listener) {}
        override fun migrate() {}
    }

    private class FakePlaybackStateManager : PlaybackStateManager {
        override val currentSong: Song? = null
        override val parent: MusicParent? = null
        override val isShuffled = false
        override val progression: com.shawnshi.tonewise.playback.state.Progression
            get() = error("unused")
        override val repeatMode = com.shawnshi.tonewise.playback.state.RepeatMode.NONE
        override val queue: List<Song> = emptyList()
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

    private class InMemorySharedPreferences : SharedPreferences {
        private val map = HashMap<String, Any?>()
        override fun getAll(): MutableMap<String, *> = HashMap(map)
        override fun getString(key: String?, defValue: String?): String? = map[key] as? String ?: defValue
        @Suppress("UNCHECKED_CAST")
        override fun getStringSet(key: String?, defValues: MutableSet<String>?): MutableSet<String>? = map[key] as? MutableSet<String> ?: defValues
        override fun getInt(key: String?, defValue: Int): Int = map[key] as? Int ?: defValue
        override fun getLong(key: String?, defValue: Long): Long = map[key] as? Long ?: defValue
        override fun getFloat(key: String?, defValue: Float): Float = map[key] as? Float ?: defValue
        override fun getBoolean(key: String?, defValue: Boolean): Boolean = map[key] as? Boolean ?: defValue
        override fun contains(key: String?): Boolean = map.containsKey(key)
        override fun edit(): SharedPreferences.Editor = object : SharedPreferences.Editor {
            private val pending = HashMap<String, Any?>()
            private var clear = false
            override fun putString(key: String?, value: String?) = apply { if (key != null) pending[key] = value }
            override fun putStringSet(key: String?, values: MutableSet<String>?) = apply { if (key != null) pending[key] = values }
            override fun putInt(key: String?, value: Int) = apply { if (key != null) pending[key] = value }
            override fun putLong(key: String?, value: Long) = apply { if (key != null) pending[key] = value }
            override fun putFloat(key: String?, value: Float) = apply { if (key != null) pending[key] = value }
            override fun putBoolean(key: String?, value: Boolean) = apply { if (key != null) pending[key] = value }
            override fun remove(key: String?) = apply { if (key != null) pending[key] = null }
            override fun clear() = apply { clear = true }
            override fun commit(): Boolean { apply(); return true }
            override fun apply() {
                if (clear) map.clear()
                for ((k, v) in pending) {
                    if (v == null) map.remove(k) else map[k] = v
                }
            }
        }
        override fun registerOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) {}
        override fun unregisterOnSharedPreferenceChangeListener(listener: SharedPreferences.OnSharedPreferenceChangeListener?) {}
    }
}
