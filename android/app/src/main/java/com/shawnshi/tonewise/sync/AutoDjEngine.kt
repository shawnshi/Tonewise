/*
 * Copyright (c) 2026 Tonewise Project
 * AutoDjEngine.kt is part of Tonewise.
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

package com.shawnshi.tonewise.sync

import java.util.Calendar
import kotlin.math.abs
import kotlin.math.exp
import kotlin.math.ln
import kotlin.math.log10
import kotlin.math.roundToInt
import kotlin.random.Random

data class AutoDjTrackCandidate(
    val trackUid: String,
    val title: String,
    val artist: String,
    val effectivePlayCount: Int,
    val rating: Int,
    val tempoBpm: Double?,
    val tempoBucket: String?,
    val djEnergy: String?,
    val djVocals: String?,
    val djScenes: List<String>,
    val moods: List<String>,
    val lastPlayedTsMs: Long = 0L,
    val workKey: String? = null,
    val movementNumber: Int? = null,
    val discNumber: Int = 0,
    val trackNumber: Int = 0,
    val relPath: String = "",
)

data class AutoDjTimeProfile(
    val periodId: String,
    val periodLabel: String,
    val description: String,
    val targetBpmCenter: Double,
    val targetBpmMin: Double,
    val targetBpmMax: Double,
    val targetEnergy: String,
    val targetValence: Double,
    val targetArousal: Double,
)

data class AutoDjSceneContext(
    val sceneId: String,
    val sceneTitle: String,
    val matchedUids: Set<String> = emptySet(),
    val sortArc: String = "flat",
)

data class AutoDjResult(
    val profile: AutoDjTimeProfile,
    val sceneTitle: String?,
    val orderedTrackUids: List<String>,
    val frequentCount: Int,
    val discoveryCount: Int,
    val sceneMatchCount: Int,
    val maxAdjacentBpmDelta: Double,
    val summaryText: String,
)

private data class SceneAcousticBias(
    val targetBpmCenter: Double,
    val targetBpmMin: Double,
    val targetBpmMax: Double,
    val targetArousal: Double,
    val targetValence: Double,
    val preferInstrumental: Boolean = false,
    val preferVocal: Boolean = false,
    val frequentRatio: Double = AutoDjEngine.DEFAULT_FREQUENT_RATIO,
    val preferRediscovery: Boolean = false,
)

/**
 * Generates a cohesive 50-track Auto DJ mix keyed to the current local time of day and an optional
 * Scene context, keeping multi-movement classical works atomic and avoiding jarring BPM/mood jumps.
 */
object AutoDjEngine {
    const val DEFAULT_TARGET_COUNT = 50
    const val DEFAULT_FREQUENT_RATIO = 0.60

    private val SCENE_BIASES =
        mapOf(
            "focus" to
                SceneAcousticBias(
                    targetBpmCenter = 90.0,
                    targetBpmMin = 68.0,
                    targetBpmMax = 112.0,
                    targetArousal = 0.34,
                    targetValence = 0.56,
                    preferInstrumental = true,
                ),
            "coding" to
                SceneAcousticBias(
                    targetBpmCenter = 106.0,
                    targetBpmMin = 84.0,
                    targetBpmMax = 128.0,
                    targetArousal = 0.48,
                    targetValence = 0.56,
                    preferInstrumental = true,
                ),
            "relax" to
                SceneAcousticBias(
                    targetBpmCenter = 76.0,
                    targetBpmMin = 56.0,
                    targetBpmMax = 98.0,
                    targetArousal = 0.25,
                    targetValence = 0.64,
                ),
            "energy" to
                SceneAcousticBias(
                    targetBpmCenter = 126.0,
                    targetBpmMin = 102.0,
                    targetBpmMax = 152.0,
                    targetArousal = 0.76,
                    targetValence = 0.68,
                ),
            "pop" to
                SceneAcousticBias(
                    targetBpmCenter = 110.0,
                    targetBpmMin = 88.0,
                    targetBpmMax = 132.0,
                    targetArousal = 0.58,
                    targetValence = 0.74,
                    preferVocal = true,
                ),
            "rediscovery_90d" to
                SceneAcousticBias(
                    targetBpmCenter = 94.0,
                    targetBpmMin = 70.0,
                    targetBpmMax = 120.0,
                    targetArousal = 0.42,
                    targetValence = 0.60,
                    frequentRatio = 0.15,
                    preferRediscovery = true,
                ),
        )

    private val POSITIVE_MOODS =
        setOf("warm", "romantic", "cheerful", "bright", "uplifting", "groovy", "happy", "bright_joyful", "warm_romantic")
    private val CALM_MOODS =
        setOf("calm", "chill", "mellow", "soothing", "peaceful", "relax", "dreamy", "calm_relaxed")
    private val FOCUS_MOODS = setOf("focus", "coding", "contemplative")
    private val TENSE_MOODS =
        setOf("melancholic", "sad", "dark", "somber", "tragic", "aggressive", "dramatic", "energetic", "deep_introspective", "high_tension")

