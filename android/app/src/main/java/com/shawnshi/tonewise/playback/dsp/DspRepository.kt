/*
 * Copyright (c) 2026 Tonewise Project
 * DspRepository.kt is part of Tonewise.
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

import android.content.Context
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.content.edit
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import javax.inject.Inject
import javax.inject.Singleton
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch

data class SyncedDspProfileSummary(
    val fileName: String,
    val displayName: String,
    val boundDeviceName: String?,
    val hasFirImpulse: Boolean,
    val hasIso226: Boolean,
)

@Singleton
class DspRepository
internal constructor(
    private val context: Context?,
    private val prefs: SharedPreferences,
    checkRomConflict: Boolean,
) : DspConfigSource {
    @Inject
    constructor(
        @ApplicationContext context: Context
    ) : this(
        context = context,
        prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE),
        checkRomConflict = true,
    )

    private val _activeDeviceFingerprint = MutableStateFlow("UNKNOWN:system output")
    val activeDeviceFingerprint: StateFlow<String> = _activeDeviceFingerprint

    private val _activeProfileLabel = MutableStateFlow("System Output")
    val activeProfileLabel: StateFlow<String> = _activeProfileLabel

    private val _deviceConfig =
        MutableStateFlow(loadConfigForFingerprint(_activeDeviceFingerprint.value))
    val deviceConfig: StateFlow<DspChainConfig> = _deviceConfig

    private val _autoEqPolicy = MutableStateFlow(loadAutoEqPolicy())
    val autoEqPolicy: StateFlow<AutoEqPolicy> = _autoEqPolicy

    private val _activeContentResolution = MutableStateFlow(DISABLED_AUTO_EQ)
    val activeContentResolution: StateFlow<ResolvedAutoEq> = _activeContentResolution

    private var lastTrackInput: TrackAutoEqInput? = null
    private var lastWorkKey: String? = null
    private val autoEqResolutionCacheLock = Any()
    private val autoEqResolutionCache =
        object : LinkedHashMap<String, ResolvedAutoEq>(64, 0.75f, true) {
            override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, ResolvedAutoEq>?): Boolean =
                size > 64
        }

    private val _config =
        MutableStateFlow(
            composeEffectiveConfig(
                _deviceConfig.value,
                _autoEqPolicy.value,
                _activeContentResolution.value,
            )
        )
    override val config: StateFlow<DspChainConfig> = _config

    private val ioScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var pendingSaveJob: Job? = null
    private var pendingAutoEqSaveJob: Job? = null
    private val _romConflictHint = MutableStateFlow<String?>(null)
    val romConflictHint: StateFlow<String?> = _romConflictHint

    init {
        if (checkRomConflict) {
            ioScope.launch {
                _romConflictHint.value = detectRomAudioEffectConflict()
            }
        }
    }

    private val _usbBitPerfectConfirmed =
        MutableStateFlow(prefs.getBoolean(KEY_USB_VOLUME_CONFIRMED, false))
    val usbBitPerfectConfirmed: StateFlow<Boolean> = _usbBitPerfectConfirmed

    private val _syncedProfiles = MutableStateFlow<List<SyncedDspProfileSummary>>(emptyList())
    val syncedProfiles: StateFlow<List<SyncedDspProfileSummary>> = _syncedProfiles

    init {
        if (context != null) {
            ioScope.launch { refreshSyncedDeviceProfiles() }
        }
    }

    fun onDeviceRouteChanged(
        routeTypeName: String,
        deviceName: String,
        stableId: String? = null,
    ) {
        val cleanName = deviceName.trim().ifEmpty { "System Output" }
        val keyPart =
            stableId?.trim()?.takeIf { it.isNotEmpty() }?.lowercase()
                ?: cleanName.lowercase()
        val fp = "$routeTypeName:$keyPart"
        if (fp == _activeDeviceFingerprint.value) return
        _activeDeviceFingerprint.value = fp
        _activeProfileLabel.value = "$cleanName ($routeTypeName)"
        val hasUserOverride = prefs.contains("$KEY_PROFILE_PREFIX$fp")
        _deviceConfig.value =
            if (hasUserOverride) {
                loadConfigForFingerprint(fp)
            } else {
                tryAutoLoadSyncedProfileForDevice(cleanName)
                    ?: if (routeTypeName == "AIRPLAY") {
                        DspChainConfig(
                            enabled = false,
                            crossfeedEnabled = false,
                            iso226Enabled = false,
                            limiterEnabled = true,
                        )
                    } else {
                        DspChainConfig()
                    }
            }
        recomputeEffectiveConfig()
    }

    fun listSyncedDeviceProfiles(): List<SyncedDspProfileSummary> = _syncedProfiles.value

    fun refreshSyncedDeviceProfiles() {
        val ctx = context ?: return
        val dir = File(ctx.filesDir, SYNCED_PROFILES_REL_DIR)
        if (!dir.isDirectory) {
            _syncedProfiles.value = emptyList()
            return
        }
        val list =
            dir.walkTopDown()
                .filter { it.isFile && it.extension.equals("txt", ignoreCase = true) }
                .take(128)
                .mapNotNull { file ->
                    val raw = runCatching { file.readText(Charsets.UTF_8) }.getOrNull() ?: return@mapNotNull null
                    val directives = TonewiseDspEngine.parseExtendedApoDirectives(raw)
                    val relName = file.relativeTo(dir).path.replace('\\', '/')
                    SyncedDspProfileSummary(
                        fileName = relName,
                        displayName = file.nameWithoutExtension,
                        boundDeviceName = directives.boundDeviceName,
                        hasFirImpulse = !directives.firImpulsePath.isNullOrBlank(),
                        hasIso226 = directives.iso226Enabled == true,
                    )
                }
                .sortedBy { it.displayName.lowercase() }
                .toList()
        _syncedProfiles.value = list

        // If current active device has no user override yet, auto-apply a newly synced matching profile.
        val fp = _activeDeviceFingerprint.value
        if (!prefs.contains("$KEY_PROFILE_PREFIX$fp")) {
            val deviceName = fp.substringAfter(':', "")
            if (deviceName.isNotEmpty()) {
                tryAutoLoadSyncedProfileForDevice(deviceName)?.let { loaded ->
                    _deviceConfig.value = loaded
                    recomputeEffectiveConfig()
                }
            }
        }
    }

    fun applySyncedDeviceProfile(fileName: String): Boolean {
        val ctx = context ?: return false
        val dir = File(ctx.filesDir, SYNCED_PROFILES_REL_DIR)
        val file = resolveSafeProfileFile(dir, fileName) ?: return false
        val parsed = parseSyncedProfileFile(file, dir) ?: return false
        val fp = _activeDeviceFingerprint.value
        pendingSaveJob?.cancel()
        pendingSaveJob = null
        _deviceConfig.value = parsed
        saveConfigForFingerprint(fp, parsed)
        recomputeEffectiveConfig()
        return true
    }

    internal fun tryAutoLoadSyncedProfileForDevice(
        deviceName: String,
        profilesDirOverride: File? = null,
    ): DspChainConfig? {
        val dir =
            profilesDirOverride
                ?: context?.let { File(it.filesDir, SYNCED_PROFILES_REL_DIR) }
                ?: return null
        if (!dir.isDirectory || deviceName.isBlank()) return null

        val files =
            dir.walkTopDown()
                .filter { it.isFile && it.extension.equals("txt", ignoreCase = true) }
                .take(128)
                .toList()
        for (file in files) {
            val raw = runCatching { file.readText(Charsets.UTF_8) }.getOrNull() ?: continue
            val directives = TonewiseDspEngine.parseExtendedApoDirectives(raw)
            val stem = file.nameWithoutExtension
            val matches =
                (!directives.boundDeviceName.isNullOrBlank() &&
                    deviceName.contains(directives.boundDeviceName, ignoreCase = true)) ||
                    (stem.length >= 2 && deviceName.contains(stem, ignoreCase = true))
            if (!matches) continue
            return parseSyncedProfileText(raw, file.parentFile ?: dir, dir)
        }
        return null
    }

    private fun parseSyncedProfileFile(file: File, rootDir: File): DspChainConfig? {
        if (!file.isFile) return null
        val raw = runCatching { file.readText(Charsets.UTF_8) }.getOrNull() ?: return null
        return parseSyncedProfileText(raw, file.parentFile ?: rootDir, rootDir)
    }

    private fun parseSyncedProfileText(raw: String, baseDir: File, rootDir: File): DspChainConfig {
        val base = TonewiseDspEngine.parseEqualizerApo(raw)
        val directives = TonewiseDspEngine.parseExtendedApoDirectives(raw)
        val resolvedFir =
            directives.firImpulsePath?.let { rawPath ->
                val clean = rawPath.replace('\\', '/').trimStart('/')
                if (clean.contains("..") || clean.startsWith("/") || clean.contains(":")) {
                    null
                } else {
                    val cand = runCatching { File(baseDir, clean).canonicalFile }.getOrNull()
                    val rootCanon = runCatching { rootDir.canonicalFile }.getOrNull()
                    if (cand != null && rootCanon != null &&
                        cand.path.startsWith(rootCanon.path + File.separator) &&
                        cand.isFile
                    ) {
                        cand.absolutePath
                    } else {
                        null
                    }
                }
            }
        val cur = _deviceConfig.value
        return base.copy(
            externalBridgeMode = false,
            crossfeedEnabled = cur.crossfeedEnabled,
            crossfeedCutoffHz = cur.crossfeedCutoffHz,
            crossfeedFeedDb = cur.crossfeedFeedDb,
            crossfeedDelayMs = cur.crossfeedDelayMs,
            balanceDb = cur.balanceDb,
            invertLeftPhase = cur.invertLeftPhase,
            invertRightPhase = cur.invertRightPhase,
            monoFold = cur.monoFold,
            limiterEnabled = cur.limiterEnabled,
            limiterCeilingDb = cur.limiterCeilingDb,
            noiseShapingEnabled = cur.noiseShapingEnabled,
            noiseShapingMode = cur.resolvedNoiseShapingMode(),
            headroomDb = cur.headroomDb,
            crossfeedModel = cur.crossfeedModel,
            nightDrcStrength = cur.nightDrcStrength,
            iso226Enabled = directives.iso226Enabled ?: cur.iso226Enabled,
            iso226RefSplDb = directives.iso226RefSplDb ?: cur.iso226RefSplDb,
            firWavPath = resolvedFir ?: cur.firWavPath,
            firDryWetMix = cur.firDryWetMix,
        )
    }

    private fun resolveSafeProfileFile(rootDir: File, rawRelName: String): File? {
        val clean = rawRelName.replace('\\', '/').trim().trimStart('/')
        if (clean.isEmpty() || clean.contains("..") || clean.contains(':') || clean.contains('\u0000')) {
            return null
        }
        val rootCanon = runCatching { rootDir.canonicalFile }.getOrNull() ?: return null
        val cand = runCatching { File(rootDir, clean).canonicalFile }.getOrNull() ?: return null
        return if (cand.path.startsWith(rootCanon.path + File.separator) && cand.isFile) cand else null
    }

    fun updateConfig(transform: (DspChainConfig) -> DspChainConfig) {
        val fp = _activeDeviceFingerprint.value
        val updated = transform(_deviceConfig.value)
        _deviceConfig.value = updated
        recomputeEffectiveConfig()
        pendingSaveJob?.cancel()
        pendingSaveJob = ioScope.launch {
            delay(250L)
            saveConfigForFingerprint(fp, updated)
        }
    }

    fun applyPreset(presetId: DspPresetId) {
        val cur = _deviceConfig.value
        val next =
            DspChainConfig.preset(presetId).copy(
                externalBridgeMode = cur.externalBridgeMode,
                balanceDb = cur.balanceDb,
                invertLeftPhase = cur.invertLeftPhase,
                invertRightPhase = cur.invertRightPhase,
                monoFold = cur.monoFold,
                noiseShapingEnabled = cur.noiseShapingEnabled,
                noiseShapingMode = cur.resolvedNoiseShapingMode(),
                headroomDb = cur.headroomDb,
                crossfeedModel = cur.crossfeedModel,
                nightDrcStrength = cur.nightDrcStrength,
                limiterCeilingDb = cur.limiterCeilingDb,
                crossfeedDelayMs = cur.crossfeedDelayMs,
            )
        pendingSaveJob?.cancel()
        pendingSaveJob = null
        _deviceConfig.value = next
        saveConfigForFingerprint(_activeDeviceFingerprint.value, next)
        recomputeEffectiveConfig()
    }

    fun importEqualizerApo(text: String): Int {
        val parsed = TonewiseDspEngine.parseEqualizerApo(text)
        val cur = _deviceConfig.value
        val updated =
            parsed.copy(
                externalBridgeMode = false,
                crossfeedEnabled = cur.crossfeedEnabled,
                crossfeedCutoffHz = cur.crossfeedCutoffHz,
                crossfeedFeedDb = cur.crossfeedFeedDb,
                crossfeedDelayMs = cur.crossfeedDelayMs,
                balanceDb = cur.balanceDb,
                invertLeftPhase = cur.invertLeftPhase,
                invertRightPhase = cur.invertRightPhase,
                monoFold = cur.monoFold,
                limiterEnabled = cur.limiterEnabled,
                limiterCeilingDb = cur.limiterCeilingDb,
                noiseShapingEnabled = cur.noiseShapingEnabled,
                noiseShapingMode = cur.resolvedNoiseShapingMode(),
                headroomDb = cur.headroomDb,
                crossfeedModel = cur.crossfeedModel,
                nightDrcStrength = cur.nightDrcStrength,
            )
        pendingSaveJob?.cancel()
        pendingSaveJob = null
        _deviceConfig.value = updated
        saveConfigForFingerprint(_activeDeviceFingerprint.value, updated)
        recomputeEffectiveConfig()
        return updated.bands.size
    }

    fun onTrackChanged(
        genres: List<String>,
        djVocals: String?,
        workName: String?,
        workKey: String?,
    ) {
        val input =
            TrackAutoEqInput(
                genres = genres,
                djVocals = djVocals,
                workName = workName,
                workKey = workKey,
            )
        val policy = _autoEqPolicy.value
        if (!policy.enabled) {
            lastTrackInput = input
            lastWorkKey = workKey
            if (_activeContentResolution.value.applied) {
                _activeContentResolution.value = DISABLED_AUTO_EQ
                recomputeEffectiveConfig()
            }
            return
        }
        val cacheKey =
            buildString {
                append(policy.updatedAtMs)
                append('|').append(policy.customRules.size)
                append('|').append(policy.classicalAutoCrossfeed)
                append('|').append(policy.lockWithinClassicalWork)
                append('|').append(if (policy.lockWithinClassicalWork) lastWorkKey.orEmpty() else "")
                append('|').append(workKey.orEmpty())
                append('|').append(workName.orEmpty())
                append('|').append(djVocals.orEmpty())
                append('|')
                genres.joinTo(this, ",")
            }
        val cached =
            synchronized(autoEqResolutionCacheLock) { autoEqResolutionCache[cacheKey] }
        val resolved =
            cached
                ?: AutoEqResolverBridge.resolve(
                    policy = policy,
                    track = input,
                    previousWorkKey = lastWorkKey,
                    previousResolved = _activeContentResolution.value.takeIf { lastWorkKey != null },
                ).also { res ->
                    if (!policy.lockWithinClassicalWork || lastWorkKey == null || workKey != lastWorkKey) {
                        synchronized(autoEqResolutionCacheLock) {
                            autoEqResolutionCache[cacheKey] = res
                        }
                    }
                }
        lastTrackInput = input
        lastWorkKey = workKey
        _activeContentResolution.value = resolved
        recomputeEffectiveConfig()
    }

    fun updateAutoEqPolicy(transform: (AutoEqPolicy) -> AutoEqPolicy) {
        val next =
            transform(_autoEqPolicy.value)
                .copy(updatedAtMs = System.currentTimeMillis())
        _autoEqPolicy.value = next
        val enableLayerA = next.enabled && !_deviceConfig.value.enabled && !_deviceConfig.value.externalBridgeMode
        val fp = _activeDeviceFingerprint.value
        val enabledLayerA =
            if (enableLayerA) {
                _deviceConfig.value.copy(enabled = true).also { _deviceConfig.value = it }
            } else {
                null
            }
        pendingAutoEqSaveJob?.cancel()
        pendingAutoEqSaveJob =
            ioScope.launch {
                delay(180L)
                saveAutoEqPolicy(next)
                if (enabledLayerA != null) {
                    saveConfigForFingerprint(fp, enabledLayerA)
                }
            }
        reResolveLastTrackAndCompose()
    }

    fun saveAutoEqRule(slotKey: String, rule: AutoEqRuleOverride) {
        updateAutoEqPolicy { cur ->
            val mutable = cur.customRules.toMutableMap()
            mutable[slotKey] = rule
            cur.copy(customRules = mutable)
        }
    }

    fun resetAutoEqRule(slotKey: String) {
        updateAutoEqPolicy { cur ->
            val mutable = cur.customRules.toMutableMap()
            mutable.remove(slotKey)
            cur.copy(customRules = mutable)
        }
    }

    fun importApoToAutoEqRule(
        slotKey: String,
        apoText: String,
        crossfeedOverride: Boolean? = null,
    ): Int {
        val parsed = TonewiseDspEngine.parseEqualizerApo(apoText)
        saveAutoEqRule(
            slotKey = slotKey,
            rule =
                AutoEqRuleOverride(
                    preampDb = parsed.preampDb,
                    bands = parsed.bands,
                    crossfeedOverride = crossfeedOverride,
                ),
        )
        return parsed.bands.size
    }

    fun exportAutoEqPolicyJson(): String = _autoEqPolicy.value.toJsonString()

    fun mergeRemoteAutoEqPolicyJson(remoteJson: String): Boolean {
        val remote = AutoEqPolicy.fromJsonString(remoteJson)
        val local = _autoEqPolicy.value
        if (remote.updatedAtMs <= local.updatedAtMs) {
            return false
        }
        _autoEqPolicy.value = remote
        saveAutoEqPolicy(remote)
        if (remote.enabled && !_deviceConfig.value.enabled && !_deviceConfig.value.externalBridgeMode) {
            val enabledLayerA = _deviceConfig.value.copy(enabled = true)
            _deviceConfig.value = enabledLayerA
            saveConfigForFingerprint(_activeDeviceFingerprint.value, enabledLayerA)
        }
        reResolveLastTrackAndCompose()
        return true
    }

    private fun reResolveLastTrackAndCompose() {
        synchronized(autoEqResolutionCacheLock) { autoEqResolutionCache.clear() }
        val policy = _autoEqPolicy.value
        val input = lastTrackInput
        if (!policy.enabled || input == null) {
            _activeContentResolution.value = DISABLED_AUTO_EQ
        } else {
            _activeContentResolution.value =
                AutoEqResolverBridge.resolve(
                    policy = policy,
                    track = input,
                    previousWorkKey = null,
                    previousResolved = null,
                )
        }
        recomputeEffectiveConfig()
    }

    private fun recomputeEffectiveConfig() {
        _config.value =
            composeEffectiveConfig(
                _deviceConfig.value,
                _autoEqPolicy.value,
                _activeContentResolution.value,
            )
    }

    private fun composeEffectiveConfig(
        layerA: DspChainConfig,
        policy: AutoEqPolicy,
        layerB: ResolvedAutoEq,
    ): DspChainConfig {
        if (layerA.externalBridgeMode || !policy.enabled || !layerB.applied) {
            return layerA
        }
        val activeLayerAEnabled = layerA.enabled || layerA.presetId == DspPresetId.FLAT
        if (!activeLayerAEnabled) {
            return layerA
        }
        val (composedPreamp, composedBands) =
            AutoEqResolverBridge.composeDsp(
                devicePreampDb = layerA.preampDb,
                deviceBands = layerA.bands,
                contentPreampDb = layerB.preampDb,
                contentBands = layerB.bands,
            )
        val explicitCross = policy.customRules[layerB.matchedRuleKey]?.crossfeedOverride
        return layerA.copy(
            preampDb = composedPreamp,
            bands = composedBands,
            crossfeedEnabled = explicitCross ?: (layerA.crossfeedEnabled || layerB.enableCrossfeed),
        )
    }

    private fun loadAutoEqPolicy(): AutoEqPolicy {
        val raw = prefs.getString(KEY_AUTO_EQ_POLICY, null)
        return AutoEqPolicy.fromJsonString(raw)
    }

    private fun saveAutoEqPolicy(policy: AutoEqPolicy) {
        prefs.edit { putString(KEY_AUTO_EQ_POLICY, policy.toJsonString()) }
    }

    fun confirmUsbBitPerfectVolume() {
        prefs.edit { putBoolean(KEY_USB_VOLUME_CONFIRMED, true) }
        _usbBitPerfectConfirmed.value = true
    }

    private fun loadConfigForFingerprint(fp: String): DspChainConfig {
        val raw = prefs.getString("$KEY_PROFILE_PREFIX$fp", null) ?: return DspChainConfig()
        return runCatching { DspChainConfig.fromJsonString(raw) }
            .getOrDefault(DspChainConfig())
    }

    private fun saveConfigForFingerprint(fp: String, config: DspChainConfig) {
        prefs.edit { putString("$KEY_PROFILE_PREFIX$fp", config.toJsonString()) }
    }

    private fun detectRomAudioEffectConflict(): String? {
        if (context == null) return null
        val brand = "${Build.MANUFACTURER} ${Build.BRAND}".lowercase()
        val hasDolby =
            isPackageInstalled("com.dolby.daxservice") ||
                isPackageInstalled("com.dolby.daxappui")
        val hasMiSound =
            brand.contains("xiaomi") ||
                brand.contains("redmi") ||
                brand.contains("poco") ||
                isPackageInstalled("com.miui.misound")
        return when {
            hasMiSound ->
                "HyperOS / MiSound / Dolby Atmos detected: disable system sound effects in OS Settings when using Internal 64-bit DSP to avoid double DRC/EQ coloration."
            hasDolby ->
                "System Dolby Atmos effect service detected: disable OS-level Dolby/DRC when using Internal 64-bit DSP or USB BIT-PERFECT."
            else -> null
        }
    }

    private fun isPackageInstalled(pkg: String): Boolean {
        val ctx = context ?: return false
        return runCatching {
                @Suppress("DEPRECATION")
                ctx.packageManager.getPackageInfo(pkg, PackageManager.PackageInfoFlags.of(0))
                true
            }
            .recoverCatching {
                @Suppress("DEPRECATION")
                ctx.packageManager.getPackageInfo(pkg, 0)
                true
            }
            .getOrDefault(false)
    }

    companion object {
        private val DISABLED_AUTO_EQ = ResolvedAutoEq(applied = false)
        private const val PREFS_NAME = "tonewise_dsp_profiles"
        private const val KEY_PROFILE_PREFIX = "profile_"
        private const val KEY_AUTO_EQ_POLICY = "auto_eq_policy_v1"
        private const val KEY_USB_VOLUME_CONFIRMED = "usb_bit_perfect_volume_confirmed"
        const val SYNCED_PROFILES_REL_DIR = ".tonewise/dsp_profiles"
    }
}
