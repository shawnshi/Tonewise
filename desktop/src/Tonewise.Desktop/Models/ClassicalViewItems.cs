using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Tonewise.SyncHost.Workbench;
using Windows.UI;

namespace Tonewise.Desktop.Models;

public static class ClassicalUiPalette
{
    public static readonly SolidColorBrush AccentBrush = new(Color.FromArgb(0xFF, 0xE5, 0x00, 0x6B));
    public static readonly SolidColorBrush AccentInkBrush = new(Color.FromArgb(0xFF, 0xFF, 0x5C, 0x9E));
    public static readonly SolidColorBrush MutedBrush = new(Color.FromArgb(0xFF, 0xB5, 0xB5, 0xB5));
    public static readonly SolidColorBrush SubtleBorderBrush = new(Color.FromArgb(0xFF, 0x29, 0x29, 0x29));
    public static readonly SolidColorBrush MatrixTileActiveBrush = new(Color.FromArgb(0xFF, 0xE5, 0x00, 0x6B));
    public static readonly SolidColorBrush MatrixTileIdleBrush = new(Color.FromArgb(0xFF, 0x15, 0x15, 0x15));
    public static readonly SolidColorBrush MatrixTileDisabledBrush = new(Color.FromArgb(0xFF, 0x0E, 0x0E, 0x0E));
    public static readonly SolidColorBrush PrimaryInkBrush = new(Colors.White);
    public static readonly SolidColorBrush OnAccentInkBrush = new(Colors.White);
    public static readonly SolidColorBrush DimTextBrush = new(Color.FromArgb(0xFF, 0x88, 0x88, 0x88));
    public static readonly SolidColorBrush SelectionTintBrush = new(Color.FromArgb(0x26, 0xE5, 0x00, 0x6B));
    public static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);

    public static void ApplyTheme(
        bool isLight,
        bool isHighContrast,
        (byte R, byte G, byte B) accentRgb,
        (byte R, byte G, byte B) accentInkRgb,
        (byte R, byte G, byte B) onAccentRgb)
    {
        if (isHighContrast)
        {
            var ui = new Windows.UI.ViewManagement.UISettings();
            var winBg = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
            var winFg = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground);
            var hi = ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);
            AccentBrush.Color = hi;
            AccentInkBrush.Color = hi;
            MutedBrush.Color = winFg;
            SubtleBorderBrush.Color = winFg;
            MatrixTileActiveBrush.Color = hi;
            MatrixTileIdleBrush.Color = winBg;
            MatrixTileDisabledBrush.Color = winBg;
            PrimaryInkBrush.Color = winFg;
            OnAccentInkBrush.Color = winBg;
            DimTextBrush.Color = winFg;
            SelectionTintBrush.Color = winBg;
            return;
        }

        var accentColor = Color.FromArgb(0xFF, accentRgb.R, accentRgb.G, accentRgb.B);
        var accentInkColor = Color.FromArgb(0xFF, accentInkRgb.R, accentInkRgb.G, accentInkRgb.B);
        var onAccentColor = Color.FromArgb(0xFF, onAccentRgb.R, onAccentRgb.G, onAccentRgb.B);

        AccentBrush.Color = accentColor;
        AccentInkBrush.Color = accentInkColor;
        OnAccentInkBrush.Color = onAccentColor;
        MatrixTileActiveBrush.Color = accentColor;

        if (isLight)
        {
            MutedBrush.Color = Color.FromArgb(0xFF, 0x52, 0x52, 0x52);
            SubtleBorderBrush.Color = Color.FromArgb(0xFF, 0xDC, 0xDC, 0xDC);
            MatrixTileIdleBrush.Color = Color.FromArgb(0xFF, 0xEF, 0xEF, 0xEF);
            MatrixTileDisabledBrush.Color = Color.FromArgb(0xFF, 0xF4, 0xF4, 0xF4);
            PrimaryInkBrush.Color = Color.FromArgb(0xFF, 0x00, 0x00, 0x00);
            DimTextBrush.Color = Color.FromArgb(0xFF, 0x59, 0x59, 0x59);
            SelectionTintBrush.Color = Color.FromArgb(0x1C, accentRgb.R, accentRgb.G, accentRgb.B);
        }
        else
        {
            MutedBrush.Color = Color.FromArgb(0xFF, 0xB5, 0xB5, 0xB5);
            SubtleBorderBrush.Color = Color.FromArgb(0xFF, 0x29, 0x29, 0x29);
            MatrixTileIdleBrush.Color = Color.FromArgb(0xFF, 0x15, 0x15, 0x15);
            MatrixTileDisabledBrush.Color = Color.FromArgb(0xFF, 0x0E, 0x0E, 0x0E);
            PrimaryInkBrush.Color = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
            DimTextBrush.Color = Color.FromArgb(0xFF, 0x88, 0x88, 0x88);
            SelectionTintBrush.Color = Color.FromArgb(0x26, accentRgb.R, accentRgb.G, accentRgb.B);
        }
    }

    public static Brush PickAccentOrMuted(bool active) => active ? AccentInkBrush : MutedBrush;
    public static Brush PickAccentOrSubtleBorder(bool active) => active ? AccentInkBrush : SubtleBorderBrush;
    public static Brush PickSelectionBackground(bool selected) => selected ? SelectionTintBrush : TransparentBrush;
    public static Brush PickSelectionBorder(bool selected) => selected ? AccentInkBrush : TransparentBrush;
    public static Brush PickMatrixTileBackground(bool activeOrAvailable) => activeOrAvailable ? MatrixTileActiveBrush : MatrixTileDisabledBrush;
    public static Brush PickEraTileBackground(bool active) => active ? MatrixTileActiveBrush : MatrixTileIdleBrush;
    public static Brush PickEraText(bool active) => active ? OnAccentInkBrush : PrimaryInkBrush;
    public static Brush PickMatrixText(bool activeOrAvailable) => activeOrAvailable ? OnAccentInkBrush : DimTextBrush;
}

