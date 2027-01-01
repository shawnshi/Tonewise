/*
 * Copyright (c) 2026 Tonewise Project
 * MobileUiExperienceLogic.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.ui

import java.util.Locale

enum class OmniboxFacet(val wireToken: String) {
    INSTRUMENTAL("instrumental"),
    DEEP_FOCUS("scene:focus"),
    LATE_NIGHT("scene:relax"),
    HI_RES("hi-res"),
    LOVED("loved"),
    REDISCOVERY_90D("90d"),
    CLASSICAL("classical"),
}

data class ParsedOmniboxQuery(
    val textQuery: String,
    val facets: Set<OmniboxFacet>,
)

enum class SignalPathPurityTier {
    BIT_PERFECT,
    LOSSLESS,
    DSP_ENHANCED,
    OS_MIXER,
}

data class SignalPathNodeModel(
    val stepNumber: Int,
    val stageTitle: String,
    val headline: String,
    val detail: String,
    val tier: SignalPathPurityTier,
)

enum class TimeGreetingPeriod {
    MORNING,
    AFTERNOON,
    EVENING,
    LATE_NIGHT,
}

data class QueueTelemetry(
    val currentIndexOneBased: Int,
    val totalCount: Int,
    val remainingCount: Int,
    val remainingDurationMs: Long,
    val progressFraction: Float,
)

object MobileUiExperienceLogic {
    fun resolveTimeGreetingPeriod(hourOfDay: Int): TimeGreetingPeriod {
        val h = ((hourOfDay % 24) + 24) % 24
        return when (h) {
            in 5..11 -> TimeGreetingPeriod.MORNING
            in 12..17 -> TimeGreetingPeriod.AFTERNOON
            in 18..21 -> TimeGreetingPeriod.EVENING
            else -> TimeGreetingPeriod.LATE_NIGHT
        }
    }

    fun computeQueueTelemetry(durationsMs: List<Long>, currentIndex: Int): QueueTelemetry {
        if (durationsMs.isEmpty()) {
            return QueueTelemetry(
                currentIndexOneBased = 0,
                totalCount = 0,
                remainingCount = 0,
                remainingDurationMs = 0L,
                progressFraction = 0f,
            )
        }
        val safeIdx = currentIndex.coerceIn(0, durationsMs.lastIndex)
        val remainingCount = (durationsMs.lastIndex - safeIdx).coerceAtLeast(0)
        var remainingMs = 0L
        for (i in safeIdx until durationsMs.size) {
            remainingMs += durationsMs[i].coerceAtLeast(0L)
        }
        val progress = ((safeIdx + 1).toFloat() / durationsMs.size.toFloat()).coerceIn(0f, 1f)
        return QueueTelemetry(
            currentIndexOneBased = safeIdx + 1,
            totalCount = durationsMs.size,
            remainingCount = remainingCount,
            remainingDurationMs = remainingMs,
            progressFraction = progress,
        )
    }

    fun formatCompactRemainingDuration(durationMs: Long): String {
        val cleanMs = durationMs.coerceAtLeast(0L)
        val totalMin = (cleanMs + 30_000L) / 60_000L
        if (totalMin < 1L) {
            return if (cleanMs > 0L) "<1m" else "0m"
        }
        if (totalMin < 60L) {
            return "${totalMin}m"
        }
        val hours = totalMin / 60L
        val mins = totalMin % 60L
        return if (mins == 0L) "${hours}h" else "${hours}h ${mins}m"
    }

    fun formatQueueSummary(telemetry: QueueTelemetry, remainingSuffix: String): String {
        if (telemetry.totalCount <= 0) return ""
        val dur = formatCompactRemainingDuration(telemetry.remainingDurationMs)
        return "${telemetry.currentIndexOneBased} / ${telemetry.totalCount} · $dur $remainingSuffix"
    }

    fun parseRecentQueries(raw: String?): List<String> {
        if (raw.isNullOrBlank()) return emptyList()
        val seen = HashSet<String>()
        val out = ArrayList<String>()
        for (line in raw.split('\n')) {
            val clean = line.trim()
            if (clean.length < 2) continue
            val key = clean.lowercase(Locale.ROOT)
            if (seen.add(key)) {
                out.add(clean)
            }
        }
        return out
    }

    fun recordRecentQuery(
        existing: List<String>,
        query: String,
        maxItems: Int = 8,
    ): List<String> {
        val clean = query.trim()
        if (clean.length < 2) return existing.take(maxItems)
        val key = clean.lowercase(Locale.ROOT)
        val out = ArrayList<String>(maxItems)
        out.add(clean)
        for (item in existing) {
            if (out.size >= maxItems) break
            val itemClean = item.trim()
            if (itemClean.length >= 2 && itemClean.lowercase(Locale.ROOT) != key) {
                out.add(itemClean)
            }
        }
        return out
    }

    fun serializeRecentQueries(queries: List<String>): String =
        queries.map { it.trim() }.filter { it.length >= 2 }.joinToString("\n")

    fun buildQuickSearchSuggestions(
        topGenres: List<String>,
        topComposers: List<String>,
        sceneTitles: List<String>,
        maxItems: Int = 8,
    ): List<String> {
        if (maxItems <= 0) return emptyList()
        val seen = HashSet<String>()
        val out = ArrayList<String>(maxItems)

        fun tryAdd(raw: String?) {
            if (out.size >= maxItems) return
            val clean = raw?.substringBefore('·')?.trim().orEmpty()
            if (clean.isEmpty()) return
            val key = clean.lowercase(Locale.ROOT)
            if (seen.add(key)) {
                out.add(clean)
            }
        }

        val maxLen = maxOf(topGenres.size, topComposers.size, sceneTitles.size)
        for (i in 0 until maxLen) {
            if (i < sceneTitles.size) tryAdd(sceneTitles[i])
            if (i < topGenres.size) tryAdd(topGenres[i])
            if (i < topComposers.size) tryAdd(topComposers[i])
            if (out.size >= maxItems) break
        }
        return out
    }

    private val CLASSICAL_CATALOG_REGEX =
        Regex(
            """\b(?:BWV|HWV|RV|WoO|KV|Op\.?\s*posth\.?|Op\.?|Hob\.?|Sz\.?|K\.?|D\.?|S\.?|L\.?|Z\.?)\s*[IVXLCDM0-9]+(?:\s*[:/]\s*[0-9]+)?[a-zA-Z]?\b""",
            setOf(RegexOption.IGNORE_CASE),
        )

    fun extractClassicalCatalogNumber(title: String): String? {
        if (title.isBlank()) return null
        val match = CLASSICAL_CATALOG_REGEX.find(title) ?: return null
        val token = match.value.trim().replace(Regex("""\s+"""), " ")
        // Guard against matching isolated single-letter words like "D 1" only when digit follows
        if (!token.any { it.isDigit() }) return null
        return token
    }

    fun formatAudioQualityMicroBadge(
        sampleRateHz: Int?,
        mimeType: String?,
        bitrateKbps: Int? = null,
    ): String? {
        val mime = mimeType?.lowercase(Locale.ROOT).orEmpty()
        val sr = sampleRateHz ?: 0
        val isDsd = mime.contains("dsd") || mime.contains("dsf") || mime.contains("dff") || sr >= 2_822_400
        if (isDsd) return "DSD"
        val isLossless =
            mime.contains("flac") ||
                mime.contains("alac") ||
                mime.contains("wav") ||
                mime.contains("aiff") ||
                mime.contains("ape") ||
                mime.contains("wv") ||
                mime.contains("pcm")
        if (sr >= 176_400) return "192k"
        if (sr >= 88_200) return "${sr / 1000}k"
        if (isLossless) return if (bitrateKbps != null && bitrateKbps >= 1400) "HD" else "FLAC"
        return null
    }

    fun parseOmniboxQuery(raw: String?): ParsedOmniboxQuery {
        if (raw.isNullOrBlank()) return ParsedOmniboxQuery("", emptySet())
        val facets = linkedSetOf<OmniboxFacet>()
        val remaining = mutableListOf<String>()
        for (part in raw.trim().split(Regex("""\s+"""))) {
            if (part.isEmpty()) continue
            val lower = part.lowercase(Locale.ROOT)
            val matched =
                when (lower) {
                    "instrumental", "pure", "纯器乐", "纯音乐", "vocals:instrumental" ->
                        OmniboxFacet.INSTRUMENTAL
                    "scene:focus", "focus", "深度专注", "专注" -> OmniboxFacet.DEEP_FOCUS
                    "scene:relax", "relax", "night", "松弛夜晚", "放松", "夜晚" ->
                        OmniboxFacet.LATE_NIGHT
                    "hi-res", "hires", "lossless", "无损", "高解析" -> OmniboxFacet.HI_RES
                    "loved", "love", "fav", "favorite", "收藏", "已收藏" -> OmniboxFacet.LOVED
                    "90d", "rediscovery", "unheard", "90天未听", "尘封" ->
                        OmniboxFacet.REDISCOVERY_90D
                    "classical", "古典", "古典作品" -> OmniboxFacet.CLASSICAL
                    else -> null
                }
            if (matched != null) {
                facets.add(matched)
            } else {
                remaining.add(part)
            }
        }
        return ParsedOmniboxQuery(remaining.joinToString(" "), facets)
    }

    fun buildSignalPathNodes(
        sourceCodec: String?,
        sourceSampleRateHz: Int,
        sourceBitrateKbps: Int,
        decoderName: String?,
        pcmLabel: String,
        dspBypassed: Boolean,
        dspSummaryLabel: String,
        replayGainDb: Float,
        uac2DirectActive: Boolean,
        mixerBehaviorLabel: String,
        outputDeviceName: String,
        outputRouteLabel: String,
        outputSampleRateHz: Int?,
        trackChannelCount: Int,
        activeProfileName: String,
        isBitPerfect: Boolean,
        isFloatPipeline: Boolean,
        internalResamplerActive: Boolean,
        airPlayActive: Boolean = false,
    ): List<SignalPathNodeModel> {
        val srText =
            if (sourceSampleRateHz >= 1000) {
                val khz = sourceSampleRateHz / 1000.0
                if (khz % 1.0 == 0.0) "${khz.toInt()} kHz" else String.format(Locale.US, "%.1f kHz", khz)
            } else {
                "--"
            }
        val sourceDetail =
            buildString {
                append(srText)
                if (sourceBitrateKbps > 0) append(" · ${sourceBitrateKbps} kbps")
                if (trackChannelCount > 0) append(" · ${trackChannelCount}ch")
            }
        val sourceTier =
            when {
                isBitPerfect -> SignalPathPurityTier.BIT_PERFECT
                sourceSampleRateHz >= 88_200 || (sourceCodec?.uppercase(Locale.ROOT)?.contains("FLAC") == true) ->
                    SignalPathPurityTier.LOSSLESS
                else -> SignalPathPurityTier.OS_MIXER
            }
        val decodeTier =
            if (isBitPerfect) SignalPathPurityTier.BIT_PERFECT
            else if (isFloatPipeline) SignalPathPurityTier.LOSSLESS
            else SignalPathPurityTier.OS_MIXER
        val dspTier =
            when {
                dspBypassed && isBitPerfect -> SignalPathPurityTier.BIT_PERFECT
                dspBypassed -> SignalPathPurityTier.LOSSLESS
                else -> SignalPathPurityTier.DSP_ENHANCED
            }
        val transportTier =
            when {
                uac2DirectActive || isBitPerfect -> SignalPathPurityTier.BIT_PERFECT
                airPlayActive -> if (dspBypassed) SignalPathPurityTier.LOSSLESS else SignalPathPurityTier.DSP_ENHANCED
                internalResamplerActive -> SignalPathPurityTier.OS_MIXER
                else -> SignalPathPurityTier.OS_MIXER
            }
        val outSrText =
            outputSampleRateHz?.let { hz ->
                val khz = hz / 1000.0
                if (khz % 1.0 == 0.0) "${khz.toInt()} kHz" else String.format(Locale.US, "%.1f kHz", khz)
            }
        return listOf(
            SignalPathNodeModel(
                stepNumber = 1,
                stageTitle = "SOURCE FILE",
                headline = sourceCodec?.takeIf { it.isNotBlank() } ?: "--",
                detail = sourceDetail,
                tier = sourceTier,
            ),
            SignalPathNodeModel(
                stepNumber = 2,
                stageTitle = "DECODER & GAIN",
                headline = "${decoderName ?: "Media3 AudioDecoder"} → $pcmLabel",
                detail = String.format(Locale.US, "ReplayGain %+.1f dB", replayGainDb),
                tier = decodeTier,
            ),
            SignalPathNodeModel(
                stepNumber = 3,
                stageTitle = "64-BIT FLOAT DSP",
                headline = if (dspBypassed) "Bypassed (Unity)" else dspSummaryLabel.ifBlank { "Active" },
                detail = if (dspBypassed) "No processing applied" else "Double-precision biquad / true-peak safe",
                tier = dspTier,
            ),
            SignalPathNodeModel(
                stepNumber = 4,
                stageTitle = "TRANSPORT PIPELINE",
                headline =
                    when {
                        airPlayActive -> "AirPlay 2 ALAC · 16-bit / 44.1 kHz"
                        uac2DirectActive -> "USB UAC2 Exclusive"
                        else -> mixerBehaviorLabel
                    },
                detail =
                    when {
                        airPlayActive -> "Lossless Wi-Fi AirPlay 2 stream"
                        uac2DirectActive || isBitPerfect -> "Direct hardware clock · bypasses AudioFlinger"
                        internalResamplerActive -> "Internal resampler active"
                        else -> "Android system audio mixer"
                    },
                tier = transportTier,
            ),
            SignalPathNodeModel(
                stepNumber = 5,
                stageTitle = "OUTPUT ENDPOINT",
                headline = outputDeviceName,
                detail =
                    listOfNotNull(outputRouteLabel, outSrText, activeProfileName.takeIf { it.isNotBlank() })
                        .joinToString(" · "),
                tier = if (isBitPerfect) SignalPathPurityTier.BIT_PERFECT else transportTier,
            ),
        )
    }

    private val UUID_REGEX =
        Regex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$")

    fun resolveRelaySlotSubtitle(
        slotCurrentIndex: Int,
        slotQueueSize: Int,
        resolvedTrackTitle: String?,
        rawSceneId: String?,
        emptyLabel: String,
    ): String {
        if (slotQueueSize <= 0) return emptyLabel
        val oneBased = slotCurrentIndex.coerceIn(0, slotQueueSize - 1) + 1
        val cleanTrack = resolvedTrackTitle?.trim().orEmpty()
        if (cleanTrack.isNotEmpty()) {
            return "#$oneBased/$slotQueueSize · $cleanTrack"
        }
        val raw = rawSceneId?.trim()?.lowercase(Locale.ROOT).orEmpty()
        val mappedScene =
            when (raw) {
                "focus", "11111111-1111-4111-8111-111111111111" -> "专注"
                "coding", "22222222-2222-4222-8222-222222222222" -> "编程"
                "relax", "33333333-3333-4333-8333-333333333333" -> "松弛"
                "night", "sleep", "44444444-4444-4444-8444-444444444444" -> "深夜"
                "energy", "55555555-5555-4555-8555-555555555555" -> "活力"
                "pop", "66666666-6666-4666-8666-666666666666" -> "流行"
                "", "all" -> "跨端队列"
                else -> if (UUID_REGEX.matches(raw)) "跨端队列" else rawSceneId!!.trim()
            }
        return "#$oneBased/$slotQueueSize · $mappedScene"
    }

    fun computeAutoDjEnergyArcHeights(period: TimeGreetingPeriod): List<Float> =
        when (period) {
            TimeGreetingPeriod.MORNING -> listOf(0.36f, 0.52f, 0.72f, 0.88f, 1.0f)
            TimeGreetingPeriod.AFTERNOON -> listOf(0.64f, 0.88f, 1.0f, 0.92f, 0.76f)
            TimeGreetingPeriod.EVENING -> listOf(0.72f, 0.92f, 1.0f, 0.80f, 0.56f)
            TimeGreetingPeriod.LATE_NIGHT -> listOf(0.92f, 0.72f, 0.56f, 0.40f, 0.28f)
        }

    /**
     * Maps AppCompatDelegate integer night modes (NO=1, YES=2, others=system) plus [useBlackTheme]
     * to a canonical swatch preset id without depending on Android runtime classes.
     */
    fun resolveThemeSwatchPresetId(themeMode: Int, useBlackTheme: Boolean): String =
        when (themeMode) {
            1 -> "warm_paper"
            2 -> if (useBlackTheme) "oled_black" else "studio_slate"
            else -> "system"
        }
}
