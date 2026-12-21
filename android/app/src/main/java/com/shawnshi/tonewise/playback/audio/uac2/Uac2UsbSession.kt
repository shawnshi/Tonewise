/*
 * Copyright (c) 2026 Tonewise Project
 * Uac2UsbSession.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.audio.uac2

import android.content.Context
import android.hardware.usb.UsbConstants
import android.hardware.usb.UsbDevice
import android.hardware.usb.UsbDeviceConnection
import android.hardware.usb.UsbInterface
import android.hardware.usb.UsbManager
import java.nio.ByteBuffer
import java.nio.ByteOrder
import org.oxycblt.musikr.core.TonewiseCore
import timber.log.Timber as L

/**
 * Manages a user-space USB Audio Class 2.0 session via Android [UsbManager] and Rust `usbdevfs`.
 */
class Uac2UsbSession(private val context: Context) {
    private val usbManager: UsbManager? = context.getSystemService(UsbManager::class.java)
    private var connection: UsbDeviceConnection? = null
    private var claimedAc: UsbInterface? = null
    private var claimedAs: UsbInterface? = null
    private var nativeHandle: Long = 0L
    private var activeAlt: Uac2FormatAltSetting? = null
    private var activeSampleRateHz: Int = 0
    private var directPcmBuf: ByteBuffer? = null

    val isOpen: Boolean
        get() = nativeHandle != 0L && connection != null

    val currentSampleRateHz: Int
        get() = activeSampleRateHz

    fun findCompatibleUac2Device(): Pair<UsbDevice, Uac2DeviceProfile>? {
        val mgr = usbManager ?: return null
        val devices = runCatching { mgr.deviceList.values }.getOrNull() ?: return null
        for (device in devices) {
            if (!mgr.hasPermission(device)) continue
            val conn = runCatching { mgr.openDevice(device) }.getOrNull() ?: continue
            val raw = runCatching { conn.rawDescriptors }.getOrNull()
            conn.close()
            if (raw == null || raw.isEmpty()) continue
            val profile = Uac2DescriptorParser.parse(raw) ?: continue
            return device to profile
        }
        return null
    }

    fun open(sampleRateHz: Int, channels: Int, minBits: Int = 24): Boolean {
        close()
        val mgr = usbManager ?: return false
        val (device, profile) = findCompatibleUac2Device() ?: return false
        val alt = profile.bestAltSettingFor(channels, minBits) ?: profile.bestAltSettingFor(channels, 16) ?: return false
        val conn = runCatching { mgr.openDevice(device) }.getOrNull() ?: return false
        try {
            val acIf = findInterface(device, profile.audioControlInterface, 0)
            val asIf = findInterface(device, alt.interfaceNumber, alt.alternateSetting) ?: return closeAndFail(conn)
            if (acIf != null && !conn.claimInterface(acIf, true)) {
                L.w("UAC2 failed to claim AC interface ${acIf.id}")
            }
            if (!conn.claimInterface(asIf, true)) {
                return closeAndFail(conn)
            }
            if (!conn.setInterface(asIf)) {
                return closeAndFail(conn)
            }
            val clockId = alt.clockSourceId
            if (clockId > 0) {
                setClockSampleRate(conn, clockId, sampleRateHz)
            }
            val fd = conn.fileDescriptor
            val handle =
                runCatching {
                    TonewiseCore.uac2Open(
                        fd = fd,
                        endpointOut = alt.endpointAddressOut,
                        sampleRateHz = sampleRateHz,
                        channels = alt.channels,
                        subslotBytes = alt.subslotBytes,
                        maxPacketBytes = alt.maxPacketSize.coerceAtLeast(alt.channels * alt.subslotBytes * 8),
                        isHighSpeed = true,
                    )
                }.getOrDefault(0L)
            if (handle == 0L) {
                return closeAndFail(conn)
            }
            connection = conn
            claimedAc = acIf
            claimedAs = asIf
            nativeHandle = handle
            activeAlt = alt
            activeSampleRateHz = sampleRateHz
            return true
        } catch (t: Throwable) {
            L.w(t, "UAC2 session open failed")
            return closeAndFail(conn)
        }
    }

    fun writePcmBytes(src: ByteBuffer): Int {
        val handle = nativeHandle
        if (handle == 0L || !src.hasRemaining()) return 0
        val count = src.remaining()
        var direct = directPcmBuf
        if (direct == null || direct.capacity() < count) {
            direct = ByteBuffer.allocateDirect(maxOf(count, 16384)).order(ByteOrder.LITTLE_ENDIAN)
            directPcmBuf = direct
        }
        direct.clear()
        val prevLimit = src.limit()
        if (src.remaining() > direct.capacity()) {
            src.limit(src.position() + direct.capacity())
        }
        val toWrite = src.remaining()
        direct.put(src)
        src.limit(prevLimit)
        direct.flip()
        return TonewiseCore.uac2WritePcmDirect(handle, direct, toWrite)
    }

    fun close() {
        val handle = nativeHandle
        nativeHandle = 0L
        if (handle != 0L) {
            runCatching { TonewiseCore.uac2Close(handle) }
        }
        val conn = connection
        connection = null
        claimedAs?.let { runCatching { conn?.releaseInterface(it) } }
        claimedAc?.let { runCatching { conn?.releaseInterface(it) } }
        claimedAs = null
        claimedAc = null
        activeAlt = null
        activeSampleRateHz = 0
        runCatching { conn?.close() }
    }

    private fun closeAndFail(conn: UsbDeviceConnection): Boolean {
        runCatching { conn.close() }
        return false
    }

    private fun findInterface(device: UsbDevice, number: Int, altSetting: Int): UsbInterface? {
        for (i in 0 until device.interfaceCount) {
            val iface = device.getInterface(i)
            if (iface.id == number && iface.alternateSetting == altSetting) return iface
        }
        return null
    }

    private fun setClockSampleRate(conn: UsbDeviceConnection, clockId: Int, sampleRateHz: Int): Boolean {
        val payload = ByteArray(4)
        payload[0] = (sampleRateHz and 0xFF).toByte()
        payload[1] = ((sampleRateHz ushr 8) and 0xFF).toByte()
        payload[2] = ((sampleRateHz ushr 16) and 0xFF).toByte()
        payload[3] = ((sampleRateHz ushr 24) and 0xFF).toByte()
        val reqType = UsbConstants.USB_DIR_OUT or UsbConstants.USB_TYPE_CLASS or 0x01 // RECIP_INTERFACE
        val wValue = (0x01 shl 8) // CS_SAM_FREQ_CONTROL
        val wIndex = (clockId shl 8)
        val sent = conn.controlTransfer(reqType, 0x01 /* CUR */, wValue, wIndex, payload, payload.size, 250)
        return sent == payload.size
    }
}
