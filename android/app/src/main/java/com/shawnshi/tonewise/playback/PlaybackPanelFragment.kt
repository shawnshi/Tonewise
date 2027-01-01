/*
 * Copyright (c) 2021 Auxio Project
 * PlaybackPanelFragment.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.playback

import android.animation.ValueAnimator
import android.annotation.SuppressLint
import android.content.ActivityNotFoundException
import android.content.Intent
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Rect
import android.graphics.Typeface
import android.os.Build
import android.os.Bundle
import android.text.TextUtils
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.MenuItem
import android.view.TouchDelegate
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.widget.Toolbar
import androidx.core.content.res.ResourcesCompat
import androidx.core.view.isVisible
import androidx.core.view.updatePadding
import androidx.dynamicanimation.animation.SpringForce
import androidx.fragment.app.activityViewModels
import androidx.fragment.app.viewModels
import androidx.lifecycle.lifecycleScope
import coil3.ImageLoader
import coil3.request.ImageRequest
import coil3.request.SuccessResult
import coil3.request.allowHardware
import coil3.toBitmap
import com.google.android.material.R as MaterialR
import com.google.android.material.color.MaterialColors
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import kotlin.math.abs
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.databinding.FragmentPlaybackPanelBinding
import com.shawnshi.tonewise.detail.BookletPdfDialog
import com.shawnshi.tonewise.detail.DetailViewModel
import com.shawnshi.tonewise.detail.WorkRecordingsDialog
import com.shawnshi.tonewise.list.ListViewModel
import com.shawnshi.tonewise.music.ClassicalMetadataEngine
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.WorkRecording
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.music.resolveNames
import com.shawnshi.tonewise.playback.audio.SignalPathDialog
import com.shawnshi.tonewise.playback.audio.SignalPathState
import com.shawnshi.tonewise.playback.audio.airplay.AirPlayPickerDialog
import com.shawnshi.tonewise.playback.dsp.DspControlDialog
import com.shawnshi.tonewise.playback.persist.PlayCountRepository
import com.shawnshi.tonewise.playback.queue.QueueViewModel
import com.shawnshi.tonewise.playback.sleep.SleepTimerMode
import com.shawnshi.tonewise.playback.sleep.SleepTimerState
import com.shawnshi.tonewise.playback.state.RepeatMode
import com.shawnshi.tonewise.playback.ui.StyledSeekBar
import com.shawnshi.tonewise.playback.ui.VinylStyle
import com.shawnshi.tonewise.playback.ui.clock.DeskClockDialog
import com.shawnshi.tonewise.playback.ui.stepper.Direction
import com.shawnshi.tonewise.playback.ui.stepper.StepperOverlay
import com.shawnshi.tonewise.playback.ui.swiper.CarouselTransformer
import com.shawnshi.tonewise.playback.ui.swiper.CoverPagerAdapter
import com.shawnshi.tonewise.playback.ui.swiper.UserAwarePagerCallback
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.ui.ViewBindingFragment
import com.shawnshi.tonewise.ui.ZuneColorMath
import com.shawnshi.tonewise.util.collectImmediately
import com.shawnshi.tonewise.util.dampen
import com.shawnshi.tonewise.util.isNight
import com.shawnshi.tonewise.util.recycler
import com.shawnshi.tonewise.util.smoothScrollByPageTo
import com.shawnshi.tonewise.util.systemBarInsetsCompat
import org.oxycblt.musikr.MusicParent
import org.oxycblt.musikr.Song
import timber.log.Timber as L

/**
 * A [ViewBindingFragment] more information about the currently playing song, alongside all
 * available controls.
 *
 * @author Alexander Capehart (OxygenCobalt)
 *
 * TODO: Improve flickering situation on play button
 */