    fun resolveTimeProfile(hourOfDay: Int = Calendar.getInstance().get(Calendar.HOUR_OF_DAY)): AutoDjTimeProfile {
        val hour = ((hourOfDay % 24) + 24) % 24
        return when (hour) {
            in 5..8 ->
                AutoDjTimeProfile(
                    periodId = "morning",
                    periodLabel = "清晨唤醒",
                    description = "05:00–08:59 · 明快温和开启（中等偏舒缓节奏 · 暖调情绪）",
                    targetBpmCenter = 96.0,
                    targetBpmMin = 76.0,
                    targetBpmMax = 116.0,
                    targetEnergy = "low",
                    targetValence = 0.68,
                    targetArousal = 0.38,
                )
            in 9..13 ->
                AutoDjTimeProfile(
                    periodId = "day_focus",
                    periodLabel = "日间专注",
                    description = "09:00–13:59 · 稳定心流推动（均速稳定律动 · 克制情绪起伏）",
                    targetBpmCenter = 102.0,
                    targetBpmMin = 82.0,
                    targetBpmMax = 122.0,
                    targetEnergy = "medium",
                    targetValence = 0.58,
                    targetArousal = 0.46,
                )
            in 14..17 ->
                AutoDjTimeProfile(
                    periodId = "afternoon",
                    periodLabel = "午后律动",
                    description = "14:00–17:59 · 舒适松弛律动（温和明快 · 中等能量延续）",
                    targetBpmCenter = 108.0,
                    targetBpmMin = 86.0,
                    targetBpmMax = 126.0,
                    targetEnergy = "medium",
                    targetValence = 0.70,
                    targetArousal = 0.52,
                )
            in 18..21 ->
                AutoDjTimeProfile(
                    periodId = "evening",
                    periodLabel = "晚间漫游",
                    description = "18:00–21:59 · 舒缓放松过渡（柔缓中慢板 · 温暖沉浸氛围）",
                    targetBpmCenter = 92.0,
                    targetBpmMin = 72.0,
                    targetBpmMax = 114.0,
                    targetEnergy = "low",
                    targetValence = 0.64,
                    targetArousal = 0.40,
                )
            else ->
                AutoDjTimeProfile(
                    periodId = "late_night",
                    periodLabel = "深夜静谧",
                    description = "22:00–04:59 · 沉静低扰伴随（低能量慢板 · 低刺激平滑衔接）",
                    targetBpmCenter = 74.0,
                    targetBpmMin = 54.0,
                    targetBpmMax = 96.0,
                    targetEnergy = "low",
                    targetValence = 0.52,
                    targetArousal = 0.24,
                )
        }
    }

