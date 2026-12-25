/*
 * Copyright (c) 2022 Auxio Project
 * PlaybackBarFragment.kt is part of Auxio.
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
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.os.Bundle
import android.view.GestureDetector
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import android.widget.Toast
import androidx.appcompat.widget.TooltipCompat
import androidx.core.graphics.ColorUtils
import androidx.core.view.doOnLayout
import androidx.core.view.isVisible
import androidx.fragment.app.activityViewModels
import androidx.lifecycle.lifecycleScope
import com.google.android.material.R as MaterialR
import com.google.android.material.color.MaterialColors
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import kotlin.math.abs
import kotlinx.coroutines.launch
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.databinding.FragmentPlaybackBarBinding
import com.shawnshi.tonewise.detail.DetailViewModel
import com.shawnshi.tonewise.music.ClassicalMetadataEngine
import com.shawnshi.tonewise.music.MusicRepository
import com.shawnshi.tonewise.music.resolve
import com.shawnshi.tonewise.music.resolveNames
import com.shawnshi.tonewise.playback.audio.SignalPathState
import com.shawnshi.tonewise.playback.audio.SignalQualityTier
import com.shawnshi.tonewise.playback.state.RepeatMode
import com.shawnshi.tonewise.sync.LanSyncRepository
import com.shawnshi.tonewise.sync.SessionSlotStore
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.ui.ViewBindingFragment
import com.shawnshi.tonewise.ui.ZuneAppBarDrawerSheet
import com.shawnshi.tonewise.ui.ZuneColorMath
import com.shawnshi.tonewise.util.collectImmediately
import com.shawnshi.tonewise.util.getAttrColorCompat
import com.shawnshi.tonewise.util.isNight
import com.shawnshi.tonewise.util.showToast
import org.oxycblt.musikr.Song
import timber.log.Timber as L

/**
 * A [ViewBindingFragment] that shows the current playback state in a compact manner.
 *
 * @author Alexander Capehart (OxygenCobalt)
 */
@AndroidEntryPoint
class PlaybackBarFragment : ViewBindingFragment<FragmentPlaybackBarBinding>() {
    @Inject lateinit var sessionSlotStore: SessionSlotStore
    @Inject lateinit var musicRepository: MusicRepository
    @Inject lateinit var lanSyncRepository: LanSyncRepository
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    private val playbackModel: PlaybackViewModel by activityViewModels()
    private val detailModel: DetailViewModel by activityViewModels()
    private var latestSong: Song? = null
    private var latestScenePrefix: String? = null
    private var latestPurityLabel: String? = null
    private var lastBarSongUid: String? = null
    private var lastSkipDirection = 0

    override fun onCreateBinding(inflater: LayoutInflater) =
        FragmentPlaybackBarBinding.inflate(inflater)

