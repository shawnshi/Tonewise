using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Tonewise.Desktop.Models;
using Tonewise.Desktop.Motion;
using Tonewise.SyncHost.Workbench;
using Windows.UI;

namespace Tonewise.Desktop;

public sealed partial class MainWindow : Window
{
    private double _seekHoverFraction = -1.0;
    private string? _lastHighlightedTrackListUid;
    private readonly SolidColorBrush _transparentHeaderBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _darkHoverBrush = new(Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A));
    private readonly SolidColorBrush _lightHoverBrush = new(Color.FromArgb(0xFF, 0xEA, 0xEA, 0xEA));
    private readonly SolidColorBrush _darkCanvasBrush = new(Color.FromArgb(0xFF, 0x00, 0x00, 0x00));
    private readonly SolidColorBrush _lightCanvasBrush = new(Color.FromArgb(0xFF, 0xFA, 0xFA, 0xFA));
    private SolidColorBrush? _cachedHoverAccentBorderBrush;
    private (byte R, byte G, byte B) _cachedHoverAccentBorderRgb;
    private SolidColorBrush? _cachedHairlineBorderBrush;
    private ElementTheme _cachedHairlineBorderTheme;

    private string VolumePercentLabel(bool isMuted, double volumePercent) =>
        isMuted ? "MUTE" : $"{Math.Clamp(Math.Round(volumePercent), 0, 100):0}%";

    private SolidColorBrush GetCachedAccentBorderBrush()
    {
        if (_cachedHoverAccentBorderBrush is null || _cachedHoverAccentBorderRgb != _currentAccentInkRgb)
        {
            _cachedHoverAccentBorderRgb = _currentAccentInkRgb;
            _cachedHoverAccentBorderBrush = new SolidColorBrush(
                Color.FromArgb(0xFF, _currentAccentInkRgb.R, _currentAccentInkRgb.G, _currentAccentInkRgb.B));
        }
        return _cachedHoverAccentBorderBrush;
    }

    private SolidColorBrush GetCachedHairlineBorderBrush()
    {
        var theme = RootWorkbench?.ActualTheme ?? ElementTheme.Default;
        if (_cachedHairlineBorderBrush is null || _cachedHairlineBorderTheme != theme)
        {
            _cachedHairlineBorderTheme = theme;
            _cachedHairlineBorderBrush = new SolidColorBrush(theme == ElementTheme.Light
                ? Color.FromArgb(0xFF, 0xDC, 0xDC, 0xDC)
                : Color.FromArgb(0xFF, 0x29, 0x29, 0x29));
        }
        return _cachedHairlineBorderBrush;
    }

    private static int GetNavOrderIndex(string primaryNavId) => primaryNavId switch
    {
        "quickplay" => 0,
        "collection" => 1,
        "now_playing" => 2,
        "studio" => 3,
        "settings" => 4,
        _ => 1,
    };

    private float ComputeDirectionalPivotOffset(string prevStageKey, string nextPrimaryNavId, bool samePrimaryStage)
    {
        float magnitude = samePrimaryStage ? 8f : 14f;
        if (samePrimaryStage || string.IsNullOrEmpty(prevStageKey)) return magnitude;
        string prevPrimary = prevStageKey.Split(':')[0];
        int prevIdx = GetNavOrderIndex(prevPrimary);
        int nextIdx = GetNavOrderIndex(nextPrimaryNavId);
        return nextIdx >= prevIdx ? magnitude : -magnitude;
    }

    private void OnTransportPlayPauseButtonClick(object sender, RoutedEventArgs e) =>
        ZuneMotionHelper.PulseScale(TransportPlayPauseButton, 0.90f);

    private void OnTransportHeartButtonClick(object sender, RoutedEventArgs e) =>
        ZuneMotionHelper.PulseScale(TransportHeartIcon, 0.84f);

    private void SetQuickplayCardHighlight(FrameworkElement? card, bool highlighted)
    {
        if (card is null) return;
        if (card.FindName("QuickplayHoverBadge") is UIElement badge)
        {
            badge.IsHitTestVisible = highlighted;
            ZuneMotionHelper.AnimateOpacity(badge, highlighted ? 1.0f : 0.0f, durationMs: 120);
        }
        if (card.FindName("QuickplayUnpinBadge") is UIElement unpinBadge)
        {
            unpinBadge.IsHitTestVisible = highlighted;
            ZuneMotionHelper.AnimateOpacity(unpinBadge, highlighted ? 1.0f : 0.0f, durationMs: 120);
        }
        if (card.FindName("QuickplayHoverScrim") is UIElement scrim)
        {
            ZuneMotionHelper.AnimateOpacity(scrim, highlighted ? 1.0f : 0.0f, durationMs: 120);
        }
        if (card.FindName("QuickplayCoverFrame") is Border frame)
        {
            if (!_accessibilitySettings.HighContrast)
            {
                frame.BorderBrush = highlighted ? GetCachedAccentBorderBrush() : GetCachedHairlineBorderBrush();
            }
            ZuneMotionHelper.AnimateHoverLift(frame, lifted: highlighted, liftScale: 1.018f, liftY: -2f);
        }
    }

    private void OnQuickplayCardPointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetQuickplayCardHighlight(sender as FrameworkElement, highlighted: true);

    private void OnQuickplayCardPointerExited(object sender, PointerRoutedEventArgs e) =>
        SetQuickplayCardHighlight(sender as FrameworkElement, highlighted: false);

    private void OnQuickplayCardGotFocus(object sender, RoutedEventArgs e) =>
        SetQuickplayCardHighlight(sender as FrameworkElement, highlighted: true);

    private void OnQuickplayCardLostFocus(object sender, RoutedEventArgs e) =>
        SetQuickplayCardHighlight(sender as FrameworkElement, highlighted: false);

    private void OnNowPlayingCoverPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_accessibilitySettings.HighContrast && NowPlayingCoverHost is not null)
        {
            NowPlayingCoverHost.BorderBrush = GetCachedAccentBorderBrush();
        }
        if (NowPlayingCoverHoverOverlay is not null)
        {
            ZuneMotionHelper.AnimateOpacity(NowPlayingCoverHoverOverlay, 1.0f, durationMs: 140);
        }
    }

    private void OnNowPlayingCoverPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_accessibilitySettings.HighContrast && NowPlayingCoverHost is not null)
        {
            NowPlayingCoverHost.BorderBrush = GetCachedHairlineBorderBrush();
        }
        if (NowPlayingCoverHoverOverlay is not null)
        {
            ZuneMotionHelper.AnimateOpacity(NowPlayingCoverHoverOverlay, 0.0f, durationMs: 140);
        }
    }

    private int ComputeHiDpiDecodeWidth(double dipWidth, int minPx, int maxPx)
    {
        double scale = Math.Max(1.0, GetCurrentRasterScale());
        return Math.Clamp((int)Math.Ceiling(dipWidth * scale), minPx, maxPx);
    }

    private void SyncNowPlayingHeaderBackdrop()
    {
        if (TopHeaderContainer is null) return;
        if (ViewModel.IsNowPlayingViewVisible && !_accessibilitySettings.HighContrast)
        {
            TopHeaderContainer.Background = _transparentHeaderBrush;
        }
        else if (_accessibilitySettings.HighContrast)
        {
            TopHeaderContainer.ClearValue(Panel.BackgroundProperty);
        }
        else
        {
            bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
            TopHeaderContainer.Background = isLight ? _lightCanvasBrush : _darkCanvasBrush;
        }
    }

    private static (byte R, byte G, byte B) ComputeHoverRgb((byte R, byte G, byte B) rgb, bool isDark)
    {
        if (isDark)
        {
            return (
                (byte)Math.Clamp(rgb.R + (255 - rgb.R) * 0.16, 0, 255),
                (byte)Math.Clamp(rgb.G + (255 - rgb.G) * 0.16, 0, 255),
                (byte)Math.Clamp(rgb.B + (255 - rgb.B) * 0.16, 0, 255));
        }
        return (
            (byte)Math.Clamp(rgb.R * 0.86, 0, 255),
            (byte)Math.Clamp(rgb.G * 0.86, 0, 255),
            (byte)Math.Clamp(rgb.B * 0.86, 0, 255));
    }

    private static (byte R, byte G, byte B) ComputePressedRgb((byte R, byte G, byte B) rgb, bool isDark)
    {
        double factor = isDark ? 0.82 : 0.72;
        return (
            (byte)Math.Clamp(rgb.R * factor, 0, 255),
            (byte)Math.Clamp(rgb.G * factor, 0, 255),
            (byte)Math.Clamp(rgb.B * factor, 0, 255));
    }

    private void ApplyIndependentDynamicAccentDictionaries(
        (byte R, byte G, byte B) activeRgb,
        (byte R, byte G, byte B)? rawCoverSeed,
        bool isDark)
    {
        var darkRgb = isDark
            ? activeRgb
            : (ViewModel.EnableDynamicCoverAccent && rawCoverSeed.HasValue
                ? ZuneColorMath.ClampAccentForTheme(rawCoverSeed.Value.R, rawCoverSeed.Value.G, rawCoverSeed.Value.B, isDarkTheme: true)
                : ZuneColorMath.DefaultDarkAccentRgb);
        var lightRgb = !isDark
            ? activeRgb
            : (ViewModel.EnableDynamicCoverAccent && rawCoverSeed.HasValue
                ? ZuneColorMath.ClampAccentForTheme(rawCoverSeed.Value.R, rawCoverSeed.Value.G, rawCoverSeed.Value.B, isDarkTheme: false)
                : ZuneColorMath.DefaultLightAccentRgb);

        var darkInkRgb = ViewModel.EnableDynamicCoverAccent
            ? ZuneColorMath.ClampAccentInkForTheme(darkRgb.R, darkRgb.G, darkRgb.B, isDarkTheme: true)
            : ZuneColorMath.DefaultDarkAccentInkRgb;
        var lightInkRgb = lightRgb;

        var darkOnRgb = ZuneColorMath.ContrastingOnColor(darkRgb.R, darkRgb.G, darkRgb.B);
        var lightOnRgb = ZuneColorMath.ContrastingOnColor(lightRgb.R, lightRgb.G, lightRgb.B);

        var darkHoverRgb = ComputeHoverRgb(darkRgb, isDark: true);
        var darkPressedRgb = ComputePressedRgb(darkRgb, isDark: true);
        var lightHoverRgb = ComputeHoverRgb(lightRgb, isDark: false);
        var lightPressedRgb = ComputePressedRgb(lightRgb, isDark: false);

        static Color ToWinColor((byte R, byte G, byte B) c, byte a = 0xFF) => Color.FromArgb(a, c.R, c.G, c.B);

        static void SetBrush(ResourceDictionary dict, string key, Color color)
        {
            if (dict.TryGetValue(key, out object? existing) && existing is SolidColorBrush brush)
            {
                brush.Color = color;
            }
        }

        static void SetControlBrush(ResourceDictionary dict, string key, Color color)
        {
            if (dict.TryGetValue(key, out object? existing) && existing is SolidColorBrush brush)
            {
                brush.Color = color;
            }
            else
            {
                dict[key] = new SolidColorBrush(color);
            }
        }

        void UpdateThemeDictionary(ResourceDictionary dict, bool targetDark)
        {
            var baseRgb = targetDark ? darkRgb : lightRgb;
            var inkRgb = targetDark ? darkInkRgb : lightInkRgb;
            var onRgb = targetDark ? darkOnRgb : lightOnRgb;
            var hoverRgb = targetDark ? darkHoverRgb : lightHoverRgb;
            var pressedRgb = targetDark ? darkPressedRgb : lightPressedRgb;

            Color winAccent = ToWinColor(baseRgb);
            Color winHover = ToWinColor(hoverRgb);
            Color winPressed = ToWinColor(pressedRgb);
            Color winInk = ToWinColor(inkRgb);
            Color winOn = ToWinColor(onRgb);
            Color winSubtle = ToWinColor(baseRgb, targetDark ? (byte)0x26 : (byte)0x1C);
            Color winRowPlaying = ToWinColor(baseRgb, targetDark ? (byte)0x1A : (byte)0x12);

            SetBrush(dict, "ZuneAccentBrush", winAccent);
            SetBrush(dict, "ZuneAccentHoverBrush", winHover);
            SetBrush(dict, "ZuneAccentPressedBrush", winPressed);
            SetBrush(dict, "ZuneAccentInkBrush", winInk);
            SetBrush(dict, "ZuneInkOnAccentBrush", winOn);
            SetBrush(dict, "ZuneAccentSubtleBrush", winSubtle);
            SetBrush(dict, "ZuneRowPlayingBgBrush", winRowPlaying);

            SetControlBrush(dict, "AccentFillColorDefaultBrush", winAccent);
            SetControlBrush(dict, "AccentFillColorSecondaryBrush", winHover);
            SetControlBrush(dict, "AccentFillColorTertiaryBrush", winPressed);
            SetControlBrush(dict, "ToggleSwitchFillOn", winAccent);
            SetControlBrush(dict, "ToggleSwitchFillOnPointerOver", winHover);
            SetControlBrush(dict, "ToggleSwitchFillOnPressed", winPressed);
            SetControlBrush(dict, "SliderTrackValueFill", winAccent);
            SetControlBrush(dict, "SliderTrackValueFillPointerOver", winHover);
            SetControlBrush(dict, "SliderTrackValueFillPressed", winPressed);
            SetControlBrush(dict, "ProgressBarForeground", winAccent);
        }

        foreach (var dict in Application.Current.Resources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue("Default", out object? darkObj) && darkObj is ResourceDictionary darkDict)
            {
                UpdateThemeDictionary(darkDict, targetDark: true);
            }
            if (dict.ThemeDictionaries.TryGetValue("Light", out object? lightObj) && lightObj is ResourceDictionary lightDict)
            {
                UpdateThemeDictionary(lightDict, targetDark: false);
            }
        }

        if (RootWorkbench is not null)
        {
            Color activeWin = ToWinColor(activeRgb);
            Color activeHover = ToWinColor(isDark ? darkHoverRgb : lightHoverRgb);
            Color activePressed = ToWinColor(isDark ? darkPressedRgb : lightPressedRgb);
            SetControlBrush(RootWorkbench.Resources, "AccentFillColorDefaultBrush", activeWin);
            SetControlBrush(RootWorkbench.Resources, "AccentFillColorSecondaryBrush", activeHover);
            SetControlBrush(RootWorkbench.Resources, "AccentFillColorTertiaryBrush", activePressed);
            SetControlBrush(RootWorkbench.Resources, "ToggleSwitchFillOn", activeWin);
            SetControlBrush(RootWorkbench.Resources, "ToggleSwitchFillOnPointerOver", activeHover);
            SetControlBrush(RootWorkbench.Resources, "ToggleSwitchFillOnPressed", activePressed);
            SetControlBrush(RootWorkbench.Resources, "SliderTrackValueFill", activeWin);
            SetControlBrush(RootWorkbench.Resources, "SliderTrackValueFillPointerOver", activeHover);
            SetControlBrush(RootWorkbench.Resources, "SliderTrackValueFillPressed", activePressed);
            SetControlBrush(RootWorkbench.Resources, "ProgressBarForeground", activeWin);
        }

        _cachedTrackPlayingAccentBrush = null;
        _cachedRowPlayingTintBrush = null;
        RefreshTrackListPlayingHighlights();
    }

    private SolidColorBrush? _cachedTrackPlayingAccentBrush;
    private (byte R, byte G, byte B) _cachedTrackPlayingAccentRgb;

    private void RefreshTrackListPlayingHighlights()
    {
        if (TrackListView is null) return;
        int count = ViewModel.FilteredTracks.Count;
        if (count == 0) return;

        int first = 0;
        int last = count - 1;
        if (TrackListView.ItemsPanelRoot is ItemsStackPanel panel && panel.FirstVisibleIndex >= 0 && panel.LastVisibleIndex >= panel.FirstVisibleIndex)
        {
            first = Math.Max(0, panel.FirstVisibleIndex - 2);
            last = Math.Min(count - 1, panel.LastVisibleIndex + 2);
        }

        for (int i = first; i <= last; i++)
        {
            if (TrackListView.ContainerFromIndex(i) is ListViewItem container)
            {
                ApplyTrackRowPlayingHighlight(container, ViewModel.FilteredTracks[i]);
            }
        }
        _lastHighlightedTrackListUid = ViewModel.CurrentTrack?.TrackUid;
    }

    private sealed class TrackRowVisualRefs(
        Border? rowBorder,
        FrameworkElement? playingBar,
        FrameworkElement? playingGlyph,
        TextBlock? titleText,
        Image? coverImage,
        UIElement? coverPlayOverlay,
        UIElement? hoverActionsPanel)
    {
        public readonly Border? RowBorder = rowBorder;
        public readonly FrameworkElement? PlayingBar = playingBar;
        public readonly FrameworkElement? PlayingGlyph = playingGlyph;
        public readonly TextBlock? TitleText = titleText;
        public readonly Image? CoverImage = coverImage;
        public readonly UIElement? CoverPlayOverlay = coverPlayOverlay;
        public readonly UIElement? HoverActionsPanel = hoverActionsPanel;
    }

    private TrackRowVisualRefs GetOrCreateTrackRowRefs(FrameworkElement root)
    {
        if (root.Tag is TrackRowVisualRefs existing) return existing;
        var refs = new TrackRowVisualRefs(
            root.FindName("RowRootBorder") as Border,
            root.FindName("RowPlayingBar") as FrameworkElement,
            root.FindName("RowPlayingGlyph") as FrameworkElement,
            root.FindName("RowTitleText") as TextBlock,
            (root.FindName("RowCoverImage") as Image) ?? FindDescendantImage(root),
            root.FindName("RowCoverPlayOverlay") as UIElement,
            root.FindName("RowHoverActionsPanel") as UIElement);
        root.Tag = refs;
        return refs;
    }

    private void ApplyTrackRowPlayingHighlight(ListViewItem? container, TrackItem? track)
    {
        if (container?.ContentTemplateRoot is not FrameworkElement root) return;
        var refs = GetOrCreateTrackRowRefs(root);
        bool isPlayingRow = track is not null
            && ViewModel.CurrentTrack is not null
            && string.Equals(track.TrackUid, ViewModel.CurrentTrack.TrackUid, StringComparison.Ordinal);

        if (refs.RowBorder is { } rowBorder && !_accessibilitySettings.HighContrast)
        {
            rowBorder.Background = isPlayingRow ? GetRowPlayingTintBrush() : _transparentHeaderBrush;
        }
        if (refs.PlayingBar is { } bar)
        {
            bar.Visibility = isPlayingRow ? Visibility.Visible : Visibility.Collapsed;
        }
        if (refs.PlayingGlyph is { } glyph)
        {
            glyph.Visibility = isPlayingRow ? Visibility.Visible : Visibility.Collapsed;
        }
        if (refs.TitleText is { } titleText)
        {
            if (_accessibilitySettings.HighContrast)
            {
                var ui = new Windows.UI.ViewManagement.UISettings();
                titleText.Foreground = new SolidColorBrush(ui.GetColorValue(isPlayingRow
                    ? Windows.UI.ViewManagement.UIColorType.Accent
                    : Windows.UI.ViewManagement.UIColorType.Foreground));
            }
            else if (isPlayingRow)
            {
                if (_cachedTrackPlayingAccentBrush is null || _cachedTrackPlayingAccentRgb != _currentAccentInkRgb)
                {
                    _cachedTrackPlayingAccentRgb = _currentAccentInkRgb;
                    _cachedTrackPlayingAccentBrush = new SolidColorBrush(
                        Color.FromArgb(0xFF, _currentAccentInkRgb.R, _currentAccentInkRgb.G, _currentAccentInkRgb.B));
                }
                titleText.Foreground = _cachedTrackPlayingAccentBrush;
            }
            else
            {
                bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
                if (_cachedQueueNormalBrush is null || _cachedQueueNormalTheme != (RootWorkbench?.ActualTheme ?? ElementTheme.Default))
                {
                    _cachedQueueNormalTheme = RootWorkbench?.ActualTheme ?? ElementTheme.Default;
                    _cachedQueueNormalBrush = new SolidColorBrush(isLight
                        ? Color.FromArgb(0xFF, 0x00, 0x00, 0x00)
                        : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
                }
                titleText.Foreground = _cachedQueueNormalBrush;
            }
        }
    }

    private void UpdateMultiSelectBarState()
    {
        if (MultiSelectActionBar is null || MultiSelectCountText is null) return;

        int trackCount = TrackListView?.SelectedItems.Count ?? 0;
        int albumCount = ViewModel.IsAlbumsWallExpanded ? (AlbumsCoverGridView?.SelectedItems.Count ?? 0) : 0;
        int classicalCount = (ViewModel.IsNavClassicalWorks && ViewModel.IsClassicalComposerDetailOpen)
            ? ViewModel.GetSelectedClassicalTracks().Count
            : 0;

        int effectiveCount = ViewModel.IsAlbumsWallExpanded
            ? albumCount
            : ((ViewModel.IsNavClassicalWorks && ViewModel.IsClassicalComposerDetailOpen) ? classicalCount : trackCount);

        bool visible = ViewModel.IsCollectionOrStudioMainVisible
            && !ViewModel.IsSettingsViewVisible
            && !ViewModel.IsSyncScrobbleViewVisible
            && (ViewModel.IsMultiSelectMode || effectiveCount >= 2);

        if (TrackTableHeaderBorder is not null)
        {
            TrackTableHeaderBorder.Padding = ViewModel.IsMultiSelectMode
                ? new Thickness(50, 0, 18, 0)
                : new Thickness(18, 0, 18, 0);
        }

        if (!visible)
        {
            MultiSelectActionBar.Visibility = Visibility.Collapsed;
            if (GlobalNotificationBar is not null)
            {
                GlobalNotificationBar.Margin = new Thickness(0, 0, 20, 16);
            }
            return;
        }

        string unit = ViewModel.IsAlbumsWallExpanded ? "张专辑" : "首曲目";
        MultiSelectCountText.Text = effectiveCount > 0 ? $"已选 {effectiveCount} {unit}" : "批量多选模式（点击勾选）";
        if (GlobalNotificationBar is not null)
        {
            GlobalNotificationBar.Margin = new Thickness(0, 0, 20, 74);
        }
        if (MultiSelectActionBar.Visibility != Visibility.Visible)
        {
            MultiSelectActionBar.Visibility = Visibility.Visible;
            ZuneMotionHelper.PlayToastEntrance(MultiSelectActionBar);
        }
    }

    private void OnMultiSelectPlayClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsAlbumsWallExpanded)
        {
            var albums = ResolveTargetAlbumsForAction(sender);
            var tracks = albums.SelectMany(a => a.Tracks).DistinctBy(t => t.TrackUid, StringComparer.Ordinal).ToList();
            if (tracks.Count > 0)
            {
                ViewModel.PlaySelectedTracksImmediate(tracks);
            }
            return;
        }

        var targets = ResolveTargetTracksForAction(sender);
        if (targets.Count > 0)
        {
            ViewModel.PlaySelectedTracksImmediate(targets);
        }
    }

    private void OnMultiSelectEnqueueNextClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsAlbumsWallExpanded)
        {
            var albums = ResolveTargetAlbumsForAction(sender);
            var tracks = albums.SelectMany(a => a.Tracks).DistinctBy(t => t.TrackUid, StringComparer.Ordinal).ToList();
            if (tracks.Count > 0)
            {
                ViewModel.EnqueueTracksNext(tracks);
            }
            return;
        }

        var targets = ResolveTargetTracksForAction(sender);
        if (targets.Count > 0)
        {
            ViewModel.EnqueueTracksNext(targets);
        }
    }

    private void OnExitMultiSelectClick(object sender, RoutedEventArgs e)
    {
        ViewModel.IsMultiSelectMode = false;
        TrackListView?.SelectedItems.Clear();
        AlbumsCoverGridView?.SelectedItems.Clear();
        UpdateMultiSelectBarState();
    }

    private void UpdateCompactTransportLayout(double width)
    {
        bool compact = width > 0 && width < 1220;
        bool ultraCompact = width > 0 && width < 1060;

        if (TransportInfoColumn is not null)
        {
            TransportInfoColumn.Width = new GridLength(ultraCompact ? 204 : (compact ? 240 : 320));
        }
        if (TransportInfoGrid is not null)
        {
            TransportInfoGrid.Width = ultraCompact ? 196 : (compact ? 232 : 312);
        }
        if (TransportVolumeSlider is not null)
        {
            TransportVolumeSlider.Width = ultraCompact ? 68 : (compact ? 80 : 104);
        }
        if (PlaybackQueueButtonLabel is not null)
        {
            PlaybackQueueButtonLabel.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        }
        if (SignalPurityButtonLabel is not null)
        {
            SignalPurityButtonLabel.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        }
        if (TransportVolumePercentText is not null)
        {
            TransportVolumePercentText.Visibility = ultraCompact ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal void OnClassicalRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border border) return;
        if (border.Tag is ClassicalWorkViewItem work && work.IsSelected) return;
        if (border.Tag is ClassicalMovementViewItem mov && mov.IsSelected) return;
        if (_accessibilitySettings.HighContrast) return;
        bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
        border.Background = isLight ? _lightHoverBrush : _darkHoverBrush;
    }

    internal void OnClassicalRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Border border) return;
        if (border.Tag is ClassicalWorkViewItem work)
        {
            border.Background = ClassicalUiPalette.PickSelectionBackground(work.IsSelected);
        }
        else if (border.Tag is ClassicalMovementViewItem mov)
        {
            border.Background = ClassicalUiPalette.PickSelectionBackground(mov.IsSelected);
        }
    }

    private void OnNowPlayingSignalPathClick(object sender, RoutedEventArgs e)
    {
        if (SignalPathRackButton is not null)
        {
            AcousticRackFlyout?.ShowAt(SignalPathRackButton);
        }
    }

    private void OnOpenFullDspSettingsClick(object sender, RoutedEventArgs e)
    {
        AcousticRackFlyout?.Hide();
        ViewModel.NavigateToPrimary("settings", "audio");
    }

    internal static string ClassicalChevronGlyph(bool isExpanded) => isExpanded ? "\uE70D" : "\uE76C";

    private void SetEntityCardHighlighted(object sender, bool highlighted)
    {
        if (sender is not FrameworkElement card) return;
        float targetOpacity = highlighted ? 1.0f : 0.0f;
        if (card.FindName("EntityCoverHoverScrim") is UIElement scrim)
        {
            ZuneMotionHelper.AnimateOpacity(scrim, targetOpacity, durationMs: 130);
        }
        if (card.FindName("EntityQuickPlayButton") is UIElement quickBtn)
        {
            ZuneMotionHelper.AnimateOpacity(quickBtn, targetOpacity, durationMs: 130);
            quickBtn.IsHitTestVisible = highlighted;
        }
        if (card.FindName("EntityCoverFrame") is Border frame)
        {
            if (!_accessibilitySettings.HighContrast)
            {
                frame.BorderBrush = highlighted ? GetCachedAccentBorderBrush() : GetCachedHairlineBorderBrush();
            }
            ZuneMotionHelper.AnimateHoverLift(frame, highlighted, liftScale: 1.022f, liftY: -2f);
        }
    }

    private void OnEntityCardPointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetEntityCardHighlighted(sender, highlighted: true);

    private void OnEntityCardPointerExited(object sender, PointerRoutedEventArgs e) =>
        SetEntityCardHighlighted(sender, highlighted: false);

    private void OnEntityCardGotFocus(object sender, RoutedEventArgs e) =>
        SetEntityCardHighlighted(sender, highlighted: true);

    private void OnEntityCardLostFocus(object sender, RoutedEventArgs e) =>
        SetEntityCardHighlighted(sender, highlighted: false);

    private void OnEntityQuickPlayClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not EntityGroupItem group) return;
        ViewModel.EnsureEntityGroupSorted(group);
        if (group.Tracks.Count == 0) return;
        ViewModel.PlaySelectedTracksImmediate(group.Tracks);
    }

    private void OnOpenKeyboardShortcutsShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = ShowKeyboardShortcutsDialogAsync();
    }

    private void OnOpenKeyboardShortcutsClick(object sender, RoutedEventArgs e)
    {
        _ = ShowKeyboardShortcutsDialogAsync();
    }

    private async Task ShowKeyboardShortcutsDialogAsync()
    {
        if (Content?.XamlRoot is null) return;

        bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
        var accentBrush = new SolidColorBrush(Color.FromArgb(0xFF, _currentAccentInkRgb.R, _currentAccentInkRgb.G, _currentAccentInkRgb.B));
        var cardBg = new SolidColorBrush(isLight ? Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3) : Color.FromArgb(0xFF, 0x16, 0x16, 0x16));
        var keyBorder = new SolidColorBrush(isLight ? Color.FromArgb(0xFF, 0xCC, 0xCC, 0xCC) : Color.FromArgb(0xFF, 0x33, 0x33, 0x33));
        var secondaryInk = new SolidColorBrush(isLight ? Color.FromArgb(0xFF, 0x52, 0x52, 0x52) : Color.FromArgb(0xFF, 0xA6, 0xA6, 0xA6));

        var rootPanel = new StackPanel { Spacing = 14, MinWidth = 480 };

        void AddSection(string title, params (string Key, string Desc)[] items)
        {
            var sec = new StackPanel { Spacing = 6 };
            sec.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = accentBrush,
            });
            foreach (var (key, desc) in items)
            {
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var keyBadge = new Border
                {
                    Background = cardBg,
                    BorderBrush = keyBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(8, 3, 8, 3),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock
                    {
                        Text = key,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI"),
                        FontSize = 11.5,
                    },
                };
                Grid.SetColumn(keyBadge, 0);

                var descBlock = new TextBlock
                {
                    Text = desc,
                    FontSize = 12.5,
                    Foreground = secondaryInk,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(descBlock, 1);

                row.Children.Add(keyBadge);
                row.Children.Add(descBlock);
                sec.Children.Add(row);
            }
            rootPanel.Children.Add(sec);
        }

        AddSection(
            "导航与视图",
            ("Ctrl + E", "打开全局快速命令面板"),
            ("Ctrl + K", "聚焦全局搜索框"),
            ("Ctrl + L", "定位当前播放曲目"),
            ("Ctrl + I", "展开 / 收起右侧检查器"),
            ("Ctrl + Shift + T", "快速切换深色 / 浅色主题"),
            ("Alt + 1 ~ 5 / I", "切换一级视图与声学设置"),
            ("F1", "打开本快捷键一览")
        );
        AddSection(
            "播控与舞台",
            ("Space / Ctrl + P", "播放 / 暂停当前曲目"),
            ("Ctrl + ← / →", "上一首 / 下一首"),
            ("V / Shift + V", "切换唱片舞台 / 循环碟面材质")
        );
        AddSection(
            "曲库与五维整理",
            ("T", "为选中曲目打五维标签"),
            ("F2", "在属性检查器中精修元数据"),
            ("Ctrl + M", "切换批量多选模式"),
            ("Ctrl + Shift + P", "将选中项添加到歌单"),
            ("Ctrl + Shift + K", "一键 Coding 专注混音"),
            ("Ctrl + Shift + Back", "重置全部筛选条件")
        );

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            RequestedTheme = RootWorkbench?.ActualTheme ?? ElementTheme.Default,
            Title = "快捷键一览 · KEYBOARD SHORTCUTS",
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                Content = rootPanel,
            },
            CloseButtonText = "关闭",
        };
        await dialog.ShowAsync();
    }
}