    fun generate(
        candidates: List<AutoDjTrackCandidate>,
        hourOfDay: Int = Calendar.getInstance().get(Calendar.HOUR_OF_DAY),
        targetCount: Int = DEFAULT_TARGET_COUNT,
        sceneContext: AutoDjSceneContext? = null,
        nowMs: Long = System.currentTimeMillis(),
        randomSeed: Int? = null,
        recentOpenerUids: Set<String> = emptySet(),
    ): AutoDjResult {
        val timeProfile = resolveTimeProfile(hourOfDay)
        if (candidates.isEmpty() || targetCount <= 0) {
            val label = sceneContext?.sceneTitle?.let { "$it · ${timeProfile.periodLabel}" } ?: timeProfile.periodLabel
            return AutoDjResult(
                profile = timeProfile,
                sceneTitle = sceneContext?.sceneTitle,
                orderedTrackUids = emptyList(),
                frequentCount = 0,
                discoveryCount = 0,
                sceneMatchCount = 0,
                maxAdjacentBpmDelta = 0.0,
                summaryText = "$label AutoDJ：当前曲库无可编排曲目。",
            )
        }

        val sceneBias = resolveSceneBias(sceneContext)
        val effectiveProfile = blendProfile(timeProfile, sceneBias)
        val frequentRatio = sceneBias?.frequentRatio ?: DEFAULT_FREQUENT_RATIO

        val rng = if (randomSeed != null) Random(randomSeed) else Random.Default
        val deduplicated =
            LinkedHashMap<String, AutoDjTrackCandidate>(candidates.size).apply {
                for (c in candidates) {
                    putIfAbsent(c.trackUid, c)
                }
            }
        val features =
            deduplicated.values.mapIndexed { idx, candidate ->
                buildFeatureNode(
                    candidate = candidate,
                    profile = effectiveProfile,
                    sceneContext = sceneContext,
                    sceneBias = sceneBias,
                    nowMs = nowMs,
                    rng = rng,
                    index = idx,
                )
            }

        val total = minOf(targetCount, features.size)
        val targetFrequent = (total * frequentRatio).roundToInt().coerceIn(0, total)
        val targetDiscovery = total - targetFrequent

        val units = buildAtomicUnits(features, nowMs)

        val freqPool: MutableList<UnitNode>
        val discPool: MutableList<UnitNode>
        if (sceneBias?.preferRediscovery == true) {
            val (discCandidate, nonDiscCandidate) = units.partition { it.isRediscoveryCandidate }
            if (discCandidate.sumOf { it.nodes.size } >= targetDiscovery) {
                discPool = discCandidate.toMutableList()
                freqPool = nonDiscCandidate.toMutableList()
            } else {
                val (discAll, freqRest) =
                    units.partition { it.effectivePlayCount <= 1 || it.isRediscoveryCandidate }
                discPool = discAll.toMutableList()
                freqPool = freqRest.toMutableList()
            }
        } else {
            var freqAtLeast2 = 0
            var freqAtLeast1 = 0
            for (u in units) {
                val sz = u.nodes.size
                if (u.effectivePlayCount >= 2) freqAtLeast2 += sz
                if (u.effectivePlayCount >= 1) freqAtLeast1 += sz
            }
            when {
                freqAtLeast2 >= targetFrequent -> {
                    val (freq, disc) = units.partition { it.effectivePlayCount >= 2 }
                    freqPool = freq.toMutableList()
                    discPool = disc.toMutableList()
                }
                freqAtLeast1 > 0 -> {
                    val (freq, disc) = units.partition { it.effectivePlayCount >= 1 }
                    freqPool = freq.toMutableList()
                    discPool = disc.toMutableList()
                }
                else -> {
                    val orderedFallback =
                        units.sortedWith(
                            compareByDescending<UnitNode> { it.averageCompatibilityScore }
                                .thenByDescending { it.averageRating }
                                .thenBy { it.jitter }
                        )
                    freqPool = ArrayList()
                    discPool = ArrayList()
                    var freqTracks = 0
                    for (u in orderedFallback) {
                        if (freqTracks < targetFrequent && freqTracks + u.nodes.size <= total) {
                            freqPool.add(u)
                            freqTracks += u.nodes.size
                        } else {
                            discPool.add(u)
                        }
                    }
                }
            }
        }

        for (u in freqPool) {
            u.poolWeight =
                u.averageCompatibilityScore +
                    log10(1.0 + u.effectivePlayCount) * 1.15 +
                    u.averageRating * 0.12 +
                    u.recencyPenalty +
                    u.gumbelNoise * 1.15
            u.isFrequent = true
            for (n in u.nodes) {
                n.poolWeight = u.poolWeight
                n.isFrequent = true
            }
        }

        for (u in discPool) {
            val rarityBonus = if (u.effectivePlayCount == 0) 1.0 else 0.65
            u.poolWeight =
                u.averageCompatibilityScore +
                    rarityBonus +
                    (if (u.averageRating >= 4.5) 0.25 else 0.0) +
                    u.recencyPenalty +
                    u.gumbelNoise * 1.30
            u.isFrequent = false
            for (n in u.nodes) {
                n.poolWeight = u.poolWeight
                n.isFrequent = false
            }
        }

        val selectedUnits = ArrayList<UnitNode>(units.size)
        val usedUnitKeys = HashSet<String>()
        val artistCounts = HashMap<String, Int>()
        val matchedUnits = if (sceneContext != null) units.filter { it.isSceneMatched } else emptyList()
        var selectedTracks = 0

        if (matchedUnits.isNotEmpty()) {
            val matchedFreq = freqPool.filter { it.isSceneMatched }
            val matchedDisc = discPool.filter { it.isSceneMatched }
            selectedTracks +=
                pickCohesiveUnitSubset(
                    pool = matchedFreq,
                    neededTracks = targetFrequent,
                    maxTotalTracks = total,
                    dest = selectedUnits,
                    usedUnitKeys = usedUnitKeys,
                    artistCounts = artistCounts,
                    maxPerArtist = 2,
                )
            selectedTracks +=
                pickCohesiveUnitSubset(
                    pool = matchedDisc,
                    neededTracks = minOf(targetDiscovery, (total - selectedTracks).coerceAtLeast(0)),
                    maxTotalTracks = (total - selectedTracks).coerceAtLeast(0),
                    dest = selectedUnits,
                    usedUnitKeys = usedUnitKeys,
                    artistCounts = artistCounts,
                    maxPerArtist = 2,
                )
            if (selectedTracks < total) {
                val remainingMatched =
                    matchedUnits
                        .filter { it.unitKey !in usedUnitKeys }
                        .onEach { it.poolWeight = it.averageCompatibilityScore + it.recencyPenalty + it.gumbelNoise * 1.10 }
                selectedTracks +=
                    pickCohesiveUnitSubset(
                        pool = remainingMatched,
                        neededTracks = total - selectedTracks,
                        maxTotalTracks = total - selectedTracks,
                        dest = selectedUnits,
                        usedUnitKeys = usedUnitKeys,
                        artistCounts = artistCounts,
                        maxPerArtist = 4,
                    )
            }
        }

        if (selectedTracks < total) {
            val fallbackFreq = freqPool.filter { it.unitKey !in usedUnitKeys }
            val fallbackDisc = discPool.filter { it.unitKey !in usedUnitKeys }
            val freqPickedSoFar = selectedUnits.sumOf { if (it.isFrequent) it.nodes.size else 0 }
            val discPickedSoFar = selectedTracks - freqPickedSoFar
            val needFreq = (targetFrequent - freqPickedSoFar).coerceAtLeast(0)
            selectedTracks +=
                pickCohesiveUnitSubset(
                    pool = fallbackFreq,
                    neededTracks = minOf(needFreq, total - selectedTracks),
                    maxTotalTracks = (total - selectedTracks).coerceAtLeast(0),
                    dest = selectedUnits,
                    usedUnitKeys = usedUnitKeys,
                    artistCounts = artistCounts,
                    maxPerArtist = 2,
                )
            val needDisc = (targetDiscovery - discPickedSoFar).coerceAtLeast(0)
            selectedTracks +=
                pickCohesiveUnitSubset(
                    pool = fallbackDisc,
                    neededTracks = minOf(needDisc, total - selectedTracks),
                    maxTotalTracks = (total - selectedTracks).coerceAtLeast(0),
                    dest = selectedUnits,
                    usedUnitKeys = usedUnitKeys,
                    artistCounts = artistCounts,
                    maxPerArtist = 2,
                )
        }

        if (selectedTracks < total) {
            val remainingPool =
                units
                    .filter { it.unitKey !in usedUnitKeys }
                    .onEach { it.poolWeight = it.averageCompatibilityScore + it.recencyPenalty + it.gumbelNoise * 1.10 }
            selectedTracks +=
                pickCohesiveUnitSubset(
                    pool = remainingPool,
                    neededTracks = total - selectedTracks,
                    maxTotalTracks = total - selectedTracks,
                    dest = selectedUnits,
                    usedUnitKeys = usedUnitKeys,
                    artistCounts = artistCounts,
                    maxPerArtist = 4,
                )
        }

        if (selectedUnits.isEmpty() && units.isNotEmpty()) {
            selectedUnits.add((matchedUnits.ifEmpty { units }).minBy { it.nodes.size })
        }

        val sequencedUnits =
            when (sceneContext?.sortArc?.trim()?.lowercase()) {
                "energy_asc" ->
                    sequenceByEnergyBuckets(
                        selected = selectedUnits,
                        ascending = true,
                        profile = effectiveProfile,
                        sceneBias = sceneBias,
                        recentOpenerUids = recentOpenerUids,
                        rng = rng,
                    )
                "energy_desc_sleep" ->
                    sequenceByEnergyBuckets(
                        selected = selectedUnits,
                        ascending = false,
                        profile = effectiveProfile,
                        sceneBias = sceneBias,
                        recentOpenerUids = recentOpenerUids,
                        rng = rng,
                    )
                "rediscovery_90d" ->
                    sequenceRediscoveryArc(
                        selected = selectedUnits,
                        profile = effectiveProfile,
                        sceneBias = sceneBias,
                        recentOpenerUids = recentOpenerUids,
                        rng = rng,
                    )
                "work_shuffle" -> selectedUnits.toMutableList().apply { shuffle(rng) }
                else ->
                    sequenceUnitsSmoothly(
                            selected = selectedUnits,
                            profile = effectiveProfile,
                            sceneBias = sceneBias,
                            ratioTarget = frequentRatio,
                            recentOpenerUids = recentOpenerUids,
                            rng = rng,
                        )
                        .also { applyLocalUnitSmoothingSwaps(it) }
            }

        val sequenced = sequencedUnits.flatMap { it.nodes }

        var maxBpmDelta = 0.0
        for (i in 1 until sequenced.size) {
            val delta = abs(sequenced[i].bpm - sequenced[i - 1].bpm)
            if (delta > maxBpmDelta) maxBpmDelta = delta
        }

        val finalFreq = sequenced.count { it.isFrequent }
        val finalDisc = sequenced.size - finalFreq
        val sceneMatchCount = sequenced.count { it.isSceneMatched }
        val roundedDelta = ((maxBpmDelta * 10.0).roundToInt()) / 10.0
        val modeLabel =
            if (sceneContext != null) {
                "「${sceneContext.sceneTitle} · ${timeProfile.periodLabel}」"
            } else {
                "「${timeProfile.periodLabel}」"
            }
        val scenePart =
            if (sceneContext != null && sceneMatchCount > 0) {
                "场景命中 $sceneMatchCount 首 · "
            } else {
                ""
            }
        val summary =
            "Auto DJ 已按$modeLabel 生成 ${sequenced.size} 首（${scenePart}常听 $finalFreq 首 · 探索 $finalDisc 首 · 最大邻曲 BPM 差 ${formatDelta(roundedDelta)}）"

        return AutoDjResult(
            profile = timeProfile,
            sceneTitle = sceneContext?.sceneTitle,
            orderedTrackUids = sequenced.map { it.candidate.trackUid },
            frequentCount = finalFreq,
            discoveryCount = finalDisc,
            sceneMatchCount = sceneMatchCount,
            maxAdjacentBpmDelta = roundedDelta,
            summaryText = summary,
        )
    }

