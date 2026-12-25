/*
 * Copyright (c) 2026 Tonewise Project
 * TonewiseTrackSwipeCallback.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.list.recycler

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.view.HapticFeedbackConstants
import androidx.core.content.ContextCompat
import androidx.core.graphics.ColorUtils
import androidx.recyclerview.widget.ItemTouchHelper
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.R as MaterialR
import com.google.android.material.color.MaterialColors
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.ui.ZuneColorMath
import com.shawnshi.tonewise.util.isNight
import kotlin.math.abs
import kotlin.math.min
import org.oxycblt.musikr.Song

/**
 * Bi-directional damped spring swipe callback for library/detail/search track rows.
 * - Right short pull (>= 56dp): Play next
 * - Right deep pull (>= 128dp): Add to queue
 * - Left short pull (>= 56dp): Toggle loved
 * - Left deep pull (>= 128dp): Open 5D Quick-Tag
 * Rows snap smoothly back to origin on release; no destructive removal.
 */
class TonewiseTrackSwipeCallback(
    private val context: Context,
    private val resolveSong: (position: Int) -> Song?,
    private val isSelectionActive: () -> Boolean,
    private val isLoved: (Song) -> Boolean,
    private val onPlayNext: (Song) -> Unit,
    private val onAddToQueue: (Song) -> Unit,
    private val onToggleLove: (Song) -> Unit,
    private val onQuickTag: (Song) -> Unit,
    private val isSwipeable: (RecyclerView.ViewHolder) -> Boolean = { it is SongViewHolder },
) : ItemTouchHelper.SimpleCallback(0, ItemTouchHelper.LEFT or ItemTouchHelper.RIGHT) {

    private val density = context.resources.displayMetrics.density
    private val shortThresholdPx = 56f * density
    private val deepThresholdPx = 128f * density
    private val maxVisualDragPx = 152f * density
    private val textMarginPx = 20f * density
    private val bgRect = RectF()
    private val bgPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }
    private val labelPaint =
        Paint(Paint.ANTI_ALIAS_FLAG).apply {
            textSize = 12f * density
            isFakeBoldText = true
            color = Color.WHITE
        }
    private val railPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { style = Paint.Style.FILL }

    private var lastStage = STAGE_NONE

    override fun getMovementFlags(
        recyclerView: RecyclerView,
        viewHolder: RecyclerView.ViewHolder,
    ): Int {
        if (isSelectionActive()) return 0
        if (!isSwipeable(viewHolder)) return 0
        val pos = viewHolder.bindingAdapterPosition
        if (pos == RecyclerView.NO_POSITION || resolveSong(pos) == null) return 0
        return makeMovementFlags(0, ItemTouchHelper.LEFT or ItemTouchHelper.RIGHT)
    }

    override fun onMove(
        recyclerView: RecyclerView,
        viewHolder: RecyclerView.ViewHolder,
        target: RecyclerView.ViewHolder,
    ): Boolean = false

    override fun getSwipeThreshold(viewHolder: RecyclerView.ViewHolder): Float {
        // Trigger recovery ourselves on release via onChildDraw/clearView
        return 1.25f
    }

    override fun getSwipeEscapeVelocity(defaultValue: Float): Float = Float.MAX_VALUE

    override fun onSwiped(viewHolder: RecyclerView.ViewHolder, direction: Int) {
        // Never remove rows from non-queue lists
    }

    private fun computeStage(dX: Float): Int =
        when {
            dX >= deepThresholdPx -> STAGE_RIGHT_DEEP
            dX >= shortThresholdPx -> STAGE_RIGHT_SHORT
            dX <= -deepThresholdPx -> STAGE_LEFT_DEEP
            dX <= -shortThresholdPx -> STAGE_LEFT_SHORT
            else -> STAGE_NONE
        }

    override fun onChildDraw(
        c: Canvas,
        recyclerView: RecyclerView,
        viewHolder: RecyclerView.ViewHolder,
        dX: Float,
        dY: Float,
        actionState: Int,
        isCurrentlyActive: Boolean,
    ) {
        if (actionState != ItemTouchHelper.ACTION_STATE_SWIPE) {
            super.onChildDraw(c, recyclerView, viewHolder, dX, dY, actionState, isCurrentlyActive)
            return
        }

        val itemView = viewHolder.itemView
        if (isCurrentlyActive && abs(dX) > 4f * density) {
            recyclerView.parent?.requestDisallowInterceptTouchEvent(true)
        }

        val dampedDx =
            if (dX >= 0f) min(dX * 0.85f, maxVisualDragPx)
            else -min(abs(dX) * 0.85f, maxVisualDragPx)

        val stage = computeStage(dampedDx)
        if (isCurrentlyActive && stage != lastStage) {
            if (stage == STAGE_RIGHT_DEEP || stage == STAGE_LEFT_DEEP) {
                itemView.performHapticFeedback(HapticFeedbackConstants.CONTEXT_CLICK)
            } else if (stage != STAGE_NONE) {
                itemView.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            }
            lastStage = stage
        }

        if (!isCurrentlyActive && lastStage != STAGE_NONE) {
            val pos = viewHolder.bindingAdapterPosition
            val song = if (pos != RecyclerView.NO_POSITION) resolveSong(pos) else null
            val commitStage = lastStage
            lastStage = STAGE_NONE
            if (song != null) {
                itemView.post {
                    when (commitStage) {
                        STAGE_RIGHT_SHORT -> onPlayNext(song)
                        STAGE_RIGHT_DEEP -> onAddToQueue(song)
                        STAGE_LEFT_SHORT -> onToggleLove(song)
                        STAGE_LEFT_DEEP -> onQuickTag(song)
                    }
                }
            }
        }

        if (abs(dampedDx) > 1f) {
            val isDark = context.isNight
            val accent =
                MaterialColors.getColor(
                    itemView,
                    androidx.appcompat.R.attr.colorPrimary,
                    if (isDark) ZuneColorMath.DEFAULT_DARK_MAGENTA else ZuneColorMath.DEFAULT_LIGHT_MAGENTA,
                )
            val surfaceBg =
                MaterialColors.getColor(
                    itemView,
                    MaterialR.attr.colorSurfaceContainer,
                    if (isDark) 0xFF18181C.toInt() else 0xFFEFEDE7.toInt(),
                )
            val progress = (abs(dampedDx) / shortThresholdPx).coerceIn(0f, 1f)
            val isDeep = stage == STAGE_RIGHT_DEEP || stage == STAGE_LEFT_DEEP
            val railColor =
                when (stage) {
                    STAGE_RIGHT_DEEP -> if (isDark) 0xFF34D399.toInt() else 0xFF047857.toInt()
                    STAGE_LEFT_DEEP -> if (isDark) 0xFF38BDF8.toInt() else 0xFF0284C7.toInt()
                    STAGE_RIGHT_SHORT, STAGE_LEFT_SHORT -> accent
                    else -> ColorUtils.blendARGB(surfaceBg, accent, 0.35f)
                }
            bgPaint.color =
                if (stage == STAGE_NONE) surfaceBg
                else ColorUtils.blendARGB(surfaceBg, railColor, if (isDeep) 0.30f else 0.20f)
            railPaint.color = railColor
            labelPaint.color =
                MaterialColors.getColor(
                    itemView,
                    MaterialR.attr.colorOnSurface,
                    if (isDark) Color.WHITE else Color.BLACK,
                )
            labelPaint.alpha = (progress * 255).toInt()

            val top = itemView.top.toFloat()
            val bottom = itemView.bottom.toFloat()
            val centerY = (top + bottom) * 0.5f - (labelPaint.descent() + labelPaint.ascent()) * 0.5f
            val pos = viewHolder.bindingAdapterPosition
            val song = if (pos != RecyclerView.NO_POSITION) resolveSong(pos) else null

            if (dampedDx > 0f) {
                bgRect.set(itemView.left.toFloat(), top, itemView.left + dampedDx, bottom)
                c.drawRect(bgRect, bgPaint)
                c.drawRect(itemView.left.toFloat(), top, itemView.left + 3f * density, bottom, railPaint)
                val label =
                    context.getString(
                        if (isDeep) R.string.lbl_swipe_add_queue else R.string.lbl_swipe_play_next
                    )
                labelPaint.textAlign = Paint.Align.LEFT
                c.drawText(label, itemView.left + textMarginPx, centerY, labelPaint)
            } else {
                bgRect.set(itemView.right + dampedDx, top, itemView.right.toFloat(), bottom)
                c.drawRect(bgRect, bgPaint)
                c.drawRect(itemView.right - 3f * density, top, itemView.right.toFloat(), bottom, railPaint)
                val loved = song != null && isLoved(song)
                val label =
                    context.getString(
                        when {
                            isDeep -> R.string.lbl_swipe_quick_tag
                            loved -> R.string.lbl_swipe_unlove
                            else -> R.string.lbl_swipe_love
                        }
                    )
                labelPaint.textAlign = Paint.Align.RIGHT
                c.drawText(label, itemView.right - textMarginPx, centerY, labelPaint)
            }
        }

        itemView.translationX = dampedDx
    }

    override fun clearView(recyclerView: RecyclerView, viewHolder: RecyclerView.ViewHolder) {
        super.clearView(recyclerView, viewHolder)
        val pos = viewHolder.bindingAdapterPosition
        val commitStage = lastStage
        lastStage = STAGE_NONE
        if (commitStage != STAGE_NONE && pos != RecyclerView.NO_POSITION) {
            val song = resolveSong(pos)
            if (song != null) {
                viewHolder.itemView.post {
                    when (commitStage) {
                        STAGE_RIGHT_SHORT -> onPlayNext(song)
                        STAGE_RIGHT_DEEP -> onAddToQueue(song)
                        STAGE_LEFT_SHORT -> onToggleLove(song)
                        STAGE_LEFT_DEEP -> onQuickTag(song)
                    }
                }
            }
        }
        viewHolder.itemView.translationX = 0f
    }

    private companion object {
        const val STAGE_NONE = 0
        const val STAGE_RIGHT_SHORT = 1
        const val STAGE_RIGHT_DEEP = 2
        const val STAGE_LEFT_SHORT = 3
        const val STAGE_LEFT_DEEP = 4
    }
}
