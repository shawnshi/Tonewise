/*
 * Copyright (c) 2026 Tonewise Project
 * HomeViewModelInitOrderTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.home

import java.io.File
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Regression guard for the Dropbox crash:
 * `NullPointerException: Attempt to invoke virtual method EnumMap.remove(Object) on a null object reference`
 * at `HomeViewModel.invalidateMusic` <- `HomeGeneratorImpl.onMusicChanges` <- `MusicRepositoryImpl.addUpdateListener`
 * <- `HomeViewModel.<init>`.
 */
class HomeViewModelInitOrderTest {
    private fun findRepoRoot(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").canonicalFile
        while (dir != null) {
            if (File(dir, "protocol/schemas/manifest.sql").isFile && File(dir, "android").isDirectory) {
                return dir
            }
            dir = dir.parentFile
        }
        error("Could not locate Tonewise repo root from ${System.getProperty("user.dir")}")
    }

    @Test
    fun homeViewModel_initializesSortJobsBeforeInitBlockAttachesListener() {
        val src =
            File(
                    findRepoRoot(),
                    "android/app/src/main/java/com/shawnshi/tonewise/home/HomeViewModel.kt",
                )
                .readText(Charsets.UTF_8)

        val sortJobsDecl = src.indexOf("private val sortJobs = EnumMap<MusicType, Job>")
        val initAttach = src.indexOf("homeGenerator.attach()")
        assertTrue("sortJobs declaration must exist", sortJobsDecl >= 0)
        assertTrue("homeGenerator.attach() must exist", initAttach >= 0)
        assertTrue(
            "sortJobs must be initialized BEFORE init { homeGenerator.attach() } so synchronous onMusicChanges() cannot NPE",
            sortJobsDecl < initAttach,
        )
    }

    @Test
    fun quickplayPinStore_initializesPendingMutationsBeforeInitBlock() {
        val src =
            File(
                    findRepoRoot(),
                    "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayPinStore.kt",
                )
                .readText(Charsets.UTF_8)

        val fieldDecl = src.indexOf("private val pendingMutations = mutableListOf")
        val initBlock = src.indexOf("init {")
        assertTrue("pendingMutations declaration must exist", fieldDecl >= 0)
        assertTrue("init block must exist", initBlock >= 0)
        assertTrue(
            "pendingMutations must be initialized BEFORE init block",
            fieldDecl < initBlock,
        )
    }

    @Test
    fun musicRepository_snapshotsListenersBeforeDispatchAndPrehydrates() {
        val src =
            File(
                    findRepoRoot(),
                    "android/app/src/main/java/com/shawnshi/tonewise/music/MusicRepository.kt",
                )
                .readText(Charsets.UTF_8)

        assertTrue(src.contains("indexingListeners.toList()"))
        assertTrue(src.contains("updateListeners.toList()"))
        assertTrue(src.contains("override fun prehydrateIfNeeded()"))
    }
}