    private fun resolveSceneBias(sceneContext: AutoDjSceneContext?): SceneAcousticBias? {
        if (sceneContext == null) return null
        val id = sceneContext.sceneId.trim().lowercase()
        SCENE_BIASES[id]?.let { return it }
        BUILTIN_SCENE_UUID_TO_KEY[id]?.let { mapped ->
            SCENE_BIASES[mapped]?.let { return it }
        }
        return when (sceneContext.sortArc.trim().lowercase()) {
            "rediscovery_90d" -> SCENE_BIASES["rediscovery_90d"]
            "energy_desc_sleep" -> SCENE_BIASES["relax"]
            "energy_asc" -> SCENE_BIASES["energy"]
            "work_shuffle" -> SCENE_BIASES["coding"]
            else -> null
        }
    }

    private val BUILTIN_SCENE_UUID_TO_KEY =
        mapOf(
            "11111111-1111-4111-8111-111111111111" to "focus",
            "22222222-2222-4222-8222-222222222222" to "coding",
            "33333333-3333-4333-8333-333333333333" to "relax",
            "44444444-4444-4444-8444-444444444444" to "rediscovery_90d",
            "55555555-5555-4555-8555-555555555555" to "energy",
            "66666666-6666-4666-8666-666666666666" to "pop",
        )

    private fun blendProfile(
        timeProfile: AutoDjTimeProfile,
        sceneBias: SceneAcousticBias?,
    ): AutoDjTimeProfile {
        if (sceneBias == null) return timeProfile
        return timeProfile.copy(
            targetBpmCenter = sceneBias.targetBpmCenter * 0.60 + timeProfile.targetBpmCenter * 0.40,
            targetBpmMin = sceneBias.targetBpmMin * 0.60 + timeProfile.targetBpmMin * 0.40,
            targetBpmMax = sceneBias.targetBpmMax * 0.60 + timeProfile.targetBpmMax * 0.40,
            targetArousal = sceneBias.targetArousal * 0.60 + timeProfile.targetArousal * 0.40,
            targetValence = sceneBias.targetValence * 0.60 + timeProfile.targetValence * 0.40,
        )
    }

    private fun formatDelta(value: Double): String =
        if (abs(value - value.roundToInt()) < 0.05) {
            value.roundToInt().toString()
        } else {
            String.format(java.util.Locale.US, "%.1f", value)
        }

    private class FeatureNode(
        val candidate: AutoDjTrackCandidate,
        val originalIndex: Int,
        val bpm: Double,
        val hasMeasuredBpm: Boolean,
        val arousal: Double,
        val valence: Double,
        val baseCompatibilityScore: Double,
        val jitter: Double,
        val gumbelNoise: Double,
        val primaryArtist: String,
        val isSceneMatched: Boolean,
        val isRediscoveryCandidate: Boolean,
    ) {
        var poolWeight: Double = 0.0
        var isFrequent: Boolean = false
    }

