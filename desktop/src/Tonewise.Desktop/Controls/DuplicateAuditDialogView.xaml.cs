using System.Diagnostics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Tonewise.SyncHost.Curation;
using Windows.UI;

namespace Tonewise.Desktop.Controls;

public sealed partial class DuplicateAuditDialogView : UserControl
{
    private readonly DuplicateAuditSelectionState _state;
    private DuplicateAuditFilterMode _filterMode = DuplicateAuditFilterMode.All;
    private bool _initialized;
    private Dictionary<string, bool> _fileExistsCache = new(StringComparer.OrdinalIgnoreCase);
    private sealed record RowVisualHandle(
        Border RowBorder,
        Border Rail,
        CheckBox CheckBox,
        Border StatusBadge,
        TextBlock StatusBadgeText,
        TextBlock PathText,
        bool IsRecommendedKeep);
    private sealed record GroupVisualHandle(
        string GroupId,
        int TotalEntries,
        Border CardBorder,
        TextBlock CountText,
        Border OrphanBanner);
    private readonly Dictionary<string, RowVisualHandle> _rowHandles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GroupVisualHandle> _groupHandles = new(StringComparer.Ordinal);

    public event EventHandler? SelectionStateChanged;

    public bool PermanentDelete => PermanentDeleteCheckBox.IsChecked == true;
    public bool CanConfirmDelete => _state.CanConfirmDelete;
    public int SelectedCount => _state.SelectedCount;

    public IReadOnlyList<DuplicateTrackEntry> GetSelectedEntries() => _state.GetSelectedEntries();

    public DuplicateAuditDialogView(DuplicateAuditReport report)
    {
        InitializeComponent();
        _state = new DuplicateAuditSelectionState(report);

        Loaded += (_, _) =>
        {
            if (!_initialized)
            {
                _initialized = true;
                UpdateSummaryAndTabs();
                RenderGroups();
            }
            _ = PrecomputeFileExistsAsync(report);
        };
        ActualThemeChanged += (_, _) =>
        {
            UpdateSummaryAndTabs();
            RenderGroups();
        };
    }

    private async Task PrecomputeFileExistsAsync(DuplicateAuditReport report)
    {
        var paths = report.Groups
            .SelectMany(g => g.Entries)
            .Select(e => e.FullPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var existsMap = await Task.Run(() =>
        {
            var map = new Dictionary<string, bool>(paths.Count, StringComparer.OrdinalIgnoreCase);
            foreach (string p in paths)
            {
                map[p] = LongPathHelper.FileExists(p);
            }
            return map;
        });
        _fileExistsCache = existsMap;
        // Reveal buttons check existence lazily on click; no full UI rebuild required.
    }

    private void OnFilterTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
            return;

        _filterMode = tag switch
        {
            "Exact" => DuplicateAuditFilterMode.ExactFingerprintOnly,
            "Metadata" => DuplicateAuditFilterMode.MetadataMatchOnly,
            "Selected" => DuplicateAuditFilterMode.SelectedOnly,
            _ => DuplicateAuditFilterMode.All,
        };

        UpdateSummaryAndTabs();
        RenderGroups();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        RenderGroups();
    }

    private void OnSelectExactPresetClick(object sender, RoutedEventArgs e)
    {
        _state.ApplyExactFingerprintOnly();
        RefreshAll();
    }

    private void OnSelectRecommendedPresetClick(object sender, RoutedEventArgs e)
    {
        _state.ApplyRecommended();
        RefreshAll();
    }

    private void OnClearAllPresetClick(object sender, RoutedEventArgs e)
    {
        _state.ClearAll();
        RefreshAll();
    }

