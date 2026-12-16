/*
 * Copyright (c) 2026 Tonewise Project
 * MobileUiExperienceLogic.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.ui

import java.util.Locale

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
}
