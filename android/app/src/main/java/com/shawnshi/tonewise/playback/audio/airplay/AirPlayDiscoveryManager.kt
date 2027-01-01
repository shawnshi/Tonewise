/*
 * Copyright (c) 2026 Tonewise Project
 * AirPlayDiscoveryManager.kt is part of Tonewise.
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

package com.shawnshi.tonewise.playback.audio.airplay

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.PowerManager
import android.util.Log
import androidx.core.content.edit
import dagger.hilt.android.qualifiers.ApplicationContext
import java.net.Inet4Address
import java.util.ArrayDeque
import java.util.Locale
import javax.inject.Inject
import javax.inject.Singleton
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import timber.log.Timber as L

/**
 * Discovers AirPlay 2 speakers on the LAN via Android [NsdManager] (no multicast quirks on
 * HyperOS/OEM Android) and manages the active singleton [AirPlayOutputSession].
 */
@Singleton
class AirPlayDiscoveryManager
@Inject
constructor(
    @ApplicationContext private val context: Context,
) {
    private val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    private val nsdManager: NsdManager? = context.getSystemService(NsdManager::class.java)
    private val ioScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    private val resolveLock = Any()
    private val pendingResolveQueue = ArrayDeque<NsdServiceInfo>()
    private var resolveInFlight = false
    private var activeDiscoveryListener: NsdManager.DiscoveryListener? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var streamWifiLock: WifiManager.WifiLock? = null
    private var streamWakeLock: PowerManager.WakeLock? = null

    private val discoveredMap = LinkedHashMap<String, AirPlayDevice>()
    private val manualList = mutableListOf<AirPlayDevice>()
    private var connectJob: Job? = null

    val session = AirPlayOutputSession()

    private val _devices = MutableStateFlow<List<AirPlayDevice>>(emptyList())
    val devices: StateFlow<List<AirPlayDevice>> = _devices

    private val _activeDevice = MutableStateFlow<AirPlayDevice?>(null)
    val activeDevice: StateFlow<AirPlayDevice?> = _activeDevice

    private val _connectionState =
        MutableStateFlow<AirPlayConnectionState>(AirPlayConnectionState.Disconnected)
    val connectionState: StateFlow<AirPlayConnectionState> = _connectionState

    private val _airPlayVolumeDb = MutableStateFlow(loadSavedVolumeDb())
    val airPlayVolumeDb: StateFlow<Float> = _airPlayVolumeDb

    private val _isDiscovering = MutableStateFlow(false)
    val isDiscovering: StateFlow<Boolean> = _isDiscovering

    init {
        manualList.addAll(AirPlayDevice.decodeListJson(prefs.getString(KEY_MANUAL_DEVICES, null)))
        session.setDirectVolumeDb(_airPlayVolumeDb.value)
        publishDevices()
    }

    fun startDiscovery() {
        val manager = nsdManager ?: return
        if (activeDiscoveryListener != null) return
        acquireMulticastLock()

        val listener =
            object : NsdManager.DiscoveryListener {
                override fun onDiscoveryStarted(regType: String) {
                    _isDiscovering.value = true
                    L.d("AirPlay NSD discovery started for $regType")
                }

                override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                    if (serviceInfo.serviceType.contains("_airplay._tcp")) {
                        synchronized(resolveLock) {
                            if (activeDiscoveryListener != null) {
                                enqueueResolveLocked(manager, serviceInfo)
                            }
                        }
                    }
                }

                override fun onServiceLost(serviceInfo: NsdServiceInfo) {
                    val lostName = serviceInfo.serviceName
                    synchronized(discoveredMap) {
                        val keysToRemove =
                            discoveredMap.entries
                                .filter { it.value.name.equals(lostName, ignoreCase = true) }
                                .map { it.key }
                        keysToRemove.forEach { discoveredMap.remove(it) }
                    }
                    publishDevices()
                }

                override fun onDiscoveryStopped(serviceType: String) {
                    _isDiscovering.value = false
                    synchronized(resolveLock) {
                        pendingResolveQueue.clear()
                        resolveInFlight = false
                    }
                    releaseMulticastLock()
                }

                override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {
                    L.w("AirPlay NSD startDiscovery failed: $errorCode")
                    _isDiscovering.value = false
                    activeDiscoveryListener = null
                    releaseMulticastLock()
                }

                override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {
                    L.w("AirPlay NSD stopDiscovery failed: $errorCode")
                    _isDiscovering.value = false
                    releaseMulticastLock()
                }
            }

        activeDiscoveryListener = listener
        runCatching {
                manager.discoverServices(AIRPLAY_SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
            }
            .onFailure { err ->
                L.w(err, "AirPlay NSD discoverServices failed")
                activeDiscoveryListener = null
                _isDiscovering.value = false
                releaseMulticastLock()
            }
    }

    fun stopDiscovery() {
        val manager = nsdManager ?: return
        val listener = activeDiscoveryListener ?: return
        activeDiscoveryListener = null
        synchronized(resolveLock) {
            pendingResolveQueue.clear()
            resolveInFlight = false
        }
        runCatching { manager.stopServiceDiscovery(listener) }
        _isDiscovering.value = false
        releaseMulticastLock()
    }

    fun rescan() {
        stopDiscovery()
        synchronized(discoveredMap) { discoveredMap.clear() }
        publishDevices()
        startDiscovery()
    }

    fun addManualDevice(name: String, host: String, port: Int = 7000): AirPlayDevice? {
        val cleanHost = host.trim()
        if (cleanHost.isEmpty()) return null
        val safePort = port.coerceIn(1, 65535)
        val cleanName = name.trim().ifEmpty { cleanHost }
        val dev =
            AirPlayDevice(
                id = "manual:$cleanHost:$safePort",
                name = cleanName,
                host = cleanHost,
                port = safePort,
                isManual = true,
            )
        synchronized(manualList) {
            manualList.removeAll { it.id.equals(dev.id, ignoreCase = true) }
            manualList.add(dev)
            prefs.edit { putString(KEY_MANUAL_DEVICES, AirPlayDevice.encodeListJson(manualList)) }
        }
        publishDevices()
        return dev
    }

    fun removeManualDevice(id: String) {
        synchronized(manualList) {
            manualList.removeAll { it.id.equals(id, ignoreCase = true) }
            prefs.edit { putString(KEY_MANUAL_DEVICES, AirPlayDevice.encodeListJson(manualList)) }
        }
        if (_activeDevice.value?.id.equals(id, ignoreCase = true)) {
            disconnect()
        }
        publishDevices()
    }

    fun selectDevice(device: AirPlayDevice) {
        connectJob?.cancel()
        _connectionState.value = AirPlayConnectionState.Connecting(device)
        connectJob =
            ioScope.launch {
                session.setDirectVolumeDb(_airPlayVolumeDb.value)
                val result = session.open(device)
                result
                    .onSuccess { status ->
                        acquireStreamLocks()
                        _activeDevice.value = device
                        _connectionState.value =
                            AirPlayConnectionState.Connected(
                                device = device,
                                timingProtocol = status.timingProtocol,
                            )
                        Log.i(
                            LOG_TAG,
                            "connected name=${device.name} host=${device.host}:${device.port} timing=${status.timingProtocol}",
                        )
                    }
                    .onFailure { err ->
                        releaseStreamLocks()
                        L.w(err, "AirPlay connect failed for %s (%s:%d)", device.name, device.host, device.port)
                        Log.w(
                            LOG_TAG,
                            "connect failed name=${device.name} host=${device.host}:${device.port} err=${err.message}",
                        )
                        _activeDevice.value = null
                        _connectionState.value =
                            AirPlayConnectionState.Error(
                                deviceName = device.name,
                                message = err.message ?: "Connection failed",
                            )
                    }
            }
    }

    fun disconnect() {
        connectJob?.cancel()
        connectJob = null
        releaseStreamLocks()
        val hadActive = _activeDevice.value != null || session.isOpen
        _activeDevice.value = null
        _connectionState.value = AirPlayConnectionState.Disconnected
        if (hadActive) {
            Log.i(LOG_TAG, "disconnect requested")
            ioScope.launch { session.close() }
        }
    }

    fun setVolumeAttenuationDb(attenDb: Double) {
        if (_activeDevice.value == null || !session.isOpen) return
        session.setVolumeAttenuationDb(attenDb)
        _airPlayVolumeDb.value = session.getVolumeDb()
    }

    fun setDirectVolumeDb(db: Float) {
        val clamped = if (!db.isFinite() || db <= -100f) -144f else db.coerceIn(-30f, 0f)
        _airPlayVolumeDb.value = clamped
        prefs.edit { putFloat(KEY_LAST_VOLUME_DB, clamped) }
        session.setDirectVolumeDb(clamped)
    }

    fun onSessionError(message: String) {
        val devName = _activeDevice.value?.name ?: "AirPlay"
        Log.w(LOG_TAG, "session error name=$devName err=$message")
        releaseStreamLocks()
        _activeDevice.value = null
        _connectionState.value = AirPlayConnectionState.Error(devName, message)
        ioScope.launch { session.close() }
    }

    private fun loadSavedVolumeDb(): Float {
        val raw = prefs.getFloat(KEY_LAST_VOLUME_DB, -6f)
        return if (!raw.isFinite() || raw <= -100f) -6f else raw.coerceIn(-30f, 0f)
    }

    private fun publishDevices() {
        val merged = LinkedHashMap<String, AirPlayDevice>()
        synchronized(discoveredMap) {
            for ((k, v) in discoveredMap) {
                merged[k.lowercase(Locale.ROOT)] = v
            }
        }
        synchronized(manualList) {
            for (m in manualList) {
                // Skip duplicate manual entry if same host:port is already discovered via mDNS.
                val dup = merged.values.any { it.host == m.host && it.port == m.port }
                if (!dup) {
                    merged[m.id.lowercase(Locale.ROOT)] = m
                }
            }
        }
        _devices.value = merged.values.sortedBy { it.name.lowercase(Locale.ROOT) }
    }

    private fun enqueueResolveLocked(manager: NsdManager, serviceInfo: NsdServiceInfo) {
        val name = serviceInfo.serviceName
        if (pendingResolveQueue.none { it.serviceName == name }) {
            pendingResolveQueue.addLast(serviceInfo)
        }
        if (!resolveInFlight) {
            drainResolveQueueLocked(manager)
        }
    }

    private fun drainResolveQueueLocked(manager: NsdManager) {
        if (activeDiscoveryListener == null) {
            pendingResolveQueue.clear()
            resolveInFlight = false
            return
        }
        val next = pendingResolveQueue.pollFirst()
        if (next == null) {
            resolveInFlight = false
            return
        }
        resolveInFlight = true
        try {
            @Suppress("DEPRECATION")
            manager.resolveService(
                next,
                object : NsdManager.ResolveListener {
                    override fun onResolveFailed(info: NsdServiceInfo, errorCode: Int) {
                        L.w("AirPlay NSD resolve failed (${info.serviceName}): $errorCode")
                        synchronized(resolveLock) {
                            resolveInFlight = false
                            drainResolveQueueLocked(manager)
                        }
                    }

                    override fun onServiceResolved(resolved: NsdServiceInfo) {
                        if (activeDiscoveryListener != null) {
                            extractAirPlayDevice(resolved)?.let { dev ->
                                synchronized(discoveredMap) { discoveredMap[dev.id] = dev }
                                publishDevices()
                            }
                        }
                        synchronized(resolveLock) {
                            resolveInFlight = false
                            drainResolveQueueLocked(manager)
                        }
                    }
                },
            )
        } catch (t: Throwable) {
            L.w(t, "AirPlay NSD resolveService failed synchronously")
            resolveInFlight = false
            drainResolveQueueLocked(manager)
        }
    }

    private fun extractAirPlayDevice(info: NsdServiceInfo): AirPlayDevice? {
        val host =
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                info.hostAddresses.firstOrNull { it is Inet4Address && !it.isLoopbackAddress }?.hostAddress
                    ?: info.hostAddresses.firstOrNull { !it.isLoopbackAddress }?.hostAddress
            } else {
                @Suppress("DEPRECATION")
                info.host?.hostAddress
            } ?: return null
        val port = info.port.takeIf { it in 1..65535 } ?: 7000
        val txt = info.attributes
        val deviceId =
            readTxt(txt, "deviceid")
                ?: readTxt(txt, "pi")
                ?: "$host:$port"
        val normalizedId = deviceId.trim().uppercase(Locale.ROOT).replace('-', ':')
        val model = readTxt(txt, "model")
        val name = info.serviceName.trim().ifEmpty { host }
        return AirPlayDevice(
            id = normalizedId,
            name = name,
            host = host,
            port = port,
            model = model,
            isManual = false,
        )
    }

    private fun readTxt(attrs: Map<String, ByteArray>?, key: String): String? {
        val bytes = attrs?.get(key) ?: return null
        return runCatching { String(bytes, Charsets.UTF_8).trim() }
            .getOrNull()
            ?.takeIf { it.isNotEmpty() }
    }

    private fun acquireMulticastLock() {
        runCatching {
                if (multicastLock == null) {
                    val wifi =
                        context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                    multicastLock =
                        wifi?.createMulticastLock("Tonewise-AirPlay-Discovery")?.apply {
                            setReferenceCounted(false)
                        }
                }
                if (multicastLock?.isHeld == false) {
                    multicastLock?.acquire()
                }
            }
            .onFailure { L.d("AirPlay MulticastLock acquire skipped: ${it.message}") }
    }

    private fun releaseMulticastLock() {
        runCatching {
            if (multicastLock?.isHeld == true) {
                multicastLock?.release()
            }
        }
    }

    private fun acquireStreamLocks() {
        runCatching {
                if (streamWifiLock == null) {
                    val wifi =
                        context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                    val mode =
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                            WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                        } else {
                            @Suppress("DEPRECATION")
                            WifiManager.WIFI_MODE_FULL_HIGH_PERF
                        }
                    streamWifiLock =
                        wifi?.createWifiLock(mode, "Tonewise:AirPlayWifi")?.apply {
                            setReferenceCounted(false)
                        }
                }
                if (streamWifiLock?.isHeld == false) {
                    streamWifiLock?.acquire()
                    Log.i(LOG_TAG, "wifi lock acquired")
                }
            }
            .onFailure { Log.w(LOG_TAG, "wifi lock acquire skipped: ${it.message}") }

        runCatching {
                if (streamWakeLock == null) {
                    val pm =
                        context.applicationContext.getSystemService(Context.POWER_SERVICE) as? PowerManager
                    streamWakeLock =
                        pm?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "Tonewise:AirPlayStream")?.apply {
                            setReferenceCounted(false)
                        }
                }
                if (streamWakeLock?.isHeld == false) {
                    streamWakeLock?.acquire()
                    Log.i(LOG_TAG, "wake lock acquired")
                }
            }
            .onFailure { Log.w(LOG_TAG, "wake lock acquire skipped: ${it.message}") }
    }

    private fun releaseStreamLocks() {
        runCatching {
            if (streamWifiLock?.isHeld == true) {
                streamWifiLock?.release()
                Log.i(LOG_TAG, "wifi lock released")
            }
        }
        runCatching {
            if (streamWakeLock?.isHeld == true) {
                streamWakeLock?.release()
                Log.i(LOG_TAG, "wake lock released")
            }
        }
    }

    companion object {
        private const val LOG_TAG = "TonewiseAirPlay"
        private const val AIRPLAY_SERVICE_TYPE = "_airplay._tcp."
        private const val PREFS_NAME = "tonewise_airplay_devices"
        private const val KEY_MANUAL_DEVICES = "manual_devices_v1"
        private const val KEY_LAST_VOLUME_DB = "last_volume_db"
    }
}
