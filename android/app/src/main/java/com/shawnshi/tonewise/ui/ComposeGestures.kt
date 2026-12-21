/*
 * Copyright (c) 2026 Tonewise Project
 * ComposeGestures.kt is part of Tonewise.
 */

package com.shawnshi.tonewise.ui

import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.composed
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.input.nestedscroll.NestedScrollConnection
import androidx.compose.ui.input.nestedscroll.NestedScrollSource
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.LocalView
import kotlin.math.abs

/**
 * Prevents an ancestor ViewPager2 (e.g., HomeFragment Panorama pager) from hijacking
 * horizontal drags inside nested Compose chip rows, carousels, or version switchers.
 */
fun Modifier.disallowParentPagerIntercept(): Modifier = composed {
    val hostView = LocalView.current
    val connection =
        remember(hostView) {
            object : NestedScrollConnection {
                override fun onPreScroll(available: Offset, source: NestedScrollSource): Offset {
                    if (abs(available.x) > abs(available.y) && abs(available.x) > 0.5f) {
                        hostView.parent?.requestDisallowInterceptTouchEvent(true)
                    }
                    return Offset.Zero
                }
            }
        }
    this.nestedScroll(connection)
}