    private void OnPermanentDeleteToggled(object sender, RoutedEventArgs e)
    {
        PermanentDeleteCheckBox.Foreground = PermanentDelete
            ? ResolveBrush("ZuneDangerInkBrush", Color.FromArgb(0xFF, 0xF8, 0x71, 0x71))
            : ResolveBrush("ZuneInkSecondaryBrush", Color.FromArgb(0xFF, 0xB5, 0xB5, 0xB5));
        UpdateSummaryAndTabs();
        SelectionStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshAll()
    {
        UpdateSummaryAndTabs();
        RenderGroups();
        SelectionStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshInPlaceAfterToggle(string groupId, DuplicateTrackEntry entry)
    {
        bool isSelected = _state.IsSelected(groupId, entry);
        var emptiedGroupIds = _state.GetEmptiedGroupIds();
        bool isGroupEmptied = emptiedGroupIds.Contains(groupId);
        var dangerSurfaceBrush = ResolveBrush("ZuneDangerSurfaceBrush", Color.FromArgb(0x26, 0xB4, 0x23, 0x18));
        var dangerInkBrush = ResolveBrush("ZuneDangerInkBrush", Color.FromArgb(0xFF, 0xFD, 0xA4, 0xAF));
        var successBrush = ResolveBrush("ZuneStatusSuccessBrush", Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
        var elevatedBrush = ResolveBrush("ZuneSurfaceElevatedBrush", Color.FromArgb(0xFF, 0x15, 0x15, 0x15));
        var hairlineBrush = ResolveBrush("ZuneHairlineBrush", Color.FromArgb(0xFF, 0x29, 0x29, 0x29));
        var inkPrimary = ResolveBrush("ZuneInkPrimaryBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var inkSecondary = ResolveBrush("ZuneInkSecondaryBrush", Color.FromArgb(0xFF, 0xB5, 0xB5, 0xB5));
        var transparentBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        string rowKey = $"{groupId}::{entry.FullPath}";
        if (_rowHandles.TryGetValue(rowKey, out var row))
        {
            row.RowBorder.Background = isSelected ? dangerSurfaceBrush : transparentBrush;
            row.Rail.Background = isSelected
                ? dangerInkBrush
                : (row.IsRecommendedKeep ? successBrush : transparentBrush);
            row.StatusBadge.Background = isSelected ? dangerSurfaceBrush : elevatedBrush;
            row.StatusBadge.BorderBrush = isSelected
                ? dangerInkBrush
                : (row.IsRecommendedKeep ? successBrush : hairlineBrush);
            row.StatusBadgeText.Text = isSelected ? "待清理" : "保留";
            row.StatusBadgeText.Foreground = isSelected
                ? dangerInkBrush
                : (row.IsRecommendedKeep ? successBrush : inkSecondary);
            row.PathText.Foreground = isSelected ? inkSecondary : inkPrimary;
            if (row.CheckBox.IsChecked != isSelected)
            {
                row.CheckBox.IsChecked = isSelected;
            }
        }

        if (_groupHandles.TryGetValue(groupId, out var grp))
        {
            int selectedInGroup = _state.CountSelectedInGroup(groupId);
            long reclaimInGroup = _state.GetSelectedReclaimableBytesInGroup(groupId);
            grp.CountText.Text = selectedInGroup > 0
                ? $"已选 {selectedInGroup}/{grp.TotalEntries} · {FormatBytes(reclaimInGroup)}"
                : $"保留全部 ({grp.TotalEntries})";
            grp.CountText.Foreground = isGroupEmptied ? dangerInkBrush : inkSecondary;
            grp.CardBorder.BorderBrush = isGroupEmptied ? dangerInkBrush : hairlineBrush;
            grp.OrphanBanner.Visibility = isGroupEmptied ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateSummaryAndTabs();
        SelectionStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSummaryAndTabs()
    {
        var report = _state.Report;
        bool hasEmptied = _state.HasEmptiedGroup;
        int selectedCount = _state.SelectedCount;
        long selectedBytes = _state.SelectedReclaimableBytes;

        var accentBrush = ResolveBrush("ZuneAccentBrush", Color.FromArgb(0xFF, 0xE5, 0x00, 0x6B));
        var accentInkBrush = ResolveBrush("ZuneAccentInkBrush", Color.FromArgb(0xFF, 0xFF, 0x5C, 0x9E));
        var dangerInkBrush = ResolveBrush("ZuneDangerInkBrush", Color.FromArgb(0xFF, 0xFD, 0xA4, 0xAF));
        var dangerSurfaceBrush = ResolveBrush("ZuneDangerSurfaceBrush", Color.FromArgb(0x26, 0xB4, 0x23, 0x18));
        var subtleBrush = ResolveBrush("ZuneSurfaceSubtleBrush", Color.FromArgb(0xFF, 0x0E, 0x0E, 0x0E));
        var hairlineBrush = ResolveBrush("ZuneHairlineBrush", Color.FromArgb(0xFF, 0x29, 0x29, 0x29));
        var inkPrimary = ResolveBrush("ZuneInkPrimaryBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var inkSecondary = ResolveBrush("ZuneInkSecondaryBrush", Color.FromArgb(0xFF, 0xB5, 0xB5, 0xB5));
        var transparentBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        KpiGroupsValue.Text = report.GroupCount.ToString("N0");
        KpiGroupsDetail.Text = $"指纹一致 {report.ExactFingerprintGroupCount} · 元数据疑似 {report.MetadataMatchGroupCount}";

        KpiRedundantValue.Text = report.RedundantTrackCount.ToString("N0");
        KpiRedundantDetail.Text = $"共检查 {report.TotalIndexedTracks:N0} 首（跳过副本 {report.DiskSkippedDuplicatesChecked:N0}）";

        KpiSelectedValue.Text = selectedCount.ToString("N0");
        KpiSelectedValue.Foreground = hasEmptied ? dangerInkBrush : accentInkBrush;
        KpiSelectedDetail.Text = hasEmptied ? "存在整组清空风险" : "每组均至少保留 1 份";
        KpiSelectedDetail.Foreground = hasEmptied ? dangerInkBrush : inkSecondary;
        KpiSelectedCard.Background = hasEmptied ? dangerSurfaceBrush : subtleBrush;
        KpiSelectedCard.BorderBrush = hasEmptied ? dangerInkBrush : hairlineBrush;

        KpiReclaimValue.Text = FormatBytes(selectedBytes);
        KpiReclaimDetail.Text = $"总计可释放 {FormatBytes(report.ReclaimableBytes)}";

        FilterAllButton.Content = $"全部 ({_state.CountGroupsMatching(DuplicateAuditFilterMode.All)})";
        FilterExactButton.Content = $"指纹一致 ({_state.CountGroupsMatching(DuplicateAuditFilterMode.ExactFingerprintOnly)})";
        FilterMetaButton.Content = $"元数据疑似 ({_state.CountGroupsMatching(DuplicateAuditFilterMode.MetadataMatchOnly)})";
        FilterSelectedButton.Content = $"已勾选 ({_state.CountGroupsMatching(DuplicateAuditFilterMode.SelectedOnly)})";

        ApplyTabStyle(FilterAllButton, _filterMode == DuplicateAuditFilterMode.All, accentBrush, transparentBrush, inkPrimary, inkSecondary);
        ApplyTabStyle(FilterExactButton, _filterMode == DuplicateAuditFilterMode.ExactFingerprintOnly, accentBrush, transparentBrush, inkPrimary, inkSecondary);
        ApplyTabStyle(FilterMetaButton, _filterMode == DuplicateAuditFilterMode.MetadataMatchOnly, accentBrush, transparentBrush, inkPrimary, inkSecondary);
        ApplyTabStyle(FilterSelectedButton, _filterMode == DuplicateAuditFilterMode.SelectedOnly, accentBrush, transparentBrush, inkPrimary, inkSecondary);

        if (hasEmptied)
        {
            FooterSummaryText.Text = "检测到至少一组重复曲目的全部副本均被勾选删除。为防误删孤本，请至少取消勾选 1 个保留版本。";
            FooterSummaryText.Foreground = dangerInkBrush;
        }
        else
        {
            string modeNote = PermanentDelete ? "警告：将永久删除所选文件且不可恢复" : "默认移至回收站，可随时恢复";
            FooterSummaryText.Text = $"已勾选 {selectedCount} 个副本，预计释放 {FormatBytes(selectedBytes)}；{modeNote}。";
            FooterSummaryText.Foreground = PermanentDelete ? dangerInkBrush : inkSecondary;
        }
    }

    private static void ApplyTabStyle(
        Button btn,
        bool isActive,
        Brush accentBrush,
        Brush transparentBrush,
        Brush inkPrimary,
        Brush inkSecondary)
    {
        btn.BorderBrush = isActive ? accentBrush : transparentBrush;
        btn.Foreground = isActive ? inkPrimary : inkSecondary;
        btn.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void RenderGroups()
    {
        GroupsContainer.Children.Clear();
        _rowHandles.Clear();
        _groupHandles.Clear();
        var visibleGroups = _state.GetVisibleGroups(_filterMode, SearchBox?.Text);
        if (visibleGroups.Count == 0)
        {
            GroupsScrollViewer.Visibility = Visibility.Collapsed;
            EmptyFilterPanel.Visibility = Visibility.Visible;
            return;
        }

        GroupsScrollViewer.Visibility = Visibility.Visible;
        EmptyFilterPanel.Visibility = Visibility.Collapsed;

        var emptiedGroupIds = _state.GetEmptiedGroupIds();

        var accentBrush = ResolveBrush("ZuneAccentBrush", Color.FromArgb(0xFF, 0xE5, 0x00, 0x6B));
        var onAccentBrush = ResolveBrush("ZuneInkOnAccentBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var cardBrush = ResolveBrush("ZuneSurfaceCardBrush", Color.FromArgb(0xFF, 0x11, 0x11, 0x11));
        var subtleBrush = ResolveBrush("ZuneSurfaceSubtleBrush", Color.FromArgb(0xFF, 0x0E, 0x0E, 0x0E));
        var elevatedBrush = ResolveBrush("ZuneSurfaceElevatedBrush", Color.FromArgb(0xFF, 0x15, 0x15, 0x15));
        var hairlineBrush = ResolveBrush("ZuneHairlineBrush", Color.FromArgb(0xFF, 0x29, 0x29, 0x29));
        var hairlineSubtleBrush = ResolveBrush("ZuneHairlineSubtleBrush", Color.FromArgb(0xFF, 0x1E, 0x1E, 0x1E));
        var controlBorderBrush = ResolveBrush("ZuneBorderControlBrush", Color.FromArgb(0xFF, 0x73, 0x73, 0x73));
        var inkPrimary = ResolveBrush("ZuneInkPrimaryBrush", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var inkSecondary = ResolveBrush("ZuneInkSecondaryBrush", Color.FromArgb(0xFF, 0xB5, 0xB5, 0xB5));
        var inkTertiary = ResolveBrush("ZuneInkTertiaryBrush", Color.FromArgb(0xFF, 0x88, 0x88, 0x88));
        var dangerSurfaceBrush = ResolveBrush("ZuneDangerSurfaceBrush", Color.FromArgb(0x26, 0xB4, 0x23, 0x18));
        var dangerInkBrush = ResolveBrush("ZuneDangerInkBrush", Color.FromArgb(0xFF, 0xFD, 0xA4, 0xAF));
        var successBrush = ResolveBrush("ZuneStatusSuccessBrush", Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
        var warnBrush = ResolveBrush("ZuneStatusWarnBrush", Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B));
        var transparentBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        var monoFont = new FontFamily("Cascadia Mono, Consolas, Segoe UI");
        var flatBtnStyle = Application.Current.Resources.TryGetValue("ZuneFlatButtonStyle", out object? rawStyle)
            ? rawStyle as Style
            : null;

        foreach (var group in visibleGroups)
        {
            bool isGroupEmptied = emptiedGroupIds.Contains(group.GroupId);
            bool isExact = group.MatchKind == DuplicateMatchKind.ExactAudioFingerprint;
            int selectedInGroup = _state.CountSelectedInGroup(group.GroupId);
            long reclaimInGroup = _state.GetSelectedReclaimableBytesInGroup(group.GroupId);

            bool hasMultipleAlbums = group.Entries
                .Select(e => e.Album?.Trim() ?? "")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count() > 1;

            var cardStack = new StackPanel { Spacing = 0 };

            // Group Header
            var headerGrid = new Grid
            {
                Background = subtleBrush,
                BorderBrush = hairlineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 8, 12, 8),
                ColumnSpacing = 10,
            };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var headerLeft = new StackPanel { Spacing = 3 };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new Border
            {
                Padding = new Thickness(6, 2, 6, 2),
                Background = isExact ? accentBrush : elevatedBrush,
                BorderBrush = isExact ? accentBrush : controlBorderBrush,
                BorderThickness = new Thickness(isExact ? 0 : 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = group.MatchBadge,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isExact ? onAccentBrush : inkPrimary,
                },
            });

            var titleBlock = new TextBlock
            {
                Text = group.DisplayTitle,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = inkPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 480,
            };
            ToolTipService.SetToolTip(titleBlock, group.DisplayTitle);
            titleRow.Children.Add(titleBlock);
            headerLeft.Children.Add(titleRow);

            headerLeft.Children.Add(new TextBlock
            {
                Text = group.DetailSummary,
                FontSize = 11.5,
                Foreground = inkSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(headerLeft, 0);
            headerGrid.Children.Add(headerLeft);

            var headerRight = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var groupCountText = new TextBlock
            {
                Text = selectedInGroup > 0
                    ? $"已选 {selectedInGroup}/{group.Entries.Count} · {FormatBytes(reclaimInGroup)}"
                    : $"保留全部 ({group.Entries.Count})",
                FontSize = 11,
                FontFamily = monoFont,
                Foreground = isGroupEmptied ? dangerInkBrush : inkSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
            };
            headerRight.Children.Add(groupCountText);

            string gid = group.GroupId;
            var keepRecBtn = new Button
            {
                Content = "仅留推荐",
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                Style = flatBtnStyle,
            };
            keepRecBtn.Click += (_, _) =>
            {
                _state.ApplyGroupRecommended(gid);
                RefreshAll();
            };
            headerRight.Children.Add(keepRecBtn);

            var keepAllBtn = new Button
            {
                Content = "全部保留",
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                Style = flatBtnStyle,
            };
            keepAllBtn.Click += (_, _) =>
            {
                _state.KeepAllInGroup(gid);
                RefreshAll();
            };
            headerRight.Children.Add(keepAllBtn);

            Grid.SetColumn(headerRight, 1);
            headerGrid.Children.Add(headerRight);
            cardStack.Children.Add(headerGrid);

            // Inline Orphan Guard Banner (always created so toggling updates Visibility in-place without rebuilding)
            var orphanBanner = new Border
            {
                Visibility = isGroupEmptied ? Visibility.Visible : Visibility.Collapsed,
                Background = dangerSurfaceBrush,
                BorderBrush = dangerInkBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 6, 12, 6),
                Child = new TextBlock
                {
                    Text = "此组所有副本均被勾选删除，请至少取消勾选 1 个版本以保留孤本。",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = dangerInkBrush,
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            cardStack.Children.Add(orphanBanner);

            // Candidate Rows
            for (int i = 0; i < group.Entries.Count; i++)
            {
                var entry = group.Entries[i];
                bool isChecked = _state.IsSelected(group.GroupId, entry);
                bool isLastRow = i == group.Entries.Count - 1;

                var rowBorder = new Border
                {
                    Background = isChecked ? dangerSurfaceBrush : transparentBrush,
                    BorderBrush = hairlineSubtleBrush,
                    BorderThickness = new Thickness(0, 0, 0, isLastRow ? 0 : 1),
                };

                var rowGrid = new Grid { ColumnSpacing = 10 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) }); // Visual rail
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) }); // CheckBox
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Status + path
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) }); // Tabular specs
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Reveal button

                // Left 3px rail
                var rail = new Border
                {
                    Background = isChecked
                        ? dangerInkBrush
                        : (entry.IsRecommendedKeep ? successBrush : transparentBrush),
                };
                Grid.SetColumn(rail, 0);
                rowGrid.Children.Add(rail);

                // Col 1: CheckBox
                var cb = new CheckBox
                {
                    IsChecked = isChecked,
                    MinWidth = 0,
                    Padding = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var capturedGroupId = group.GroupId;
                var capturedEntry = entry;
                cb.Checked += (_, _) =>
                {
                    if (_state.IsSelected(capturedGroupId, capturedEntry)) return;
                    _state.SetSelected(capturedGroupId, capturedEntry, true);
                    RefreshInPlaceAfterToggle(capturedGroupId, capturedEntry);
                };
                cb.Unchecked += (_, _) =>
                {
                    if (!_state.IsSelected(capturedGroupId, capturedEntry)) return;
                    _state.SetSelected(capturedGroupId, capturedEntry, false);
                    RefreshInPlaceAfterToggle(capturedGroupId, capturedEntry);
                };
                Grid.SetColumn(cb, 1);
                rowGrid.Children.Add(cb);

                // Col 2: Clickable metadata & path area (isolated from CheckBox & reveal button to prevent double toggle)
                var infoPanel = new StackPanel
                {
                    Spacing = 3,
                    Padding = new Thickness(0, 8, 0, 8),
                    Background = transparentBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                infoPanel.Tapped += (_, _) =>
                {
                    _state.ToggleSelected(capturedGroupId, capturedEntry);
                    RefreshInPlaceAfterToggle(capturedGroupId, capturedEntry);
                };

                var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var statusBadgeText = new TextBlock
                {
                    Text = isChecked ? "待清理" : "保留",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isChecked ? dangerInkBrush : (entry.IsRecommendedKeep ? successBrush : inkSecondary),
                };
                var statusBadge = new Border
                {
                    Padding = new Thickness(5, 1, 5, 1),
                    Background = isChecked ? dangerSurfaceBrush : elevatedBrush,
                    BorderBrush = isChecked ? dangerInkBrush : (entry.IsRecommendedKeep ? successBrush : hairlineBrush),
                    BorderThickness = new Thickness(1),
                    Child = statusBadgeText,
                };
                badgeRow.Children.Add(statusBadge);

                if (entry.IsRecommendedKeep)
                {
                    badgeRow.Children.Add(new Border
                    {
                        Padding = new Thickness(5, 1, 5, 1),
                        Background = elevatedBrush,
                        BorderBrush = successBrush,
                        BorderThickness = new Thickness(1),
                        Child = new TextBlock
                        {
                            Text = "推荐保留",
                            FontSize = 10.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = successBrush,
                        },
                    });
                    if (!string.IsNullOrWhiteSpace(entry.KeepReason))
                    {
                        badgeRow.Children.Add(new TextBlock
                        {
                            Text = entry.KeepReason,
                            FontSize = 11,
                            Foreground = inkSecondary,
                            VerticalAlignment = VerticalAlignment.Center,
                        });
                    }
                }

                if (entry.IsUnindexedDiskCopy)
                {
                    badgeRow.Children.Add(new Border
                    {
                        Padding = new Thickness(5, 1, 5, 1),
                        Background = elevatedBrush,
                        BorderBrush = warnBrush,
                        BorderThickness = new Thickness(1),
                        Child = new TextBlock
                        {
                            Text = "未入库副本",
                            FontSize = 10.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = warnBrush,
                        },
                    });
                }

                if (hasMultipleAlbums && !string.IsNullOrWhiteSpace(entry.Album))
                {
                    var albumNote = new TextBlock
                    {
                        Text = entry.Album,
                        FontSize = 11,
                        Foreground = inkTertiary,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 220,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    ToolTipService.SetToolTip(albumNote, entry.Album);
                    badgeRow.Children.Add(albumNote);
                }

                infoPanel.Children.Add(badgeRow);

                var pathText = new TextBlock
                {
                    Text = entry.RelPath,
                    FontSize = 11.5,
                    FontFamily = monoFont,
                    Foreground = isChecked ? inkSecondary : inkPrimary,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                ToolTipService.SetToolTip(pathText, entry.FullPath);
                infoPanel.Children.Add(pathText);

                Grid.SetColumn(infoPanel, 2);
                rowGrid.Children.Add(infoPanel);

                // Col 3: Right-aligned tabular audio specs & stats
                var specPanel = new StackPanel
                {
                    Spacing = 2,
                    Padding = new Thickness(0, 8, 0, 8),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = transparentBrush,
                };
                specPanel.Tapped += (_, _) =>
                {
                    _state.ToggleSelected(capturedGroupId, capturedEntry);
                    RefreshInPlaceAfterToggle(capturedGroupId, capturedEntry);
                };

                string sr = entry.SampleRateHz > 0 ? $"{entry.SampleRateHz / 1000.0:0.#}kHz" : "";
                string bd = entry.BitDepth is > 0 ? $"/{entry.BitDepth}bit" : "";
                string br = entry.BitrateKbps is > 0 ? $" · {entry.BitrateKbps}kbps" : "";
                specPanel.Children.Add(new TextBlock
                {
                    Text = $"{entry.Codec.ToUpperInvariant()} {sr}{bd}{br}",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = monoFont,
                    Foreground = inkPrimary,
                    HorizontalAlignment = HorizontalAlignment.Right,
                });

                string dur = FormatDuration(entry.DurationMs);
                string stat = entry.IsUnindexedDiskCopy
                    ? "未入库"
                    : (entry.EffectivePlayCount > 0 || entry.Rating >= 5
                        ? $"播放 {entry.EffectivePlayCount}{(entry.Rating >= 5 ? " · ♥" : "")}"
                        : "已入库");
                specPanel.Children.Add(new TextBlock
                {
                    Text = $"{FormatBytes(entry.FileSize)} · {dur} · {stat}",
                    FontSize = 11,
                    FontFamily = monoFont,
                    Foreground = inkSecondary,
                    HorizontalAlignment = HorizontalAlignment.Right,
                });
                Grid.SetColumn(specPanel, 3);
                rowGrid.Children.Add(specPanel);

                // Col 4: Reveal in Explorer button (never blocks UI thread with sync disk I/O)
                bool fileExists = !_fileExistsCache.TryGetValue(entry.FullPath, out bool cachedExists) || cachedExists;
                var revealBtn = new Button
                {
                    Margin = new Thickness(0, 0, 10, 0),
                    Padding = new Thickness(8, 6, 8, 6),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = fileExists,
                    Style = flatBtnStyle,
                    Content = new FontIcon
                    {
                        Glyph = "\uE838",
                        FontSize = 13,
                    },
                };
                ToolTipService.SetToolTip(revealBtn, fileExists ? "在资源管理器中定位文件" : "文件在磁盘上不存在");
                string pathToReveal = entry.FullPath;
                revealBtn.Click += (_, _) => RevealInExplorer(pathToReveal);
                Grid.SetColumn(revealBtn, 4);
                rowGrid.Children.Add(revealBtn);

                rowBorder.Child = rowGrid;
                cardStack.Children.Add(rowBorder);
                _rowHandles[$"{group.GroupId}::{entry.FullPath}"] = new RowVisualHandle(
                    rowBorder, rail, cb, statusBadge, statusBadgeText, pathText, entry.IsRecommendedKeep);
            }

            var groupCardBorder = new Border
            {
                Background = cardBrush,
                BorderBrush = isGroupEmptied ? dangerInkBrush : hairlineBrush,
                BorderThickness = new Thickness(1),
                Child = cardStack,
            };
            _groupHandles[group.GroupId] = new GroupVisualHandle(
                group.GroupId, group.Entries.Count, groupCardBorder, groupCountText, orphanBanner);
            GroupsContainer.Children.Add(groupCardBorder);
        }
    }

    private Brush ResolveBrush(string key, Color fallback)
    {
        string themeKey = ActualTheme == ElementTheme.Light ? "Light" : "Default";
        var resources = Application.Current.Resources;
        if (resources.ThemeDictionaries.TryGetValue(themeKey, out object? dictObj)
            && dictObj is ResourceDictionary dict
            && dict.TryGetValue(key, out object? themedBrushObj)
            && themedBrushObj is Brush themedBrush)
        {
            return themedBrush;
        }
        foreach (var merged in resources.MergedDictionaries)
        {
            if (merged.ThemeDictionaries.TryGetValue(themeKey, out object? mDictObj)
                && mDictObj is ResourceDictionary mDict
                && mDict.TryGetValue(key, out object? mBrushObj)
                && mBrushObj is Brush mBrush)
            {
                return mBrush;
            }
            if (merged.TryGetValue(key, out object? mDirectObj) && mDirectObj is Brush mDirect)
            {
                return mDirect;
            }
        }
        if (resources.TryGetValue(key, out object? brushObj) && brushObj is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(fallback);
    }

    private static void RevealInExplorer(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        try
        {
            string clean = LongPathHelper.StripExtendedPrefix(fullPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{clean}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // Non-fatal shell launch failure
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private static string FormatDuration(long durationMs)
    {
        if (durationMs <= 0) return "--:--";
        var ts = TimeSpan.FromMilliseconds(durationMs);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}