    private class UnitNode(
        val unitKey: String,
        val nodes: List<FeatureNode>,
        val effectivePlayCount: Int,
        val averageRating: Double,
        val averageCompatibilityScore: Double,
        val jitter: Double,
        val gumbelNoise: Double,
        val recencyPenalty: Double,
        val primaryArtist: String,
        val isRediscoveryCandidate: Boolean,
        val isSceneMatched: Boolean,
        val minLastPlayedTsMs: Long,
    ) {
        val entryNode: FeatureNode get() = nodes.first()
        val exitNode: FeatureNode get() = nodes.last()
        var poolWeight: Double = 0.0
        var isFrequent: Boolean = false
    }

    private fun sampleGumbel(rng: Random): Double {
        val u = rng.nextDouble().coerceIn(1e-6, 1.0 - 1e-6)
        return (-ln(-ln(u))).coerceIn(-2.5, 3.0)
    }

    private fun computeRecencyPenalty(lastPlayedTsMs: Long, nowMs: Long): Double {
        if (lastPlayedTsMs <= 0L || nowMs <= lastPlayedTsMs) return 0.0
        val elapsedHours = (nowMs - lastPlayedTsMs) / 3_600_000.0
        return when {
            elapsedHours < 6.0 -> -3.2
            elapsedHours < 24.0 -> -2.0
            elapsedHours < 168.0 -> -0.9
            elapsedHours < 336.0 -> -0.35
            else -> 0.0
        }
    }

    private fun unitEnergyScore(unit: UnitNode): Double =
        unit.nodes
            .map { node ->
                when (node.candidate.djEnergy?.trim()?.lowercase()) {
                    "low" -> 1.0
                    "medium" -> 2.0
                    "high" -> 3.0
                    else -> node.arousal * 3.0
                }
            }
            .average()

    private fun unitEnergyTier(unit: UnitNode): Int {
        val score = unitEnergyScore(unit)
        return when {
            score < 1.34 -> 0
            score < 2.34 -> 1
            else -> 2
        }
    }

    private fun buildAtomicUnits(features: List<FeatureNode>, nowMs: Long): List<UnitNode> {
        val blocksByKey = LinkedHashMap<String, MutableList<FeatureNode>>(features.size)
        for (node in features) {
            val work = node.candidate.workKey?.trim()?.lowercase().orEmpty()
            val unitKey = if (work.isEmpty()) "track::${node.candidate.trackUid}" else "work::$work"
            blocksByKey.getOrPut(unitKey) { ArrayList(2) }.add(node)
        }

        val result = ArrayList<UnitNode>(blocksByKey.size)
        for ((key, list) in blocksByKey) {
            if (list.size > 1) {
                list.sortWith { a, b ->
                    val da = a.candidate.discNumber.takeIf { it > 0 } ?: Int.MAX_VALUE
                    val db = b.candidate.discNumber.takeIf { it > 0 } ?: Int.MAX_VALUE
                    if (da != db) return@sortWith da.compareTo(db)
                    val ma = a.candidate.movementNumber?.takeIf { it > 0 } ?: Int.MAX_VALUE
                    val mb = b.candidate.movementNumber?.takeIf { it > 0 } ?: Int.MAX_VALUE
                    if (ma != mb) return@sortWith ma.compareTo(mb)
                    val ta = a.candidate.trackNumber.takeIf { it > 0 } ?: Int.MAX_VALUE
                    val tb = b.candidate.trackNumber.takeIf { it > 0 } ?: Int.MAX_VALUE
                    if (ta != tb) return@sortWith ta.compareTo(tb)
                    val pathCmp = a.candidate.relPath.compareTo(b.candidate.relPath, ignoreCase = true)
                    if (pathCmp != 0) pathCmp else a.originalIndex.compareTo(b.originalIndex)
                }
            }
            val maxLastPlayed = list.maxOf { it.candidate.lastPlayedTsMs }
            result.add(
                UnitNode(
                    unitKey = key,
                    nodes = list,
                    effectivePlayCount = list.maxOf { it.candidate.effectivePlayCount },
                    averageRating = list.map { it.candidate.rating.toDouble() }.average(),
                    averageCompatibilityScore = list.map { it.baseCompatibilityScore }.average(),
                    jitter = list.first().jitter,
                    gumbelNoise = list.first().gumbelNoise,
                    recencyPenalty = computeRecencyPenalty(maxLastPlayed, nowMs),
                    primaryArtist = list.first().primaryArtist,
                    isRediscoveryCandidate = list.any { it.isRediscoveryCandidate },
                    isSceneMatched = list.any { it.isSceneMatched },
                    minLastPlayedTsMs = list.minOf { it.candidate.lastPlayedTsMs },
                )
            )
        }
        return result
    }

