/*
 * Copyright (c) 2026 Tonewise Project
 * AirPlayDevice.kt is part of Tonewise.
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

import java.util.Locale
import org.oxycblt.musikr.core.TonewiseCore

data class AirPlayDevice(
    val id: String,
    val name: String,
    val host: String,
    val port: Int = 7000,
    val model: String? = null,
    val isManual: Boolean = false,
) {
    val endpointKey: String
        get() = "AIRPLAY:${id.trim().lowercase(Locale.ROOT)}"

    companion object {
        fun encodeListJson(devices: List<AirPlayDevice>): String {
            val arr =
                devices.map { d ->
                    linkedMapOf<String, Any?>(
                        "id" to d.id,
                        "name" to d.name,
                        "host" to d.host,
                        "port" to d.port,
                        "model" to d.model,
                        "is_manual" to d.isManual,
                    )
                }
            return TonewiseCore.stringifyJson(arr)
        }

        fun decodeListJson(raw: String?): List<AirPlayDevice> {
            if (raw.isNullOrBlank()) return emptyList()
            return runCatching {
                    @Suppress("UNCHECKED_CAST")
                    val list = TonewiseCore.parseJson(raw) as? List<Any?> ?: return emptyList()
                    list.mapNotNull { item ->
                        @Suppress("UNCHECKED_CAST")
                        val map = item as? Map<String, Any?> ?: return@mapNotNull null
                        val host = map["host"]?.toString()?.trim().orEmpty()
                        if (host.isEmpty()) return@mapNotNull null
                        val port = ((map["port"] as? Number)?.toInt() ?: 7000).coerceIn(1, 65535)
                        val id =
                            map["id"]?.toString()?.trim()?.takeIf { it.isNotEmpty() }
                                ?: "manual:$host:$port"
                        val name =
                            map["name"]?.toString()?.trim()?.takeIf { it.isNotEmpty() } ?: host
                        AirPlayDevice(
                            id = id,
                            name = name,
                            host = host,
                            port = port,
                            model = map["model"]?.toString()?.takeIf { it.isNotBlank() && it != "null" },
                            isManual = map["is_manual"] as? Boolean ?: true,
                        )
                    }
                }
                .getOrDefault(emptyList())
        }
    }
}

data class AirPlaySessionStatus(
    val connected: Boolean = false,
    val timingProtocol: String = "NTP",
    val ptpLocked: Boolean = false,
    val ptpPackets: Long = 0L,
    val ntpPackets: Long = 0L,
    val packetsSent: Long = 0L,
    val audioPacketsSent: Long = 0L,
    val silencePacketsSent: Long = 0L,
    val queuedPackets: Long = 0L,
    val retransmitsSent: Long = 0L,
    val lastError: String? = null,
) {
    companion object {
        fun fromJson(raw: String?): AirPlaySessionStatus? {
            if (raw.isNullOrBlank()) return null
            return runCatching {
                    @Suppress("UNCHECKED_CAST")
                    val map = TonewiseCore.parseJson(raw) as? Map<String, Any?> ?: return null
                    AirPlaySessionStatus(
                        connected = map["connected"] as? Boolean ?: false,
                        timingProtocol = map["timing_protocol"]?.toString() ?: "NTP",
                        ptpLocked = map["ptp_locked"] as? Boolean ?: false,
                        ptpPackets = (map["ptp_packets"] as? Number)?.toLong() ?: 0L,
                        ntpPackets = (map["ntp_packets"] as? Number)?.toLong() ?: 0L,
                        packetsSent = (map["packets_sent"] as? Number)?.toLong() ?: 0L,
                        audioPacketsSent = (map["audio_packets_sent"] as? Number)?.toLong() ?: 0L,
                        silencePacketsSent = (map["silence_packets_sent"] as? Number)?.toLong() ?: 0L,
                        queuedPackets = (map["queued_packets"] as? Number)?.toLong() ?: 0L,
                        retransmitsSent = (map["retransmits_sent"] as? Number)?.toLong() ?: 0L,
                        lastError =
                            map["last_error"]?.toString()?.takeIf { it.isNotBlank() && it != "null" },
                    )
                }
                .getOrNull()
        }
    }
}

sealed class AirPlayConnectionState {
    data object Disconnected : AirPlayConnectionState()

    data class Connecting(val device: AirPlayDevice) : AirPlayConnectionState()

    data class Connected(val device: AirPlayDevice, val timingProtocol: String) :
        AirPlayConnectionState()

    data class Error(val deviceName: String, val message: String) : AirPlayConnectionState()
}