    override fun onBindingCreated(
        binding: FragmentPlaybackBarBinding,
        savedInstanceState: Bundle?,
    ) {
        super.onBindingCreated(binding, savedInstanceState)

        // --- UI SETUP ---
        var suppressNextClick = false
        var downX = 0f
        var downY = 0f
        var isHorizontalDragging = false
        val density = resources.displayMetrics.density
        val touchSlop = ViewConfiguration.get(requireContext()).scaledTouchSlop.toFloat()
        val maxVisualDragPx = 42f * density
        val swipeThresholdPx = 52f * density
        val swipeVelocityPx = 180f * density
        val commitDragDistancePx = 68f * density

        fun setSwipeVisualOffset(offsetPx: Float, animate: Boolean) {
            val targets = arrayOf(binding.playbackCover, binding.playbackSong, binding.playbackInfo)
            val targetAlpha = 1f - (abs(offsetPx) / maxVisualDragPx).coerceIn(0f, 1f) * 0.28f
            for (v in targets) {
                v.animate().cancel()
                if (animate && ValueAnimator.areAnimatorsEnabled()) {
                    v.animate().translationX(offsetPx).alpha(targetAlpha).setDuration(180L).start()
                } else {
                    v.translationX = offsetPx
                    v.alpha = targetAlpha
                }
            }
        }

        val swipeDetector =
            GestureDetector(
                requireContext(),
                object : GestureDetector.SimpleOnGestureListener() {
                    override fun onFling(
                        e1: MotionEvent?,
                        e2: MotionEvent,
                        velocityX: Float,
                        velocityY: Float,
                    ): Boolean {
                        val startX = e1?.x ?: return false
                        val dx = e2.x - startX
                        val dy = e2.y - (e1.y)
                        if (abs(dx) > swipeThresholdPx && abs(dx) > abs(dy) * 1.4f && abs(velocityX) > swipeVelocityPx) {
                            suppressNextClick = true
                            binding.root.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                            setSwipeVisualOffset(0f, animate = true)
                            if (dx < 0f) {
                                lastSkipDirection = -1
                                playbackModel.next()
                            } else {
                                lastSkipDirection = 1
                                playbackModel.prev()
                            }
                            return true
                        }
                        if (dy < -swipeThresholdPx && abs(dy) > abs(dx) * 1.35f && abs(velocityY) > swipeVelocityPx) {
                            suppressNextClick = true
                            binding.root.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                            playbackModel.openPlayback()
                            return true
                        }
                        return false
                    }
                },
            )
        binding.root.apply {
            setOnClickListener {
                if (suppressNextClick) {
                    suppressNextClick = false
                    return@setOnClickListener
                }
                playbackModel.openPlayback()
            }
            setOnLongClickListener {
                playbackModel.song.value?.let(detailModel::showAlbum)
                true
            }
            setOnTouchListener { v, event ->
                when (event.actionMasked) {
                    MotionEvent.ACTION_DOWN -> {
                        suppressNextClick = false
                        isHorizontalDragging = false
                        downX = event.x
                        downY = event.y
                    }
                    MotionEvent.ACTION_MOVE -> {
                        val dx = event.x - downX
                        val dy = event.y - downY
                        if (!isHorizontalDragging && abs(dx) > touchSlop && abs(dx) > abs(dy) * 1.35f) {
                            isHorizontalDragging = true
                            suppressNextClick = true
                            v.parent?.requestDisallowInterceptTouchEvent(true)
                        }
                        if (isHorizontalDragging) {
                            val clamped = (dx * 0.35f).coerceIn(-maxVisualDragPx, maxVisualDragPx)
                            setSwipeVisualOffset(clamped, animate = false)
                        }
                    }
                    MotionEvent.ACTION_UP,
                    MotionEvent.ACTION_CANCEL -> {
                        if (isHorizontalDragging) {
                            isHorizontalDragging = false
                            suppressNextClick = true
                            v.parent?.requestDisallowInterceptTouchEvent(false)
                            setSwipeVisualOffset(0f, animate = true)
                            val handledFling = swipeDetector.onTouchEvent(event)
                            val totalDx = event.x - downX
                            if (!handledFling && event.actionMasked == MotionEvent.ACTION_UP && abs(totalDx) >= commitDragDistancePx) {
                                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                                if (totalDx < 0f) {
                                    lastSkipDirection = -1
                                    playbackModel.next()
                                } else {
                                    lastSkipDirection = 1
                                    playbackModel.prev()
                                }
                            }
                            val cancelEvent = MotionEvent.obtain(event).apply {
                                action = MotionEvent.ACTION_CANCEL
                            }
                            v.onTouchEvent(cancelEvent)
                            cancelEvent.recycle()
                            return@setOnTouchListener true
                        }
                    }
                }
                swipeDetector.onTouchEvent(event)
                false
            }
        }

        // Set up marquee on song information
        binding.playbackSong.isSelected = true
        binding.playbackInfo.isSelected = true
        binding.playbackScenePill.isVisible = false
        binding.root.doOnLayout { (binding.root.parent as? View)?.requestApplyInsets() }

        // Set up actions
        binding.playbackPrevAction?.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.prev()
        }
        binding.playbackPlayPause.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            playbackModel.togglePlaying()
        }
        binding.playbackAppbarMore.apply {
            contentDescription = getString(R.string.lbl_queue)
            TooltipCompat.setTooltipText(this, getString(R.string.lbl_queue_long_press_more))
            setOnClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                playbackModel.openQueue()
            }
            setOnLongClickListener { v ->
                v.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
                if (parentFragmentManager.findFragmentByTag(ZuneAppBarDrawerSheet.TAG) == null) {
                    ZuneAppBarDrawerSheet().show(parentFragmentManager, ZuneAppBarDrawerSheet.TAG)
                }
                true
            }
        }
        if (!uiSettings.roundMode) {
            binding.playbackProgressBar.trackCornerRadius = 0
        }

        // -- VIEWMODEL SETUP ---
        collectImmediately(playbackModel.song, ::updateSong)
        collectImmediately(playbackModel.isPlaying, ::updatePlaying)
        collectImmediately(playbackModel.positionDs, ::updatePosition)
        collectImmediately(
            sessionSlotStore.activeSceneLabel,
            sessionSlotStore.activeSlotIndex,
            playbackModel.pagerQueue,
            ::updateScenePill,
        )
        collectImmediately(
            playbackModel.currentBarAction,
            playbackModel.repeatMode,
            playbackModel.isShuffled,
            ::updateBarAction,
        )
        collectImmediately(playbackModel.signalPath, ::updateSignalPurity)
        collectImmediately(dynamicAccentController.activeAccentArgb) { activeArgb ->
            val tint =
                if (uiSettings.enableDynamicCoverAccent && activeArgb != null) {
                    ZuneColorMath.clampAccentForContrast(activeArgb, requireContext().isNight)
                } else {
                    requireContext()
                        .getAttrColorCompat(androidx.appcompat.R.attr.colorPrimary)
                        .defaultColor
                }
            binding.playbackProgressBar.setIndicatorColor(tint)
            val surfaceBase =
                MaterialColors.getColor(
                    binding.root,
                    MaterialR.attr.colorSurfaceContainer,
                    if (requireContext().isNight) Color.BLACK else Color.WHITE,
                )
            val bgColor =
                if (uiSettings.enableDynamicCoverAccent && activeArgb != null) {
                    ColorUtils.blendARGB(surfaceBase, tint, 0.05f)
                } else {
                    surfaceBase
                }
            if (uiSettings.roundMode) {
                val radiusPx = 20f * resources.displayMetrics.density
                binding.root.background =
                    GradientDrawable().apply {
                        shape = GradientDrawable.RECTANGLE
                        setColor(bgColor)
                        cornerRadii = floatArrayOf(radiusPx, radiusPx, radiusPx, radiusPx, 0f, 0f, 0f, 0f)
                    }
            } else {
                binding.root.setBackgroundColor(bgColor)
            }
        }
    }

    override fun onDestroyBinding(binding: FragmentPlaybackBarBinding) {
        super.onDestroyBinding(binding)
        binding.playbackCover.animate().cancel()
        binding.playbackSong.animate().cancel()
        binding.playbackInfo.animate().cancel()
        binding.root.setOnTouchListener(null)
        binding.root.setOnClickListener(null)
        binding.root.setOnLongClickListener(null)
        binding.playbackPrevAction?.setOnClickListener(null)
        binding.playbackPlayPause.setOnClickListener(null)
        binding.playbackAppbarMore.setOnClickListener(null)
        binding.playbackAppbarMore.setOnLongClickListener(null)
        binding.playbackSecondaryAction.setOnClickListener(null)
        binding.playbackSecondaryAction.clearPendingIcon()
        // Marquee elements leak if they are not disabled when the views are destroyed.
        binding.playbackSong.isSelected = false
        binding.playbackInfo.isSelected = false
    }

    private fun updateScenePill(sceneLabel: String, slotIndex: Int, queue: PagerQueue) {
        binding?.playbackScenePill?.isVisible = false
        val isDefault = sceneLabel.equals("Default", ignoreCase = true)
        latestScenePrefix =
            if ((isDefault && slotIndex == 1) || queue.queue.isEmpty()) {
                null
            } else if (isDefault) {
                getString(R.string.lbl_scene_pill_default) + " #$slotIndex"
            } else {
                sceneLabel
            }
        refreshInfoLine()
    }

    private fun updateSignalPurity(state: SignalPathState) {
        val next =
            when {
                state.uac2DirectActive || state.qualityTier == SignalQualityTier.BIT_PERFECT -> "UAC2"
                state.sourceSampleRateHz >= 88_200 -> "${state.sourceSampleRateHz / 1000}k"
                !state.dspBypassed && state.floatPipelineEnabled -> "64-BIT"
                else -> null
            }
        if (next != latestPurityLabel) {
            latestPurityLabel = next
            refreshInfoLine()
        }
    }

    private fun refreshInfoLine() {
        val b = binding ?: return
        val song = latestSong ?: return
        val baseArtist = song.artists.resolveNames(requireContext())
        val extras = listOfNotNull(latestPurityLabel, latestScenePrefix).filter { it.isNotBlank() }
        b.playbackInfo.text =
            if (extras.isNotEmpty()) "$baseArtist · ${extras.joinToString(" · ")}" else baseArtist
    }

    private fun updateSong(song: Song?) {
        if (song == null) {
            // Nothing to do.
            return
        }

        val context = requireContext()
        val binding = requireBinding()
        val uidStr = song.uid.toString()
        val trackChanged = lastBarSongUid != null && lastBarSongUid != uidStr
        lastBarSongUid = uidStr
        latestSong = song
        binding.playbackCover.bind(song)

        val rawTitle = song.name.resolve(context)
        val genreNames = song.genres.map { it.name.resolve(context) }
        val isClassical =
            ClassicalPlaybackActions.isClassicalTrack(
                workName = song.workName,
                genreNames = genreNames,
                conductors = song.conductors,
                composers = song.composers,
                title = rawTitle,
            )
        val displayTitle =
            if (isClassical) {
                val artistNames =
                    song.artists.map { it.name.resolve(context) }.filter { it.isNotBlank() }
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
                    .workTitle
                    .ifBlank { rawTitle }
            } else {
                rawTitle
            }
        binding.playbackSong.text = displayTitle
        refreshInfoLine()
        binding.playbackProgressBar.max = song.durationMs.msToDs().toInt()
        if (trackChanged && binding.root.isShown && ValueAnimator.areAnimatorsEnabled()) {
            val offsetPx =
                when {
                    lastSkipDirection < 0 -> 20f * resources.displayMetrics.density
                    lastSkipDirection > 0 -> -20f * resources.displayMetrics.density
                    else -> 0f
                }
            lastSkipDirection = 0
            for (v in arrayOf(binding.playbackSong, binding.playbackInfo)) {
                v.animate().cancel()
                v.alpha = 0.4f
                v.translationX = offsetPx
                v.animate().alpha(1f).translationX(0f).setDuration(140L).start()
            }
        }
    }

    private fun updatePlaying(isPlaying: Boolean) {
        val button = requireBinding().playbackPlayPause
        button.isChecked = isPlaying
        button.contentDescription = getString(if (isPlaying) R.string.desc_pause else R.string.desc_play)
    }

    private fun updatePosition(positionDs: Long) {
        val binding = requireBinding()
        if (binding.root.alpha <= 0f) return
        binding.playbackProgressBar.progress = positionDs.toInt()
    }

    private fun updateBarAction(
        actionMode: ActionMode,
        repeatMode: RepeatMode,
        isShuffled: Boolean,
    ) {
        val binding = requireBinding()
        when (actionMode) {
            ActionMode.NEXT -> {
                L.d("Using skip next action")
                binding.playbackSecondaryAction.apply {
                    if (tag != actionMode) {
                        setIconResource(R.drawable.ic_skip_next_24)
                        contentDescription = getString(R.string.desc_skip_next)
                        setOnClickListener { v ->
                            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                            playbackModel.next()
                        }
                        isChecked = false
                        tag = actionMode
                    }
                }
            }
            ActionMode.REPEAT -> {
                L.d("Using repeat mode action")
                binding.playbackSecondaryAction.apply {
                    if (tag != actionMode) {
                        contentDescription = getString(R.string.desc_change_repeat)
                        setOnClickListener { v ->
                            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                            playbackModel.toggleRepeatMode()
                        }
                        tag = actionMode
                    }
                    setIconResource(repeatMode.icon)
                    isChecked = repeatMode != RepeatMode.NONE
                }
            }
            ActionMode.SHUFFLE -> {
                L.d("Using shuffle action")
                binding.playbackSecondaryAction.apply {
                    if (tag != actionMode) {
                        setIconResource(R.drawable.sel_shuffle_state_24)
                        contentDescription = getString(R.string.desc_shuffle)
                        setOnClickListener { v ->
                            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                            playbackModel.toggleShuffled()
                        }
                        tag = actionMode
                    }
                    isChecked = isShuffled
                }
            }
        }
    }
}
