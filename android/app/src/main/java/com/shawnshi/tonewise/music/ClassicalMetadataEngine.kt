/*
 * Copyright (c) 2026 Tonewise Project
 * ClassicalMetadataEngine.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.music

import java.util.LinkedHashMap
import org.oxycblt.musikr.core.TonewiseCore

data class ParsedWorkMovement(
    val work: String,
    val movement: String,
    val movementNumber: Int?,
)

data class SeparatedPerformers(
    val soloists: List<String>,
    val ensemble: String?,
)

data class ClassicalNowPlayingLines(
    val line1: String,
    val line2: String,
    val line3Tiers: List<String>,
    val workTitle: String = line1,
)

/**
 * Thin Kotlin facade over the unified Rust kernel (`tonewise_classical_dispatch_json`)
 * with bounded synchronized LRU caches (cap 4096). Single source of truth lives in
 * `core/crates/tonewise-metadata/src/classical.rs`.
 */
object ClassicalMetadataEngine {
    private const val MAX_CACHE_ENTRIES = 4096

    private class BoundedLruCache<V>(private val maxEntries: Int = MAX_CACHE_ENTRIES) {
        private val map =
            object : LinkedHashMap<String, V>(128, 0.75f, true) {
                override fun removeEldestEntry(eldest: MutableMap.MutableEntry<String, V>?): Boolean =
                    size > maxEntries
            }

        @Synchronized
        fun getOrPut(key: String, compute: () -> V): V {
            val existing = map[key]
            if (existing != null || map.containsKey(key)) {
                @Suppress("UNCHECKED_CAST")
                return existing as V
            }
            val computed = compute()
            map[key] = computed
            return computed
        }
    }

    private val genreCache = BoundedLruCache<Boolean>()
    private val nonClassicalGenreCache = BoundedLruCache<Boolean>()
    private val workSignalCache = BoundedLruCache<Boolean>()
    private val isClassicalTrackCache = BoundedLruCache<Boolean>()
    private val eraCache = BoundedLruCache<String?>()
    private val formCache = BoundedLruCache<String>()
    private val ensembleCache = BoundedLruCache<Boolean>()
    private val abbrEnsembleCache = BoundedLruCache<String>()
    private val composerNormCache = BoundedLruCache<String>()
    private val surnameCache = BoundedLruCache<String>()
    private val movementPrefixCache = BoundedLruCache<Pair<Int?, String>>()
    private val splitWorkCache = BoundedLruCache<ParsedWorkMovement>()

    private fun dispatch(payload: Map<String, Any?>): Any? {
        val reqJson = TonewiseCore.stringifyJson(payload)
        val respJson = TonewiseCore.classicalDispatchJson(reqJson)
        return TonewiseCore.parseJson(respJson)
    }

    @Suppress("UNCHECKED_CAST")
    private fun asStringList(value: Any?): List<String> =
        (value as? List<Any?>).orEmpty().mapNotNull { it?.toString() }

    private fun asIntOrNull(value: Any?): Int? =
        when (value) {
            is Number -> value.toInt()
            else -> null
        }

    fun isClassicalGenre(genre: String?): Boolean {
        val g = genre.orEmpty()
        if (g.isEmpty()) return false
        return genreCache.getOrPut(g) {
            dispatch(linkedMapOf("op" to "is_classical_genre", "genre" to g)) == true
        }
    }

    fun isExplicitNonClassicalGenre(genre: String?): Boolean {
        val g = genre.orEmpty()
        if (g.isEmpty()) return false
        return nonClassicalGenreCache.getOrPut(g) {
            dispatch(linkedMapOf("op" to "is_explicit_non_classical_genre", "genre" to g)) == true
        }
    }

    fun hasClassicalWorkSignal(text: String?): Boolean {
        val t = text.orEmpty()
        if (t.isEmpty()) return false
        return workSignalCache.getOrPut(t) {
            dispatch(linkedMapOf("op" to "has_classical_work_signal", "text" to t)) == true
        }
    }

    fun isClassicalTrack(
        genre: String?,
        work: String?,
        composer: String?,
        conductor: String?,
        title: String?,
    ): Boolean {
        val g = genre.orEmpty()
        val w = work.orEmpty()
        val c = composer.orEmpty()
        val d = conductor.orEmpty()
        val t = title.orEmpty()
        val key = "$g\u001f$w\u001f$c\u001f$d\u001f$t"
        return isClassicalTrackCache.getOrPut(key) {
            dispatch(
                linkedMapOf(
                    "op" to "is_classical_track",
                    "genre" to g,
                    "work" to w,
                    "composer" to c,
                    "conductor" to d,
                    "title" to t,
                ),
            ) == true
        }
    }