public sealed class ClassicalComposerViewItem
{
    private BitmapImage? _portraitBitmap;
    private bool _portraitLoaded;

    public ClassicalComposerViewItem(ClassicalComposerNode<TrackItem> node)
    {
        Node = node;
        HasLocalPortrait = !string.IsNullOrWhiteSpace(node.LocalPortraitPath);
    }

    public ClassicalComposerNode<TrackItem> Node { get; }
    public string ComposerName => Node.ComposerName;
    public string DisplayLowercase => Node.DisplayLowercase;
    public string? Era => Node.Era;
    public string Initial => Node.Initial;
    public string InitialLowercase => Node.Initial.ToLowerInvariant();
    public string StatsLine => Node.StatsLine;
    public string? LocalPortraitPath => Node.LocalPortraitPath;
    public bool HasLocalPortrait { get; }

    public BitmapImage? PortraitBitmap
    {
        get
        {
            if (!HasLocalPortrait) return null;
            if (!_portraitLoaded)
            {
                _portraitLoaded = true;
                try
                {
                    var bmp = new BitmapImage(new Uri(Node.LocalPortraitPath!))
                    {
                        DecodePixelWidth = 88,
                    };
                    _portraitBitmap = bmp;
                }
                catch
                {
                    _portraitBitmap = null;
                }
            }
            return _portraitBitmap;
        }
    }
}

public sealed partial class ClassicalMovementViewItem : ObservableObject
{
    public ClassicalMovementViewItem(
        string workKey,
        ClassicalMovementNode<TrackItem> node,
        bool isPlaying,
        bool isSelected = false,
        bool isMultiSelectVisible = false)
    {
        WorkKey = workKey;
        Node = node;
        _isPlaying = isPlaying;
        _isSelected = isSelected;
        _isMultiSelectVisible = isMultiSelectVisible;
    }

    public string WorkKey { get; }
    public ClassicalMovementNode<TrackItem> Node { get; }
    public int Index => Node.Index;
    public string RomanNumeral => Node.RomanNumeral;
    public string DisplayTitle => Node.DisplayTitle;
    public string DurationDisplay => Node.DurationDisplay;
    public string TrackUid => Node.TrackUid;
    public TrackItem Track => Node.Track;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isMultiSelectVisible;
}