    private fun buildFeatureNode(
        candidate: AutoDjTrackCandidate,
        profile: AutoDjTimeProfile,
        sceneContext: AutoDjSceneContext?,
        sceneBias: SceneAcousticBias?,
        nowMs: Long,
        rng: Random,
        index: Int,
    ): FeatureNode {
        val rawBpm = candidate.tempoBpm
        val hasMeasuredBpm =
            (rawBpm != null && rawBpm.isFinite() && rawBpm in 30.0..240.0) ||
                !candidate.tempoBucket.isNullOrBlank()
        val bpm = estimateBpm(candidate, profile)
        val arousal = estimateArousal(candidate, bpm)
        val valence = estimateValence(candidate)

        val bpmDelta = abs(bpm - profile.targetBpmCenter)
        val bandPenalty =
            if (bpm < profile.targetBpmMin - 12.0 || bpm > profile.targetBpmMax + 12.0) 7.5 else 0.0
        var compat =
            6.0 -
                (bpmDelta / 16.0) -
                bandPenalty -
                4.0 * abs(arousal - profile.targetArousal) -
                3.5 * abs(valence - profile.targetValence)

        if (!hasMeasuredBpm) {
            compat -= 0.6
        }

        val isSceneMatched = sceneContext != null && candidate.trackUid in sceneContext.matchedUids
        if (isSceneMatched) {
            compat += 6.0
        }

        val vocals = candidate.djVocals?.trim()?.lowercase().orEmpty()
        if (sceneBias?.preferInstrumental == true) {
            when (vocals) {
                "instrumental" -> compat += 1.8
                "vocal" -> compat -= 1.2
            }
        } else if (sceneBias?.preferVocal == true) {
            when (vocals) {
                "vocal" -> compat += 1.6
                "instrumental" -> compat -= 0.8
            }
        }

        val isRediscovery =
            candidate.effectivePlayCount == 0 ||
                candidate.lastPlayedTsMs <= 0L ||
                (nowMs - candidate.lastPlayedTsMs) >= 90L * 86_400_000L
        if (sceneBias?.preferRediscovery == true && isRediscovery) {
            compat += 2.5
        }

        val primaryArtist =
            candidate.artist
                .split(';', ',', '、', '，', '/', '×')
                .firstOrNull { it.isNotBlank() }
                ?.trim()
                .orEmpty()

        return FeatureNode(
            candidate = candidate,
            originalIndex = index,
            bpm = bpm,
            hasMeasuredBpm = hasMeasuredBpm,
            arousal = arousal,
            valence = valence,
            baseCompatibilityScore = compat,
            jitter = rng.nextDouble(),
            gumbelNoise = sampleGumbel(rng),
            primaryArtist = primaryArtist,
            isSceneMatched = isSceneMatched,
            isRediscoveryCandidate = isRediscovery,
        )
    }

    private fun estimateBpm(c: AutoDjTrackCandidate, profile: AutoDjTimeProfile): Double {
        val bpm = c.tempoBpm
        if (bpm != null && bpm.isFinite() && bpm in 30.0..240.0) {
            return bpm
        }
        when (c.tempoBucket?.trim()) {
            "Very Slow" -> return 58.0
            "Slow" -> return 78.0
            "Moderate" -> return 105.0
            "Fast" -> return 135.0
            "Very Fast" -> return 160.0
        }
        return when (c.djEnergy?.trim()?.lowercase()) {
            "low" -> profile.targetBpmCenter - 8.0
            "high" -> profile.targetBpmCenter + 12.0
            else -> profile.targetBpmCenter
        }
    }

    private fun estimateArousal(c: AutoDjTrackCandidate, bpm: Double): Double {
        val energyScore =
            when (c.djEnergy?.trim()?.lowercase()) {
                "low" -> 0.24
                "medium" -> 0.52
                "high" -> 0.84
                else -> 0.48
            }
        val bpmNorm = ((bpm - 55.0) / 100.0).coerceIn(0.0, 1.0)
        return (energyScore * 0.60 + bpmNorm * 0.40).coerceIn(0.0, 1.0)
    }

    private fun estimateValence(c: AutoDjTrackCandidate): Double {
        var v = 0.55
        var moodHits = 0
        for (raw in c.moods + c.djScenes) {
            val m = raw.trim().lowercase()
            if (m.isEmpty()) continue
            when {
                m in POSITIVE_MOODS -> {
                    v += 0.22
                    moodHits++
                }
                m in CALM_MOODS -> {
                    v += 0.10
                    moodHits++
                }
                m in FOCUS_MOODS -> {
                    v += 0.02
                    moodHits++
                }
                m in TENSE_MOODS -> {
                    v -= 0.18
                    moodHits++
                }
            }
        }
        return if (moodHits > 0) v.coerceIn(0.15, 0.95) else 0.55
    }

    private fun pickCohesiveUnitSubset(
        pool: List<UnitNode>,
        neededTracks: Int,
        maxTotalTracks: Int,
        dest: MutableList<UnitNode>,
        usedUnitKeys: MutableSet<String>,
        artistCounts: MutableMap<String, Int>,
        maxPerArtist: Int,
    ): Int {
        val cap = minOf(neededTracks, maxTotalTracks)
        if (cap <= 0 || pool.isEmpty()) return 0
        val ranked = pool.sortedByDescending { it.poolWeight }
        var pickedTracks = 0

        for (pass in 0 until 2) {
            if (pickedTracks >= cap) break
            val enforceArtistCap = pass == 0
            for (unit in ranked) {
                if (pickedTracks >= cap) break
                if (unit.unitKey in usedUnitKeys) continue
                val unitLen = unit.nodes.size
                if (pickedTracks + unitLen > maxTotalTracks) continue
                if (pickedTracks > 0 && pickedTracks + unitLen > cap && unitLen > 1 && pickedTracks + 1 >= cap) {
                    continue
                }
                val artistKey = unit.primaryArtist.lowercase()
                val effectiveArtistCap =
                    if (unit.unitKey.startsWith("work::")) maxOf(maxPerArtist, 3) else maxPerArtist
                if (enforceArtistCap && artistKey.isNotEmpty() && (artistCounts[artistKey] ?: 0) >= effectiveArtistCap) {
                    continue
                }

                usedUnitKeys.add(unit.unitKey)
                if (artistKey.isNotEmpty()) {
                    artistCounts[artistKey] = (artistCounts[artistKey] ?: 0) + 1
                }
                dest.add(unit)
                pickedTracks += unitLen
            }
        }
        return pickedTracks
    }