@AndroidEntryPoint
class PlaybackPanelFragment :
    ViewBindingFragment<FragmentPlaybackPanelBinding>(),
    Toolbar.OnMenuItemClickListener,
    StyledSeekBar.Listener,
    StepperOverlay.Listener,
    UISettings.Listener {
    @Inject lateinit var musicRepository: MusicRepository
    @Inject lateinit var lanSyncRepository: LanSyncRepository
    @Inject lateinit var playCountRepository: PlayCountRepository
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    @Inject lateinit var imageLoader: ImageLoader
    private val coverPagerAdapter = CoverPagerAdapter(this)
    private val playbackModel: PlaybackViewModel by activityViewModels()
    private val detailModel: DetailViewModel by activityViewModels()
    private val listModel: ListViewModel by activityViewModels()
    private val queueModel: QueueViewModel by viewModels()
    private var equalizerLauncher: ActivityResultLauncher<Intent>? = null
    private var userAwarePagerCallback: UserAwarePagerCallback? = null
    private var accentSampleJob: Job? = null
    private var latestCoverSeedArgb: Int? = null
    private var defaultArtistTextColors: ColorStateList? = null
    private var pendingCreditTiers: List<String> = emptyList()
    private var creditLayoutListener: View.OnLayoutChangeListener? = null
    private var defaultPlayPauseBgTint: ColorStateList? = null
    private var defaultPlayPauseIconTint: ColorStateList? = null
    private var isCurrentSongClassical: Boolean = false
    private var isMovementTitleExpanded: Boolean = false
    private var lastBoundSongUid: String? = null
    private var currentWorkRecording: WorkRecording? = null
    private var currentMovementChips: List<NowPlayingMovementChip> = emptyList()
    private var lastParentTitle: String? = null
    private var lastSleepTimerState: SleepTimerState = SleepTimerState()
    private val interRegularTypeface: Typeface by lazy(LazyThreadSafetyMode.NONE) {
        ResourcesCompat.getFont(requireContext(), R.font.inter_regular) ?: Typeface.DEFAULT
    }
    private val interSemiboldTypeface: Typeface by lazy(LazyThreadSafetyMode.NONE) {
        ResourcesCompat.getFont(requireContext(), R.font.inter_semibold) ?: Typeface.DEFAULT_BOLD
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // AudioEffect expects you to use startActivityForResult with the panel intent. There is no
        // contract analogue for this intent, so the generic contract is used instead.
        equalizerLauncher =
            registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
                // Nothing to do
            }
    }

    override fun onCreateBinding(inflater: LayoutInflater) =
        FragmentPlaybackPanelBinding.inflate(inflater)

    override fun onBindingCreated(
        binding: FragmentPlaybackPanelBinding,
        savedInstanceState: Bundle?,
    ) {
        super.onBindingCreated(binding, savedInstanceState)

        // --- UI SETUP ---
        binding.root.setOnApplyWindowInsetsListener { view, insets ->
            val bars = insets.systemBarInsetsCompat
            view.updatePadding(bottom = bars.bottom)
            insets
        }

        binding.playbackToolbar.apply {
            setNavigationOnClickListener { playbackModel.openMain() }
            setOnMenuItemClickListener(this@PlaybackPanelFragment)
        }

        binding.playbackPager.apply {
            // intentional LTR override since thepager is a chronological element
            layoutDirection = View.LAYOUT_DIRECTION_LTR
            adapter = coverPagerAdapter
            userAwarePagerCallback =
                UserAwarePagerCallback(this) {
                        // Posting the queue goto command prevents the seekbar pos from desyncing
                        // from the song's duration, which creates a visual flicker in the seekbar.
                        post { queueModel.goto(it) }
                    }
                    .also { it.attach() }
            setPageTransformer(CarouselTransformer())
            recycler().apply {
                // Make it possible to collapse the bottom sheet from the ViewPager's touch area.
                isNestedScrollingEnabled = false
                // Visual effect consistency
                // TODO: Custom overscroll?
                overScrollMode = View.OVER_SCROLL_NEVER
            }
            // Make it easier to collapse the bottom sheet
            dampen()
            offscreenPageLimit = 1
        }

        binding.playbackComposer.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            val song = playbackModel.song.value ?: return@setOnClickListener
            if (isCurrentSongClassical) {
                val composer = ClassicalPlaybackActions.resolvePrimaryCredit(song.composers)
                if (composer != null) {
                    detailModel.showComposer(composer)
                } else {
                    detailModel.showAlbum(song)
                }
            } else {
                detailModel.showAlbum(song)
            }
        }
        defaultArtistTextColors = binding.playbackArtist.textColors
        binding.playbackSong.apply {
            isSelected = false
            setOnClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                handleLine1Click()
            }
        }
        binding.playbackArtist.apply {
            isSelected = false
            setOnClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                handleLine2Click()
            }
        }
        binding.playbackAlbum.apply {
            isSelected = false
            setOnClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                navigateToCurrentAlbum()
            }
        }
        binding.playbackMeta.apply {
            isSelected = false
            setOnClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                handleLine3Click()
            }
            val listener =
                View.OnLayoutChangeListener { _, left, _, right, _, _, _, _, _ ->
                    if (pendingCreditTiers.isNotEmpty() && right - left > 0) {
                        text = selectFittingCreditTier(this, pendingCreditTiers, right - left)
                    }
                }
            addOnLayoutChangeListener(listener)
            creditLayoutListener = listener
        }

        binding.playbackBitPerfectBadge?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            openSignalPathDialog()
        }
        binding.playbackActionRecordings?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            openCurrentRecordingsDialog()
        }
        binding.playbackActionBooklet?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            openBookletPdfDialog()
        }
        binding.playbackActionDsp?.apply {
            setOnClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                openDspControlDialog()
            }
            setOnLongClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
                openSignalPathDialog()
                true
            }
        }
        binding.playbackActionQueue?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.openQueue()
        }
        binding.playbackQuickTag?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            val song = playbackModel.song.value ?: return@setOnClickListener
            if (parentFragmentManager.findFragmentByTag(com.shawnshi.tonewise.sync.QuickTagDialog.TAG) == null) {
                com.shawnshi.tonewise.sync.QuickTagDialog.newInstance(song.uid.toString())
                    .show(parentFragmentManager, com.shawnshi.tonewise.sync.QuickTagDialog.TAG)
            }
        }

        binding.playbackSeekBar?.apply {
            listener = this@PlaybackPanelFragment
            setRectilinearMode(!uiSettings.roundMode)
        }
        applySignalBadgesGeometry()
        defaultPlayPauseBgTint = binding.playbackPlayPause.backgroundTintList
        defaultPlayPauseIconTint = binding.playbackPlayPause.iconTint
        uiSettings.registerListener(this)
        refreshMosaicBackdrop()
        binding.playbackVinylView.apply {
            onSwipeNext = { playbackModel.next() }
            onSwipePrev = { playbackModel.prev() }
            onDoubleTapSeek = ::seek
            onLongPress = { cycleVinylStyle() }
            onTogglePlayPause = { playbackModel.togglePlaying() }
        }
        binding.playbackStageToggle.apply {
            setOnClickListener {
                performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                uiSettings.playbackVinylMode = !uiSettings.playbackVinylMode
                applyStageVisualMode()
            }
            setOnLongClickListener {
                cycleVinylStyle()
                true
            }
        }
        applyStageVisualMode(animate = false)
        applyVinylStyle()

        // Set up actions
        binding.playbackRepeat.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.toggleRepeatMode()
        }
        binding.playbackSkipPrev.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.prev()
        }
        binding.playbackPlayPause.apply {
            @SuppressLint("RestrictedApi")
            setCornerSpringForce(
                SpringForce().apply {
                    stiffness = 700f
                    dampingRatio = 0.9f
                }
            )
            setOnClickListener {
                performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                playbackModel.togglePlaying()
            }
        }
        binding.playbackSkipNext.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.next()
        }
        binding.playbackShuffle.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.toggleShuffled()
        }
        binding.playbackLove?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            if (ValueAnimator.areAnimatorsEnabled()) {
                v.animate().cancel()
                v.scaleX = 0.82f
                v.scaleY = 0.82f
                v.animate().scaleX(1.16f).scaleY(1.16f).setDuration(110L).withEndAction {
                    if (v.isAttachedToWindow) {
                        v.animate().scaleX(1f).scaleY(1f).setDuration(120L).start()
                    }
                }.start()
            }
            playbackModel.song.value?.let { current ->
                val nextLoved = !lanSyncRepository.isLoved(current)
                lanSyncRepository.enqueueTagMutation(
                    current,
                    "rating",
                    if (nextLoved) "5" else "0",
                )
                updateLoveButton(current)
            }
        }

        // --- VIEWMODEL SETUP --
        collectImmediately(playbackModel.song) { song ->
            updateSong(song, playbackModel.currentPlayCount.value)
        }
        collectImmediately(lanSyncRepository.pendingMutationCount) { _ ->
            updateLoveButton(playbackModel.song.value)
        }
        collectImmediately(playbackModel.sleepTimerState, ::updateSleepClockBadge)
        collectImmediately(playbackModel.waveformEnvelope, ::updateWaveform)
        collectImmediately(playbackModel.parent, ::updateParent)
        collectImmediately(playbackModel.positionDs, ::updatePosition)
        collectImmediately(playbackModel.repeatMode, ::updateRepeat)
        collectImmediately(playbackModel.isPlaying, ::updatePlaying)
        collectImmediately(playbackModel.isShuffled, ::updateShuffled)
        collectImmediately(playbackModel.isClassicalShuffleLocked, ::updateClassicalShuffleLockBadge)
        collectImmediately(playbackModel.signalPath, ::updateSignalPathBadges)
        collectImmediately(playbackModel.pagerQueue, ::updatePager)
        collectImmediately(playbackModel.isPlaybackSheetExpanded, ::updateSheetExpanded)
        collectImmediately(dynamicAccentController.activeAccentArgb, ::applyDynamicAccent)
    }

    // FIXME: Old code!! Maybe not necessary anymore?
    //    override fun onStart() {
    //        super.onStart()
    //        playbackModel.song.value?.let { requireBinding().playbackCover.bind(it) }
    //        requireBinding().root.viewTreeObserver.addOnGlobalLayoutListener(this)
    //    }

    //    override fun onStop() {
    //        super.onStop()
    //        requireBinding().root.viewTreeObserver.removeOnGlobalLayoutListener(this)
    //    }

    //    override fun onGlobalLayout() {
    //        if (binding == null || lastCoverWidth < 0) {
    //            return
    //        }
    // Hacky workaround for cover radius not being preserved in between sizing changes
    // (i.e split screen or landscape mode)
    // For some reason ConstraintLayout does several passes on 1:1 elements that causes their
    // size to radically change, so we wait until it stabilizes and then force an image
    // reload if needed. Optimistically this is a no-op from coil caching, but when the cover
    // did accidentally load the wrong image (with weird corner radius intended for bigger
    // covers) we can force it to reload.
    // If this breaks, it's fine since we also started a load as we normally did w/state
    // updates, so the cover will not break.
    //        val binding = requireBinding()
    //        val coverWidth = binding.playbackCover.width
    //        if (lastCoverWidth != coverWidth) {
    //            lastCoverWidth = coverWidth
    //        } else {
    //            playbackModel.song.value?.let { binding.playbackCover.bind(it) }
    //            lastCoverWidth = -1
    //        }
    //    }

    override fun onDestroyBinding(binding: FragmentPlaybackPanelBinding) {
        uiSettings.unregisterListener(this)
        accentSampleJob?.cancel()
        accentSampleJob = null
        binding.playbackInfoContainer.animate().cancel()
        binding.playbackLove?.animate()?.cancel()
        binding.playbackVinylView.animate().cancel()
        binding.playbackPager.animate().cancel()
        binding.playbackVinylView.apply {
            onSwipeNext = null
            onSwipePrev = null
            onDoubleTapSeek = null
            onLongPress = null
            onTogglePlayPause = null
        }
        binding.playbackSeekBar?.listener = null
        binding.playbackRepeat.clearPendingIcon()
        creditLayoutListener?.let { binding.playbackMeta.removeOnLayoutChangeListener(it) }
        creditLayoutListener = null
        pendingCreditTiers = emptyList()
        currentWorkRecording = null
        currentMovementChips = emptyList()
        binding.playbackMovementStrip?.removeAllViews()
        binding.playbackSong.isSelected = false
        binding.playbackArtist.isSelected = false
        binding.playbackAlbum.isSelected = false
        binding.playbackMeta.isSelected = false
        binding.playbackToolbar.setNavigationOnClickListener {}
        binding.playbackToolbar.setOnMenuItemClickListener(null)
        binding.root.setOnApplyWindowInsetsListener(null)
        userAwarePagerCallback?.release()
        binding.playbackPager.adapter = null
    }

    override fun onDestroy() {
        super.onDestroy()
        equalizerLauncher = null
    }

    override fun onRoundModeChanged() {
        applySignalBadgesGeometry()
        binding?.playbackSeekBar?.setRectilinearMode(!uiSettings.roundMode)
    }

    private fun applySignalBadgesGeometry() {
        val b = binding ?: return
        val bgRes = if (uiSettings.roundMode) R.drawable.bg_signal_pill else R.drawable.bg_signal_rect
        val badgeBgRes = if (uiSettings.roundMode) R.drawable.bg_status_badge_pill else R.drawable.bg_status_badge_rect
        b.playbackBitPerfectBadge?.setBackgroundResource(badgeBgRes)
        b.playbackShuffleLockBadge?.setBackgroundResource(badgeBgRes)
        b.playbackActionRecordings?.setBackgroundResource(badgeBgRes)
        b.playbackActionBooklet?.setBackgroundResource(bgRes)
        b.playbackActionDsp?.setBackgroundResource(bgRes)
        b.playbackActionQueue?.setBackgroundResource(bgRes)
        b.playbackQuickTag?.setBackgroundResource(bgRes)
        if (currentMovementChips.isNotEmpty()) {
            renderMovementChips(currentMovementChips)
        }
    }

    override fun onVinylStyleChanged() {
        applyVinylStyle()
    }

    override fun onPlaybackBackdropChanged() {
        applyBackdropStyle()
    }

    override fun onMenuItemClick(item: MenuItem): Boolean {
        if (item.itemId == R.id.action_airplay_output) {
            if (parentFragmentManager.findFragmentByTag(AirPlayPickerDialog.TAG) == null) {
                AirPlayPickerDialog.newInstance()
                    .show(parentFragmentManager, AirPlayPickerDialog.TAG)
            }
            return true
        }
        if (item.itemId == R.id.action_toggle_backdrop) {
            binding?.playbackToolbar?.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            val nextAmbient = !uiSettings.useAmbientPlaybackBackdrop
            uiSettings.useAmbientPlaybackBackdrop = nextAmbient
            applyBackdropStyle()
            Toast.makeText(
                    requireContext().applicationContext,
                    getString(
                        if (nextAmbient) R.string.lbl_backdrop_ambient_enabled
                        else R.string.lbl_backdrop_mosaic_enabled
                    ),
                    Toast.LENGTH_SHORT,
                )
                .show()
            return true
        }
        if (item.itemId == R.id.action_desk_clock) {
            if (parentFragmentManager.findFragmentByTag(DeskClockDialog.TAG) == null) {
                DeskClockDialog.newInstance().show(parentFragmentManager, DeskClockDialog.TAG)
            }
            return true
        }
        if (item.itemId == R.id.action_song_more) {
            playbackModel.song.value?.let {
                listModel.openMenu(R.menu.playback_song, it, PlaySong.ByItself)
            }
            return true
        }

        return false
    }

    override fun onSeekConfirmed(positionDs: Long) {
        playbackModel.seekTo(positionDs)
    }

    private fun selectFittingCreditTier(
        textView: android.widget.TextView,
        tiers: List<String>,
        measuredWidthPx: Int,
    ): String {
        if (tiers.isEmpty()) return ""
        val available = (measuredWidthPx - textView.paddingLeft - textView.paddingRight).toFloat()
        if (available <= 0f) return tiers.first()
        for (tier in tiers) {
            if (textView.paint.measureText(tier) <= available) {
                return tier
            }
        }
        return tiers.last()
    }

    private fun updateSong(song: Song?, playCount: Int) {
        if (song == null) {
            // Nothing to do.
            return
        }

        val binding = requireBinding()
        val context = requireContext()
        L.d("Updating song display: $song")
        val rawTitle = song.name.resolve(context)
        val genreNames = song.genres.map { it.name.resolve(context) }
        val isSongClassical =
            ClassicalPlaybackActions.isClassicalTrack(
                workName = song.workName,
                genreNames = genreNames,
                conductors = song.conductors,
                composers = song.composers,
                title = rawTitle,
            )
        val songUidStr = song.uid.toString()
        val trackChanged = lastBoundSongUid != null && lastBoundSongUid != songUidStr
        if (lastBoundSongUid != songUidStr) {
            lastBoundSongUid = songUidStr
            isMovementTitleExpanded = false
        }
        if (trackChanged && binding.root.isShown && ValueAnimator.areAnimatorsEnabled()) {
            val shiftPx = 10f * resources.displayMetrics.density
            binding.playbackInfoContainer.apply {
                animate().cancel()
                alpha = 0.45f
                translationY = shiftPx
                animate()
                    .alpha(1f)
                    .translationY(0f)
                    .setDuration(180L)
                    .setInterpolator(android.view.animation.DecelerateInterpolator())
                    .start()
            }
        }
        isCurrentSongClassical = isSongClassical

        binding.playbackComposer.isVisible = false
        binding.playbackAlbum.isVisible = false

        if (isSongClassical) {
            val artistNames = song.artists.map { it.name.resolve(context) }.filter { it.isNotBlank() }
            val formatted =
                ClassicalMetadataEngine.formatClassicalNowPlaying(
                    rawTitle = rawTitle,
                    explicitWork = song.workName,
                    explicitMovement = song.movementName,
                    explicitMovementNumber = song.movementNumber,
                    album = song.album.name.resolve(context),
                    composers = song.composers,
                    artists = artistNames,
                    conductors = song.conductors,
                    year = song.date?.year,
                )
            val tiers = formatted.line3Tiers
            pendingCreditTiers = tiers

            binding.playbackSong.apply {
                typeface = interSemiboldTypeface
                textSize = 17.5f
                isSingleLine = false
                maxLines = 2
                ellipsize = TextUtils.TruncateAt.END
                isSelected = false
                text = formatted.workTitle
            }
            binding.playbackArtist.apply {
                typeface = interRegularTypeface
                textSize = 14f
                setTextColor(binding.playbackSong.textColors)
                isSingleLine = false
                maxLines = if (isMovementTitleExpanded) 3 else 2
                ellipsize = TextUtils.TruncateAt.END
                isSelected = false
                text = formatted.line2
            }
            binding.playbackMeta.apply {
                typeface = interRegularTypeface
                textSize = 12.5f
                visibility = View.VISIBLE
                isSingleLine = true
                maxLines = 1
                ellipsize = TextUtils.TruncateAt.END
                isSelected = false
                val fallbackMeta =
                    if (tiers.isNotEmpty()) {
                        selectFittingCreditTier(this, tiers, width)
                    } else {
                        song.album.name.resolve(context)
                    }
                text = fallbackMeta
            }
        } else {
            pendingCreditTiers = emptyList()
            val artistPart = song.artists.resolveNames(context).trim()
            val albumPart = song.album.name.resolve(context).takeIf { it.isNotBlank() }
            val yearPart = song.date?.year?.takeIf { it > 0 }?.toString()
            val albumYearLine = listOfNotNull(albumPart, yearPart).joinToString(" · ")

            binding.playbackSong.apply {
                typeface = interSemiboldTypeface
                textSize = 21f
                isSingleLine = false
                maxLines = 2
                ellipsize = TextUtils.TruncateAt.END
                isSelected = false
                text = rawTitle
            }
            binding.playbackArtist.apply {
                typeface = interRegularTypeface
                textSize = 14f
                defaultArtistTextColors?.let(::setTextColor)
                isSingleLine = true
                maxLines = 1
                ellipsize = TextUtils.TruncateAt.END
                isSelected = false
                text = artistPart
            }
            binding.playbackMeta.apply {
                typeface = interRegularTypeface
                textSize = 12.5f
                isSingleLine = true
                maxLines = 1
                ellipsize = TextUtils.TruncateAt.END
                isSelected = false
                text = albumYearLine
                visibility = if (albumYearLine.isNotEmpty()) View.VISIBLE else View.INVISIBLE
            }
        }
        updateLoveButton(song)
        val classicalWork = if (isSongClassical) musicRepository.findWorkForSong(song) else null
        val recordingPair =
            classicalWork?.let { work ->
                NowPlayingStageLogic.resolveRecordingMovements(
                    currentSongUid = songUidStr,
                    recordings = work.recordings,
                    movementTitleResolver = { mov -> mov.movementName ?: mov.name.resolve(context) },
                )
            }
        currentWorkRecording = recordingPair?.first
        currentMovementChips = recordingPair?.second ?: emptyList()
        val activeMovementIdx = currentMovementChips.indexOfFirst { it.isActive }
        val eyebrow =
            NowPlayingStageLogic.buildEyebrow(
                isClassical = isSongClassical,
                composers = song.composers,
                genre = genreNames.firstOrNull(),
                year = song.date?.year,
                movementIndexOneBased = if (activeMovementIdx >= 0) activeMovementIdx + 1 else 0,
                movementTotalCount = currentMovementChips.size,
            )
        binding.playbackComposer.apply {
            isVisible = !eyebrow.isNullOrBlank()
            text = eyebrow ?: ""
            setTextColor(resolveAccentInkColor())
        }
        renderMovementChips(currentMovementChips)

        val recCount = classicalWork?.recordings?.size ?: 0
        binding.playbackActionRecordings?.apply {
            isVisible = recCount > 1
            if (recCount > 1) {
                text = getString(R.string.fmt_classical_recordings_pill, recCount)
            }
        }
        updateStatusBadgesVisibility()
        binding.playbackVinylView.submitCover(imageLoader, song.cover, viewLifecycleOwner.lifecycleScope)
        binding.playbackSeekBar?.durationDs = song.durationMs.msToDs()
        refreshMosaicBackdrop()
        updateDynamicCoverAccent(song)
    }

    private fun resolveAccentInkColor(): Int {
        val isDark = requireContext().isNight
        val rawAccent =
            if (uiSettings.enableDynamicCoverAccent) {
                dynamicAccentController.activeAccentArgb.value
            } else {
                null
            } ?: MaterialColors.getColor(
                requireBinding().playbackPlayPause,
                androidx.appcompat.R.attr.colorPrimary,
                if (isDark) ZuneColorMath.DEFAULT_DARK_MAGENTA else ZuneColorMath.DEFAULT_LIGHT_MAGENTA,
            )
        return ZuneColorMath.clampAccentInkForTheme(rawAccent, isDark)
    }

    private var lastMovementChipStructureSig: String? = null
    private var lastSignalPathBadgeSig: String? = null

    private fun renderMovementChips(chips: List<NowPlayingMovementChip>) {
        val b = binding ?: return
        val scroll = b.playbackMovementScroll ?: return
        val strip = b.playbackMovementStrip ?: return
        if (chips.size < 2) {
            strip.removeAllViews()
            lastMovementChipStructureSig = null
            scroll.isVisible = false
            return
        }
        scroll.isVisible = true

        val ctx = requireContext()
        val accentInk = resolveAccentInkColor()
        val secondaryInk =
            MaterialColors.getColor(
                strip,
                MaterialR.attr.colorOnSurfaceVariant,
                if (ctx.isNight) Color.LTGRAY else Color.DKGRAY,
            )

        val cfg = resources.configuration
        val isCompactLandscape =
            cfg.orientation == Configuration.ORIENTATION_LANDSCAPE && cfg.screenHeightDp < 500
        val structSig = buildString {
            append(uiSettings.roundMode).append('|').append(isCompactLandscape).append('|')
            for (c in chips) {
                append(c.romanLabel).append(':').append(c.title).append(':').append(c.durationLabel).append(';')
            }
        }
        if (structSig == lastMovementChipStructureSig && strip.childCount == chips.size) {
            var activeView: View? = null
            for (i in chips.indices) {
                val chip = chips[i]
                val tv = strip.getChildAt(i) as? TextView ?: continue
                tv.typeface = if (chip.isActive) interSemiboldTypeface else interRegularTypeface
                tv.setTextColor(if (chip.isActive) accentInk else secondaryInk)
                tv.alpha = if (chip.isActive) 1.0f else 0.78f
                if (chip.isActive) activeView = tv
            }
            activeView?.let { target ->
                scroll.post {
                    if (binding === b && scroll.isAttachedToWindow) {
                        val centerOffset = (target.left + target.width / 2) - (scroll.width / 2)
                        scroll.smoothScrollTo(centerOffset.coerceAtLeast(0), 0)
                    }
                }
            }
            return
        }

        lastMovementChipStructureSig = structSig
        strip.removeAllViews()

        val density = resources.displayMetrics.density
        val badgeBgRes =
            if (uiSettings.roundMode) R.drawable.bg_status_badge_pill
            else R.drawable.bg_status_badge_rect
        val horizPad = (10f * density).toInt()
        val gapPx = (6f * density).toInt()
        val minWidthPx = (44f * density).toInt()
        val minHeightPx = ((if (isCompactLandscape) 36f else 48f) * density).toInt()
        var activeView: View? = null

        chips.forEachIndexed { i, chip ->
            val tv =
                TextView(ctx).apply {
                    setBackgroundResource(badgeBgRes)
                    isClickable = true
                    isFocusable = true
                    minWidth = minWidthPx
                    minHeight = minHeightPx
                    gravity = android.view.Gravity.CENTER
                    setPadding(horizPad, 0, horizPad, 0)
                    maxLines = 1
                    textSize = 11f
                    typeface = if (chip.isActive) interSemiboldTypeface else interRegularTypeface
                    text = "${chip.romanLabel} · ${chip.durationLabel}"
                    setTextColor(if (chip.isActive) accentInk else secondaryInk)
                    alpha = if (chip.isActive) 1.0f else 0.78f
                    contentDescription = "${chip.romanLabel}. ${chip.title} (${chip.durationLabel})"
                    setOnClickListener { v ->
                        v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                        onMovementChipClicked(chip)
                    }
                }
            val lp =
                LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.WRAP_CONTENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT,
                    )
                    .apply { if (i < chips.lastIndex) marginEnd = gapPx }
            strip.addView(tv, lp)
            if (chip.isActive) {
                activeView = tv
            }
        }

        activeView?.let { target ->
            scroll.post {
                if (binding === b && scroll.isAttachedToWindow) {
                    val centerOffset = (target.left + target.width / 2) - (scroll.width / 2)
                    scroll.smoothScrollTo(centerOffset.coerceAtLeast(0), 0)
                }
            }
        }
    }

    private fun onMovementChipClicked(chip: NowPlayingMovementChip) {
        if (chip.isActive) return
        val queue = playbackModel.pagerQueue.value.queue
        val queueIdx = queue.indexOfFirst { it.uid.toString() == chip.songUid }
        if (queueIdx >= 0) {
            queueModel.goto(queueIdx)
            return
        }
        val rec = currentWorkRecording ?: return
        if (chip.index in rec.movements.indices) {
            playbackModel.playClassicalRecording(rec.movements, chip.index)
        }
    }

    private fun applyStageVisualMode(animate: Boolean = true) {
        val b = binding ?: return
        val vinylMode = uiSettings.playbackVinylMode
        val shouldAnimate =
            animate &&
                b.root.isAttachedToWindow &&
                b.root.isShown &&
                ValueAnimator.areAnimatorsEnabled()
        b.playbackVinylView.animate().cancel()
        b.playbackPager.animate().cancel()
        if (shouldAnimate) {
            if (vinylMode) {
                b.playbackVinylView.apply {
                    alpha = 0f
                    scaleX = 0.96f
                    scaleY = 0.96f
                    isVisible = true
                    animate().alpha(1f).scaleX(1f).scaleY(1f).setDuration(180L).start()
                }
                b.playbackPager.animate()
                    .alpha(0f)
                    .setDuration(180L)
                    .withEndAction {
                        if (binding === b && uiSettings.playbackVinylMode) {
                            b.playbackPager.visibility = View.INVISIBLE
                            b.playbackPager.alpha = 1f
                        }
                    }
                    .start()
            } else {
                b.playbackPager.apply {
                    alpha = 0f
                    scaleX = 0.96f
                    scaleY = 0.96f
                    visibility = View.VISIBLE
                    animate().alpha(1f).scaleX(1f).scaleY(1f).setDuration(180L).start()
                }
                b.playbackVinylView.animate()
                    .alpha(0f)
                    .setDuration(180L)
                    .withEndAction {
                        if (binding === b && !uiSettings.playbackVinylMode) {
                            b.playbackVinylView.isVisible = false
                            b.playbackVinylView.alpha = 1f
                        }
                    }
                    .start()
            }
        } else {
            b.playbackVinylView.alpha = 1f
            b.playbackVinylView.scaleX = 1f
            b.playbackVinylView.scaleY = 1f
            b.playbackVinylView.isVisible = vinylMode
            b.playbackPager.alpha = 1f
            b.playbackPager.scaleX = 1f
            b.playbackPager.scaleY = 1f
            b.playbackPager.visibility = if (vinylMode) View.INVISIBLE else View.VISIBLE
        }
        b.playbackPager.isUserInputEnabled = !vinylMode
        val rawAccent =
            if (uiSettings.enableDynamicCoverAccent) {
                dynamicAccentController.activeAccentArgb.value
            } else {
                null
            } ?: MaterialColors.getColor(
                b.playbackStageToggle,
                androidx.appcompat.R.attr.colorPrimary,
                if (requireContext().isNight) Color.WHITE else Color.BLACK,
            )
        val activeInk = ZuneColorMath.clampAccentInkForTheme(rawAccent, requireContext().isNight)
        val inactiveColor =
            MaterialColors.getColor(
                b.playbackStageToggle,
                MaterialR.attr.colorOnSurfaceVariant,
                if (requireContext().isNight) Color.LTGRAY else Color.DKGRAY,
            )
        b.playbackStageToggle.setIconResource(
            if (vinylMode) R.drawable.ic_song_24 else R.drawable.ic_album_24
        )
        b.playbackStageToggle.contentDescription =
            getString(
                if (vinylMode) stageVinylDescRes(uiSettings.playbackVinylStyle)
                else R.string.desc_stage_cover_mode
            )
        b.playbackStageToggle.iconTint =
            ColorStateList.valueOf(if (vinylMode) activeInk else inactiveColor)
        b.playbackStageToggle.alpha = if (vinylMode) 1.0f else 0.85f
    }

    private fun applyVinylStyle() {
        val b = binding ?: return
        val style = uiSettings.playbackVinylStyle
        b.playbackVinylView.setVinylStyle(style)
        b.playbackVinylView.setCoverSeedColor(latestCoverSeedArgb)
        if (uiSettings.playbackVinylMode) {
            b.playbackStageToggle.contentDescription = getString(stageVinylDescRes(style))
        }
        if (style == VinylStyle.COVER_PEARL && latestCoverSeedArgb == null) {
            playbackModel.song.value?.let(::updateDynamicCoverAccent)
        }
    }

    private fun stageVinylDescRes(style: VinylStyle): Int =
        when (style) {
            VinylStyle.CLASSIC_BLACK -> R.string.desc_stage_vinyl_dark
            VinylStyle.COVER_PEARL -> R.string.desc_stage_vinyl_pearl
            VinylStyle.GROOVE_DIFFRACTION -> R.string.desc_stage_vinyl_amber
        }

    private fun cycleVinylStyle() {
        val next = uiSettings.playbackVinylStyle.next()
        uiSettings.playbackVinylStyle = next
        if (!uiSettings.playbackVinylMode) {
            uiSettings.playbackVinylMode = true
            applyStageVisualMode()
        }
        applyVinylStyle()
        val label = getString(vinylStyleLabelRes(next))
        Toast.makeText(
                requireContext().applicationContext,
                getString(R.string.fmt_vinyl_style_switched, label),
                Toast.LENGTH_SHORT,
            )
            .show()
    }

    private fun vinylStyleLabelRes(style: VinylStyle): Int =
        when (style) {
            VinylStyle.CLASSIC_BLACK -> R.string.set_vinyl_style_classic
            VinylStyle.COVER_PEARL -> R.string.set_vinyl_style_pearl
            VinylStyle.GROOVE_DIFFRACTION -> R.string.set_vinyl_style_diffraction
        }

    private fun applyBackdropStyle() {
        val b = binding ?: return
        b.playbackMosaicBackdrop.setAmbientBackdrop(
            enabled = uiSettings.useAmbientPlaybackBackdrop,
            seedArgb = latestCoverSeedArgb,
        )
    }

    private fun refreshMosaicBackdrop() {
        val b = binding ?: return
        applyBackdropStyle()
        if (uiSettings.useAmbientPlaybackBackdrop) {
            return
        }
        val covers =
            musicRepository.library
                ?.albums
                ?.mapNotNull { it.covers.covers.firstOrNull() }
                .orEmpty()
        b.playbackMosaicBackdrop.submitCovers(
            imageLoader = imageLoader,
            covers = covers,
            darkSurface = requireContext().isNight,
            scope = viewLifecycleOwner.lifecycleScope,
        )
    }

    private fun updateDynamicCoverAccent(song: Song) {
        accentSampleJob?.cancel()
        if (!uiSettings.enableDynamicCoverAccent) {
            dynamicAccentController.clear()
        }
        val cover = song.cover
        if (cover == null) {
            latestCoverSeedArgb = null
            binding?.playbackVinylView?.setCoverSeedColor(null)
            applyBackdropStyle()
            if (!uiSettings.enableDynamicCoverAccent) {
                dynamicAccentController.clear()
            }
            return
        }
        if (
            !uiSettings.enableDynamicCoverAccent &&
                !uiSettings.useAmbientPlaybackBackdrop &&
                uiSettings.playbackVinylStyle != VinylStyle.COVER_PEARL
        ) {
            return
        }
        val appContext = requireContext().applicationContext
        val dark = requireContext().isNight
        accentSampleJob =
            viewLifecycleOwner.lifecycleScope.launch {
                val sampleResult =
                    withContext(Dispatchers.IO) {
                        val req =
                            ImageRequest.Builder(appContext)
                                .data(cover)
                                .size(48, 48)
                                .allowHardware(false)
                                .build()
                        val res = runCatching { imageLoader.execute(req) }.getOrNull()
                        val bmp = (res as? SuccessResult)?.image?.toBitmap() ?: return@withContext null
                        val w = bmp.width
                        val h = bmp.height
                        if (w <= 0 || h <= 0) return@withContext null
                        val arr = IntArray(w * h)
                        bmp.getPixels(arr, 0, w, 0, 0, w, h)
                        val seedArgb = ZuneColorMath.selectVibrantSeed(arr)
                        arr to seedArgb
                    }
                if (!isAdded) return@launch
                if (sampleResult != null) {
                    val (pixels, seedArgb) = sampleResult
                    latestCoverSeedArgb = seedArgb
                    binding?.playbackVinylView?.setCoverSeedColor(seedArgb)
                    applyBackdropStyle()
                    if (uiSettings.enableDynamicCoverAccent) {
                        dynamicAccentController.updateFromSeed(seedArgb, dark)
                    }
                } else {
                    latestCoverSeedArgb = null
                    binding?.playbackVinylView?.setCoverSeedColor(null)
                    applyBackdropStyle()
                    dynamicAccentController.clear()
                }
            }
    }

    private fun applyDynamicAccent(argb: Int?) {
        val b = binding ?: return
        val effective = if (uiSettings.enableDynamicCoverAccent) argb else null
        b.playbackSeekBar?.setDynamicAccentColor(effective)
        val isDark = requireContext().isNight
        val defaultPrimary =
            MaterialColors.getColor(
                b.playbackPlayPause,
                androidx.appcompat.R.attr.colorPrimary,
                if (isDark) ZuneColorMath.DEFAULT_DARK_MAGENTA else ZuneColorMath.DEFAULT_LIGHT_MAGENTA,
            )
        val accentInkColor = ZuneColorMath.clampAccentInkForTheme(effective ?: defaultPrimary, isDark)
        b.playbackActionDsp?.setTextColor(accentInkColor)
        b.playbackBitPerfectBadge?.setTextColor(accentInkColor)
        b.playbackActionRecordings?.setTextColor(accentInkColor)
        if (b.playbackComposer.isVisible) {
            b.playbackComposer.setTextColor(accentInkColor)
        }
        if (currentMovementChips.isNotEmpty()) {
            renderMovementChips(currentMovementChips)
        }
        if (effective != null) {
            val surfaceColor =
                MaterialColors.getColor(
                    b.playbackPlayPause,
                    MaterialR.attr.colorSurfaceContainer,
                    if (isDark) Color.BLACK else Color.WHITE,
                )
            val pausedContainer =
                androidx.core.graphics.ColorUtils.blendARGB(surfaceColor, effective, 0.24f)
            val states =
                arrayOf(
                    intArrayOf(android.R.attr.state_checked),
                    intArrayOf(-android.R.attr.state_checked),
                )
            b.playbackPlayPause.backgroundTintList =
                ColorStateList(states, intArrayOf(effective, pausedContainer))
            b.playbackPlayPause.iconTint =
                ColorStateList(
                    states,
                    intArrayOf(ZuneColorMath.contrastingOnColor(effective), effective),
                )
        } else {
            b.playbackPlayPause.backgroundTintList = defaultPlayPauseBgTint
            b.playbackPlayPause.iconTint = defaultPlayPauseIconTint
        }
        applyStageVisualMode(animate = false)
    }

    private fun updateParent(parent: MusicParent?) {
        val context = requireContext()
        lastParentTitle =
            parent?.run { name.resolve(context) } ?: context.getString(R.string.lbl_all_songs)
        refreshToolbarSubtitle()
    }

    private fun refreshToolbarSubtitle() {
        val b = binding ?: return
        val baseTitle = lastParentTitle ?: getString(R.string.lbl_all_songs)
        val sleep = lastSleepTimerState
        b.playbackToolbar.subtitle =
            when (sleep.mode) {
                SleepTimerMode.COUNTDOWN ->
                    if (sleep.remainingMs > 0L) {
                        "$baseTitle · ${NowPlayingStageLogic.formatCompactDurationMs(sleep.remainingMs)}"
                    } else {
                        baseTitle
                    }
                SleepTimerMode.END_OF_TRACK -> "$baseTitle · ${getString(R.string.lbl_sleep_end_track)}"
                SleepTimerMode.END_OF_WORK -> "$baseTitle · ${getString(R.string.lbl_sleep_end_work)}"
                SleepTimerMode.OFF -> baseTitle
            }
    }

    private fun updatePosition(positionDs: Long) {
        val b = binding ?: return
        if (!b.root.isShown || b.root.alpha <= 0.01f) return
        b.playbackSeekBar?.positionDs = positionDs
        val durDs = b.playbackSeekBar?.durationDs ?: 0L
        if (durDs > 0L) {
            b.playbackVinylView.setTrackProgress((positionDs.toFloat() / durDs.toFloat()).coerceIn(0f, 1f))
        }
    }

    private fun updateLoveButton(song: Song?) {
        val b = requireBinding()
        val btn = b.playbackLove ?: return
        val loved = song != null && lanSyncRepository.isLoved(song)
        btn.setIconResource(if (loved) R.drawable.ic_heart_filled_24 else R.drawable.ic_heart_outline_24)
        btn.iconTint =
            if (loved) {
                val loveArgb =
                    Color.parseColor(if (requireContext().isNight) "#E8684A" else "#B8361E")
                ColorStateList.valueOf(loveArgb)
            } else {
                ColorStateList.valueOf(
                    MaterialColors.getColor(
                        btn,
                        MaterialR.attr.colorOnSurfaceVariant,
                        if (requireContext().isNight) Color.LTGRAY else Color.DKGRAY,
                    )
                )
            }
    }

    private fun updateSleepClockBadge(state: SleepTimerState) {
        lastSleepTimerState = state
        refreshToolbarSubtitle()
        val b = binding ?: return
        val clockItem = b.playbackToolbar.menu.findItem(R.id.action_desk_clock) ?: return
        val icon = clockItem.icon?.mutate() ?: return
        val tintColor =
            if (state.mode != SleepTimerMode.OFF) {
                Color.parseColor(if (requireContext().isNight) "#D9B372" else "#8A6112")
            } else {
                MaterialColors.getColor(
                    b.playbackToolbar,
                    MaterialR.attr.colorOnSurfaceVariant,
                    if (requireContext().isNight) Color.WHITE else Color.BLACK,
                )
            }
        icon.setTint(tintColor)
        clockItem.icon = icon
    }

    private fun updateWaveform(envelope: FloatArray?) {
        requireBinding().playbackSeekBar?.setWaveformEnvelope(envelope)
    }

    private fun updateRepeat(repeatMode: RepeatMode) {
        val repeatButton = requireBinding().playbackRepeat
        repeatButton.isChecked = repeatMode != RepeatMode.NONE
        repeatButton.setIconResource(repeatMode.icon)
    }

    private fun updateSheetExpanded(expanded: Boolean) {
        val b = requireBinding()
        b.playbackMosaicBackdrop.setPlaybackSheetExpanded(expanded)
        b.playbackVinylView.setPlaybackSheetExpanded(expanded)
        b.playbackSeekBar?.setWaveEnabled(playbackModel.isPlaying.value && expanded)
        if (expanded) {
            updatePosition(playbackModel.positionDs.value)
        }
    }

    private fun updatePlaying(isPlaying: Boolean) {
        val b = requireBinding()
        val playPause = b.playbackPlayPause
        playPause.isChecked = isPlaying
        playPause.contentDescription =
            getString(if (isPlaying) R.string.desc_pause else R.string.desc_play)
        b.playbackVinylView.setPlaying(isPlaying)
        b.playbackMosaicBackdrop.setPlaybackActive(isPlaying)
        b.playbackSeekBar?.setWaveEnabled(
            isPlaying && playbackModel.isPlaybackSheetExpanded.value
        )
        if (!uiSettings.playbackVinylMode) {
            val targetScale = if (isPlaying) 1.0f else 0.95f
            if (b.root.isShown && ValueAnimator.areAnimatorsEnabled()) {
                b.playbackPager
                    .animate()
                    .scaleX(targetScale)
                    .scaleY(targetScale)
                    .setDuration(220L)
                    .setInterpolator(android.view.animation.DecelerateInterpolator())
                    .start()
            } else {
                b.playbackPager.scaleX = targetScale
                b.playbackPager.scaleY = targetScale
            }
        } else {
            b.playbackPager.scaleX = 1.0f
            b.playbackPager.scaleY = 1.0f
        }
    }

    private fun updateShuffled(isShuffled: Boolean) {
        requireBinding().playbackShuffle.isChecked = isShuffled
    }

    private fun updateClassicalShuffleLockBadge(locked: Boolean) {
        val b = binding ?: return
        b.playbackShuffleLockBadge?.isVisible = locked
        updateStatusBadgesVisibility()
    }

    private fun updateSignalPathBadges(state: SignalPathState) {
        val b = binding ?: return
        val dspText = getString(R.string.lbl_now_playing_dsp)
        val sig = "${state.dspBypassed}|${state.airPlayActive}|${uiSettings.roundMode}|${b.playbackShuffleLockBadge?.isVisible == true}|${b.playbackActionRecordings?.isVisible == true}|$dspText"
        if (sig == lastSignalPathBadgeSig) return
        lastSignalPathBadgeSig = sig
        b.playbackBitPerfectBadge?.isVisible = state.dspBypassed
        b.playbackActionDsp?.text = dspText
        b.playbackToolbar.menu.findItem(R.id.action_airplay_output)?.icon?.mutate()?.let { icon ->
            val tint =
                if (state.airPlayActive) {
                    resolveAccentInkColor()
                } else {
                    MaterialColors.getColor(
                        b.playbackToolbar,
                        MaterialR.attr.colorOnSurfaceVariant,
                        if (requireContext().isNight) Color.WHITE else Color.BLACK,
                    )
                }
            icon.setTint(tint)
        }
        updateStatusBadgesVisibility()
    }

    private fun updateStatusBadgesVisibility() {
        val b = binding ?: return
        val anyVisible =
            (b.playbackBitPerfectBadge?.isVisible == true) ||
                (b.playbackShuffleLockBadge?.isVisible == true) ||
                (b.playbackActionRecordings?.isVisible == true)
        b.playbackStatusBadges?.isVisible = anyVisible
        b.playbackStatusBadgesScroll?.isVisible = anyVisible
        if (anyVisible) {
            applySignalBadgesGeometry()
        } else {
            b.playbackStatusBadges?.touchDelegate = null
        }
    }

    private fun updatePager(queue: PagerQueue) {
        requireBinding().playbackActionQueue?.text =
            getString(R.string.fmt_now_playing_queue_count, queue.queue.size)
        // Right now there's easily 140ms of frame skipping when going next/prev. This is primarily
        // the fault of specifically the nested bottom sheet UI setup, which is intractable to
        // optimize. If I don't do multiple remeasures/relayouts on every slightest state
        // instability
        // I will suddenly encounter insane issues where the sheet fails to measure, appears below
        // the sidebar, flies away, not changing with ui scale, etc, often only on third-party OEM
        // ROMs that randomly mangle  SDK APIs and the SystemUI chrome for no reason.
        //
        // Historically this was not an issue, as I did not animate next/prev. Now I do, and it's
        // highly noticeable. So at least for plain next/prev I have to hack around it, do not
        // execute any transition until the state has fully adjudicated and laid out the UI. It's
        // not effective for swiping but there's nothing I can do there.
        //
        // Eventually one day Claude Fable 6.7 will probably be able to figure out that you need to
        // reflect into System.FoobaCrumbo::beegieConnector(GoolaUtils.PlubBud) and call it
        // specifically with 0x189B31FA alongside disabling the AndroidX Helpo SuperCharge by
        // manually clobbering `BottomSheetM2InternalBoogieCompat::scrimbloManager` to null for it
        // to not actually randomly mangle the sheets and do it in 1 clean layout, but for now I
        // must do this to keep my sanity.
        //
        // Actual snippet here was codex, just cleaned & adapted it / cognitive ownership
        requireBinding().playbackPager.apply {
            if (!isAttachedToWindow) {
                post { updatePagerImpl(queue) }
                return
            }

            postOnAnimation { updatePagerImpl(queue) }
        }
    }

    private fun updatePagerImpl(queue: PagerQueue) {
        // Android insanity means this may be executed after view destruction
        // but only on some devices.
        val binding = binding ?: return

        val command = playbackModel.pagerCommand.consume()
        if (command == null) {
            // This probably shouldn't happen in practice, as QueueViewModel directly
            // attaches to PlaybackStateManager and will basically always initialize
            // with a command as a result.
            //
            // If it does happen we should just make sure the UI state is aligned. Don't
            // want broken UI.
            coverPagerAdapter.update(queue.queue, null)
            binding.playbackPager.setCurrentItem(queue.index, false)
            return
        }

        if (command.update != null) {
            // queue needs to be updated.
            coverPagerAdapter.update(queue.queue, command.update)
        }

        if (command.scroll != null) {
            // we need to scroll, however the smooth scroll only really looks best
            // when we are only doing next/prev due to various factors. better to
            // just not animate on outright gotos or queue updates
            val delta = binding.playbackPager.currentItem - command.scroll
            if (delta == 0) {
                // user scroll, carry on
                return
            }
            if (command.update == null && abs(delta) == 1) {
                binding.playbackPager.smoothScrollByPageTo(command.scroll)
            } else {
                binding.playbackPager.setCurrentItem(command.scroll, false)
            }
        }
    }

    private fun handleLine1Click() {
        val song = playbackModel.song.value ?: return
        if (isCurrentSongClassical) {
            val composer = ClassicalPlaybackActions.resolvePrimaryCredit(song.composers)
            if (composer != null) {
                detailModel.showComposer(composer)
            } else {
                detailModel.showAlbum(song)
            }
        } else {
            detailModel.showAlbum(song)
        }
    }

    private fun handleLine2Click() {
        val song = playbackModel.song.value ?: return
        if (isCurrentSongClassical) {
            isMovementTitleExpanded = !isMovementTitleExpanded
            binding?.playbackArtist?.maxLines = if (isMovementTitleExpanded) 3 else 1
        } else {
            detailModel.showArtist(song)
        }
    }

    private fun handleLine3Click() {
        val song = playbackModel.song.value ?: return
        if (isCurrentSongClassical) {
            val conductor = ClassicalPlaybackActions.resolvePrimaryCredit(song.conductors)
            if (conductor != null) {
                detailModel.showConductor(conductor)
            } else {
                detailModel.showArtist(song)
            }
        } else {
            detailModel.showAlbum(song.album)
        }
    }

    private fun openBookletPdfDialog() {
        if (parentFragmentManager.findFragmentByTag(BookletPdfDialog.TAG) == null) {
            BookletPdfDialog.newInstance().show(parentFragmentManager, BookletPdfDialog.TAG)
        }
    }

    private fun openDspControlDialog() {
        if (parentFragmentManager.findFragmentByTag(DspControlDialog.TAG) == null) {
            DspControlDialog.newInstance().show(parentFragmentManager, DspControlDialog.TAG)
        }
    }

    private fun openSignalPathDialog() {
        if (parentFragmentManager.findFragmentByTag(SignalPathDialog.TAG) == null) {
            SignalPathDialog.newInstance().show(parentFragmentManager, SignalPathDialog.TAG)
        }
    }

    private fun openCurrentRecordingsDialog() {
        val song = playbackModel.song.value ?: return
        val work = musicRepository.findWorkForSong(song) ?: return
        if (parentFragmentManager.findFragmentByTag(WorkRecordingsDialog.TAG) == null) {
            WorkRecordingsDialog.newInstance(work.key)
                .show(parentFragmentManager, WorkRecordingsDialog.TAG)
        }
    }

    private fun navigateToCurrentSong() {
        playbackModel.song.value?.let(detailModel::showAlbum)
    }

    private fun navigateToCurrentArtist() {
        playbackModel.song.value?.let(detailModel::showArtist)
    }

    private fun navigateToCurrentAlbum() {
        playbackModel.song.value?.let { detailModel.showAlbum(it.album) }
    }

    override fun seek(direction: Direction) {
        when (direction) {
            Direction.FORWARDS -> playbackModel.stepForward()
            Direction.BACKWARDS -> playbackModel.stepBackwards()
        }
    }
}
