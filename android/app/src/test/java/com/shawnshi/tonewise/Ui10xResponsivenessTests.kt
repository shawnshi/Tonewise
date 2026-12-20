package com.shawnshi.tonewise

import com.shawnshi.tonewise.detail.MusicBioRepositoryImpl
import com.shawnshi.tonewise.detail.list.DiscHeader
import com.shawnshi.tonewise.music.ClassicalMetadataEngine
import com.shawnshi.tonewise.playback.state.DeferredPlayback
import com.shawnshi.tonewise.playback.state.PlaybackCommand
import com.shawnshi.tonewise.playback.state.PlaybackStateHolder
import com.shawnshi.tonewise.playback.state.Progression
import com.shawnshi.tonewise.playback.state.RawQueue
import com.shawnshi.tonewise.playback.state.RepeatMode
import com.shawnshi.tonewise.playback.state.StateAck
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.PersonRole
import org.oxycblt.musikr.Song
import org.oxycblt.musikr.tag.Disc

class Ui10xResponsivenessTests {

    @Test
    fun classicalMetadataEngine_shortSurname_handlesAsciiCompoundCommaAndCjk() {
        assertEquals("Beethoven", ClassicalMetadataEngine.shortSurname("Ludwig van Beethoven"))
        assertEquals("Beethoven", ClassicalMetadataEngine.shortSurname("Beethoven, Ludwig van"))
        assertEquals("de Falla", ClassicalMetadataEngine.shortSurname("Manuel de Falla"))
        assertEquals("Vaughan Williams", ClassicalMetadataEngine.shortSurname("Ralph Vaughan Williams"))
        assertEquals("贝多芬", ClassicalMetadataEngine.shortSurname("贝多芬"))
        assertEquals("", ClassicalMetadataEngine.shortSurname("   "))
    }

    @Test
    fun discHeader_dataClassEquality_matchesDiscNumberAndName() {
        val a = DiscHeader(Disc(number = 1, name = "CD1"))
        val b = DiscHeader(Disc(number = 1, name = "CD1"))
        val c = DiscHeader(Disc(number = 2, name = "CD2"))
        assertEquals(a, b)
        assertNotEquals(a, c)
    }

    @Test
    fun playbackStateHolder_resolveCurrentHeapIndex_isOverridableWithoutFullResolveQueue() {
        var resolveQueueCalls = 0
        var resolveIndexCalls = 0
        val holder =
            object : PlaybackStateHolder {
                override val progression: Progression
                    get() = throw UnsupportedOperationException("Not used in index test")
                override val repeatMode: RepeatMode = RepeatMode.NONE
                override val parent: MusicParent? = null
                override val audioSessionId: Int = 0

                override fun resolveCurrentHeapIndex(): Int {
                    resolveIndexCalls++
                    return 3
                }

                override fun resolveQueue(): RawQueue {
                    resolveQueueCalls++
                    return RawQueue(emptyList(), emptyList(), 3)
                }

                override fun newPlayback(command: PlaybackCommand) {}
                override fun playing(playing: Boolean) {}
                override fun seekTo(positionMs: Long) {}
                override fun repeatMode(repeatMode: RepeatMode) {}
                override fun next() {}
                override fun prev() {}
                override fun goto(index: Int) {}
                override fun playNext(songs: List<Song>, ack: StateAck.PlayNext) {}
                override fun addToQueue(songs: List<Song>, ack: StateAck.AddToQueue) {}
                override fun move(from: Int, to: Int, ack: StateAck.Move) {}
                override fun remove(at: Int, ack: StateAck.Remove) {}
                override fun shuffled(shuffled: Boolean) {}
                override fun handleDeferred(action: DeferredPlayback): Boolean = false
                override fun applySavedState(
                    parent: MusicParent?,
                    rawQueue: RawQueue,
                    positionMs: Long,
                    repeatMode: RepeatMode,
                    ack: StateAck.NewPlayback?,
                ) {}
                override fun endSession() {}
                override fun reset(ack: StateAck.NewPlayback) {}
            }

        assertEquals(3, holder.resolveCurrentHeapIndex())
        assertTrue(resolveIndexCalls == 1)
        assertEquals(0, resolveQueueCalls)
    }

    @Test
    fun musicBioRepository_lazyCuratedBios_resolveKnownComposers() {
        val bach =
            MusicBioRepositoryImpl.findCuratedPersonBio(
                name = "Johann Sebastian Bach",
                role = PersonRole.COMPOSER,
                isZh = false,
            )
        val beethoven =
            MusicBioRepositoryImpl.findCuratedPersonBio(
                name = "Ludwig van Beethoven",
                role = PersonRole.COMPOSER,
                isZh = true,
            )
        assertTrue(!bach.isNullOrBlank())
        assertTrue(!beethoven.isNullOrBlank())
    }
}
