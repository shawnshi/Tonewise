/*
 * Copyright (c) 2026 Tonewise Project
 * ZunePanoramaHeaderView.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.home

import android.content.Context
import android.content.res.Configuration
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.graphics.Typeface
import android.util.AttributeSet
import android.util.TypedValue
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import androidx.annotation.ColorInt
import androidx.core.graphics.ColorUtils
import com.google.android.material.R as MR
import com.google.android.material.color.MaterialColors
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.util.getAttrColorCompat
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Zune Panorama Level-1 header displaying `quickplay · collection · autodj` on a single horizontal
 * line with active underline indicator, unconstrained horizontal measurement, and accessibility-safe
 * scroll clamping when system font scale exceeds screen width.
 */
class ZunePanoramaHeaderView
@JvmOverloads
constructor(context: Context, attrs: AttributeSet? = null, defStyleAttr: Int = 0) :
    FrameLayout(context, attrs, defStyleAttr) {

    private val hubTitles =
        listOf(
            context.getString(R.string.lbl_hub_quickplay),
            context.getString(R.string.lbl_hub_collection),
            context.getString(R.string.lbl_hub_autodj),
        )
    private val strip: LinearLayout
    private val itemViews = ArrayList<TextView>(hubTitles.size)
    private val indicatorPaint =
        Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.FILL
            color = context.getAttrColorCompat(androidx.appcompat.R.attr.colorPrimary).defaultColor
        }
    private val indicatorHeightPx = 2f * resources.displayMetrics.density
    private val fadeWidthPx = 24f * resources.displayMetrics.density
    private val fadePaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private var fadeShaderColor = Color.TRANSPARENT
    private var fadeSurfaceColor =
        MaterialColors.getColor(this, MR.attr.colorSurface, Color.BLACK)
    private var fadeShaderWidth = -1
    private var fadeShaderRtl = false
    private var currentPosition = 0
    private var currentOffset = 0f

    var onSelectHub: ((Int) -> Unit)? = null

    init {
        clipChildren = true
        clipToPadding = true
        clipToOutline = true
        val density = resources.displayMetrics.density
        val cfg = resources.configuration
        val isCompactLandscape =
            cfg.orientation == Configuration.ORIENTATION_LANDSCAPE && cfg.screenHeightDp < 500
        val startPad = 0
        val endPad = (16f * density).toInt()
        val topPad = (2f * density).toInt()
        val bottomPad = ((if (isCompactLandscape) 2f else 6f) * density).toInt()
        val gap = ((if (isCompactLandscape) 22f else 18f) * density).toInt()
        val minTouchHeight = ((if (isCompactLandscape) 40f else 48f) * density).toInt()
        val titleSizeSp = if (isCompactLandscape) 21f else 26f

        strip =
            LinearLayout(context).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPaddingRelative(startPad, topPad, endPad, bottomPad)
                layoutParams =
                    LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT)
            }

        val activeColor = context.getAttrColorCompat(MR.attr.colorOnSurface).defaultColor
        val lightTypeface = Typeface.create("sans-serif-light", Typeface.NORMAL)
        val rippleAttr = TypedValue()
        val hasRipple =
            context.theme.resolveAttribute(android.R.attr.selectableItemBackground, rippleAttr, true)

        for ((index, label) in hubTitles.withIndex()) {
            val tv =
                TextView(context).apply {
                    text = label
                    typeface = lightTypeface
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, titleSizeSp)
                    letterSpacing = -0.02f
                    includeFontPadding = false
                    maxLines = 1
                    isSingleLine = true
                    ellipsize = null
                    gravity = Gravity.CENTER_VERTICAL
                    minHeight = minTouchHeight
                    setTextColor(activeColor)
                    alpha = if (index == 0) 1f else 0.58f
                    isSelected = index == 0
                    if (hasRipple && rippleAttr.resourceId != 0) {
                        setBackgroundResource(rippleAttr.resourceId)
                    }
                    setPaddingRelative(0, 0, if (index < hubTitles.lastIndex) gap else 0, 0)
                    isClickable = true
                    isFocusable = true
                    setOnClickListener {
                        performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                        onSelectHub?.invoke(index)
                    }
                    androidx.core.view.ViewCompat.setAccessibilityDelegate(
                        this,
                        object : androidx.core.view.AccessibilityDelegateCompat() {
                            override fun onInitializeAccessibilityNodeInfo(
                                host: android.view.View,
                                info: androidx.core.view.accessibility.AccessibilityNodeInfoCompat,
                            ) {
                                super.onInitializeAccessibilityNodeInfo(host, info)
                                info.setCollectionItemInfo(
                                    androidx.core.view.accessibility.AccessibilityNodeInfoCompat.CollectionItemInfoCompat.obtain(
                                        0, 1, index, 1, false, host.isSelected,
                                    )
                                )
                            }
                        },
                    )
                }
            itemViews.add(tv)
            strip.addView(tv)
        }
        androidx.core.view.ViewCompat.setAccessibilityDelegate(
            strip,
            object : androidx.core.view.AccessibilityDelegateCompat() {
                override fun onInitializeAccessibilityNodeInfo(
                    host: android.view.View,
                    info: androidx.core.view.accessibility.AccessibilityNodeInfoCompat,
                ) {
                    super.onInitializeAccessibilityNodeInfo(host, info)
                    info.setCollectionInfo(
                        androidx.core.view.accessibility.AccessibilityNodeInfoCompat.CollectionInfoCompat.obtain(
                            1, hubTitles.size, false,
                        )
                    )
                }
            },
        )
        addView(strip)
    }

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val unconstrainedW = MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED)
        strip.measure(unconstrainedW, heightMeasureSpec)
        val measuredW = resolveSize(strip.measuredWidth, widthMeasureSpec)
        val measuredH = resolveSize(strip.measuredHeight, heightMeasureSpec)
        setMeasuredDimension(measuredW, measuredH)
    }

    override fun onLayout(changed: Boolean, left: Int, top: Int, right: Int, bottom: Int) {
        val isRtl = layoutDirection == LAYOUT_DIRECTION_RTL
        val stripLeft = if (isRtl) width - strip.measuredWidth else 0
        strip.layout(stripLeft, 0, stripLeft + strip.measuredWidth, strip.measuredHeight)
        applyParallaxAndAlpha()
    }

    fun setAccentColor(@ColorInt color: Int) {
        if (indicatorPaint.color == color) return
        indicatorPaint.color = color
        invalidate()
    }

    fun updateScroll(position: Int, positionOffset: Float) {
        currentPosition = position.coerceIn(0, itemViews.lastIndex)
        currentOffset = positionOffset.coerceIn(0f, 1f)
        applyParallaxAndAlpha()
    }

    private fun applyParallaxAndAlpha() {
        if (itemViews.isEmpty()) return
        val idx0 = currentPosition.coerceIn(0, itemViews.lastIndex)
        val continuousPos = (idx0 + currentOffset).coerceIn(0f, itemViews.lastIndex.toFloat())
        val maxScroll = (strip.measuredWidth - width).coerceAtLeast(0)
        if (maxScroll <= 0) {
            strip.translationX = 0f
        } else {
            val denom = itemViews.lastIndex.coerceAtLeast(1).toFloat()
            val dir = if (layoutDirection == LAYOUT_DIRECTION_RTL) 1f else -1f
            strip.translationX = dir * maxScroll * (continuousPos / denom)
        }

        val roundedPos = continuousPos.roundToInt().coerceIn(0, itemViews.lastIndex)
        for ((index, tv) in itemViews.withIndex()) {
            val dist = abs(index - continuousPos).coerceIn(0f, 1f)
            tv.alpha = 1f - 0.42f * dist
            tv.isSelected = index == roundedPos
        }
        invalidate()
    }

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        refreshFadeSurfaceColor()
    }

    override fun onConfigurationChanged(newConfig: Configuration?) {
        super.onConfigurationChanged(newConfig)
        refreshFadeSurfaceColor()
    }

    private fun refreshFadeSurfaceColor() {
        val resolved = MaterialColors.getColor(this, MR.attr.colorSurface, Color.BLACK)
        if (fadeSurfaceColor != resolved) {
            fadeSurfaceColor = resolved
            invalidate()
        }
    }

    override fun dispatchDraw(canvas: Canvas) {
        val save = canvas.save()
        canvas.clipRect(0, 0, width, height)
        try {
            super.dispatchDraw(canvas)
            val needsRightFade = strip.measuredWidth > width && width > fadeWidthPx * 2
            val isRtl = layoutDirection == LAYOUT_DIRECTION_RTL
            if (needsRightFade) {
                if (
                    fadeShaderWidth != width ||
                        fadeShaderRtl != isRtl ||
                        fadeShaderColor != fadeSurfaceColor
                ) {
                    fadeShaderWidth = width
                    fadeShaderRtl = isRtl
                    fadeShaderColor = fadeSurfaceColor
                    val fw = fadeWidthPx.coerceAtMost(width * 0.25f)
                    val transparentSurface = ColorUtils.setAlphaComponent(fadeSurfaceColor, 0)
                    fadePaint.shader =
                        if (isRtl) {
                            LinearGradient(
                                0f,
                                0f,
                                fw,
                                0f,
                                intArrayOf(fadeSurfaceColor, transparentSurface),
                                null,
                                Shader.TileMode.CLAMP,
                            )
                        } else {
                            LinearGradient(
                                width - fw,
                                0f,
                                width.toFloat(),
                                0f,
                                intArrayOf(transparentSurface, fadeSurfaceColor),
                                null,
                                Shader.TileMode.CLAMP,
                            )
                        }
                }
                val fw = fadeWidthPx.coerceAtMost(width * 0.25f)
                if (isRtl) {
                    canvas.drawRect(0f, 0f, fw, height.toFloat(), fadePaint)
                } else {
                    canvas.drawRect(width - fw, 0f, width.toFloat(), height.toFloat(), fadePaint)
                }
            }
            if (itemViews.isEmpty()) return
            val idx0 = currentPosition.coerceIn(0, itemViews.lastIndex)
            val idx1 = (idx0 + 1).coerceAtMost(itemViews.lastIndex)
            val v0 = itemViews[idx0]
            val v1 = itemViews[idx1]
            val w0 = (v0.width - v0.paddingRight - v0.paddingLeft).coerceAtLeast(0).toFloat()
            val w1 = (v1.width - v1.paddingRight - v1.paddingLeft).coerceAtLeast(0).toFloat()
            val x0 = strip.left + v0.left + v0.paddingLeft + strip.translationX
            val x1 = strip.left + v1.left + v1.paddingLeft + strip.translationX
            val left = x0 + (x1 - x0) * currentOffset
            val right = left + w0 + (w1 - w0) * currentOffset
            val bottom = height.toFloat()
            val top = (bottom - indicatorHeightPx).coerceAtLeast(0f)
            if (right > left) {
                canvas.drawRect(left, top, right, bottom, indicatorPaint)
            }
        } finally {
            canvas.restoreToCount(save)
        }
    }
}
