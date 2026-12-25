package com.shawnshi.tonewise.sync

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class AutoDjEngineTest {
    private fun makeCandidate(
        idx: Int,
        playCount: Int = 0,
        bpm: Double? = 100.0,
        energy: String? = "medium",
        scenes: List<String> = emptyList(),
        moods: List<String> = emptyList(),
        workKey: String? = null,
        movementNumber: Int? = null,
        artist: String = "Artist ${idx % 30}",
        trackUid: String = "uid-$idx",
    ) =
        AutoDjTrackCandidate(
            trackUid = trackUid,
            title = "Track $idx",
            artist = artist,
            effectivePlayCount = playCount,
            rating = if (playCount > 0) 4 else 0,
            tempoBpm = bpm,
            tempoBucket = null,
            djEnergy = energy,
            djVocals = "vocal",
            djScenes = scenes,
            moods = moods,
            workKey = workKey,
            movementNumber = movementNumber,
        )

    @Test
    fun `resolveTimeProfile covers all 5 periods`() {
        assertEquals("morning", AutoDjEngine.resolveTimeProfile(6).periodId)
        assertEquals("day_focus", AutoDjEngine.resolveTimeProfile(10).periodId)
        assertEquals("afternoon", AutoDjEngine.resolveTimeProfile(15).periodId)
        assertEquals("evening", AutoDjEngine.resolveTimeProfile(20).periodId)
        assertEquals("late_night", AutoDjEngine.resolveTimeProfile(23).periodId)
        assertEquals("late_night", AutoDjEngine.resolveTimeProfile(2).periodId)
    }

    @Test
    fun `pure Auto DJ generates 50 songs with 60-40 split and atomic classical works`() {
        val candidates = ArrayList<AutoDjTrackCandidate>()
        // 3-movement classical work
        candidates.add(makeCandidate(1, playCount = 5, bpm = 92.0, workKey = "beethoven-5", movementNumber = 3, artist = "Berlin Phil"))
        candidates.add(makeCandidate(2, playCount = 5, bpm = 94.0, workKey = "beethoven-5", movementNumber = 1, artist = "Berlin Phil"))
        candidates.add(makeCandidate(3, playCount = 5, bpm = 90.0, workKey = "beethoven-5", movementNumber = 2, artist = "Berlin Phil"))
        for (i in 4..60) {
            candidates.add(makeCandidate(i, playCount = 4, bpm = 90.0 + (i % 15)))
        }
        for (i in 61..100) {
            candidates.add(makeCandidate(i, playCount = 0, bpm = 88.0 + (i % 16)))
        }

        val result = AutoDjEngine.generate(candidates, hourOfDay = 10, targetCount = 50, randomSeed = 42)
        assertEquals(50, result.orderedTrackUids.size)
        assertEquals(50, result.orderedTrackUids.distinct().size)
        assertEquals(50, result.frequentCount + result.discoveryCount)
        assertTrue("Expected frequent in 27..33, got ${result.frequentCount}", result.frequentCount in 27..33)
        assertTrue("Expected discovery in 17..23, got ${result.discoveryCount}", result.discoveryCount in 17..23)

        // If any movement of beethoven-5 was selected, all 3 must appear contiguously in order 1,2,3 (uid-2, uid-3, uid-1)
        val idx1 = result.orderedTrackUids.indexOf("uid-2")
        if (idx1 >= 0) {
            assertEquals("uid-3", result.orderedTrackUids[idx1 + 1])
            assertEquals("uid-1", result.orderedTrackUids[idx1 + 2])
        }

        // Pure solo library must hit exact 30 frequent : 20 discovery (6:4)
        val soloCandidates =
            (1..60).map { i -> makeCandidate(i, playCount = 4, bpm = 90.0 + (i % 15)) } +
                (61..120).map { i -> makeCandidate(i, playCount = 0, bpm = 88.0 + (i % 16)) }
        val soloResult = AutoDjEngine.generate(soloCandidates, hourOfDay = 10, targetCount = 50, randomSeed = 42)
        assertEquals(50, soloResult.orderedTrackUids.size)
        assertEquals(30, soloResult.frequentCount)
        assertEquals(20, soloResult.discoveryCount)
    }

    @Test
    fun `scene Auto DJ prioritizes matched songs, caps at 50, and backfills when under 50`() {
        val candidates = ArrayList<AutoDjTrackCandidate>()
        val matchedUids = HashSet<String>()
        for (i in 1..15) {
            val uid = "uid-$i"
            matchedUids.add(uid)
            candidates.add(makeCandidate(i, playCount = if (i % 2 == 0) 3 else 0, bpm = 85.0, energy = "low", scenes = listOf("relax")))
        }
        for (i in 16..90) {
            candidates.add(makeCandidate(i, playCount = if (i % 3 == 0) 4 else 0, bpm = 75.0 + (i % 40), energy = if (i % 2 == 0) "low" else "high"))
        }

        val sceneCtx = AutoDjSceneContext(sceneId = "relax", sceneTitle = "Relax", matchedUids = matchedUids)
        val res = AutoDjEngine.generate(candidates, hourOfDay = 23, targetCount = 50, sceneContext = sceneCtx, randomSeed = 7)

        assertEquals(50, res.orderedTrackUids.size)
        assertTrue("Expected most matched tracks included, got ${res.sceneMatchCount}", res.sceneMatchCount >= 12)
        assertTrue(res.summaryText.contains("Relax"))
    }

    @Test
    fun `scene Auto DJ varies between morning and late night for same library`() {
        val candidates =
            (1..90).map { i ->
                val band = i % 3
                makeCandidate(
                    idx = i,
                    playCount = i % 5,
                    bpm = when (band) {
                        0 -> 68.0   // Late-night slow
                        1 -> 98.0   // Morning/day moderate
                        else -> 122.0 // Afternoon upbeat
                    },
                    energy = when (band) {
                        0 -> "low"
                        1 -> "medium"
                        else -> "high"
                    },
                    moods = when (band) {
                        0 -> listOf("calm", "soothing")
                        1 -> listOf("bright", "warm")
                        else -> listOf("uplifting", "energetic")
                    },
                )
            }
        val morning = AutoDjEngine.generate(candidates, hourOfDay = 7, targetCount = 50, randomSeed = 11)
        val lateNight = AutoDjEngine.generate(candidates, hourOfDay = 23, targetCount = 50, randomSeed = 11)

        assertEquals(50, morning.orderedTrackUids.size)
        assertEquals(50, lateNight.orderedTrackUids.size)
        assertTrue(morning.orderedTrackUids != lateNight.orderedTrackUids)
    }

    @Test
    fun `scene Auto DJ keeps matched classical works un-displaced by BPM penalty and honors sortArc`() {
        val candidates = ArrayList<AutoDjTrackCandidate>()
        val matchedUids = HashSet<String>()
        // 50 matched tracks including a slow 42 BPM 3-movement work outside evening window (72..114)
        for (m in 1..3) {
            val uid = "sym-$m"
            matchedUids.add(uid)
            candidates.add(
                makeCandidate(
                    idx = m,
                    playCount = 3,
                    bpm = 42.0,
                    energy = "low",
                    scenes = listOf("focus"),
                    workKey = "alb|cond::sym",
                    movementNumber = m,
                    artist = "Vienna Phil",
                    trackUid = uid,
                )
            )
        }
        for (i in 4..50) {
            val uid = "matched-$i"
            matchedUids.add(uid)
            candidates.add(
                makeCandidate(
                    idx = i,
                    playCount = if (i % 3 == 0) 0 else 4,
                    bpm = if (i % 2 == 0) 90.0 else 115.0,
                    energy = if (i % 2 == 0) "medium" else "high",
                    scenes = listOf("focus"),
                    trackUid = uid,
                )
            )
        }
        // 40 non-matched tracks with "perfect" BPM center score
        for (i in 100..140) {
            candidates.add(makeCandidate(idx = i, playCount = 10, bpm = 92.0, energy = "low"))
        }

        val ctx =
            AutoDjSceneContext(
                sceneId = "focus",
                sceneTitle = "Focus",
                matchedUids = matchedUids,
                sortArc = "energy_asc",
            )
        val res = AutoDjEngine.generate(candidates, hourOfDay = 20, targetCount = 50, sceneContext = ctx, randomSeed = 5)
        assertTrue(res.orderedTrackUids.all { it in matchedUids })
        val symIdx = res.orderedTrackUids.indexOf("sym-1")
        assertTrue("Expected slow classical matched work included", symIdx >= 0)
        assertEquals(0, symIdx)
        assertEquals("sym-2", res.orderedTrackUids[symIdx + 1])
        assertEquals("sym-3", res.orderedTrackUids[symIdx + 2])
    }

    @Test
    fun `Auto DJ does not truncate a single multi-movement work exceeding targetCount`() {
        val candidates =
            (1..6).reversed().map { m ->
                makeCandidate(
                    idx = m,
                    playCount = 2,
                    bpm = 96.0,
                    energy = "low",
                    workKey = "partita::4",
                    movementNumber = m,
                    artist = "Bach Pianist",
                )
            }
        val res = AutoDjEngine.generate(candidates, hourOfDay = 10, targetCount = 4, randomSeed = 1)
        assertEquals(listOf("uid-1", "uid-2", "uid-3", "uid-4", "uid-5", "uid-6"), res.orderedTrackUids)
    }

    @Test
    fun `opener diversity and cooldown prevent repeating same first track`() {
        val candidates =
            (1..80).map { i ->
                makeCandidate(
                    idx = i,
                    playCount = if (i <= 45) 5 else 0,
                    bpm = 96.0 + (i % 12),
                    energy = "medium",
                    artist = "Artist $i",
                )
            }
        val openers =
            (1..10).map { seed ->
                AutoDjEngine.generate(candidates, hourOfDay = 10, targetCount = 30, randomSeed = seed)
                    .orderedTrackUids
                    .first()
            }
        val distinctCount = openers.toSet().size
        assertTrue("Expected >= 5 distinct openers across 10 seeds, got $distinctCount ($openers)", distinctCount >= 5)

        val blocked = setOf(openers.first(), openers[1])
        val afterCooldown =
            AutoDjEngine.generate(
                candidates,
                hourOfDay = 10,
                targetCount = 30,
                randomSeed = 1,
                recentOpenerUids = blocked,
            )
        assertTrue(
            "Expected opener ${afterCooldown.orderedTrackUids.first()} not in cooldown set $blocked",
            afterCooldown.orderedTrackUids.first() !in blocked,
        )
    }

    @Test
    fun `untagged BPM tracks do not monopolize opener over measured BPM tracks`() {
        val measured =
            (1..30).map { i ->
                makeCandidate(
                    idx = i,
                    playCount = 4,
                    bpm = 100.0 + (i % 5),
                    energy = "medium",
                    artist = "Measured $i",
                    trackUid = "meas-$i",
                )
            }
        val untagged =
            (31..60).map { i ->
                makeCandidate(
                    idx = i,
                    playCount = 4,
                    bpm = null,
                    energy = "medium",
                    artist = "Untagged $i",
                    trackUid = "untag-$i",
                )
            }
        val candidates = untagged + measured
        var measuredOpenerCount = 0
        for (seed in 1..20) {
            val first =
                AutoDjEngine.generate(candidates, hourOfDay = 10, targetCount = 20, randomSeed = seed)
                    .orderedTrackUids
                    .first()
            if (first.startsWith("meas-")) measuredOpenerCount++
        }
        assertTrue(
            "Expected measured-BPM tracks to open most runs (got $measuredOpenerCount/20)",
            measuredOpenerCount >= 16,
        )
    }

    @Test
    fun `recency decay cools down recently played tracks`() {
        val nowMs = 1_760_000_000_000L
        val recent =
            (1..30).map { i ->
                AutoDjTrackCandidate(
                    trackUid = "rec-$i",
                    title = "Recent $i",
                    artist = "R $i",
                    effectivePlayCount = 10,
                    rating = 4,
                    tempoBpm = 102.0,
                    tempoBucket = "Moderate",
                    djEnergy = "medium",
                    djVocals = "vocal",
                    djScenes = emptyList(),
                    moods = emptyList(),
                    lastPlayedTsMs = nowMs - 2L * 3_600_000L, // 2h ago
                )
            }
        val older =
            (1..30).map { i ->
                AutoDjTrackCandidate(
                    trackUid = "old-$i",
                    title = "Older $i",
                    artist = "O $i",
                    effectivePlayCount = 10,
                    rating = 4,
                    tempoBpm = 102.0,
                    tempoBucket = "Moderate",
                    djEnergy = "medium",
                    djVocals = "vocal",
                    djScenes = emptyList(),
                    moods = emptyList(),
                    lastPlayedTsMs = nowMs - 30L * 86_400_000L, // 30d ago
                )
            }
        val res =
            AutoDjEngine.generate(
                candidates = recent + older,
                hourOfDay = 10,
                targetCount = 20,
                nowMs = nowMs,
                randomSeed = 99,
            )
        val oldCount = res.orderedTrackUids.count { it.startsWith("old-") }
        val recCount = res.orderedTrackUids.count { it.startsWith("rec-") }
        assertTrue("Expected older tracks ($oldCount) to outnumber <6h recent tracks ($recCount)", oldCount > recCount)
    }

    @Test
    fun `scene opener personality and bucketed arcs diversify openers`() {
        val nowMs = 1_760_000_000_000L
        val focusPool =
            (1..40).map { i ->
                AutoDjTrackCandidate(
                    trackUid = "inst-$i",
                    title = "Inst $i",
                    artist = "I $i",
                    effectivePlayCount = 4,
                    rating = 4,
                    tempoBpm = 90.0 + (i % 6),
                    tempoBucket = "Moderate",
                    djEnergy = "low",
                    djVocals = "instrumental",
                    djScenes = listOf("focus"),
                    moods = listOf("calm"),
                )
            } +
                (1..40).map { i ->
                    AutoDjTrackCandidate(
                        trackUid = "voc-$i",
                        title = "Voc $i",
                        artist = "V $i",
                        effectivePlayCount = 4,
                        rating = 4,
                        tempoBpm = 90.0 + (i % 6),
                        tempoBucket = "Moderate",
                        djEnergy = "low",
                        djVocals = "vocal",
                        djScenes = listOf("focus"),
                        moods = listOf("bright"),
                    )
                }
        val allIds = focusPool.map { it.trackUid }.toSet()
        val focusCtx = AutoDjSceneContext("focus", "Focus", matchedUids = allIds, sortArc = "flat")
        val focusInstOpeners =
            (1..12).count { seed ->
                AutoDjEngine.generate(focusPool, hourOfDay = 10, targetCount = 20, sceneContext = focusCtx, randomSeed = seed)
                    .orderedTrackUids
                    .first()
                    .startsWith("inst-")
            }
        assertTrue("Focus should favor instrumental openers (got $focusInstOpeners/12)", focusInstOpeners >= 9)

        val popCtx = AutoDjSceneContext("pop", "Pop", matchedUids = allIds, sortArc = "flat")
        val popVocOpeners =
            (1..12).count { seed ->
                AutoDjEngine.generate(focusPool, hourOfDay = 15, targetCount = 20, sceneContext = popCtx, randomSeed = seed)
                    .orderedTrackUids
                    .first()
                    .startsWith("voc-")
            }
        assertTrue("Pop should favor bright vocal openers (got $popVocOpeners/12)", popVocOpeners >= 9)

        val rediscPool =
            (1..40).map { i ->
                AutoDjTrackCandidate(
                    trackUid = "dusty-$i",
                    title = "Dusty $i",
                    artist = "D $i",
                    effectivePlayCount = 0,
                    rating = 0,
                    tempoBpm = 92.0 + (i % 10),
                    tempoBucket = "Moderate",
                    djEnergy = "medium",
                    djVocals = "vocal",
                    djScenes = emptyList(),
                    moods = listOf("warm"),
                    lastPlayedTsMs = 0L,
                )
            }
        val rediscCtx =
            AutoDjSceneContext(
                "rediscovery_90d",
                "Rediscovery",
                matchedUids = rediscPool.map { it.trackUid }.toSet(),
                sortArc = "rediscovery_90d",
            )
        val rediscOpeners =
            (1..10).map { seed ->
                AutoDjEngine.generate(rediscPool, hourOfDay = 18, targetCount = 25, sceneContext = rediscCtx, nowMs = nowMs, randomSeed = seed)
                    .orderedTrackUids
                    .first()
            }
        assertTrue(
            "Rediscovery 90d should diversify openers (got ${rediscOpeners.toSet().size} distinct)",
            rediscOpeners.toSet().size >= 5,
        )

        val energyPool =
            (1..40).map { i ->
                makeCandidate(
                    idx = i,
                    playCount = 4,
                    bpm = 100.0 + (i % 20),
                    energy = if (i <= 20) "medium" else "high",
                    artist = "E $i",
                )
            }
        val energyCtx =
            AutoDjSceneContext(
                "energy",
                "Energy",
                matchedUids = energyPool.map { it.trackUid }.toSet(),
                sortArc = "energy_asc",
            )
        val energyOpeners =
            (1..10).map { seed ->
                AutoDjEngine.generate(energyPool, hourOfDay = 14, targetCount = 25, sceneContext = energyCtx, randomSeed = seed)
                    .orderedTrackUids
                    .first()
            }
        assertTrue(
            "Energy asc bucket should diversify openers (got ${energyOpeners.toSet().size} distinct)",
            energyOpeners.toSet().size >= 4,
        )
    }
}
