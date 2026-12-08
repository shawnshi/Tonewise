/*
 * Copyright (c) 2026 Tonewise Project
 * ZuneMobileUiUpgradeTest.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.ui

import com.shawnshi.tonewise.home.classical.ClassicalHierarchyLogic
import com.shawnshi.tonewise.home.collection.CollectionPivot
import com.shawnshi.tonewise.home.quickplay.QuickplayAggregator
import com.shawnshi.tonewise.home.quickplay.QuickplayPinCodec
import com.shawnshi.tonewise.home.quickplay.QuickplayPinKind
import com.shawnshi.tonewise.home.quickplay.QuickplayPinRecord
import com.shawnshi.tonewise.home.quickplay.QuickplayTrackCandidate
import com.shawnshi.tonewise.music.ClassicalMetadataEngine
import com.shawnshi.tonewise.music.ClassicalWork
import com.shawnshi.tonewise.music.FocusFilterLabels
import com.shawnshi.tonewise.music.MusicType
import com.shawnshi.tonewise.playback.ClassicalPlaybackActions
import com.shawnshi.tonewise.playback.state.ClassicalSessionShuffleLock
import com.shawnshi.tonewise.sync.AutoDjEngine
import com.shawnshi.tonewise.sync.LastFmRepository
import com.shawnshi.tonewise.sync.SceneRuleEvaluator
import com.shawnshi.tonewise.sync.SessionSlotItem
import com.shawnshi.tonewise.sync.SessionSlotStore
import com.shawnshi.tonewise.ui.accent.Accent
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ZuneMobileUiUpgradeTest {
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
    fun zuneColorMath_contrastClampMeetsWcagAaInBothModes() {
        val magentaDarkContrast =
            ZuneColorMath.contrastRatio(ZuneColorMath.DEFAULT_DARK_MAGENTA, ZuneColorMath.BLACK_SURFACE)
        val magentaLightContrast =
            ZuneColorMath.contrastRatio(ZuneColorMath.DEFAULT_LIGHT_MAGENTA, ZuneColorMath.WHITE_SURFACE)
        assertTrue("Dark Zune Magenta contrast >= 4.5 (was $magentaDarkContrast)", magentaDarkContrast >= 4.5)
        assertTrue("Light Zune Magenta contrast >= 4.5 (was $magentaLightContrast)", magentaLightContrast >= 4.5)

        val extremeSeeds =
            intArrayOf(
                0xFF0A0A14.toInt(), // Very dark navy
                0xFFFDFDC8.toInt(), // Pale yellow
                0xFF1E90FF.toInt(), // Vivid blue
                0xFF888888.toInt(), // Neutral gray -> falls back to Zune Magenta
                0xFF3A0020.toInt(), // Deep burgundy
            )
        for (seed in extremeSeeds) {
            val clampedDark = ZuneColorMath.clampAccentForContrast(seed, isDarkSurface = true)
            val clampedLight = ZuneColorMath.clampAccentForContrast(seed, isDarkSurface = false)
            assertTrue(
                "Seed ${Integer.toHexString(seed)} dark clamp contrast >= 4.5",
                ZuneColorMath.contrastRatio(clampedDark, ZuneColorMath.BLACK_SURFACE) >= 4.5,
            )
            assertTrue(
                "Seed ${Integer.toHexString(seed)} light clamp contrast >= 4.5",
                ZuneColorMath.contrastRatio(clampedLight, ZuneColorMath.WHITE_SURFACE) >= 4.5,
            )
        }
    }

    @Test
    fun zuneColorMath_selectVibrantSeedPrefersSaturatedOverGrayAndWhite() {
        val pixels =
            intArrayOf(
                0xFFFFFFFF.toInt(),
                0xFF000000.toInt(),
                0xFF7A7A7A.toInt(),
                0xFFE11D74.toInt(),
                0xFFCCCCCC.toInt(),
            )
        val picked = ZuneColorMath.selectVibrantSeed(pixels)
        assertEquals(0xFFE11D74.toInt(), picked)
        assertNull(ZuneColorMath.selectVibrantSeed(intArrayOf(0xFF000000.toInt(), 0xFF888888.toInt(), 0xFFFFFFFF.toInt())))
    }

    @Test
    fun quickplayPinCodec_roundtripsSpecialCharactersAndHandlesCorruptInput() {
        val pins =
            listOf(
                QuickplayPinRecord(
                    kind = QuickplayPinKind.ALBUM,
                    id = "alb-1",
                    title = "Beethoven: \"Symphony No. 9\"",
                    subtitle = "Karajan \\ Berlin · 1963",
                    pinnedAtMs = 1732500000000L,
                ),
                QuickplayPinRecord(
                    kind = QuickplayPinKind.WORK,
                    id = "beethoven::symphony no. 9",
                    title = "第九交响曲\n第一乐章",
                    subtitle = "Ludwig van Beethoven",
                    pinnedAtMs = 1732500001000L,
                ),
            )
        val encoded = QuickplayPinCodec.serializePins(pins)
        val decoded = QuickplayPinCodec.deserializePins(encoded)
        assertEquals(pins, decoded)
        assertTrue(QuickplayPinCodec.deserializePins("").isEmpty())
        assertTrue(QuickplayPinCodec.deserializePins("{not_an_array").isEmpty())
    }

    @Test
    fun quickplayAggregator_computesHistoryNewestAndRediscoveryCorrectly() {
        val dayMs = 86_400_000L
        val now = 200L * dayMs
        val candidates =
            listOf(
                QuickplayTrackCandidate("s1", "Track 1", "A1", "alb1", "Album Recent", 10L, 5, now - 1L * dayMs),
                QuickplayTrackCandidate("s2", "Track 2", "A1", "alb1", "Album Recent", 12L, 3, now - 2L * dayMs),
                QuickplayTrackCandidate("s3", "Track 3", "A2", "alb2", "Album Newest", 999L, 0, 0L),
                QuickplayTrackCandidate("s4", "Track 4", "A3", "alb3", "Album Dusty", 50L, 12, now - 120L * dayMs),
                QuickplayTrackCandidate("s5", "Track 5", "A4", "alb4", "Album Older Dusty", 40L, 8, now - 150L * dayMs),
            )
        val sections = QuickplayAggregator.computeSections(candidates, nowMs = now, limit = 12)
        assertEquals(listOf("alb1", "alb3", "alb4"), sections.history.map { it.albumUid })
        assertEquals("alb2", sections.newlyAdded.first().albumUid)
        assertEquals(listOf("alb4", "alb3"), sections.rediscovery.map { it.albumUid })
    }

    @Test
    fun classicalHierarchyLogic_groupsSortsAndExtractsInitials() {
        val works =
            listOf(
                ClassicalWork("k1", "Symphony No. 5", "Ludwig van Beethoven", emptyList()),
                ClassicalWork("k2", "Goldberg Variations", "Johann Sebastian Bach", emptyList()),
                ClassicalWork("k3", "梁祝小提琴协奏曲", "何占豪", emptyList()),
            )
        val groups = ClassicalHierarchyLogic.groupByComposer(works)
        assertEquals(listOf("Johann Sebastian Bach", "Ludwig van Beethoven", "何占豪"), groups.map { it.composerName })
        assertEquals(setOf("J", "L", "#"), ClassicalHierarchyLogic.extractAvailableInitials(groups))
    }

    @Test
    fun collectionPivot_preservesConvergedSevenZuneSubPivotsWithoutComposersOrScenes() {
        assertEquals(
            listOf("albums", "tracks", "artists", "genres", "classical", "conductors", "playlists"),
            CollectionPivot.DEFAULT_PIVOTS.map { it.label },
        )
        assertFalse(CollectionPivot.DEFAULT_PIVOTS.contains(CollectionPivot.COMPOSERS))
        assertFalse(CollectionPivot.DEFAULT_PIVOTS.any { it.musicType == MusicType.SCENES })
    }

    @Test
    fun accent_preservesDynamicAtIndex16_andDefaultsToZuneMagentaAt17() {
        assertEquals(16, Accent.INDEX_DYNAMIC)
        assertEquals(17, Accent.INDEX_ZUNE_MAGENTA)
        assertEquals(17, Accent.DEFAULT)
        assertEquals(17, Accent.from(17).index)
        assertEquals(17, Accent.from(999).index)
    }

    @Test
    fun sourceAndLayoutGuards_verifyZuneDefaultsDrawerAndMosaicBackdrop() {
        val repoRoot = findRepoRoot()
        val uiSettingsSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/UISettings.kt")
                .readText(Charsets.UTF_8)
        assertTrue(uiSettingsSrc.contains("getBoolean(getString(R.string.set_key_black_theme), true)"))
        assertTrue(uiSettingsSrc.contains("getBoolean(getString(R.string.set_key_round_mode), false)"))
        assertTrue(uiSettingsSrc.contains("set_key_dynamic_cover_accent"))
        assertTrue(uiSettingsSrc.contains("Accent.INDEX_DYNAMIC"))

        val mainFragSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(mainFragSrc.contains("homeModel.panoramaPage.value == 1"))
        assertTrue(mainFragSrc.contains("homeModel.collectionPivot.value == CollectionPivot.PLAYLISTS"))

        val playbackBarXml =
            File(repoRoot, "android/app/src/main/res/layout/fragment_playback_bar.xml")
                .readText(Charsets.UTF_8)
        assertTrue(playbackBarXml.contains("playback_appbar_more"))
        assertTrue(playbackBarXml.contains("SizeOverlay.Material3Expressive.Button.IconButton.Small"))

        val mosaicSrc =
            File(
                    repoRoot,
                    "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/ZuneMosaicBackdropView.kt",
                )
                .readText(Charsets.UTF_8)
        assertTrue(mosaicSrc.contains("MaterialColors.getColor"))

        val panelSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(panelSrc.contains("android.R.attr.state_checked"))

        val menuImplSrc =
            File(
                    repoRoot,
                    "android/app/src/main/java/com/shawnshi/tonewise/list/menu/MenuDialogFragmentImpl.kt",
                )
                .readText(Charsets.UTF_8)
        assertTrue(menuImplSrc.contains("lbl_unpin_quickplay"))
        assertTrue(menuImplSrc.contains("action_signal_path"))
        assertTrue(menuImplSrc.contains("action_work_recordings"))
        assertTrue(menuImplSrc.contains("action_booklet_pdf"))
        assertTrue(menuImplSrc.contains("SignalPathDialog"))
        assertTrue(menuImplSrc.contains("WorkRecordingsDialog"))
        assertTrue(menuImplSrc.contains("BookletPdfDialog"))

        val quickplaySrc =
            File(
                    repoRoot,
                    "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt",
                )
                .readText(Charsets.UTF_8)
        assertTrue(quickplaySrc.contains("sec_slots"))
        assertTrue(quickplaySrc.contains("sections.newlyAdded.chunked(2)"))

        val drawerSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/ZuneAppBarDrawerSheet.kt")
                .readText(Charsets.UTF_8)
        assertTrue(drawerSrc.contains("ScenesAndSyncDialog"))
        assertTrue(drawerSrc.contains("FocusFilterDialog"))
        assertTrue(drawerSrc.contains("lbl_rescan_started"))
        assertTrue(drawerSrc.contains("DeskClockDialog"))
        assertTrue(drawerSrc.contains("DspControlDialog"))
        assertFalse(drawerSrc.contains("\"search\""))
        assertFalse(drawerSrc.contains("\"sleep timer\""))

        val autoDjHubSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/autodj/AutoDjHubFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(autoDjHubSrc.contains("\"scenes\""))
        assertFalse(autoDjHubSrc.contains("\"5d presets\""))
        assertTrue(autoDjHubSrc.contains("FocusTriStateMatrix"))
        assertFalse(autoDjHubSrc.contains("ScenesAndSyncDialog"))

        val personalizeXml =
            File(repoRoot, "android/app/src/main/res/xml/preferences_personalize.xml")
                .readText(Charsets.UTF_8)
        assertFalse(personalizeXml.contains("set_key_home_tabs"))

        val migratedSettingsClasses =
            listOf(
                com.shawnshi.tonewise.image.ImageSettingsImpl::class.java,
                com.shawnshi.tonewise.playback.PlaybackSettingsImpl::class.java,
                com.shawnshi.tonewise.ui.UISettingsImpl::class.java,
                com.shawnshi.tonewise.home.HomeSettingsImpl::class.java,
            )
        for (settingsClass in migratedSettingsClasses) {
            assertNotNull(
                "${settingsClass.simpleName} must override migrate() to avoid Settings.migrate() NotImplementedError in Auxio.onCreate()",
                settingsClass.getDeclaredMethod("migrate"),
            )
        }

        val toolbarPlaybackXml =
            File(repoRoot, "android/app/src/main/res/menu/toolbar_playback.xml")
                .readText(Charsets.UTF_8)
        assertTrue(toolbarPlaybackXml.contains("action_song_more"))
        assertFalse(toolbarPlaybackXml.contains("action_sleep_timer"))

        val panelVariants =
            listOf(
                "android/app/src/main/res/layout/fragment_playback_panel.xml",
                "android/app/src/main/res/layout-h360dp/fragment_playback_panel.xml",
                "android/app/src/main/res/layout-h520dp/fragment_playback_panel.xml",
            )
        for (rel in panelVariants) {
            val xml = File(repoRoot, rel).readText(Charsets.UTF_8)
            assertNotNull(xml)
            assertTrue("$rel must contain ZuneMosaicBackdropView", xml.contains("ZuneMosaicBackdropView"))
            assertTrue("$rel must contain VinylTurntableView", xml.contains("VinylTurntableView"))
            assertTrue("$rel must contain playback_stage_toggle", xml.contains("playback_stage_toggle"))
            assertFalse("$rel must not contain playback_capsule_scroll", xml.contains("playback_capsule_scroll"))
            assertFalse("$rel must not contain playback_more", xml.contains("playback_more"))
            assertFalse("panel variant missing id", !xml.contains("playback_mosaic_backdrop"))
        }

        assertTrue(panelSrc.contains("action_song_more"))
        assertTrue(panelSrc.contains("playbackVinylView"))
        assertTrue(panelSrc.contains("sleepTimerState"))
    }

    @Test
    fun classicalPlaybackActions_identifiesClassicalTracksAndPrimaryCredits() {
        assertTrue(ClassicalPlaybackActions.isClassicalGenreName("Classical"))
        assertTrue(ClassicalPlaybackActions.isClassicalGenreName("古典交响"))
        assertFalse(ClassicalPlaybackActions.isClassicalGenreName("Indie Pop"))

        assertTrue(ClassicalPlaybackActions.isClassicalTrack("Symphony No. 9", emptyList(), emptyList()))
        assertTrue(ClassicalPlaybackActions.isClassicalTrack(null, listOf("Baroque"), emptyList()))
        assertTrue(ClassicalPlaybackActions.isClassicalTrack(null, emptyList(), listOf("Herbert von Karajan")))
        assertFalse(ClassicalPlaybackActions.isClassicalTrack(null, listOf("Pop"), emptyList()))

        assertEquals(
            "Ludwig van Beethoven",
            ClassicalPlaybackActions.resolvePrimaryCredit(listOf("", "  Ludwig van Beethoven  ", "Mozart")),
        )
        assertNull(ClassicalPlaybackActions.resolvePrimaryCredit(listOf("", "   ")))
        // Explicit non-classical genre exclusion parity with PC TrackItem.IsExplicitNonClassicalGenre
        assertFalse(ClassicalPlaybackActions.isClassicalTrack(null, listOf("Pop"), listOf("Session Conductor")))
        assertFalse(ClassicalPlaybackActions.isClassicalTrack("Main Theme", listOf("Soundtrack"), emptyList()))
        assertTrue(ClassicalPlaybackActions.isClassicalTrack("Symphony No. 5", listOf("Soundtrack"), emptyList()))
    }

    @Test
    fun batchAAndB_securityAndParityGuards_holdAcrossSourcesAndLogic() {
        val repoRoot = findRepoRoot()

        // P0-C3: Valid 90-day rediscovery SceneCard JSON schema
        val rediscJson = SceneRuleEvaluator.REDISCOVERY_90D_SCENE_JSON
        assertTrue(rediscJson.contains("\"title\":"))
        assertTrue(rediscJson.contains("\"updated_at_ms\":"))
        assertTrue(rediscJson.contains("\"values\":[90]"))

        // P1: Unlove rating normalized to "0" across PlaybackPanelFragment & QuickTagDialog
        val panelSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt")
                .readText(Charsets.UTF_8)
        assertFalse("PlaybackPanelFragment must unlove to rating=0, not 3", panelSrc.contains("else \"3\""))
        assertFalse("Callbacks must use isSongClassical", panelSrc.contains("isClassical = !"))

        val quickTagSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/QuickTagDialog.kt")
                .readText(Charsets.UTF_8)
        assertFalse("QuickTagDialog must unlove to rating=0, not 3", quickTagSrc.contains("else \"3\""))

        // P0-D4: AudioOutputManager gates BIT_PERFECT mixer BEFORE calling applyBitPerfectMixer
        val audioOutSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/audio/AudioOutputManager.kt")
                .readText(Charsets.UTF_8)
        val gateIdx = audioOutSrc.indexOf("!usbEarConfirmed")
        val applyIdx = audioOutSrc.indexOf("applyBitPerfectMixer(")
        assertTrue("USB ear-protection gate must execute before applyBitPerfectMixer", gateIdx > 0 && applyIdx > gateIdx)

        // P0-S1 / P0-D3: CoverProvider allow-list + ManagedSyncStorage deletedOld guard + SecretBox preservation
        val coverProvSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/image/CoverProvider.kt")
                .readText(Charsets.UTF_8)
        assertTrue(coverProvSrc.contains("isIndexedCoverId"))
        val secretBoxSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/SecretBox.kt")
                .readText(Charsets.UTF_8)
        assertTrue(secretBoxSrc.contains("KeyPermanentlyInvalidatedException"))

        // AutoDJ UUID mapping covers Focus (1111...) & Pop (6666...)
        val autoDjSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/AutoDjEngine.kt")
                .readText(Charsets.UTF_8)
        assertTrue(autoDjSrc.contains("11111111-1111-4111-8111-111111111111"))
        assertTrue(autoDjSrc.contains("66666666-6666-4666-8666-666666666666"))
    }

    @Test
    fun batchCAndD_dspZeroDbContinuity_relPathIndex_andStabilityProguardGuards() {
        // C4: TonewiseDspEngine keeps 0 dB filter slots at unity without resetting state
        val activeCfg =
            com.shawnshi.tonewise.playback.dsp.DspChainConfig(
                enabled = true,
                limiterEnabled = false,
                bands =
                    listOf(
                        com.shawnshi.tonewise.playback.dsp.BiquadBand(
                            type = com.shawnshi.tonewise.playback.dsp.BiquadType.PEAKING,
                            freqHz = 1000.0,
                            gainDb = 3.5,
                            q = 1.41,
                            enabled = true,
                        ),
                    ),
            )
        val zeroCfg =
            activeCfg.copy(
                bands = listOf(activeCfg.bands[0].copy(gainDb = 0.0)),
            )
        val engine = com.shawnshi.tonewise.playback.dsp.TonewiseDspEngine().apply {
            configure(48000, 1)
            updateConfig(activeCfg)
        }
        val warm = DoubleArray(128) { i -> 0.4 * kotlin.math.sin(2.0 * Math.PI * 440.0 * i / 48000.0) }
        engine.processInterleaved(warm, warm.size, 0.0)

        engine.updateConfig(zeroCfg)
        val zeroBlock = DoubleArray(32) { i -> 0.4 * kotlin.math.sin(2.0 * Math.PI * 440.0 * (128 + i) / 48000.0) }
        engine.processInterleaved(zeroBlock, zeroBlock.size, 0.0)
        for (i in zeroBlock.indices) {
            assertTrue("Zero-dB filter frame $i must remain finite", zeroBlock[i].isFinite())
        }

        val identityFilter =
            com.shawnshi.tonewise.playback.dsp.BiquadFilter64(zeroCfg.bands[0], 48000, 1)
        assertEquals(0.42, identityFilter.processSample(0.42, 0), 1e-12)

        // C3: SongRelPathIndex matches exact, Music/, Tonewise/, and unique stem paths identically
        val vol =
            object : org.oxycblt.musikr.fs.Volume.Internal {
                override val mediaStoreName: String? = "primary"
                override val components: org.oxycblt.musikr.fs.Components? = null
                override fun resolveName(context: android.content.Context): String = "Internal"
            }
        fun fakeSong(seed: String, unixRel: String): org.oxycblt.musikr.Song =
            object : org.oxycblt.musikr.Song {
                override val uid =
                    requireNotNull(
                        org.oxycblt.musikr.Music.UID.fromString(
                            "uas${java.util.UUID.nameUUIDFromBytes(seed.toByteArray())}"
                        )
                    )
                override val name = org.oxycblt.musikr.tag.interpret.Naming.simple().name(seed, null)
                override val track: Int? = null
                override val disc: org.oxycblt.musikr.tag.Disc? = null
                override val date: org.oxycblt.musikr.tag.Date? = null
                override val uri: android.net.Uri get() = error("unused")
                override val path =
                    org.oxycblt.musikr.fs.Path(
                        vol,
                        org.oxycblt.musikr.fs.Components.parseUnix(unixRel),
                    )
                override val format: org.oxycblt.musikr.fs.Format get() = error("unused")
                override val size: Long = 0L
                override val durationMs: Long = 180_000L
                override val bitrateKbps: Int = 900
                override val sampleRateHz: Int = 44100
                override val replayGainAdjustment = org.oxycblt.musikr.tag.ReplayGainAdjustment(null, null)
                override val modifiedMs: Long = 0L
                override val addedMs: Long = 0L
                override val cover: org.oxycblt.musikr.covers.Cover? = null
                override val album: org.oxycblt.musikr.Album get() = error("unused")
                override val artists: List<org.oxycblt.musikr.Artist> = emptyList()
                override val genres: List<org.oxycblt.musikr.Genre> = emptyList()
                override val composers: List<String> = emptyList()
                override val conductors: List<String> = emptyList()
            }

        val s1 = fakeSong("s1", "Music/Classical/Beethoven/01.flac")
        val s2 = fakeSong("s2", "Tonewise/Jazz/Miles/02.m4a")
        val songs = listOf(s1, s2)
        val legacyList = com.shawnshi.tonewise.sync.PlaylistM3u8Helper.buildSongsByRelSuffixMap(songs)
        val fastIndex = com.shawnshi.tonewise.sync.PlaylistM3u8Helper.buildSongRelPathIndex(songs)
        for (query in listOf("Classical/Beethoven/01.flac", "Jazz/Miles/02.m4a", "Classical/Beethoven/01.mp3", "missing/99.flac")) {
            assertEquals(
                com.shawnshi.tonewise.sync.PlaylistM3u8Helper.findMatchingSongByRelPath(query, legacyList)?.uid,
                com.shawnshi.tonewise.sync.PlaylistM3u8Helper.findMatchingSongByRelPath(query, fastIndex)?.uid,
            )
        }

        // C1, C2, C5 & D1 source contracts
        val repoRoot = findRepoRoot()
        for (rel in listOf(
            "android/app/src/main/java/com/shawnshi/tonewise/playback/service/ExoPlaybackStateHolder.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/playback/service/PlaybackServiceFragment.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/music/service/MusicServiceFragment.kt",
        )) {
            assertTrue("$rel must use SupervisorJob()", File(repoRoot, rel).readText(Charsets.UTF_8).contains("SupervisorJob()"))
        }
        val backdropSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/ZuneMosaicBackdropView.kt")
                .readText(Charsets.UTF_8)
        assertTrue(backdropSrc.contains("onWindowVisibilityChanged"))
        assertTrue(backdropSrc.contains("onVisibilityChanged"))

        val httpClientSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/LanHttpClient.kt")
                .readText(Charsets.UTF_8)
        assertTrue(httpClientSrc.contains("catch (ste: SocketTimeoutException)"))

        val proguardSrc = File(repoRoot, "android/app/proguard-rules.pro").readText(Charsets.UTF_8)
        assertTrue(proguardSrc.contains("FloatingActionButton"))
        assertTrue(proguardSrc.contains("mBackgroundTintHelper"))
        assertTrue(proguardSrc.contains("mRecyclerView"))
        assertTrue(proguardSrc.contains("mTouchSlop"))
    }

    @Test
    fun stage1_destructiveInteractionAndGestureGuardsHoldAcrossSources() {
        val repoRoot = findRepoRoot()

        val barSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackBarFragment.kt")
                .readText(Charsets.UTF_8)
        assertFalse("Mini player must not carry hidden slot-switch long press", barSrc.contains("hotSwitchNextSlot"))

        val classicalSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/classical/ClassicalHierarchyFragment.kt")
                .readText(Charsets.UTF_8)
        val recAbIdx = classicalSrc.indexOf("onOpenRecordingsAb")
        val togglePinIdx = classicalSrc.indexOf("onTogglePinWork")
        assertTrue(recAbIdx > 0 && togglePinIdx > recAbIdx)
        val recAbBlock = classicalSrc.substring(recAbIdx, togglePinIdx)
        assertFalse("Opening N rec dialog must not overwrite queue beforehand", recAbBlock.contains("restoreSessionQueue"))
        assertTrue(recAbBlock.contains("WorkRecordingsDialog.newInstance(work.key)"))

        val vmSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackViewModel.kt")
                .readText(Charsets.UTF_8)
        assertTrue(vmSrc.contains("data class DjFreezeBackup"))

        val panelSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt")
                .readText(Charsets.UTF_8)
        assertFalse("PlaybackPanelFragment must not render removed 5D capsules", panelSrc.contains("playbackCapsuleRow"))

        val quickplaySrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(quickplaySrc.contains("pinPendingUnpin"))
        assertTrue(quickplaySrc.contains("requestDisallowInterceptTouchEvent(true)"))

        val syncSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/ScenesAndSyncDialog.kt")
                .readText(Charsets.UTF_8)
        assertTrue(syncSrc.contains("showUnpairConfirm"))
        assertFalse("Sync dialog must not render removed queue slots section", syncSrc.contains("slotPendingOverwrite"))
        assertFalse("Sync dialog must not contain slot restore action", syncSrc.contains("onRestoreSlot ="))
        val tapIdx = quickplaySrc.indexOf("private fun handleTapRelaySlot")
        assertTrue(tapIdx > 0)
        assertFalse("Restoring slot must not rewrite playlist file on disk", quickplaySrc.substring(tapIdx).contains("scheduleM3u8WriteBack"))
    }

    @Test
    fun stage2_accessibilityTouchTargetsAndContrastContractsHold() {
        val repoRoot = findRepoRoot()

        val hubXml = File(repoRoot, "android/app/src/main/res/layout/fragment_collection_hub.xml").readText(Charsets.UTF_8)
        assertTrue(hubXml.contains("android:minHeight=\"48dp\""))
        assertTrue(hubXml.contains("android:layout_width=\"48dp\""))

        val seekXml = File(repoRoot, "android/app/src/main/res/layout/view_seek_bar.xml").readText(Charsets.UTF_8)
        assertTrue(seekXml.contains("android:layout_height=\"48dp\""))
        assertTrue(seekXml.contains("app:thumbRadius=\"4dp\""))

        val propXml = File(repoRoot, "android/app/src/main/res/layout/item_song_property.xml").readText(Charsets.UTF_8)
        assertTrue(propXml.contains("android:minHeight=\"48dp\""))
        assertTrue(propXml.contains("android:contentDescription="))

        val toolbarPlaybackXml = File(repoRoot, "android/app/src/main/res/menu/toolbar_playback.xml").readText(Charsets.UTF_8)
        assertTrue(toolbarPlaybackXml.contains("android:title=\"@string/lbl_more\""))
        for (dir in listOf("layout-h520dp", "layout-h360dp")) {
            val panelXml = File(repoRoot, "android/app/src/main/res/$dir/fragment_playback_panel.xml").readText(Charsets.UTF_8)
            assertTrue(panelXml.contains("android:contentDescription=\"@string/lbl_love_track\""))
            assertTrue(panelXml.contains("android:contentDescription=\"@string/desc_toggle_vinyl_mode\""))
        }

        val barXml = File(repoRoot, "android/app/src/main/res/layout/fragment_playback_bar.xml").readText(Charsets.UTF_8)
        assertTrue(barXml.contains("android:contentDescription=\"@string/desc_skip_next\""))

        val locXml = File(repoRoot, "android/app/src/main/res/layout/dialog_music_locations.xml").readText(Charsets.UTF_8)
        assertTrue(locXml.contains("android:importantForAccessibility=\"no\""))

        val errXml = File(repoRoot, "android/app/src/main/res/layout/dialog_error_details.xml").readText(Charsets.UTF_8)
        assertTrue(errXml.contains("android:contentDescription=\"@android:string/copy\""))

        val clockKt = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/clock/DeskClockDialog.kt").readText(Charsets.UTF_8)
        assertTrue(clockKt.contains("0xFF828894"))
        assertFalse(clockKt.contains("0xFF5A606B"))

        val classicalKt = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/classical/ClassicalHierarchyFragment.kt").readText(Charsets.UTF_8)
        assertTrue(classicalKt.contains("OnBackPressedCallback"))
        assertTrue(classicalKt.contains("verticalScroll(rememberScrollState())"))
        assertTrue(classicalKt.contains("desc_classical_jump_hint"))

        val seekKt = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/StyledSeekBar.kt").readText(Charsets.UTF_8)
        assertTrue(seekKt.contains("setLabelFormatter"))
        assertTrue(seekKt.contains("ViewCompat.setStateDescription"))

        val barKt = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackBarFragment.kt").readText(Charsets.UTF_8)
        assertTrue(barKt.contains("R.string.desc_pause"))
        val panelKt = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt").readText(Charsets.UTF_8)
        assertTrue(panelKt.contains("R.string.desc_pause"))
    }

    @Test
    fun stage3_rectilinearTheme_DynamicAccent_AndI18nParityHold() {
        val darkContrast = ZuneColorMath.contrastRatio(ZuneColorMath.DEFAULT_DARK_MAGENTA, ZuneColorMath.BLACK_SURFACE)
        val whiteOnDarkContrast = ZuneColorMath.contrastRatio(0xFFFFFFFF.toInt(), ZuneColorMath.DEFAULT_DARK_MAGENTA)
        assertTrue("DEFAULT_DARK_MAGENTA on black must pass AA (got $darkContrast)", darkContrast >= 4.5)
        assertTrue("White on DEFAULT_DARK_MAGENTA must pass AA (got $whiteOnDarkContrast)", whiteOnDarkContrast >= 4.5)

        val repoRoot = findRepoRoot()
        val stylesUi = File(repoRoot, "android/app/src/main/res/values/styles_ui.xml").readText(Charsets.UTF_8)
        assertTrue(stylesUi.contains("ShapeAppearance.Tonewise.Zero"))
        assertTrue(stylesUi.contains("ThemeOverlay.Tonewise.Rectilinear"))

        val mainActivity = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainActivity.kt").readText(Charsets.UTF_8)
        assertTrue(mainActivity.contains("ThemeOverlay_Tonewise_Rectilinear"))

        for (rel in listOf(
            "android/app/src/main/java/com/shawnshi/tonewise/playback/dsp/DspControlDialog.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/playback/audio/SignalPathDialog.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/detail/WorkRecordingsDialog.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/detail/BookletPdfDialog.kt",
        )) {
            val kt = File(repoRoot, rel).readText(Charsets.UTF_8)
            assertFalse("$rel must not hardcode RoundedCornerShape(12.dp)", kt.contains("RoundedCornerShape(12.dp)"))
            assertFalse("$rel must not hardcode RoundedCornerShape(14.dp)", kt.contains("RoundedCornerShape(14.dp)"))
            assertTrue("$rel must bind roundMode & dynamicAccentArgb", kt.contains("dynamicAccentArgb ="))
        }

        val docFactory = javax.xml.parsers.DocumentBuilderFactory.newInstance()
        fun parseNames(relPath: String): Set<String> {
            val doc = docFactory.newDocumentBuilder().parse(File(repoRoot, relPath))
            val out = LinkedHashSet<String>()
            val nodes = doc.documentElement.childNodes
            for (i in 0 until nodes.length) {
                val n = nodes.item(i)
                if (n is org.w3c.dom.Element && n.hasAttribute("name")) {
                    out.add(n.getAttribute("name"))
                }
            }
            return out
        }

        val baseKeys = parseNames("android/app/src/main/res/values/strings.xml")
        val cnKeys = parseNames("android/app/src/main/res/values-zh-rCN/strings.xml")
        val twKeys = parseNames("android/app/src/main/res/values-zh-rTW/strings.xml")
        assertTrue("Missing zh-rCN keys: ${baseKeys - cnKeys}", (baseKeys - cnKeys).isEmpty())
        assertTrue("Missing zh-rTW keys: ${baseKeys - twKeys}", (baseKeys - twKeys).isEmpty())
    }

    @Test
    fun stage4_performancePagerLimit_QuickplayCache_MosaicPause_AndReducedMotionHold() {
        val repoRoot = findRepoRoot()

        val homeFrag = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/HomeFragment.kt").readText(Charsets.UTF_8)
        assertTrue(homeFrag.contains("offscreenPageLimit = 1"))
        assertTrue(homeFrag.contains("ValueAnimator.areAnimatorsEnabled()"))

        val homeVm = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/HomeViewModel.kt").readText(Charsets.UTF_8)
        assertTrue(homeVm.contains("val quickplaySections: StateFlow<QuickplaySections>"))
        assertTrue(homeVm.contains("KEY_QUICKPLAY_SECTIONS_SNAPSHOT"))
        assertTrue(homeVm.contains("delay(180L)"))

        val quickplayFrag = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt").readText(Charsets.UTF_8)
        assertTrue(quickplayFrag.contains("homeModel.quickplaySections"))

        val mosaicView = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/ZuneMosaicBackdropView.kt").readText(Charsets.UTF_8)
        assertTrue(mosaicView.contains("setPlaybackSheetExpanded"))
        assertTrue(mosaicView.contains("!isSheetExpanded"))

        val playbackVm = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackViewModel.kt").readText(Charsets.UTF_8)
        assertTrue(playbackVm.contains("isPlaybackSheetExpanded"))

        val mainFrag = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainFragment.kt").readText(Charsets.UTF_8)
        assertTrue(mainFrag.contains("setPlaybackSheetExpanded"))

        val panelFrag = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt").readText(Charsets.UTF_8)
        assertTrue(panelFrag.contains("isPlaybackSheetExpanded"))

        val wavySlider = File(repoRoot, "android/app/src/main/java/com/google/android/material/slider/WavySlider.kt").readText(Charsets.UTF_8)
        assertTrue(wavySlider.contains("ValueAnimator.areAnimatorsEnabled()"))
    }

    @Test
    fun zunePanoramaHeader_AndDefaultRelaySlotsPresetsHold() {
        val defaults = SessionSlotStore.withDefaultPresets(emptyList())
        assertEquals(listOf(1, 2, 3, 4, 5), defaults.map { it.slotIndex })
        assertEquals(
            listOf("Focus", "Coding", "Relax", "Energy", "Classical"),
            defaults.map { it.name },
        )
        assertTrue(defaults.all { it.updatedAtMs == 0L })
        assertTrue(defaults.none { SessionSlotStore.isSlotPopulated(it) })

        val customSlot2 =
            SessionSlotItem(
                slotIndex = 2,
                name = "Deep Code",
                sceneId = "coding",
                updatedAtMs = 1763251200000L,
                queueTrackUids = listOf("uid_a", "uid_b"),
                currentIndex = 1,
                positionMs = 42_000L,
            )
        val merged = SessionSlotStore.withDefaultPresets(listOf(customSlot2))
        assertEquals(5, merged.size)
        assertEquals("Focus", merged[0].name)
        assertEquals("Deep Code", merged[1].name)
        assertTrue(SessionSlotStore.isSlotPopulated(merged[1]))
        assertEquals("Classical", merged[4].name)
        assertFalse(SessionSlotStore.isSlotPopulated(merged[4]))

        val repoRoot = findRepoRoot()
        val headerSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/ZunePanoramaHeaderView.kt")
                .readText(Charsets.UTF_8)
        assertTrue(headerSrc.contains("maxLines = 1"))
        assertTrue(headerSrc.contains("isSingleLine = true"))
        assertTrue(headerSrc.contains("override fun onMeasure"))
        assertTrue(headerSrc.contains("MeasureSpec.UNSPECIFIED"))
        assertTrue(headerSrc.contains("maxScroll = (strip.measuredWidth - width).coerceAtLeast(0)"))
    }

    @Test
    fun nowPlaying_NonClassicalThreeLines_and_SingleRowSeekBarHold() {
        val repoRoot = findRepoRoot()

        val seekXml =
            File(repoRoot, "android/app/src/main/res/layout/view_seek_bar.xml")
                .readText(Charsets.UTF_8)
        assertTrue(seekXml.contains("<LinearLayout"))
        assertTrue(seekXml.contains("android:orientation=\"horizontal\""))
        assertTrue(seekXml.contains("android:layout_weight=\"1\""))
        assertTrue(seekXml.contains("android:layout_height=\"48dp\""))
        assertTrue(seekXml.contains("app:thumbRadius=\"4dp\""))

        val h360Xml =
            File(repoRoot, "android/app/src/main/res/layout-h360dp/fragment_playback_panel.xml")
                .readText(Charsets.UTF_8)
        val seekIdx = h360Xml.indexOf("android:id=\"@+id/playback_seek_bar\"")
        assertTrue(seekIdx > 0)
        val seekBlock = h360Xml.substring(seekIdx, (seekIdx + 360).coerceAtMost(h360Xml.length))
        assertTrue(seekBlock.contains("app:layout_constraintEnd_toEndOf=\"parent\""))

        val panelSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(panelSrc.contains("val albumYearLine = listOfNotNull(albumPart, yearPart).joinToString(\" · \")"))
        assertTrue(panelSrc.contains("if (albumYearLine.isNotEmpty()) View.VISIBLE else View.INVISIBLE"))
    }

    @Test
    fun playbackLove_MovedToUtilityBarBelowControls_WithFullWidthInfoAcrossAllLayouts() {
        val repoRoot = findRepoRoot()
        val panelVariants =
            listOf(
                "android/app/src/main/res/layout/fragment_playback_panel.xml",
                "android/app/src/main/res/layout-h360dp/fragment_playback_panel.xml",
                "android/app/src/main/res/layout-h520dp/fragment_playback_panel.xml",
            )
        for (rel in panelVariants) {
            val xml = File(repoRoot, rel).readText(Charsets.UTF_8)
            assertTrue("$rel must contain playback_utility_bar", xml.contains("android:id=\"@+id/playback_utility_bar\""))
            assertTrue("$rel must contain playback_love", xml.contains("android:id=\"@+id/playback_love\""))
            assertTrue("$rel must contain lbl_love_track", xml.contains("android:contentDescription=\"@string/lbl_love_track\""))
            assertFalse(
                "$rel must not constrain playback_info_container to playback_love",
                xml.contains("app:layout_constraintEnd_toStartOf=\"@+id/playback_love\""),
            )
            assertFalse(
                "$rel must not overlay playback_stage_toggle with #66000000 on cover",
                xml.contains("app:backgroundTint=\"#66000000\""),
            )
        }
    }

    @Test
    fun androidP0ThroughP3_Contrast_Labels_ClassicalParity_ShuffleLock_AndEcosystemGuardsHold() {
        val ink = ZuneColorMath.clampAccentInkForTheme(0xFFFF1E7A.toInt(), isDarkSurface = true)
        val elevatedContrast = ZuneColorMath.contrastRatio(ink, ZuneColorMath.ELEVATED_DARK_SURFACE)
        assertTrue("Dark accent ink contrast on #1C1C1C >= 4.5 (was $elevatedContrast)", elevatedContrast >= 4.5)

        val focusKeys =
            listOf("focus", "coding", "instrumental", "low", "very slow", "calm_relaxed", "energy_asc", "unknown")
        for (k in focusKeys) {
            assertNotNull("Missing FocusFilterLabels mapping for $k", FocusFilterLabels.labelResForKey(k))
        }

        assertEquals(42, ClassicalMetadataEngine.parseRomanNumeral("XLII"))
        assertEquals(99, ClassicalMetadataEngine.parseRomanNumeral("XCIX"))
        assertNull(ClassicalMetadataEngine.parseRomanNumeral("XXXX"))
        assertEquals("XCIX", ClassicalMetadataEngine.formatRomanNumeral(99))
        assertEquals("Vaughan Williams", ClassicalMetadataEngine.shortSurname("Ralph Vaughan Williams"))
        assertEquals("de Falla", ClassicalMetadataEngine.shortSurname("Manuel de Falla"))
        assertEquals("谭盾", ClassicalMetadataEngine.shortSurname("谭盾"))
        assertEquals("陈其钢", ClassicalMetadataEngine.shortSurname("陈 其钢"))
        assertEquals("Beethoven", ClassicalMetadataEngine.shortSurname("Ludwig van Beethoven"))

        val shuffleLock = ClassicalSessionShuffleLock()
        assertFalse(
            shuffleLock.resolveForNewPlayback(
                currentShuffleEnabled = true,
                commandShuffled = false,
                suppressGlobalShuffle = true,
                restoreGlobalShuffleOnUnlock = false,
            )
        )
        assertTrue(shuffleLock.isLocked)
        assertTrue(
            shuffleLock.resolveForNewPlayback(
                currentShuffleEnabled = false,
                commandShuffled = false,
                suppressGlobalShuffle = false,
                restoreGlobalShuffleOnUnlock = true,
            )
        )
        assertFalse(shuffleLock.isLocked)

        assertFalse(
            shuffleLock.resolveForNewPlayback(
                currentShuffleEnabled = true,
                commandShuffled = false,
                suppressGlobalShuffle = true,
                restoreGlobalShuffleOnUnlock = false,
            )
        )
        assertFalse(
            shuffleLock.resolveForNewPlayback(
                currentShuffleEnabled = false,
                commandShuffled = false,
                suppressGlobalShuffle = false,
                restoreGlobalShuffleOnUnlock = false,
            )
        )

        val repoRoot = findRepoRoot()
        val mediaSessionSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/service/MediaSessionHolder.kt")
                .readText(Charsets.UTF_8)
        val widgetSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/widgets/WidgetProvider.kt")
                .readText(Charsets.UTF_8)
        val widgetDefaultXml =
            File(repoRoot, "android/app/src/main/res/layout/widget_default.xml")
                .readText(Charsets.UTF_8)
        val manifestXml =
            File(repoRoot, "android/app/src/main/AndroidManifest.xml")
                .readText(Charsets.UTF_8)
        val browserSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/music/service/MusicBrowser.kt")
                .readText(Charsets.UTF_8)
        val sliderSrc =
            File(repoRoot, "android/app/src/main/java/com/google/android/material/slider/WavySlider.kt")
                .readText(Charsets.UTF_8)

        assertTrue(mediaSessionSrc.contains("ic_tonewise_24"))
        assertTrue(mediaSessionSrc.contains("formatClassicalNowPlaying"))
        assertTrue(widgetSrc.contains("formatClassicalNowPlaying"))
        assertTrue(widgetSrc.contains("private fun useRoundedRemoteViews(uiSettings: UISettings) = uiSettings.roundMode"))
        assertTrue(widgetDefaultXml.contains("ic_tonewise_24"))
        assertTrue(manifestXml.contains("ic_tonewise_24"))
        assertTrue(browserSrc.contains("TabNode.Quickplay"))
        assertTrue(browserSrc.contains("MusicType.SCENES"))
        assertTrue(sliderSrc.contains("setSystemGestureExclusionRects"))
        assertTrue(sliderSrc.contains("0.25×"))

        val queueBehaviorSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/queue/QueueBottomSheetBehavior.kt")
                .readText(Charsets.UTF_8)
        assertTrue(queueBehaviorSrc.contains("isHideable = true"))
        assertTrue(queueBehaviorSrc.contains("skipCollapsed = true"))
        assertTrue(queueBehaviorSrc.contains("peekHeight = 0"))

        val mainFragmentSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(mainFragmentSrc.contains("binding.queueSheet.isInvisible = false"))
        assertTrue(mainFragmentSrc.contains("addBottomSheetCallback("))
        assertTrue(mainFragmentSrc.contains("postInvalidateOnAnimation()"))

        val syncDialogSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/ScenesAndSyncDialog.kt")
                .readText(Charsets.UTF_8)
        assertFalse(syncDialogSrc.contains("lbl_handoff_slots"))
        assertFalse(syncDialogSrc.contains("lbl_save_slot_1"))

        val quickplaySrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/quickplay/QuickplayFragment.kt")
                .readText(Charsets.UTF_8)
        assertTrue(quickplaySrc.contains("presetScenes"))
        assertTrue(quickplaySrc.contains("generateAutoDjPlaylist"))
        assertTrue(quickplaySrc.contains("ensurePresetRelaySlotsSeeded()"))

        val lanSyncSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/LanSyncRepository.kt")
                .readText(Charsets.UTF_8)
        assertTrue(lanSyncSrc.contains("fun ensurePresetRelaySlotsSeeded()"))

        val playbackMenuXml =
            File(repoRoot, "android/app/src/main/res/menu/toolbar_playback.xml")
                .readText(Charsets.UTF_8)
        val playbackPanelXml =
            File(repoRoot, "android/app/src/main/res/layout/fragment_playback_panel.xml")
                .readText(Charsets.UTF_8)
        assertFalse(playbackMenuXml.contains("action_open_equalizer"))
        assertTrue(playbackPanelXml.contains("playback_action_dsp"))

        val lastFmSrc =
            File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/sync/LastFmRepository.kt")
                .readText(Charsets.UTF_8)
        assertTrue(lastFmSrc.contains("fun updateScrobblePreferences("))
        assertTrue(lastFmSrc.contains("JSONObject(postForm(LASTFM_API_URL, body))"))
        assertNull(
            LastFmRepository.validateCredentialsFormat(
                "0123456789abcdef0123456789abcdef",
                "fedcba9876543210fedcba9876543210",
            )
        )
        assertNotNull(
            LastFmRepository.validateCredentialsFormat(
                "0123456789abcdef0123456789abcdef",
                "0123456789abcdef0123456789abcdef",
            )
        )
        assertNotNull(
            LastFmRepository.validateCredentialsFormat(
                "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz",
                "fedcba9876543210fedcba9876543210",
            )
        )
    }

    @Test
    fun vinylMaterialStyles_pearlColorMath_diffractionBounds_andSettingsWiringHold() {
        // Style cycling & fallback behavior
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.CLASSIC_BLACK, com.shawnshi.tonewise.playback.ui.VinylStyle.fromIntCode(0))
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.COVER_PEARL, com.shawnshi.tonewise.playback.ui.VinylStyle.fromIntCode(1))
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.GROOVE_DIFFRACTION, com.shawnshi.tonewise.playback.ui.VinylStyle.fromIntCode(2))
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.CLASSIC_BLACK, com.shawnshi.tonewise.playback.ui.VinylStyle.fromIntCode(-1))
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.CLASSIC_BLACK, com.shawnshi.tonewise.playback.ui.VinylStyle.fromIntCode(99))
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.COVER_PEARL, com.shawnshi.tonewise.playback.ui.VinylStyle.CLASSIC_BLACK.next())
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.GROOVE_DIFFRACTION, com.shawnshi.tonewise.playback.ui.VinylStyle.COVER_PEARL.next())
        assertEquals(com.shawnshi.tonewise.playback.ui.VinylStyle.CLASSIC_BLACK, com.shawnshi.tonewise.playback.ui.VinylStyle.GROOVE_DIFFRACTION.next())

        // Saturated neon seeds must clamp to soft low-saturation nacre; light mode rim darker than body
        val neonSeeds = intArrayOf(0xFFFF00FF.toInt(), 0xFF00FF00.toInt(), 0xFFFF1A00.toInt())
        for (seed in neonSeeds) {
            for (dark in listOf(false, true)) {
                val p = com.shawnshi.tonewise.playback.ui.VinylMaterialMath.derivePearlPalette(seed, dark)
                assertEquals(4, p.bodyStops.size)
                for (stop in p.bodyStops) {
                    val s = ZuneColorMath.rgbToHsl(stop)[1]
                    assertTrue("Pearl stop saturation $s must stay <= 0.43", s <= 0.43f)
                }
                if (!dark) {
                    assertTrue(
                        "Light surface outer rim must be darker than inner pearl",
                        ZuneColorMath.relativeLuminance(p.outerRimArgb) < ZuneColorMath.relativeLuminance(p.bodyStops[0]),
                    )
                }
            }
        }

        // Null / monochrome seeds produce warm champagne pearl rather than flat gray
        for (mono in listOf(null, 0xFF808080.toInt())) {
            val p = com.shawnshi.tonewise.playback.ui.VinylMaterialMath.derivePearlPalette(mono, isDarkSurface = false)
            val hsl = ZuneColorMath.rgbToHsl(p.bodyStops[1])
            assertTrue("Fallback hue ${hsl[0]} should stay warm (20..55)", hsl[0] in 20f..55f)
            assertTrue("Fallback sat ${hsl[1]} should stay pearlescent (0.10..0.35)", hsl[1] in 0.10f..0.35f)
        }

        // Diffraction spectrum strictly confined to dual narrow lobes with restrained alpha
        val stops = com.shawnshi.tonewise.playback.ui.VinylMaterialMath.diffractionSpectrumStops()
        val positions = com.shawnshi.tonewise.playback.ui.VinylMaterialMath.diffractionSpectrumPositions()
        assertEquals(stops.size, positions.size)
        for (i in 1 until positions.size) {
            assertTrue("Diffraction positions must be monotonic", positions[i] >= positions[i - 1])
        }
        assertEquals(0f, positions.first(), 1e-6f)
        assertEquals(1f, positions.last(), 1e-6f)
        for (stop in stops) {
            val alpha = (stop ushr 24) and 0xFF
            assertTrue("Diffraction alpha $alpha must remain <= 96", alpha <= 96)
        }

        val repoRoot = findRepoRoot()
        val uiSettingsSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/UISettings.kt").readText(Charsets.UTF_8)
        assertTrue(uiSettingsSrc.contains("var playbackVinylStyle: VinylStyle"))
        assertTrue(uiSettingsSrc.contains("fun onVinylStyleChanged()"))

        val prefUiXml = File(repoRoot, "android/app/src/main/res/xml/preferences_ui.xml").readText(Charsets.UTF_8)
        assertTrue(prefUiXml.contains("set_key_playback_vinyl_style"))

        val turntableSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/ui/VinylTurntableView.kt").readText(Charsets.UTF_8)
        assertTrue(turntableSrc.contains("VinylStyle.COVER_PEARL"))
        assertTrue(turntableSrc.contains("VinylStyle.GROOVE_DIFFRACTION"))
        assertTrue(turntableSrc.contains("fun setCoverSeedColor("))
        assertTrue(turntableSrc.contains("var onLongPress:"))

        val panelSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt").readText(Charsets.UTF_8)
        assertTrue(panelSrc.contains("onLongPress = { cycleVinylStyle() }"))
        assertTrue(panelSrc.contains("uiSettings.playbackVinylStyle != VinylStyle.COVER_PEARL"))
    }

    @Test
    fun wave1ZuneMetro2UxUpgradeContractsHold() {
        // Quantized selectVibrantSeed resists small bright outlier pixels when dominant chromatic cluster exists
        val terracotta = 0xFFC25A32.toInt()
        val neonGreenSticker = 0xFF00FF44.toInt()
        val samples = IntArray(40) { idx -> if (idx < 38) terracotta else neonGreenSticker }
        assertEquals(terracotta, ZuneColorMath.selectVibrantSeed(samples))

        // Single-pixel vibrant selection and neutral arrays retain expected compatibility
        assertEquals(
            0xFFE11D74.toInt(),
            ZuneColorMath.selectVibrantSeed(intArrayOf(0xFFFFFFFF.toInt(), 0xFF000000.toInt(), 0xFF808080.toInt(), 0xFFE11D74.toInt(), 0xFFD0D0D0.toInt())),
        )
        assertEquals(null, ZuneColorMath.selectVibrantSeed(intArrayOf(0xFFFFFFFF.toInt(), 0xFF000000.toInt(), 0xFF808080.toInt())))

        val repoRoot = findRepoRoot()
        val themeSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/TonewiseComposeTheme.kt").readText(Charsets.UTF_8)
        assertTrue(themeSrc.contains("TonewiseDisplayFontFamily"))
        assertTrue(themeSrc.contains("forceDark: Boolean = false"))

        val signalRectFile = File(repoRoot, "android/app/src/main/res/drawable/bg_signal_rect.xml")
        assertTrue(signalRectFile.exists())
        assertTrue(signalRectFile.readText(Charsets.UTF_8).contains("<ripple"))

        val dspSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/dsp/DspControlDialog.kt").readText(Charsets.UTF_8)
        assertTrue(dspSrc.contains("lbl_dsp_tab_peq"))
        assertTrue(dspSrc.contains("isFaderDragging"))
        assertTrue(dspSrc.contains("HapticFeedbackType.TextHandleMove"))

        val autoDjSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/autodj/AutoDjHubFragment.kt").readText(Charsets.UTF_8)
        assertTrue(autoDjSrc.contains("lbl_focus_hint"))
        assertFalse(autoDjSrc.contains("RectangleShape"))

        val mainSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/MainFragment.kt").readText(Charsets.UTF_8)
        assertTrue(mainSrc.contains("pendingOpenQueueAfterPlaybackExpand"))
    }

    @Test
    fun wave2ZuneMetro2SecondarySurfacesAndHapticsContractsHold() {
        val repoRoot = findRepoRoot()

        val searchXml = File(repoRoot, "android/app/src/main/res/layout/fragment_search.xml").readText(Charsets.UTF_8)
        assertTrue(searchXml.contains("@string/lbl_search_empty_title"))
        assertTrue(searchXml.contains("@string/lbl_search_clear"))
        assertFalse(searchXml.contains("未找到匹配的音乐"))
        assertFalse(searchXml.contains("清空搜索"))

        val songItemXml = File(repoRoot, "android/app/src/main/res/layout/item_song.xml").readText(Charsets.UTF_8)
        assertTrue(songItemXml.contains("fontFeatureSettings=\"tnum\""))
        assertFalse(songItemXml.contains("android:alpha=\"0.8\""))

        val dragSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/queue/QueueDragCallback.kt").readText(Charsets.UTF_8)
        assertTrue(dragSrc.contains("HapticFeedbackConstants.CLOCK_TICK"))
        assertTrue(dragSrc.contains("HapticFeedbackConstants.CONFIRM"))

        val drawerSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/ZuneAppBarDrawerSheet.kt").readText(Charsets.UTF_8)
        assertTrue(drawerSrc.contains("LocalTonewiseAccentInk"))
        assertTrue(drawerSrc.contains("painterResource("))

        for (relPath in listOf(
            "android/app/src/main/java/com/shawnshi/tonewise/detail/WorkRecordingsDialog.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/detail/BookletPdfDialog.kt",
            "android/app/src/main/java/com/shawnshi/tonewise/home/focus/FocusFilterDialog.kt",
        )) {
            val src = File(repoRoot, relPath).readText(Charsets.UTF_8)
            assertTrue("$relPath must use MaterialTheme.shapes.small on action buttons", src.contains("shape = MaterialTheme.shapes.small"))
        }
    }

    @Test
    fun wave3Metro25EleganceContractsHold() {
        val repoRoot = findRepoRoot()

        val themesBlack = File(repoRoot, "android/app/src/main/res/values/themes_black.xml").readText(Charsets.UTF_8)
        val blackStyleCount = Regex("""<style name="Theme\.Auxio\.[^"]*Black"""").findAll(themesBlack).count()
        val bgItemCount = Regex("""<item name="android:colorBackground">""").findAll(themesBlack).count()
        assertEquals("Every .Black theme must define true black android:colorBackground", blackStyleCount, bgItemCount)

        val composeTheme = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/ui/TonewiseComposeTheme.kt").readText(Charsets.UTF_8)
        assertTrue(composeTheme.contains("primaryContainer = Color(derivedPrimaryContainer)"))
        assertTrue(composeTheme.contains("secondaryContainer = Color(derivedSecondaryContainer)"))

        val classicalSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/home/classical/ClassicalHierarchyFragment.kt").readText(Charsets.UTF_8)
        assertTrue(classicalSrc.contains("Modifier.weight(1f).horizontalScroll("))
        assertTrue(classicalSrc.contains("TonewiseDisplayFontFamily"))

        val panelSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/PlaybackPanelFragment.kt").readText(Charsets.UTF_8)
        assertTrue(panelSrc.contains("applyStageVisualMode(animate = false)"))
        assertTrue(panelSrc.contains("bg_status_badge_pill"))

        val dspSrc = File(repoRoot, "android/app/src/main/java/com/shawnshi/tonewise/playback/dsp/DspControlDialog.kt").readText(Charsets.UTF_8)
        assertTrue(dspSrc.contains("hostView.parent?.requestDisallowInterceptTouchEvent(true)"))
    }
}
