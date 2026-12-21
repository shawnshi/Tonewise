/*
 * Copyright (c) 2026 Tonewise Project
 * ZuneMosaicBackdropView.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.playback.ui

import android.animation.ValueAnimator
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.RadialGradient
import android.graphics.Rect
import android.graphics.RectF
import android.graphics.Shader
import android.util.AttributeSet
import android.view.View
import android.view.animation.LinearInterpolator
import androidx.core.graphics.ColorUtils
import coil3.ImageLoader
import coil3.request.ImageRequest
import coil3.request.SuccessResult
import coil3.request.allowHardware
import coil3.toBitmap
import com.google.android.material.R as MaterialR
import com.google.android.material.color.MaterialColors
import com.shawnshi.tonewise.ui.ZuneColorMath
import kotlin.math.max
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.oxycblt.musikr.covers.Cover

/**
 * Low-opacity edge-to-edge 0dp square album-cover mosaic backdrop rendered behind Now Playing,
 * overlaid with a directional surface scrim to preserve WCAG contrast for foreground typography.
 */
class ZuneMosaicBackdropView
@JvmOverloads
constructor(context: Context, attrs: AttributeSet? = null, defStyleAttr: Int = 0) :
    View(context, attrs, defStyleAttr) {

    private var tiles: List<Bitmap> = emptyList()
    private var lastSignature: String? = null
    private var loadJob: Job? = null
    private var isDarkSurface: Boolean = true
    private var isSheetExpanded: Boolean = false
    private var panOffsetPx: Float = 0f
    private var panAnimator: ValueAnimator? = null
    private var ambientEnabled: Boolean = false
    private var ambientSeedArgb: Int? = null
    private var transitionFromSeed: Int? = null
    private var transitionFraction: Float = 1f
    private var ambientCrossfadeAnimator: ValueAnimator? = null

    private val tilePaint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val scrimPaint = Paint()
    private val ambientPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val ambientSecondaryPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val ambientScrimPaint = Paint()
    private var lastScrimHeight = -1
    private var lastScrimBaseColor = 0
    private var cachedBaseColor: Int = Color.BLACK
    private var cachedColorValid: Boolean = false
    private var lastAmbW = -1
    private var lastAmbH = -1
    private var lastAmbBaseColor = 0
    private var lastAmbSeed = 0
    private var lastAmbDark = false
    private var mosaicCacheBitmap: Bitmap? = null
    private var lastMosaicW = -1
    private var lastMosaicH = -1
    private var lastMosaicDark = false
    private var lastMosaicSig: String? = null
    private var mosaicBuildScope: CoroutineScope? = null
    private var mosaicBuildJob: Job? = null
    private var mosaicBuildGen = 0L
    private var inFlightMosaicKey: String? = null
    private val mosaicDestRect = RectF()
    private val bitmapBlitPaint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val dstRect = RectF()
    private val srcRect = Rect()

    fun submitCovers(
        imageLoader: ImageLoader,
        covers: List<Cover>,
        darkSurface: Boolean,
        scope: CoroutineScope,
    ) {
        val sample = covers.distinctBy { it.id }.take(36)
        val signature = "${darkSurface}:${sample.joinToString(",") { it.id }}"
        isDarkSurface = darkSurface
        tilePaint.alpha = if (darkSurface) 36 else 26 // ~14% dark / ~10% light
        if (signature == lastSignature) {
            invalidate()
            return
        }
        lastSignature = signature
        cachedColorValid = false
        mosaicCacheBitmap?.let { if (!it.isRecycled) it.recycle() }
        mosaicCacheBitmap = null
        loadJob?.cancel()
        if (sample.isEmpty()) {
            tiles = emptyList()
            invalidate()
            return
        }

        val appContext = context.applicationContext
        loadJob =
            scope.launch {
                val decoded =
                    withContext(Dispatchers.IO) {
                        val list = ArrayList<Bitmap>(sample.size)
                        for (cover in sample) {
                            val req =
                                ImageRequest.Builder(appContext)
                                    .data(cover)
                                    .size(96, 96)
                                    .allowHardware(false)
                                    .build()
                            val res = runCatching { imageLoader.execute(req) }.getOrNull()
                            if (res is SuccessResult) {
                                list.add(res.image.toBitmap())
                            }
                        }
                        list
                    }
                tiles = decoded
                invalidate()
                maybeStartPanAnimator()
            }
    }

    override fun onAttachedToWindow() {
        super.onAttachedToWindow()
        cachedColorValid = false
        maybeStartPanAnimator()
    }

    override fun onConfigurationChanged(newConfig: android.content.res.Configuration?) {
        super.onConfigurationChanged(newConfig)
        cachedColorValid = false
        invalidate()
    }

    override fun onVisibilityChanged(changedView: View, visibility: Int) {
        super.onVisibilityChanged(changedView, visibility)
        maybeStartPanAnimator()
    }

    override fun onWindowVisibilityChanged(visibility: Int) {
        super.onWindowVisibilityChanged(visibility)
        maybeStartPanAnimator()
    }

    override fun onDetachedFromWindow() {
        panAnimator?.cancel()
        panAnimator = null
        ambientCrossfadeAnimator?.cancel()
        ambientCrossfadeAnimator = null
        loadJob?.cancel()
        loadJob = null
        mosaicBuildJob?.cancel()
        mosaicBuildJob = null
        mosaicBuildScope?.cancel()
        mosaicBuildScope = null
        inFlightMosaicKey = null
        mosaicCacheBitmap?.let { if (!it.isRecycled) it.recycle() }
        mosaicCacheBitmap = null
        super.onDetachedFromWindow()
    }

    private var isPlaybackActive = false

    fun setPlaybackSheetExpanded(expanded: Boolean) {
        if (isSheetExpanded == expanded) return
        isSheetExpanded = expanded
        maybeStartPanAnimator()
    }

    fun setPlaybackActive(active: Boolean) {
        if (isPlaybackActive == active) return
        isPlaybackActive = active
        maybeStartPanAnimator()
    }

    /**
     * Switches between a soft cover-derived radial glow ([enabled] = true) and the classic
     * 36-cover scrolling Zune mosaic ([enabled] = false).
     */
    fun setAmbientBackdrop(enabled: Boolean, seedArgb: Int?) {
        if (ambientEnabled == enabled && ambientSeedArgb == seedArgb) return
        val prevSeed = ambientSeedArgb
        ambientEnabled = enabled
        ambientSeedArgb = seedArgb
        lastAmbW = -1
        maybeStartPanAnimator()
        ambientCrossfadeAnimator?.cancel()
        ambientCrossfadeAnimator = null
        if (enabled && prevSeed != null && seedArgb != null && prevSeed != seedArgb && isAttachedToWindow && ValueAnimator.areAnimatorsEnabled()) {
            transitionFromSeed = prevSeed
            transitionFraction = 0f
            ambientCrossfadeAnimator =
                ValueAnimator.ofFloat(0f, 1f).apply {
                    duration = 320L
                    interpolator = android.view.animation.DecelerateInterpolator()
                    addUpdateListener { anim ->
                        transitionFraction = anim.animatedValue as Float
                        lastAmbW = -1
                        invalidate()
                    }
                    start()
                }
        } else {
            transitionFromSeed = null
            transitionFraction = 1f
            invalidate()
        }
    }

    private fun maybeStartPanAnimator() {
        if (
            ambientEnabled ||
                !isAttachedToWindow ||
                !isShown ||
                !isSheetExpanded ||
                !isPlaybackActive ||
                windowVisibility != View.VISIBLE ||
                tiles.isEmpty() ||
                !ValueAnimator.areAnimatorsEnabled()
        ) {
            panAnimator?.cancel()
            panAnimator = null
            return
        }
        if (panAnimator != null) return
        val maxDrift = resources.displayMetrics.density * 28f
        var lastInvalidatedOffset = Float.NaN
        panAnimator =
            ValueAnimator.ofFloat(0f, maxDrift).apply {
                duration = 26_000L
                repeatCount = ValueAnimator.INFINITE
                repeatMode = ValueAnimator.REVERSE
                interpolator = LinearInterpolator()
                addUpdateListener { anim ->
                    val next = anim.animatedValue as Float
                    panOffsetPx = next
                    if (lastInvalidatedOffset.isNaN() || kotlin.math.abs(next - lastInvalidatedOffset) >= 0.5f) {
                        lastInvalidatedOffset = next
                        invalidate()
                    }
                }
                start()
            }
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        val w = width
        val h = height
        if (w <= 0 || h <= 0) return

        if (!cachedColorValid) {
            val fallbackColor = if (isDarkSurface) Color.BLACK else Color.WHITE
            cachedBaseColor = MaterialColors.getColor(this, MaterialR.attr.colorSurface, fallbackColor)
            cachedColorValid = true
        }
        val baseColor = cachedBaseColor
        if (!ambientEnabled) {
            canvas.drawColor(baseColor)
        }

        if (ambientEnabled) {
            val targetSeed =
                ambientSeedArgb
                    ?: if (isDarkSurface) Color.parseColor("#8A6D3B") else Color.parseColor("#3B6E8C")
            val fromSeed = transitionFromSeed
            val seed =
                if (fromSeed != null && transitionFraction < 1f) {
                    ColorUtils.blendARGB(fromSeed, targetSeed, transitionFraction)
                } else {
                    targetSeed
                }
            if (w != lastAmbW || h != lastAmbH || baseColor != lastAmbBaseColor || seed != lastAmbSeed || isDarkSurface != lastAmbDark) {
                lastAmbW = w
                lastAmbH = h
                lastAmbBaseColor = baseColor
                lastAmbSeed = seed
                lastAmbDark = isDarkSurface
                val glowAlpha = if (isDarkSurface) 0.28f else 0.18f
                val midAlpha = if (isDarkSurface) 0.12f else 0.08f
                val glowColor = ColorUtils.blendARGB(baseColor, seed or 0xFF000000.toInt(), glowAlpha)
                val midColor = ColorUtils.blendARGB(baseColor, seed or 0xFF000000.toInt(), midAlpha)
                ambientPaint.shader =
                    RadialGradient(
                        w * 0.28f,
                        h * 0.24f,
                        max(w, h) * 0.66f,
                        intArrayOf(glowColor, midColor, baseColor),
                        floatArrayOf(0f, 0.55f, 1f),
                        Shader.TileMode.CLAMP,
                    )

                val hsl = ZuneColorMath.rgbToHsl(seed or 0xFF000000.toInt())
                val shiftedSeed = ZuneColorMath.hslToRgb((hsl[0] + 28f) % 360f, (hsl[1] * 0.85f).coerceIn(0f, 1f), hsl[2])
                val secAlpha = if (isDarkSurface) 0.18f else 0.11f
                val secColor = ColorUtils.setAlphaComponent(shiftedSeed, (secAlpha * 255f).toInt())
                val secMid = ColorUtils.setAlphaComponent(shiftedSeed, (secAlpha * 0.35f * 255f).toInt())
                ambientSecondaryPaint.shader =
                    RadialGradient(
                        w * 0.78f,
                        h * 0.68f,
                        max(w, h) * 0.62f,
                        intArrayOf(secColor, secMid, Color.TRANSPARENT),
                        floatArrayOf(0f, 0.52f, 1f),
                        Shader.TileMode.CLAMP,
                    )

                val topScrim = ColorUtils.setAlphaComponent(baseColor, if (isDarkSurface) 105 else 90)
                val midScrim = ColorUtils.setAlphaComponent(baseColor, if (isDarkSurface) 36 else 28)
                val botScrim = ColorUtils.setAlphaComponent(baseColor, if (isDarkSurface) 150 else 135)
                ambientScrimPaint.shader =
                    LinearGradient(
                        0f,
                        0f,
                        0f,
                        h.toFloat(),
                        intArrayOf(topScrim, midScrim, botScrim),
                        floatArrayOf(0f, 0.44f, 1f),
                        Shader.TileMode.CLAMP,
                    )
            }
            canvas.drawRect(0f, 0f, w.toFloat(), h.toFloat(), ambientPaint)
            canvas.drawRect(0f, 0f, w.toFloat(), h.toFloat(), ambientSecondaryPaint)
            canvas.drawRect(0f, 0f, w.toFloat(), h.toFloat(), ambientScrimPaint)
            return
        }

        if (tiles.isNotEmpty()) {
            val maxDriftPx = (resources.displayMetrics.density * 28f).toInt() + 4
            val curSig = lastSignature
            val needsRebuild =
                mosaicCacheBitmap == null ||
                    mosaicCacheBitmap?.isRecycled == true ||
                    lastMosaicW != w ||
                    lastMosaicH != h ||
                    lastMosaicDark != isDarkSurface ||
                    lastMosaicSig != curSig
            if (needsRebuild) {
                val buildKey = "$w:$h:$isDarkSurface:$curSig"
                if (inFlightMosaicKey != buildKey) {
                    inFlightMosaicKey = buildKey
                    val gen = ++mosaicBuildGen
                    val tilesSnapshot = tiles
                    val alphaSnapshot = tilePaint.alpha
                    val cols = if (w > h) 8 else 5
                    val cell = (w.toFloat() / cols).coerceAtLeast(1f)
                    val rows = (h / cell).toInt() + 2
                    val cacheW = (w + maxDriftPx + cell.toInt() * 2).coerceAtLeast(w)
                    val cacheScale = 0.4f
                    val scaledW = (cacheW * cacheScale).toInt().coerceAtLeast(1)
                    val scaledH = (h * cacheScale).toInt().coerceAtLeast(1)
                    mosaicBuildJob?.cancel()
                    val scope = mosaicBuildScope ?: CoroutineScope(SupervisorJob() + Dispatchers.Default).also { mosaicBuildScope = it }
                    mosaicBuildJob =
                        scope.launch {
                            val offscreen = Bitmap.createBitmap(scaledW, scaledH, Bitmap.Config.ARGB_8888)
                            val cCanvas = Canvas(offscreen)
                            cCanvas.scale(cacheScale, cacheScale)
                            val localPaint = Paint(Paint.FILTER_BITMAP_FLAG).apply { alpha = alphaSnapshot }
                            val localSrc = Rect()
                            val localDst = RectF()
                            var idx = 0
                            for (r in 0 until rows) {
                                for (c in -1 until cols + 1) {
                                    val bmp = tilesSnapshot[idx % tilesSnapshot.size]
                                    idx++
                                    if (bmp.isRecycled) continue
                                    val left = (c + 1) * cell
                                    val top = r * cell
                                    localDst.set(left, top, left + cell, top + cell)
                                    localSrc.set(0, 0, bmp.width, bmp.height)
                                    cCanvas.drawBitmap(bmp, localSrc, localDst, localPaint)
                                }
                            }
                            post {
                                if (gen != mosaicBuildGen || !isAttachedToWindow) {
                                    if (!offscreen.isRecycled) offscreen.recycle()
                                    return@post
                                }
                                mosaicCacheBitmap?.let { if (!it.isRecycled) it.recycle() }
                                mosaicCacheBitmap = offscreen
                                lastMosaicW = w
                                lastMosaicH = h
                                lastMosaicDark = isDarkSurface
                                lastMosaicSig = curSig
                                inFlightMosaicKey = null
                                invalidate()
                            }
                        }
                }
            }
            val baked = mosaicCacheBitmap
            if (baked != null && !baked.isRecycled) {
                val cell = (w.toFloat() / (if (w > h) 8 else 5)).coerceAtLeast(1f)
                val destW = (w + maxDriftPx + cell * 2f).coerceAtLeast(w.toFloat())
                val left = -(cell + panOffsetPx)
                mosaicDestRect.set(left, 0f, left + destW, h.toFloat())
                canvas.drawBitmap(baked, null, mosaicDestRect, bitmapBlitPaint)
            }
        }

        if (lastScrimHeight != h || lastScrimBaseColor != baseColor) {
            lastScrimHeight = h
            lastScrimBaseColor = baseColor
            val edgeAlpha = if (isDarkSurface) 235 else 240
            val midAlpha = if (isDarkSurface) 175 else 190
            val r = Color.red(baseColor)
            val g = Color.green(baseColor)
            val b = Color.blue(baseColor)
            scrimPaint.shader =
                LinearGradient(
                    0f,
                    0f,
                    0f,
                    h.toFloat(),
                    intArrayOf(
                        Color.argb(edgeAlpha, r, g, b),
                        Color.argb(midAlpha, r, g, b),
                        Color.argb(edgeAlpha, r, g, b),
                    ),
                    floatArrayOf(0f, 0.42f, 1f),
                    Shader.TileMode.CLAMP,
                )
        }
        canvas.drawRect(0f, 0f, w.toFloat(), h.toFloat(), scrimPaint)
    }
}
