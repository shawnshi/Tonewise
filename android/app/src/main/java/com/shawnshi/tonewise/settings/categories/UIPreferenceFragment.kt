/*
 * Copyright (c) 2023 Auxio Project
 * UIPreferenceFragment.kt is part of Auxio.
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
 
package com.shawnshi.tonewise.settings.categories

import android.content.res.Configuration
import android.view.View
import androidx.appcompat.app.AppCompatDelegate
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.ComposeView
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.ViewCompositionStrategy
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.navigation.fragment.findNavController
import androidx.preference.Preference
import com.shawnshi.tonewise.R
import com.shawnshi.tonewise.settings.BasePreferenceFragment
import com.shawnshi.tonewise.settings.ui.WrappedDialogPreference
import com.shawnshi.tonewise.ui.DynamicAccentController
import com.shawnshi.tonewise.ui.LocalTonewiseAccentInk
import com.shawnshi.tonewise.ui.MobileUiExperienceLogic
import com.shawnshi.tonewise.ui.TonewiseComposeTheme
import com.shawnshi.tonewise.ui.UISettings
import com.shawnshi.tonewise.util.isNight
import com.shawnshi.tonewise.util.navigateSafe
import dagger.hilt.android.AndroidEntryPoint
import javax.inject.Inject
import timber.log.Timber as L

/**
 * Display preferences with visual dual-field optical theme swatch cards.
 */
@AndroidEntryPoint
class UIPreferenceFragment : BasePreferenceFragment(R.xml.preferences_ui) {
    @Inject lateinit var uiSettings: UISettings
    @Inject lateinit var dynamicAccentController: DynamicAccentController