public sealed partial class ClassicalRecordingViewItem : ObservableObject
{
    public ClassicalRecordingViewItem(string workKey, int index, ClassicalRecordingNode<TrackItem> node, bool isSelected)
    {
        WorkKey = workKey;
        Index = index;
        Node = node;
        _isSelected = isSelected;
    }

    public string WorkKey { get; }
    public int Index { get; }
    public ClassicalRecordingNode<TrackItem> Node { get; }
    public string ScopeKey => Node.ScopeKey;
    public string BadgeLabel => Node.BadgeLabel;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class ClassicalWorkViewItem : ObservableObject
{
    private string? _lastActiveTrackUid;
    private IReadOnlySet<string>? _lastSelectedTrackUids;
    private bool _childrenRealized;
    private IReadOnlyList<TrackItem>? _cachedSelectedRecordingTracks;
    private int _cachedSelectedRecordingIndex = -1;

    public ClassicalWorkViewItem(
        ClassicalWorkNode<TrackItem> node,
        bool isExpanded,
        string? activeTrackUid,
        IReadOnlySet<string>? selectedTrackUids = null,
        bool isMultiSelectVisible = false)
    {
        Node = node;
        CatalogBadge = ClassicalCatalogNumberExtractor.ExtractBadge(node.WorkTitle);
        _isExpanded = isExpanded;
        _isMultiSelectVisible = isMultiSelectVisible;
        _lastActiveTrackUid = activeTrackUid;
        _lastSelectedTrackUids = selectedTrackUids;
        if (isExpanded)
        {
            RealizeChildrenIfNeeded();
        }
        else
        {
            RecomputeIsSelectedFromNode();
        }
    }

    public ClassicalWorkNode<TrackItem> Node { get; }
    public string Key => Node.Key;
    public string WorkTitle => Node.WorkTitle;
    public string CatalogBadge { get; }
    public bool HasCatalogBadge => !string.IsNullOrEmpty(CatalogBadge);
    public string ComposerName => Node.ComposerName;
    public string VersionCountLabel => Node.VersionCountLabel;
    public BulkObservableCollection<ClassicalRecordingViewItem> Recordings { get; } = [];
    public BulkObservableCollection<ClassicalMovementViewItem> ActiveMovements { get; } = [];

    [ObservableProperty]
    private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            RealizeChildrenIfNeeded();
        }
    }

    [ObservableProperty]
    private int _selectedRecordingIndex;

    partial void OnSelectedRecordingIndexChanged(int value)
    {
        _cachedSelectedRecordingTracks = null;
        _cachedSelectedRecordingIndex = -1;
    }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isMultiSelectVisible;

    public IReadOnlyList<TrackItem> SelectedRecordingTracks
    {
        get
        {
            if (Node.Recordings.Count == 0) return [];
            int idx = Math.Clamp(SelectedRecordingIndex, 0, Node.Recordings.Count - 1);
            if (_cachedSelectedRecordingTracks is not null && _cachedSelectedRecordingIndex == idx)
            {
                return _cachedSelectedRecordingTracks;
            }
            var movs = Node.Recordings[idx].Movements;
            var list = new List<TrackItem>(movs.Count);
            for (int i = 0; i < movs.Count; i++) list.Add(movs[i].Track);
            _cachedSelectedRecordingIndex = idx;
            _cachedSelectedRecordingTracks = list;
            return list;
        }
    }

    private void RealizeChildrenIfNeeded()
    {
        if (_childrenRealized) return;
        _childrenRealized = true;
        int clamped = Node.Recordings.Count > 0 ? Math.Clamp(SelectedRecordingIndex, 0, Node.Recordings.Count - 1) : 0;
        var recItems = new List<ClassicalRecordingViewItem>(Node.Recordings.Count);
        for (int i = 0; i < Node.Recordings.Count; i++)
        {
            recItems.Add(new ClassicalRecordingViewItem(Node.Key, i, Node.Recordings[i], i == clamped));
        }
        Recordings.ReplaceAll(recItems);
        RebuildActiveMovements(_lastActiveTrackUid, _lastSelectedTrackUids);
    }

    private void RecomputeIsSelectedFromNode()
    {
        if (Node.Recordings.Count == 0 || _lastSelectedTrackUids is null || _lastSelectedTrackUids.Count == 0)
        {
            IsSelected = false;
            return;
        }
        int idx = Math.Clamp(SelectedRecordingIndex, 0, Node.Recordings.Count - 1);
        var movs = Node.Recordings[idx].Movements;
        if (movs.Count == 0)
        {
            IsSelected = false;
            return;
        }
        bool all = true;
        for (int i = 0; i < movs.Count; i++)
        {
            if (!_lastSelectedTrackUids.Contains(movs[i].TrackUid))
            {
                all = false;
                break;
            }
        }
        IsSelected = all;
    }

    public void SelectRecording(int recIndex, string? activeTrackUid, IReadOnlySet<string>? selectedTrackUids = null)
    {
        if (Node.Recordings.Count == 0) return;
        _lastActiveTrackUid = activeTrackUid;
        _lastSelectedTrackUids = selectedTrackUids;
        int clamped = Math.Clamp(recIndex, 0, Node.Recordings.Count - 1);
        SelectedRecordingIndex = clamped;
        if (!_childrenRealized)
        {
            RecomputeIsSelectedFromNode();
            return;
        }
        for (int i = 0; i < Recordings.Count; i++)
        {
            Recordings[i].IsSelected = i == clamped;
        }
        RebuildActiveMovements(activeTrackUid, selectedTrackUids);
    }

    public void UpdatePlayingTrackUid(string? activeTrackUid)
    {
        _lastActiveTrackUid = activeTrackUid;
        if (!_childrenRealized) return;
        foreach (var mov in ActiveMovements)
        {
            mov.IsPlaying = activeTrackUid is not null
                && string.Equals(mov.TrackUid, activeTrackUid, StringComparison.Ordinal);
        }
    }

    public void UpdateSelectionState(IReadOnlySet<string> selectedTrackUids)
    {
        _lastSelectedTrackUids = selectedTrackUids;
        if (!_childrenRealized)
        {
            RecomputeIsSelectedFromNode();
            return;
        }
        foreach (var mov in ActiveMovements)
        {
            mov.IsSelected = selectedTrackUids.Contains(mov.TrackUid);
        }
        IsSelected = ActiveMovements.Count > 0 && ActiveMovements.All(m => m.IsSelected);
    }

    public void SetMultiSelectVisible(bool visible)
    {
        IsMultiSelectVisible = visible;
        if (!_childrenRealized) return;
        foreach (var mov in ActiveMovements)
        {
            mov.IsMultiSelectVisible = visible;
        }
    }

    private void RebuildActiveMovements(string? activeTrackUid, IReadOnlySet<string>? selectedTrackUids)
    {
        if (Node.Recordings.Count == 0)
        {
            ActiveMovements.ReplaceAll([]);
            IsSelected = false;
            return;
        }
        int idx = Math.Clamp(SelectedRecordingIndex, 0, Node.Recordings.Count - 1);
        var movNodes = Node.Recordings[idx].Movements;
        var items = new List<ClassicalMovementViewItem>(movNodes.Count);
        bool allSelected = movNodes.Count > 0;
        foreach (var movNode in movNodes)
        {
            bool playing = activeTrackUid is not null
                && string.Equals(movNode.TrackUid, activeTrackUid, StringComparison.Ordinal);
            bool selected = selectedTrackUids?.Contains(movNode.TrackUid) == true;
            if (!selected) allSelected = false;
            items.Add(new ClassicalMovementViewItem(Key, movNode, playing, selected, IsMultiSelectVisible));
        }
        ActiveMovements.ReplaceAll(items);
        IsSelected = allSelected;
    }
}

public sealed partial class ClassicalJumpTileItem : ObservableObject
{
    public ClassicalJumpTileItem(string key, bool isAvailable, bool isSelected = false)
    {
        Key = key;
        _isAvailable = isAvailable;
        _isSelected = isSelected;
    }

    public string Key { get; }

    [ObservableProperty]
    private bool _isAvailable;

    [ObservableProperty]
    private bool _isSelected;
}