    fun parseRomanNumeral(raw: String?): Int? {
        val s = raw.orEmpty()
        if (s.isEmpty()) return null
        return asIntOrNull(dispatch(linkedMapOf("op" to "parse_roman_numeral", "raw" to s)))
    }

    fun formatRomanNumeral(n: Int): String {
        if (n <= 0) return n.toString()
        return dispatch(linkedMapOf("op" to "format_roman_numeral", "n" to n))?.toString()
            ?: n.toString()
    }

    fun parseMovementPrefix(raw: String?): Pair<Int?, String> {
        val r = raw.orEmpty()
        if (r.isEmpty()) return null to ""
        return movementPrefixCache.getOrPut(r) {
            @Suppress("UNCHECKED_CAST")
            val obj = dispatch(linkedMapOf("op" to "parse_movement_prefix", "raw" to r)) as? Map<String, Any?>
            val num = asIntOrNull(obj?.get("number"))
            val rem = obj?.get("remaining_title")?.toString().orEmpty()
            num to rem
        }
    }

    fun splitWorkAndMovement(
        rawTitle: String?,
        explicitWork: String? = null,
        explicitMovement: String? = null,
        explicitMovementNumber: Int? = null,
    ): ParsedWorkMovement {
        val title = rawTitle.orEmpty()
        val work = explicitWork
        val mvt = explicitMovement
        val num = explicitMovementNumber?.takeIf { it > 0 }
        val key = "$title\u001f${work.orEmpty()}\u001f${mvt.orEmpty()}\u001f${num ?: ""}"
        return splitWorkCache.getOrPut(key) {
            val payload = LinkedHashMap<String, Any?>()
            payload["op"] = "split_work_and_movement"
            payload["raw_title"] = title
            if (work != null) payload["explicit_work"] = work
            if (mvt != null) payload["explicit_movement"] = mvt
            if (num != null) payload["explicit_mvt_num"] = num
            @Suppress("UNCHECKED_CAST")
            val obj = dispatch(payload) as? Map<String, Any?>
            ParsedWorkMovement(
                work = obj?.get("work")?.toString().orEmpty(),
                movement = obj?.get("movement")?.toString().orEmpty(),
                movementNumber = asIntOrNull(obj?.get("movement_number")),
            )
        }
    }

    fun normalizeComposerName(raw: String?): String {
        val r = raw.orEmpty()
        if (r.isEmpty()) return ""
        return composerNormCache.getOrPut(r) {
            dispatch(linkedMapOf("op" to "normalize_composer_name", "raw" to r))?.toString().orEmpty()
        }
    }

    fun classifyComposerEra(composer: String?, rawGenre: String? = null): String? {
        val c = composer.orEmpty()
        val g = rawGenre.orEmpty()
        val key = "$c\u001f$g"
        return eraCache.getOrPut(key) {
            dispatch(
                linkedMapOf(
                    "op" to "classify_composer_era",
                    "composer" to c,
                    "genre" to g,
                ),
            )?.toString()?.takeIf { it.isNotEmpty() }
        }
    }

    fun classifyWorkForm(workTitle: String?, rawGenre: String? = null): String {
        val w = workTitle.orEmpty()
        val g = rawGenre.orEmpty()
        val key = "$w\u001f$g"
        return formCache.getOrPut(key) {
            dispatch(
                linkedMapOf(
                    "op" to "classify_work_form",
                    "work" to w,
                    "genre" to g,
                ),
            )?.toString() ?: "other"
        }
    }

    fun isEnsembleName(name: String?): Boolean {
        val n = name.orEmpty()
        if (n.isEmpty()) return false
        return ensembleCache.getOrPut(n) {
            dispatch(linkedMapOf("op" to "is_ensemble_name", "name" to n)) == true
        }
    }