    override fun onSetupHeaderCompose(composeView: ComposeView) {
        composeView.visibility = View.VISIBLE
        composeView.setViewCompositionStrategy(ViewCompositionStrategy.DisposeOnViewTreeLifecycleDestroyed)
        composeView.setContent {
            val activeAccent by dynamicAccentController.activeAccentArgb.collectAsStateWithLifecycle()
            var activePresetId by
                remember {
                    mutableStateOf(
                        MobileUiExperienceLogic.resolveThemeSwatchPresetId(
                            uiSettings.theme,
                            uiSettings.useBlackTheme,
                        )
                    )
                }

            TonewiseComposeTheme(
                roundMode = uiSettings.roundMode,
                dynamicAccentArgb = if (uiSettings.enableDynamicCoverAccent) activeAccent else null,
            ) {
                val accentInk = LocalTonewiseAccentInk.current
                val cfg = LocalConfiguration.current
                val wide =
                    cfg.orientation == Configuration.ORIENTATION_LANDSCAPE && cfg.screenWidthDp >= 600
                val swatches =
                    listOf(
                        ThemeSwatchSpec(
                            id = "oled_black",
                            title = stringResource(R.string.lbl_settings_theme_oled),
                            subtitle = stringResource(R.string.lbl_settings_theme_oled_sub),
                            leftBg = Color(0xFF000000),
                            rightBg = Color(0xFF000000),
                            ink = Color(0xFFF4F4F6),
                        ),
                        ThemeSwatchSpec(
                            id = "studio_slate",
                            title = stringResource(R.string.lbl_settings_theme_slate),
                            subtitle = stringResource(R.string.lbl_settings_theme_slate_sub),
                            leftBg = Color(0xFF09090B),
                            rightBg = Color(0xFF18181C),
                            ink = Color(0xFFF4F4F6),
                        ),
                        ThemeSwatchSpec(
                            id = "warm_paper",
                            title = stringResource(R.string.lbl_settings_theme_paper),
                            subtitle = stringResource(R.string.lbl_settings_theme_paper_sub),
                            leftBg = Color(0xFFF7F6F2),
                            rightBg = Color(0xFFEFEDE7),
                            ink = Color(0xFF141413),
                        ),
                        ThemeSwatchSpec(
                            id = "system",
                            title = stringResource(R.string.lbl_settings_theme_system),
                            subtitle = stringResource(R.string.lbl_settings_theme_system_sub),
                            leftBg = Color(0xFF09090B),
                            rightBg = Color(0xFFF7F6F2),
                            ink = Color(0xFF141413),
                        ),
                    )

                fun applyPreset(presetId: String) {
                    val (targetMode, targetBlack) =
                        when (presetId) {
                            "oled_black" -> AppCompatDelegate.MODE_NIGHT_YES to true
                            "studio_slate" -> AppCompatDelegate.MODE_NIGHT_YES to false
                            "warm_paper" -> AppCompatDelegate.MODE_NIGHT_NO to uiSettings.useBlackTheme
                            else -> AppCompatDelegate.MODE_NIGHT_FOLLOW_SYSTEM to uiSettings.useBlackTheme
                        }
                    activePresetId = presetId
                    uiSettings.theme = targetMode
                    uiSettings.useBlackTheme = targetBlack
                    AppCompatDelegate.setDefaultNightMode(targetMode)
                    requireActivity().recreate()
                }

                Surface(color = MaterialTheme.colorScheme.surface) {
                    Column(
                        modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp),
                    ) {
                        Text(
                            text = stringResource(R.string.lbl_settings_header_themes),
                            style = MaterialTheme.typography.titleSmall,
                            color = accentInk,
                        )
                        val rows = if (wide) listOf(swatches) else swatches.chunked(2)
                        for (row in rows) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                            ) {
                                for (spec in row) {
                                    ThemeSwatchCard(
                                        spec = spec,
                                        isSelected = activePresetId == spec.id,
                                        accentInk = accentInk,
                                        onClick = { applyPreset(spec.id) },
                                        modifier = Modifier.weight(1f),
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    override fun onOpenDialogPreference(preference: WrappedDialogPreference) {
        if (preference.key == getString(R.string.set_key_accent)) {
            L.d("Navigating to accent dialog")
            findNavController().navigateSafe(UIPreferenceFragmentDirections.accentSettings())
        }
    }

    override fun onSetupPreference(preference: Preference) {
        when (preference.key) {
            getString(R.string.set_key_theme) -> {
                L.d("Configuring theme setting")
                preference.onPreferenceChangeListener =
                    Preference.OnPreferenceChangeListener { _, _ ->
                        L.d("Theme changed, recreating")
                        requireActivity().recreate()
                        true
                    }
            }
            getString(R.string.set_key_accent) -> {
                L.d("Configuring accent setting")
                preference.summary = getString(uiSettings.accent.name)
            }
            getString(R.string.set_key_black_theme) -> {
                L.d("Configuring black theme setting")
                preference.onPreferenceChangeListener =
                    Preference.OnPreferenceChangeListener { _, _ ->
                        val activity = requireActivity()
                        if (activity.isNight) {
                            L.d("Black theme changed in night mode, recreating")
                            activity.recreate()
                        }

                        true
                    }
            }
            getString(R.string.set_key_round_mode) -> {
                L.d("Configuring round mode setting")
                preference.onPreferenceChangeListener =
                    Preference.OnPreferenceChangeListener { _, _ ->
                        L.d("Round mode changed, recreating")
                        view?.post { activity?.recreate() }
                        true
                    }
            }
            getString(R.string.set_key_dynamic_cover_accent) -> {
                preference.onPreferenceChangeListener =
                    Preference.OnPreferenceChangeListener { _, newValue ->
                        if (newValue == false) {
                            dynamicAccentController.clear()
                        }
                        true
                    }
            }
        }
    }
}

private data class ThemeSwatchSpec(
    val id: String,
    val title: String,
    val subtitle: String,
    val leftBg: Color,
    val rightBg: Color,
    val ink: Color,
)

@Composable
private fun ThemeSwatchCard(
    spec: ThemeSwatchSpec,
    isSelected: Boolean,
    accentInk: Color,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Column(
        modifier =
            modifier
                .clip(MaterialTheme.shapes.small)
                .background(MaterialTheme.colorScheme.surfaceContainerLow, MaterialTheme.shapes.small)
                .border(
                    width = if (isSelected) 1.5.dp else 1.dp,
                    color = if (isSelected) accentInk else MaterialTheme.colorScheme.outlineVariant,
                    shape = MaterialTheme.shapes.small,
                )
                .clickable(onClick = onClick)
                .padding(8.dp),
        verticalArrangement = Arrangement.spacedBy(6.dp),
    ) {
        Row(modifier = Modifier.fillMaxWidth().height(34.dp).border(0.5.dp, MaterialTheme.colorScheme.outlineVariant)) {
            Box(modifier = Modifier.weight(1f).fillMaxHeight().background(spec.leftBg)) {
                Box(
                    modifier =
                        Modifier.align(Alignment.CenterStart)
                            .padding(start = 6.dp)
                            .size(6.dp)
                            .background(MaterialTheme.colorScheme.primary)
                )
            }
            Box(modifier = Modifier.weight(1f).fillMaxHeight().background(spec.rightBg)) {
                if (isSelected) {
                    Text(
                        text = stringResource(R.string.lbl_settings_theme_active),
                        fontSize = 9.sp,
                        fontWeight = FontWeight.SemiBold,
                        color = accentInk,
                        maxLines = 1,
                        modifier = Modifier.align(Alignment.CenterEnd).padding(end = 4.dp),
                    )
                }
            }
        }
        Column(verticalArrangement = Arrangement.spacedBy(1.dp)) {
            Text(
                text = spec.title,
                style = MaterialTheme.typography.labelLarge,
                fontWeight = FontWeight.SemiBold,
                color = MaterialTheme.colorScheme.onSurface,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            Text(
                text = spec.subtitle,
                style = MaterialTheme.typography.labelSmall.copy(fontFamily = FontFamily.Monospace),
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
        }
    }
}
