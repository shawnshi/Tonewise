/*
 * Copyright (c) 2026 Tonewise Project
 * CollectionHubFragment.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.home.collection

import android.annotation.SuppressLint
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.LayerDrawable
import android.graphics.drawable.RippleDrawable
import android.os.Bundle
import android.util.TypedValue
import android.view.Gravity
import android.view.HapticFeedbackConstants
import android.view.LayoutInflater
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.view.AccessibilityDelegateCompat
import androidx.core.view.ViewCompat
import androidx.core.view.accessibility.AccessibilityNodeInfoCompat
import androidx.core.view.isVisible
import androidx.fragment.app.Fragment
import androidx.fragment.app.activityViewModels
import androidx.recyclerview.widget.RecyclerView
import com.google.android.material.R as MR
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.databinding.FragmentCollectionHubBinding
import com.shawnshi.tonewise.home.HomeViewModel
import com.shawnshi.tonewise.home.classical.ClassicalHierarchyFragment
import com.shawnshi.tonewise.home.list.AlbumListFragment
import com.shawnshi.tonewise.home.list.ArtistListFragment
import com.shawnshi.tonewise.home.list.ComposerListFragment
import com.shawnshi.tonewise.home.list.ConductorListFragment
import com.shawnshi.tonewise.home.list.GenreListFragment
import com.shawnshi.tonewise.home.list.PlaylistListFragment
import com.shawnshi.tonewise.home.list.SongListFragment
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.ui.ViewBindingFragment
import com.shawnshi.tonewise.ui.ZuneColorMath
import com.shawnshi.tonewise.util.collectImmediately
import com.shawnshi.tonewise.util.getAttrColorCompat
import com.shawnshi.tonewise.util.isNight
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject

/**
 * Zune Level-1 `collection` hub containing the tap-switched Level-2 lowercase sub-pivot strip
 * (`albums · tracks · artists · genres · classical · composers · conductors · playlists`)
 * and child fragment host.
 */
@AndroidEntryPoint
class CollectionHubFragment : ViewBindingFragment<FragmentCollectionHubBinding>() {
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController
    private val homeModel: HomeViewModel by activityViewModels()
    private val pivotViews = LinkedHashMap<CollectionPivot, TextView>()
    private var renderedPivot: CollectionPivot? = null

    override fun onCreateBinding(inflater: LayoutInflater) =
        FragmentCollectionHubBinding.inflate(inflater)

    @SuppressLint("ClickableViewAccessibility")
    override fun onBindingCreated(
        binding: FragmentCollectionHubBinding,
        savedInstanceState: Bundle?,
    ) {
        super.onBindingCreated(binding, savedInstanceState)

        binding.collectionPivotScroll.setOnTouchListener { v, event ->
            val canScroll = v.canScrollHorizontally(1) || v.canScrollHorizontally(-1)
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN, MotionEvent.ACTION_MOVE ->
                    if (canScroll) v.parent?.requestDisallowInterceptTouchEvent(true)
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL ->
                    v.parent?.requestDisallowInterceptTouchEvent(false)
            }
            false
        }
        binding.collectionSortButton.setOnClickListener { v ->
            v.performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
            homeModel.openSortForCurrentPivot()
        }
        if (isCompactLandscape()) {
            val density = resources.displayMetrics.density
            val compactH = (40f * density).toInt()
            val padV = (8f * density).toInt()
            val padH = (12f * density).toInt()
            (binding.collectionPivotScroll.parent as? View)?.minimumHeight = compactH
            binding.collectionSortButton.apply {
                layoutParams =
                    layoutParams.apply {
                        width = (48f * density).toInt()
                        height = compactH
                    }
                setPadding(padH, padV, padH, padV)
            }
        }

