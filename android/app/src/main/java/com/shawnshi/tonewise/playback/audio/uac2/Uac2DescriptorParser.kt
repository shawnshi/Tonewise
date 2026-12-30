/*
 * Copyright (c) 2026 Tonewise Project
 * Uac2DescriptorParser.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.audio.uac2

data class Uac2FormatAltSetting(
    val interfaceNumber: Int,
    val alternateSetting: Int,
    val channels: Int,
    val subslotBytes: Int,
    val bitResolution: Int,
    val isPcmFormat: Boolean,
    val endpointAddressOut: Int,
    val maxPacketSize: Int,
    val feedbackEndpointIn: Int?,
    val clockSourceId: Int,
)

data class Uac2DeviceProfile(
    val audioControlInterface: Int,
    val clockSourceIds: List<Int>,
    val streamingAlts: List<Uac2FormatAltSetting>,
    val featureUnitId: Int = 0,
    val hasHardwareVolume: Boolean = false,
    val hasHardwareMute: Boolean = false,
) {
    fun bestAltSettingFor(channels: Int, minBits: Int = 16): Uac2FormatAltSetting? =
        streamingAlts
            .filter { it.isPcmFormat && it.channels >= channels && it.bitResolution >= minBits }
            .sortedWith(compareBy<Uac2FormatAltSetting> { it.channels != channels }.thenByDescending { it.bitResolution })
            .firstOrNull()
}

/**
 * Pure-Kotlin binary parser for USB Audio Class 2.0 (protocol `0x20`) configuration descriptors.
 */
object Uac2DescriptorParser {
    private const val DESC_INTERFACE = 0x04
    private const val DESC_ENDPOINT = 0x05
    private const val DESC_CS_INTERFACE = 0x24

    private const val USB_CLASS_AUDIO = 0x01
    private const val SUBCLASS_AUDIOCONTROL = 0x01
    private const val SUBCLASS_AUDIOSTREAMING = 0x02
    private const val PROTOCOL_UAC2 = 0x20

    private const val AC_FEATURE_UNIT = 0x06
    private const val AC_CLOCK_SOURCE = 0x0A
    private const val AS_GENERAL = 0x01
    private const val AS_FORMAT_TYPE = 0x02