    fun separatePerformers(
        artists: List<String>,
        albumArtist: String?,
        conductors: List<String>,
        explicitOrchestra: String? = null,
        explicitSoloists: List<String> = emptyList(),
    ): SeparatedPerformers {
        val payload = LinkedHashMap<String, Any?>()
        payload["op"] = "separate_performers"
        payload["artists"] = artists
        if (albumArtist != null) payload["album_artist"] = albumArtist
        payload["conductors"] = conductors
        if (explicitOrchestra != null) payload["explicit_orchestra"] = explicitOrchestra
        payload["explicit_soloists"] = explicitSoloists
        @Suppress("UNCHECKED_CAST")
        val obj = dispatch(payload) as? Map<String, Any?>
        return SeparatedPerformers(
            soloists = asStringList(obj?.get("soloists")),
            ensemble = obj?.get("ensemble")?.toString()?.takeIf { it.isNotEmpty() },
        )
    }

    fun abbreviateEnsemble(name: String?): String {
        val n = name.orEmpty()
        if (n.isEmpty()) return ""
        return abbrEnsembleCache.getOrPut(n) {
            dispatch(linkedMapOf("op" to "abbreviate_ensemble", "name" to n))?.toString().orEmpty()
        }
    }

    fun shortSurname(name: String?): String {
        val n = name.orEmpty()
        if (n.isEmpty()) return ""
        return surnameCache.getOrPut(n) {
            dispatch(linkedMapOf("op" to "short_surname", "name" to n))?.toString().orEmpty()
        }
    }

    fun buildClassicalCreditTiers(
        composer: String?,
        conductors: List<String>,
        soloists: List<String>,
        ensemble: String?,
        year: Int?,
    ): List<String> {
        val payload = LinkedHashMap<String, Any?>()
        payload["op"] = "build_credit_tiers"
        payload["composer"] = composer.orEmpty()
        payload["conductors"] = conductors
        payload["soloists"] = soloists
        if (ensemble != null) payload["ensemble"] = ensemble
        if (year != null) payload["year"] = year
        return asStringList(dispatch(payload))
    }

    fun formatClassicalComposerWorkLine(
        composer: String?,
        workTitle: String?,
        fallbackTitle: String? = null,
    ): String {
        val payload = LinkedHashMap<String, Any?>()
        payload["op"] = "format_composer_work_line"
        payload["composer"] = composer.orEmpty()
        payload["work_title"] = workTitle.orEmpty()
        if (fallbackTitle != null) payload["fallback_title"] = fallbackTitle
        return dispatch(payload)?.toString().orEmpty()
    }

    fun stripLeadingComposerPrefix(workTitle: String?, composers: List<String>): String =
        dispatch(
            linkedMapOf(
                "op" to "strip_leading_composer_prefix",
                "work_title" to workTitle.orEmpty(),
                "composers" to composers,
            ),
        )?.toString().orEmpty()

    fun buildClassicalPerformerCreditTiers(
        artists: List<String>,
        conductors: List<String>,
        year: Int?,
    ): List<String> {
        val payload = LinkedHashMap<String, Any?>()
        payload["op"] = "build_performer_credit_tiers"
        payload["artists"] = artists
        payload["conductors"] = conductors
        if (year != null) payload["year"] = year
        return asStringList(dispatch(payload))
    }

    fun formatClassicalNowPlaying(
        rawTitle: String?,
        explicitWork: String?,
        explicitMovement: String?,
        explicitMovementNumber: Int?,
        album: String?,
        composers: List<String>,
        artists: List<String>,
        conductors: List<String>,
        year: Int?,
    ): ClassicalNowPlayingLines {
        val payload = LinkedHashMap<String, Any?>()
        payload["op"] = "format_now_playing"
        payload["raw_title"] = rawTitle.orEmpty()
        if (explicitWork != null) payload["explicit_work"] = explicitWork
        if (explicitMovement != null) payload["explicit_movement"] = explicitMovement
        val num = explicitMovementNumber?.takeIf { it > 0 }
        if (num != null) payload["explicit_mvt_num"] = num
        if (album != null) payload["album"] = album
        payload["composers"] = composers
        payload["artists"] = artists
        payload["conductors"] = conductors
        if (year != null) payload["year"] = year
        @Suppress("UNCHECKED_CAST")
        val obj = dispatch(payload) as? Map<String, Any?>
        val line1 = obj?.get("line1")?.toString().orEmpty()
        val line2 = obj?.get("line2")?.toString().orEmpty()
        val line3 = asStringList(obj?.get("line3_tiers"))
        val workTitle = obj?.get("work_title")?.toString().orEmpty().ifEmpty { line1 }
        return ClassicalNowPlayingLines(
            line1 = line1,
            line2 = line2,
            line3Tiers = line3,
            workTitle = workTitle,
        )
    }
}
