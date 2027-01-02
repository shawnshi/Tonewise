/*
 * Copyright (c) 2026 Tonewise Project
 * TonewiseCoreJNI.kt is part of Tonewise.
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
 
package org.oxycblt.musikr.core

import java.io.File
import java.nio.ByteBuffer

internal object TonewiseCoreJNI {
    @Volatile
    var isLoaded: Boolean = false
        private set

    fun ensureLoaded() {
        if (isLoaded) return
        synchronized(this) {
            if (!isLoaded) {
                try {
                    System.loadLibrary("tonewise_core")
                } catch (err: UnsatisfiedLinkError) {
                    val hostLib = findHostNativeLibrary() ?: throw err
                    System.load(hostLib.absolutePath)
                }
                try {
                    verifyAbiVersion()
                    isLoaded = true
                } catch (t: Throwable) {
                    isLoaded = false
                    throw t
                }
            }
        }
    }

    private fun findHostNativeLibrary(): File? {
        val os = System.getProperty("os.name")?.lowercase().orEmpty()
        val libName =
            when {
                os.contains("win") -> "tonewise_core.dll"
                os.contains("mac") -> "libtonewise_core.dylib"
                else -> "libtonewise_core.so"
            }
        var cur: File? = File(System.getProperty("user.dir") ?: ".").absoluteFile
        repeat(6) {
            if (cur == null) return@repeat
            val candidate = File(cur, "core/target/release/$libName")
            if (candidate.isFile) return candidate
            cur = cur?.parentFile
        }
        return null
    }

    fun loadFromPath(absolutePath: String) {
        synchronized(this) {
            if (!isLoaded) {
                System.load(absolutePath)
                try {
                    verifyAbiVersion()
                    isLoaded = true
                } catch (t: Throwable) {
                    isLoaded = false
                    throw t
                }
            }
        }
    }

    private fun verifyAbiVersion() {
        val actual = nativeAbiVersion()
        TonewiseCore.checkAbiVersionMatch(actual)
    }

    external fun nativeAbiVersion(): Int

    external fun nativeSplitArtistsJson(raw: String): String

    external fun nativeClassicalDispatchJson(requestJson: String): String

    external fun nativeEvaluateSceneJson(sceneJson: String, tracksJson: String): String

    external fun nativeEvaluateScenesBatchJson(scenesJson: String, tracksJson: String): String

    external fun nativeMergeM3u8Json(requestJson: String): String

    external fun nativeAudioFingerprintFd(fd: Int): String

    external fun nativeAudioFingerprintPath(path: String): String

    external fun nativeLookupWaveformFd(fd: Int, blake3Hex: String): String

    external fun nativeLookupWaveformPath(archivePath: String, blake3Hex: String): String

    external fun nativeLookupWaveformBytes(archivePath: String, blake3Hex: String): ByteArray?

    external fun nativeLookupWaveformFdBytes(fd: Int, blake3Hex: String): ByteArray?

    external fun nativeApplyLwwMutationsJson(requestJson: String): String

    external fun nativeApplyLwwMutationsBatchJson(requestJson: String): String

    external fun nativeMergeSessionsJson(requestJson: String): String

    external fun nativeApplyHeaderPatchFd(
        fd: Int,
        expectedOldHex: String,
        newHeader: ByteArray,
    ): String

    external fun nativeApplyHeaderPatchPath(
        path: String,
        expectedOldHex: String,
        newHeader: ByteArray,
    ): String

    external fun nativeResolveAutoEqJson(requestJson: String): String

    external fun nativeComposeDspJson(requestJson: String): String

    external fun nativeDefaultAutoEqCatalogJson(): String

    external fun nativeParseApoJson(rawApo: String): String

    external fun nativeDspCreate(sampleRate: Int, channels: Int): Long

    external fun nativeDspDestroy(handle: Long)

    external fun nativeDspReset(handle: Long)

    external fun nativeDspConfigure(
        handle: Long,
        flags: Int,
        crossfeedModel: Int,
        nightDrcStrength: Int,
        scalars: DoubleArray,
        bandTypes: IntArray,
        bandChannels: IntArray,
        bandEnabled: BooleanArray,
        bandFreqs: DoubleArray,
        bandGains: DoubleArray,
        bandQs: DoubleArray,
    ): Int

    external fun nativeDspProcessFullDirect(
        handle: Long,
        directBuf: ByteBuffer,
        frames: Int,
        replayGainDb: Double,
    ): Int

    external fun nativeDspDrainLimiterDirect(
        handle: Long,
        directBuf: ByteBuffer,
        maxFrames: Int,
    ): Int

    external fun nativeDspGetTelemetry(
        handle: Long,
        outDoubles: DoubleArray,
        outLongs: LongArray,
        resetPeak: Boolean,
    ): Int

    external fun nativeDspResetClipCount(handle: Long)

    external fun nativeDspIsSettling(handle: Long): Boolean

    external fun nativeDspSetIso226(
        handle: Long,
        enabled: Boolean,
        refSplDb: Double,
        volumeAttenDb: Double,
    ): Int

    external fun nativeDspLoadFirIr(
        handle: Long,
        leftIr: DoubleArray,
        rightIr: DoubleArray,
        irSampleRateHz: Int,
        dryWetMix: Double,
    ): Int

    external fun nativeDspClearFirIr(handle: Long)

    external fun nativeDspSetFirMix(handle: Long, dryWetMix: Double): Int

    external fun nativeResamplerCreate(
        inRate: Int,
        outRate: Int,
        channels: Int,
        phaseMode: Int,
    ): Long

    external fun nativeResamplerDestroy(handle: Long)

    external fun nativeResamplerReset(handle: Long)

    external fun nativeResamplerProcessDirect(
        handle: Long,
        inDirect: ByteBuffer,
        inFrames: Int,
        outDirect: ByteBuffer,
        outMaxFrames: Int,
    ): Int

    external fun nativeResamplerFlushDirect(
        handle: Long,
        outDirect: ByteBuffer,
        outMaxFrames: Int,
    ): Int

    external fun nativeUac2Open(
        fd: Int,
        endpointOut: Int,
        sampleRateHz: Int,
        channels: Int,
        subslotBytes: Int,
        maxPacketBytes: Int,
        isHighSpeed: Boolean,
    ): Long

    external fun nativeUac2WritePcmDirect(
        handle: Long,
        directBuf: ByteBuffer,
        byteCount: Int,
    ): Int

    external fun nativeUac2Close(handle: Long)

    external fun nativeUac2GetStats(handle: Long, outLongs: LongArray): Int

    external fun nativeAirplayOpen(
        host: String,
        port: Int,
        name: String,
        latencyMs: Int,
    ): Long

    external fun nativeAirplayLastError(): String

    external fun nativeAirplayWritePcm16Direct(
        handle: Long,
        directBuf: ByteBuffer,
        frames: Int,
    ): Int

    external fun nativeAirplaySetVolumeDb(handle: Long, db: Float): Int

    external fun nativeAirplaySetPaused(handle: Long, paused: Boolean): Int

    external fun nativeAirplayFlush(handle: Long): Int

    external fun nativeAirplayGetStatusJson(handle: Long): String

    external fun nativeAirplayQueuedFrames(handle: Long): Long

    external fun nativeAirplayClose(handle: Long)
}