    private fun computeOpenerScore(
        unit: UnitNode,
        profile: AutoDjTimeProfile,
        sceneBias: SceneAcousticBias?,
        recentOpenerUids: Set<String>,
    ): Double {
        val entry = unit.entryNode
        var score =
            -(abs(entry.bpm - profile.targetBpmCenter) / 10.0) -
                3.5 * abs(entry.arousal - profile.targetArousal) -
                2.5 * abs(entry.valence - profile.targetValence)

        if (sceneBias?.preferRediscovery == true) {
            if (unit.isRediscoveryCandidate) score += 1.2
        } else if (unit.isFrequent) {
            score += 1.1
        }
        if (unit.isSceneMatched) score += 1.8
        if (!entry.hasMeasuredBpm) score -= 1.4

        val vocals = entry.candidate.djVocals?.trim()?.lowercase().orEmpty()
        if (sceneBias?.preferInstrumental == true) {
            when (vocals) {
                "instrumental" -> score += 1.4
                "vocal" -> score -= 1.2
            }
            if (unit.nodes.size >= 3) score -= 0.9
        }
        if (sceneBias?.preferVocal == true) {
            if (vocals == "vocal") score += 1.4
            score += (entry.valence - 0.5) * 2.4
        }
        if (profile.targetArousal >= 0.65) {
            score += (entry.arousal - 0.45) * 2.0 + (entry.valence - 0.5) * 1.2
        } else if (profile.targetArousal <= 0.30) {
            score += -(entry.arousal * 2.5) + (entry.valence - 0.4) * 1.0
        }

        when (profile.periodId) {
            "morning" -> score += (entry.valence - 0.5) * 1.8
            "late_night" -> {
                score -= entry.arousal * 2.2
                if (entry.bpm > 96.0) score -= 1.0
            }
            "day_focus" -> if (vocals == "instrumental") score += 0.6
        }

        score += unit.recencyPenalty * 0.8
        if (recentOpenerUids.isNotEmpty() && unit.nodes.any { it.candidate.trackUid in recentOpenerUids }) {
            score -= 8.0
        }
        return score
    }

    private fun pickSoftmaxOpener(
        pool: List<UnitNode>,
        scoreFn: (UnitNode) -> Double,
        rng: Random,
        recentOpenerUids: Set<String>,
        topK: Int = 10,
        temperature: Double = 0.85,
    ): UnitNode {
        if (pool.size == 1) return pool.first()
        val nonCooldown =
            if (recentOpenerUids.isNotEmpty()) {
                pool.filter { u -> u.nodes.none { it.candidate.trackUid in recentOpenerUids } }
            } else {
                emptyList()
            }
        val activePool = nonCooldown.ifEmpty { pool }
        val scored =
            activePool
                .map { it to scoreFn(it) }
                .sortedByDescending { it.second }
                .take(topK.coerceAtLeast(1))
        if (scored.size == 1) return scored.first().first

        val maxScore = scored.first().second
        val weights = DoubleArray(scored.size) { i -> exp((scored[i].second - maxScore) / temperature) }
        val totalW = weights.sum()
        if (!totalW.isFinite() || totalW <= 0.0) {
            return scored[rng.nextInt(scored.size)].first
        }
        var pick = rng.nextDouble() * totalW
        for (i in scored.indices) {
            pick -= weights[i]
            if (pick <= 0.0) return scored[i].first
        }
        return scored.last().first
    }

    private fun sequenceByEnergyBuckets(
        selected: List<UnitNode>,
        ascending: Boolean,
        profile: AutoDjTimeProfile,
        sceneBias: SceneAcousticBias?,
        recentOpenerUids: Set<String>,
        rng: Random,
    ): MutableList<UnitNode> {
        if (selected.size <= 1) return selected.toMutableList()
        val grouped = selected.groupBy { unitEnergyTier(it) }
        val tierOrder = if (ascending) listOf(0, 1, 2) else listOf(2, 1, 0)
        val result = ArrayList<UnitNode>(selected.size)
        var pickedOpener = false

        for (tier in tierOrder) {
            val bucket = grouped[tier]?.toMutableList() ?: continue
            if (bucket.isEmpty()) continue
            if (!pickedOpener) {
                val opener =
                    pickSoftmaxOpener(
                        pool = bucket,
                        scoreFn = { computeOpenerScore(it, profile, sceneBias, recentOpenerUids) },
                        rng = rng,
                        recentOpenerUids = recentOpenerUids,
                    )
                result.add(opener)
                bucket.remove(opener)
                pickedOpener = true
            }
            if (ascending) {
                bucket.sortBy { it.entryNode.bpm + it.gumbelNoise * 8.0 }
            } else {
                bucket.sortByDescending { it.entryNode.bpm + it.gumbelNoise * 8.0 }
            }
            result.addAll(bucket)
        }
        return result
    }

    private fun sequenceRediscoveryArc(
        selected: List<UnitNode>,
        profile: AutoDjTimeProfile,
        sceneBias: SceneAcousticBias?,
        recentOpenerUids: Set<String>,
        rng: Random,
    ): MutableList<UnitNode> {
        if (selected.size <= 1) return selected.toMutableList()
        val (discUnits, restUnits) = selected.partition { it.isRediscoveryCandidate }
        val result = ArrayList<UnitNode>(selected.size)
        var pickedOpener = false

        for (rawGroup in listOf(discUnits, restUnits)) {
            if (rawGroup.isEmpty()) continue
            val group = rawGroup.toMutableList()
            if (!pickedOpener) {
                val opener =
                    pickSoftmaxOpener(
                        pool = group,
                        scoreFn = { computeOpenerScore(it, profile, sceneBias, recentOpenerUids) },
                        rng = rng,
                        recentOpenerUids = recentOpenerUids,
                    )
                result.add(opener)
                group.remove(opener)
                pickedOpener = true
            }
            group.sortByDescending { unit ->
                val unplayedBonus = if (unit.effectivePlayCount == 0) 1.0 else 0.0
                val neverPlayedTsBonus = if (unit.minLastPlayedTsMs <= 0L) 0.5 else 0.0
                unplayedBonus + neverPlayedTsBonus + unit.gumbelNoise * 1.4
            }
            result.addAll(group)
        }
        return result
    }