    fun parse(rawDescriptors: ByteArray): Uac2DeviceProfile? {
        var acInterface = -1
        var featureUnitId = 0
        var hasHardwareVolume = false
        var hasHardwareMute = false
        val clockIds = mutableListOf<Int>()
        val alts = mutableListOf<Uac2FormatAltSetting>()

        var curClass = 0
        var curSubClass = 0
        var curProtocol = 0
        var curIfNum = -1
        var curAlt = 0

        var pendingClockId = 0
        var pendingIsPcm = false
        var pendingChannels = 0
        var pendingSubslot = 0
        var pendingBitRes = 0
        var pendingEpOut = -1
        var pendingMaxPkt = 0
        var pendingFeedbackIn: Int? = null

        fun flushAlt() {
            if (curClass == USB_CLASS_AUDIO &&
                curSubClass == SUBCLASS_AUDIOSTREAMING &&
                curProtocol == PROTOCOL_UAC2 &&
                curAlt > 0 &&
                pendingEpOut >= 0 &&
                pendingSubslot in 1..4 &&
                pendingChannels in 1..8
            ) {
                alts +=
                    Uac2FormatAltSetting(
                        interfaceNumber = curIfNum,
                        alternateSetting = curAlt,
                        channels = pendingChannels,
                        subslotBytes = pendingSubslot,
                        bitResolution = pendingBitRes.coerceIn(8, pendingSubslot * 8),
                        isPcmFormat = pendingIsPcm,
                        endpointAddressOut = pendingEpOut,
                        maxPacketSize = pendingMaxPkt,
                        feedbackEndpointIn = pendingFeedbackIn,
                        clockSourceId = pendingClockId.ifZero { clockIds.firstOrNull() ?: 0 },
                    )
            }
            pendingClockId = 0
            pendingIsPcm = false
            pendingChannels = 0
            pendingSubslot = 0
            pendingBitRes = 0
            pendingEpOut = -1
            pendingMaxPkt = 0
            pendingFeedbackIn = null
        }

        var off = 0
        while (off + 2 <= rawDescriptors.size) {
            val len = rawDescriptors[off].toInt() and 0xFF
            if (len < 2 || off + len > rawDescriptors.size) break
            val type = rawDescriptors[off + 1].toInt() and 0xFF

            when (type) {
                DESC_INTERFACE -> {
                    flushAlt()
                    if (len >= 9) {
                        curIfNum = rawDescriptors[off + 2].toInt() and 0xFF
                        curAlt = rawDescriptors[off + 3].toInt() and 0xFF
                        curClass = rawDescriptors[off + 5].toInt() and 0xFF
                        curSubClass = rawDescriptors[off + 6].toInt() and 0xFF
                        curProtocol = rawDescriptors[off + 7].toInt() and 0xFF
                        if (curClass == USB_CLASS_AUDIO &&
                            curSubClass == SUBCLASS_AUDIOCONTROL &&
                            curProtocol == PROTOCOL_UAC2
                        ) {
                            acInterface = curIfNum
                        }
                    }
                }
                DESC_CS_INTERFACE -> {
                    if (len >= 3 && curClass == USB_CLASS_AUDIO && curProtocol == PROTOCOL_UAC2) {
                        val subType = rawDescriptors[off + 2].toInt() and 0xFF
                        if (curSubClass == SUBCLASS_AUDIOCONTROL && subType == AC_CLOCK_SOURCE && len >= 8) {
                            val clockId = rawDescriptors[off + 3].toInt() and 0xFF
                            if (clockId !in clockIds) clockIds += clockId
                        } else if (curSubClass == SUBCLASS_AUDIOCONTROL && subType == AC_FEATURE_UNIT && len >= 10) {
                            // UAC2 Feature Unit: bUnitID(3), bSourceID(4), bmaControls(0)(5..8) [LE uint32]
                            val unitId = rawDescriptors[off + 3].toInt() and 0xFF
                            val masterCtrl =
                                (rawDescriptors[off + 5].toInt() and 0xFF) or
                                    ((rawDescriptors[off + 6].toInt() and 0xFF) shl 8) or
                                    ((rawDescriptors[off + 7].toInt() and 0xFF) shl 16) or
                                    ((rawDescriptors[off + 8].toInt() and 0xFF) shl 24)
                            val rwMute = (masterCtrl and 0x03) == 0x03
                            val rwVol = (masterCtrl and 0x0C) == 0x0C
                            if (featureUnitId == 0 || rwVol) {
                                featureUnitId = unitId
                                hasHardwareMute = hasHardwareMute || rwMute
                                hasHardwareVolume = hasHardwareVolume || rwVol
                            }
                        } else if (curSubClass == SUBCLASS_AUDIOSTREAMING) {
                            if (subType == AS_GENERAL && len >= 16) {
                                // UAC2 AS_GENERAL: bTerminalLink(3), bmControls(4), bFormatType(5), bmFormats(6..9), bNrChannels(10)
                                val fmtType = rawDescriptors[off + 5].toInt() and 0xFF
                                val bmFormats =
                                    (rawDescriptors[off + 6].toInt() and 0xFF) or
                                        ((rawDescriptors[off + 7].toInt() and 0xFF) shl 8) or
                                        ((rawDescriptors[off + 8].toInt() and 0xFF) shl 16) or
                                        ((rawDescriptors[off + 9].toInt() and 0xFF) shl 24)
                                pendingIsPcm = fmtType == 1 && (bmFormats and 0x01) != 0
                                pendingChannels = rawDescriptors[off + 10].toInt() and 0xFF
                                pendingClockId = rawDescriptors[off + 3].toInt() and 0xFF
                            } else if (subType == AS_FORMAT_TYPE && len >= 6) {
                                // UAC2 Type I: bFormatType(3)=1, bSubslotSize(4), bBitResolution(5)
                                if ((rawDescriptors[off + 3].toInt() and 0xFF) == 1) {
                                    pendingSubslot = rawDescriptors[off + 4].toInt() and 0xFF
                                    pendingBitRes = rawDescriptors[off + 5].toInt() and 0xFF
                                }
                            }
                        }
                    }
                }
                DESC_ENDPOINT -> {
                    if (len >= 7 &&
                        curClass == USB_CLASS_AUDIO &&
                        curSubClass == SUBCLASS_AUDIOSTREAMING &&
                        curProtocol == PROTOCOL_UAC2
                    ) {
                        val epAddr = rawDescriptors[off + 2].toInt() and 0xFF
                        val bmAttr = rawDescriptors[off + 3].toInt() and 0xFF
                        val isIso = (bmAttr and 0x03) == 0x01
                        val maxPkt =
                            (rawDescriptors[off + 4].toInt() and 0xFF) or
                                ((rawDescriptors[off + 5].toInt() and 0xFF) shl 8)
                        if (isIso) {
                            val isIn = (epAddr and 0x80) != 0
                            if (!isIn) {
                                pendingEpOut = epAddr
                                pendingMaxPkt = maxPkt
                            } else {
                                pendingFeedbackIn = epAddr
                            }
                        }
                    }
                }
            }
            off += len
        }
        flushAlt()

        if (acInterface < 0 || alts.isEmpty()) return null
        return Uac2DeviceProfile(
            audioControlInterface = acInterface,
            clockSourceIds = clockIds,
            streamingAlts = alts,
            featureUnitId = featureUnitId,
            hasHardwareVolume = hasHardwareVolume,
            hasHardwareMute = hasHardwareMute,
        )
    }

    private fun Int.ifZero(fallback: () -> Int): Int = if (this != 0) this else fallback()
}
