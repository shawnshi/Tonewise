/*
 * Copyright (c) 2026 Tonewise Project
 * ClassicalWorkKey.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.music

import org.oxycblt.musikr.Song
import org.oxycblt.musikr.tag.Name

/**
 * Single source of truth for classical recording/work identity keys and movement ordering across
 * library indexing, WorkShuffle, ReplayGain dynamic context, AutoDJ, scene evaluation, and
 * sleep-timer boundaries.
 */
object ClassicalWorkKey {
    fun recordingScope(song: Song): String {
        val albumUid = song.album.uid.toString()
        val conductor = song.conductors.firstOrNull()?.trim()?.lowercase().orEmpty()
        return if (conductor.isNotEmpty()) "$albumUid|$conductor" else albumUid
    }

    private fun resolvePrimaryGenre(song: Song): String? {
        val genreNames = song.genres.mapNotNull { (it.name as? Name.Known)?.raw }
        return genreNames.firstOrNull { ClassicalMetadataEngine.isClassicalGenre(it) }
            ?: genreNames.firstOrNull { ClassicalMetadataEngine.isExplicitNonClassicalGenre(it) }
            ?: genreNames.firstOrNull()
    }

    fun effectiveMovementNumber(song: Song): Int? {
        song.movementNumber?.takeIf { it > 0 }?.let { return it }
        return ClassicalMetadataEngine.splitWorkAndMovement(
            rawTitle = song.name.raw,
            explicitWork = song.workName,
            explicitMovement = song.movementName,
            explicitMovementNumber = null,
        ).movementNumber?.takeIf { it > 0 }
    }

    fun effectiveWorkName(song: Song): String? {
        val explicitWork = song.workName?.trim()?.takeIf { it.isNotEmpty() }
        if (explicitWork != null) return explicitWork
        val rawTitle = song.name.raw
        if (!ClassicalMetadataEngine.isClassicalTrack(
                genre = resolvePrimaryGenre(song),
                work = null,
                composer = song.composers.firstOrNull(),
                conductor = song.conductors.firstOrNull(),
                title = rawTitle,
            )
        ) {
            return null
        }
        val parsed =
            ClassicalMetadataEngine.splitWorkAndMovement(
                rawTitle = rawTitle,
                explicitWork = null,
                explicitMovement = song.movementName,
                explicitMovementNumber = song.movementNumber,
            )
        val derivedWork = parsed.work.trim()
        if (derivedWork.isEmpty() || (parsed.movement.isBlank() && parsed.movementNumber == null)) {
            return null
        }
        return derivedWork
    }

    fun workBlockKey(song: Song): String? {
        val explicitWork = song.workName?.trim()?.takeIf { it.isNotEmpty() }
        if (explicitWork != null) {
            val parsed =
                ClassicalMetadataEngine.splitWorkAndMovement(
                    rawTitle = song.name.raw,
                    explicitWork = explicitWork,
                    explicitMovement = song.movementName,
                    explicitMovementNumber = song.movementNumber,
                )
            val normalizedWork = parsed.work.trim().lowercase().ifEmpty { explicitWork.lowercase() }
            return "${recordingScope(song)}::$normalizedWork"
        }

        val rawTitle = song.name.raw
        if (!ClassicalMetadataEngine.isClassicalTrack(
                genre = resolvePrimaryGenre(song),
                work = null,
                composer = song.composers.firstOrNull(),
                conductor = song.conductors.firstOrNull(),
                title = rawTitle,
            )
        ) {
            return null
        }

        val parsed =
            ClassicalMetadataEngine.splitWorkAndMovement(
                rawTitle = rawTitle,
                explicitWork = null,
                explicitMovement = song.movementName,
                explicitMovementNumber = song.movementNumber,
            )
        val derivedWork = parsed.work.trim().lowercase()
        if (derivedWork.isEmpty() || (parsed.movement.isBlank() && parsed.movementNumber == null)) {
            return null
        }
        return "${recordingScope(song)}::$derivedWork"
    }

    fun movementComparator(): Comparator<Song> =
        compareBy(
            { it.disc?.number?.takeIf { d -> d > 0 } ?: Int.MAX_VALUE },
            { effectiveMovementNumber(it) ?: Int.MAX_VALUE },
            { it.track?.takeIf { t -> t > 0 } ?: Int.MAX_VALUE },
            { it.name.raw },
        )

    fun orderPreservingWorks(songs: List<Song>): List<Song> {
        if (songs.size <= 1) return songs
        val blocks = LinkedHashMap<String, MutableList<Song>>(songs.size)
        for ((idx, song) in songs.withIndex()) {
            val blockKey = workBlockKey(song) ?: "track::$idx::${song.uid}"
            blocks.getOrPut(blockKey) { ArrayList(2) }.add(song)
        }
        val cmp = movementComparator()
        val ordered = ArrayList<Song>(songs.size)
        for (block in blocks.values) {
            if (block.size > 1) {
                block.sortWith(cmp)
            }
            ordered.addAll(block)
        }
        return ordered
    }
}