    private fun sequenceUnitsSmoothly(
        selected: List<UnitNode>,
        profile: AutoDjTimeProfile,
        sceneBias: SceneAcousticBias?,
        ratioTarget: Double,
        recentOpenerUids: Set<String>,
        rng: Random,
    ): MutableList<UnitNode> {
        if (selected.size <= 2) return selected.toMutableList()
        val remaining = selected.toMutableList()
        val result = ArrayList<UnitNode>(selected.size)

        val first =
            pickSoftmaxOpener(
                pool = remaining,
                scoreFn = { computeOpenerScore(it, profile, sceneBias, recentOpenerUids) },
                rng = rng,
                recentOpenerUids = recentOpenerUids,
            )
        remaining.remove(first)
        result.add(first)
        var tracksSoFar = first.nodes.size
        var freqSoFar = if (first.isFrequent) first.nodes.size else 0

        while (remaining.isNotEmpty()) {
            val prev = result.last()
            var bestCost = Double.MAX_VALUE
            var bestBpmDiff = Double.MAX_VALUE
            val scored = ArrayList<Triple<UnitNode, Double, Double>>(remaining.size)
            for (cand in remaining) {
                val projTotal = tracksSoFar + cand.nodes.size
                val projFreq = freqSoFar + if (cand.isFrequent) cand.nodes.size else 0
                val cadencePenalty = abs(projFreq - (ratioTarget * projTotal)) * 0.45
                val bpmDiff = abs(prev.exitNode.bpm - cand.entryNode.bpm)
                val cost = computeTransitionCost(prev.exitNode, cand.entryNode) + cadencePenalty
                scored.add(Triple(cand, cost, bpmDiff))
                if (cost < bestCost) {
                    bestCost = cost
                    bestBpmDiff = bpmDiff
                }
            }
            val maxAllowedBpm = maxOf(16.0, bestBpmDiff + 4.0)
            val topPool =
                scored
                    .filter { it.second <= bestCost + 1.2 && it.third <= maxAllowedBpm }
                    .sortedBy { it.second }
                    .take(3)
            val chosen =
                if (topPool.size <= 1) {
                    topPool.firstOrNull()?.first ?: remaining.first()
                } else {
                    val weights = DoubleArray(topPool.size) { i -> exp(-(topPool[i].second - bestCost) / 0.65) }
                    val totalW = weights.sum()
                    if (!totalW.isFinite() || totalW <= 0.0) {
                        topPool[0].first
                    } else {
                        var pick = rng.nextDouble() * totalW
                        var selectedCand = topPool.last().first
                        for (i in topPool.indices) {
                            pick -= weights[i]
                            if (pick <= 0.0) {
                                selectedCand = topPool[i].first
                                break
                            }
                        }
                        selectedCand
                    }
                }
            result.add(chosen)
            remaining.remove(chosen)
            tracksSoFar += chosen.nodes.size
            if (chosen.isFrequent) freqSoFar += chosen.nodes.size
        }
        return result
    }

    private fun computeTransitionCost(a: FeatureNode, b: FeatureNode): Double {
        val bpmDiff = abs(a.bpm - b.bpm)
        val bpmCost = (bpmDiff / 10.0) + if (bpmDiff > 14.0) (bpmDiff - 14.0) * 0.35 else 0.0
        val arousalCost = abs(a.arousal - b.arousal) * 4.5
        val valenceCost = abs(a.valence - b.valence) * 4.0
        val sameArtistCost =
            if (a.primaryArtist.isNotEmpty() && a.primaryArtist.equals(b.primaryArtist, ignoreCase = true)) {
                2.8
            } else {
                0.0
            }
        return bpmCost + arousalCost + valenceCost + sameArtistCost
    }

    private fun squaredPairCost(a: FeatureNode, b: FeatureNode): Double {
        val c = computeTransitionCost(a, b)
        return c * c
    }

    private fun applyLocalUnitSmoothingSwaps(seq: MutableList<UnitNode>) {
        val n = seq.size
        if (n < 4) return
        for (pass in 0 until 3) {
            var improved = false
            for (i in 1 until n - 2) {
                for (j in i + 1 until n - 1) {
                    if (seq[i].isFrequent != seq[j].isFrequent) continue
                    val before =
                        squaredPairCost(seq[i - 1].exitNode, seq[i].entryNode) +
                            (if (j == i + 1) {
                                squaredPairCost(seq[i].exitNode, seq[j].entryNode)
                            } else {
                                squaredPairCost(seq[i].exitNode, seq[i + 1].entryNode) +
                                    squaredPairCost(seq[j - 1].exitNode, seq[j].entryNode)
                            }) +
                            squaredPairCost(seq[j].exitNode, seq[j + 1].entryNode)

                    val after =
                        squaredPairCost(seq[i - 1].exitNode, seq[j].entryNode) +
                            (if (j == i + 1) {
                                squaredPairCost(seq[j].exitNode, seq[i].entryNode)
                            } else {
                                squaredPairCost(seq[j].exitNode, seq[i + 1].entryNode) +
                                    squaredPairCost(seq[j - 1].exitNode, seq[i].entryNode)
                            }) +
                            squaredPairCost(seq[i].exitNode, seq[j + 1].entryNode)

                    if (after + 1e-6 < before) {
                        val tmp = seq[i]
                        seq[i] = seq[j]
                        seq[j] = tmp
                        improved = true
                    }
                }
            }
            if (!improved) break
        }
    }
}