        collectImmediately(homeModel.visibleCollectionPivots) { pivots ->
            buildPivotStrip(binding, pivots)
            applyActivePivot(homeModel.collectionPivot.value)
        }
        collectImmediately(homeModel.collectionPivot, ::applyActivePivot)
        collectImmediately(dynamicAccentController.activeAccentArgb) { _ ->
            refreshPivotStyling(homeModel.collectionPivot.value)
        }
    }

    override fun onDestroyBinding(binding: FragmentCollectionHubBinding) {
        super.onDestroyBinding(binding)
        pivotViews.clear()
        renderedPivot = null
    }

    private fun isCompactLandscape(): Boolean {
        val cfg = resources.configuration
        return cfg.orientation == Configuration.ORIENTATION_LANDSCAPE && cfg.screenHeightDp < 500
    }

    private fun buildPivotStrip(
        binding: FragmentCollectionHubBinding,
        pivots: List<CollectionPivot>,
    ) {
        val context = requireContext()
        val density = resources.displayMetrics.density
        val compact = isCompactLandscape()
        val padH = ((if (compact) 12f else 10f) * density).toInt()
        val textSp = if (compact) 14f else 15f
        val minH = ((if (compact) 40f else 48f) * density).toInt()
        val mediumFace = Typeface.create("sans-serif-medium", Typeface.NORMAL)

        binding.collectionPivotStrip.removeAllViews()
        pivotViews.clear()

        for ((index, pivot) in pivots.withIndex()) {
            val tv =
                TextView(context).apply {
                    text = pivot.label
                    typeface = mediumFace
                    setTextSize(TypedValue.COMPLEX_UNIT_SP, textSp)
                    gravity = Gravity.CENTER_VERTICAL
                    minimumHeight = minH
                    setPadding(padH, 0, padH, 0)
                    layoutParams =
                        LinearLayout.LayoutParams(
                            LinearLayout.LayoutParams.WRAP_CONTENT,
                            LinearLayout.LayoutParams.MATCH_PARENT,
                        )
                    isClickable = true
                    isFocusable = true
                    setOnClickListener {
                        performHapticFeedback(HapticFeedbackConstants.CLOCK_TICK)
                        if (homeModel.collectionPivot.value == pivot) {
                            scrollActiveChildToTop()
                        } else {
                            homeModel.selectCollectionPivot(pivot)
                        }
                    }
                }
            ViewCompat.setAccessibilityDelegate(
                tv,
                object : AccessibilityDelegateCompat() {
                    override fun onInitializeAccessibilityNodeInfo(
                        host: View,
                        info: AccessibilityNodeInfoCompat,
                    ) {
                        super.onInitializeAccessibilityNodeInfo(host, info)
                        info.setCollectionItemInfo(
                            AccessibilityNodeInfoCompat.CollectionItemInfoCompat.obtain(
                                0,
                                1,
                                index,
                                1,
                                false,
                                host.isSelected,
                            )
                        )
                    }
                },
            )
            pivotViews[pivot] = tv
            binding.collectionPivotStrip.addView(tv)
        }
    }

    private fun resolveActiveAccentColor(): Int {
        val context = requireContext()
        val raw =
            if (uiSettings.enableDynamicCoverAccent) {
                dynamicAccentController.activeAccentArgb.value
            } else {
                null
            }
        val seed = raw ?: context.getAttrColorCompat(androidx.appcompat.R.attr.colorPrimary).defaultColor
        return ZuneColorMath.clampAccentInkForTheme(seed, context.isNight)
    }

    private fun refreshPivotStyling(pivot: CollectionPivot) {
        val context = requireContext()
        val activeColor = resolveActiveAccentColor()
        val mutedColor = context.getAttrColorCompat(MR.attr.colorOnSurfaceVariant).defaultColor
        val rippleColor =
            context
                .getAttrColorCompat(androidx.appcompat.R.attr.colorControlHighlight)
                .defaultColor
        val underlinePx = (2f * resources.displayMetrics.density).toInt().coerceAtLeast(1)

        for ((item, tv) in pivotViews) {
            val selected = item == pivot
            tv.setTextColor(if (selected) activeColor else mutedColor)
            tv.alpha = if (selected) 1f else 0.85f
            tv.isSelected = selected
            val existingLayer = (tv.background as? RippleDrawable)?.findDrawableByLayerId(android.R.id.background) as? LayerDrawable
            val existingBar = existingLayer?.getDrawable(1) as? GradientDrawable
            if (existingBar != null && existingLayer.numberOfLayers == 2) {
                existingBar.setColor(if (selected) activeColor else Color.TRANSPARENT)
                tv.invalidate()
                continue
            }
            val bar =
                GradientDrawable().apply {
                    shape = GradientDrawable.RECTANGLE
                    setColor(if (selected) activeColor else Color.TRANSPARENT)
                }
            val content =
                LayerDrawable(arrayOf(ColorDrawable(Color.TRANSPARENT), bar)).apply {
                    setLayerGravity(1, Gravity.BOTTOM or Gravity.FILL_HORIZONTAL)
                    setLayerHeight(1, underlinePx)
                }
            val mask = ColorDrawable(Color.WHITE)
            val ripple = RippleDrawable(ColorStateList.valueOf(rippleColor), content, mask)
            ripple.setId(0, android.R.id.background)
            tv.background = ripple
        }
    }

    private fun applyActivePivot(pivot: CollectionPivot) {
        val binding = requireBinding()
        refreshPivotStyling(pivot)

        val sortable = pivot.musicType != null
        binding.collectionSortButton.visibility = if (sortable) View.VISIBLE else View.INVISIBLE
        binding.collectionSortButton.isEnabled = sortable

        val selectedView = pivotViews[pivot]
        if (selectedView != null) {
            binding.collectionPivotScroll.post {
                val scrollWidth = binding.collectionPivotScroll.width
                val centerTarget =
                    selectedView.left - (scrollWidth - selectedView.width) / 2
                binding.collectionPivotScroll.smoothScrollTo(centerTarget.coerceAtLeast(0), 0)
            }
        }

        val targetTag = "pivot_${pivot.name}"
        if (renderedPivot == pivot && childFragmentManager.findFragmentByTag(targetTag)?.isVisible == true) {
            return
        }
        renderedPivot = pivot
        val tx = childFragmentManager.beginTransaction()
        if (!childFragmentManager.isStateSaved) {
            tx.setCustomAnimations(android.R.anim.fade_in, android.R.anim.fade_out)
        }
        for (existing in childFragmentManager.fragments) {
            if (existing.tag != targetTag && existing.isVisible) {
                tx.hide(existing)
                tx.setMaxLifecycle(existing, androidx.lifecycle.Lifecycle.State.STARTED)
            }
        }
        val cached = childFragmentManager.findFragmentByTag(targetTag)
        if (cached != null) {
            tx.show(cached)
            tx.setMaxLifecycle(cached, androidx.lifecycle.Lifecycle.State.RESUMED)
        } else {
            val fragment: Fragment =
                when (pivot) {
                    CollectionPivot.ALBUMS -> AlbumListFragment()
                    CollectionPivot.TRACKS -> SongListFragment()
                    CollectionPivot.ARTISTS -> ArtistListFragment()
                    CollectionPivot.GENRES -> GenreListFragment()
                    CollectionPivot.CLASSICAL -> ClassicalHierarchyFragment()
                    CollectionPivot.COMPOSERS -> ComposerListFragment()
                    CollectionPivot.CONDUCTORS -> ConductorListFragment()
                    CollectionPivot.PLAYLISTS -> PlaylistListFragment()
                }
            tx.add(R.id.collection_fragment_container, fragment, targetTag)
            tx.setMaxLifecycle(fragment, androidx.lifecycle.Lifecycle.State.RESUMED)
        }
        tx.commitNowAllowingStateLoss()
    }

    private fun scrollActiveChildToTop() {
        val activeTag = "pivot_${homeModel.collectionPivot.value.name}"
        val activeFragment =
            childFragmentManager.findFragmentByTag(activeTag)
                ?: childFragmentManager.fragments.firstOrNull { it.isVisible }
                ?: return
        val recycler = findFirstRecyclerView(activeFragment.view) ?: return
        recycler.smoothScrollToPosition(0)
    }

    private fun findFirstRecyclerView(root: View?): RecyclerView? {
        if (root == null) return null
        if (root is RecyclerView) return root
        if (root is ViewGroup) {
            for (i in 0 until root.childCount) {
                val found = findFirstRecyclerView(root.getChildAt(i))
                if (found != null) return found
            }
        }
        return null
    }
}
