using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Tonewise.Desktop.Models;
using Tonewise.SyncHost.Playlists;
using Windows.System;

namespace Tonewise.Desktop;

public sealed partial class MainWindow : Window
{
    private IReadOnlyList<EntityGroupItem> ResolveTargetAlbumsForAction(object? sender)
    {
        if (ViewModel.IsAlbumsWallExpanded && AlbumsCoverGridView is not null)
        {
            var selected = AlbumsCoverGridView.SelectedItems.OfType<EntityGroupItem>().ToList();
            var rightClicked = _rightClickedEntityGroup;
            if (rightClicked is not null)
            {
                if (selected.Count > 1 && selected.Any(a => string.Equals(a.Key, rightClicked.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    return selected;
                }
                if (selected.Count <= 1)
                {
                    return [rightClicked];
                }
            }
            if (selected.Count > 0)
            {
                return selected;
            }
        }

        if (ViewModel.IsAlbumsGridMode && ViewModel.SelectedEntityGroup is not null)
        {
            return [ViewModel.SelectedEntityGroup];
        }

        return [];
    }

    private IReadOnlyList<EntityGroupItem> ResolveTargetEntityGroupsForAction(object? sender)
    {
        if (ViewModel.IsAlbumsWallExpanded)
        {
            return ResolveTargetAlbumsForAction(sender);
        }

        var group = _rightClickedEntityGroup
            ?? (sender as FrameworkElement)?.DataContext as EntityGroupItem
            ?? ViewModel.SelectedEntityGroup;
        return group is not null ? [group] : [];
    }

    private async void OnAddToPlaylistShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsInteractiveInputFocused())
            return;

        args.Handled = true;
        if (ViewModel.IsAlbumsWallExpanded)
        {
            var albums = ResolveTargetAlbumsForAction(this);
            var albumTracks = albums.SelectMany(a => a.Tracks).DistinctBy(t => t.TrackUid, StringComparer.Ordinal).ToList();
            string desc = albums.Count == 1
                ? $"专辑「{albums[0].Title}」（共 {albumTracks.Count} 首）"
                : $"已选 {albums.Count} 张专辑（共 {albumTracks.Count} 首）";
            await RunSafeUiActionAsync(() => ShowAddToPlaylistDialogAsync(albumTracks, desc), "添加到歌单");
            return;
        }

        var tracks = ResolveTargetTracksForAction(this);
        await RunSafeUiActionAsync(() => ShowAddToPlaylistDialogAsync(tracks), "添加到歌单");
    }

    private async void OnToolbarAddToPlaylistClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.IsAlbumsWallExpanded)
        {
            var albums = ResolveTargetAlbumsForAction(sender);
            var albumTracks = albums.SelectMany(a => a.Tracks).DistinctBy(t => t.TrackUid, StringComparer.Ordinal).ToList();
            string desc = albums.Count == 1
                ? $"专辑「{albums[0].Title}」（共 {albumTracks.Count} 首）"
                : $"已选 {albums.Count} 张专辑（共 {albumTracks.Count} 首）";
            await RunSafeUiActionAsync(() => ShowAddToPlaylistDialogAsync(albumTracks, desc), "添加到歌单");
            return;
        }

        await RunSafeUiActionAsync(() => ShowAddToPlaylistDialogAsync(ResolveTargetTracksForAction(sender)), "添加到歌单");
    }

    private async void OnAddSelectedEntityGroupToPlaylistClick(object sender, RoutedEventArgs e)
    {
        var group = ViewModel.SelectedEntityGroup;
        if (group is null)
        {
            ViewModel.Notify("请先选择一个分组。", "warning");
            return;
        }
        await RunSafeUiActionAsync(
            () => ShowAddToPlaylistDialogAsync(group.Tracks, $"分组「{group.Title}」（共 {group.Tracks.Count} 首）"),
            "添加到歌单");
    }

    private async void OnDeleteSelectedAlbumClick(object sender, RoutedEventArgs e)
    {
        var group = ViewModel.SelectedEntityGroup;
        if (group is null)
        {
            ViewModel.Notify("请先选择要删除的专辑。", "warning");
            return;
        }
        await RunSafeUiActionAsync(() => ShowDeleteAlbumsConfirmAndExecuteAsync([group]), "删除专辑");
    }

    private async void OnContextAddEntityGroupToPlaylistClick(object sender, RoutedEventArgs e)
    {
        var groups = ResolveTargetEntityGroupsForAction(sender);
        _rightClickedEntityGroup = null;
        if (groups.Count == 0)
        {
            ViewModel.Notify("请先选择专辑或分组。", "warning");
            return;
        }
        var tracks = groups.SelectMany(g => g.Tracks).DistinctBy(t => t.TrackUid, StringComparer.Ordinal).ToList();
        string desc = groups.Count == 1
            ? $"「{groups[0].Title}」（共 {tracks.Count} 首）"
            : $"已选 {groups.Count} 个分组（共 {tracks.Count} 首）";
        await RunSafeUiActionAsync(() => ShowAddToPlaylistDialogAsync(tracks, desc), "添加到歌单");
    }

    private async void OnContextDeleteEntityGroupClick(object sender, RoutedEventArgs e)
    {
        var albums = ResolveTargetAlbumsForAction(sender);
        _rightClickedEntityGroup = null;
        if (albums.Count == 0)
        {
            ViewModel.Notify("请先选择要删除的专辑。", "warning");
            return;
        }
        await RunSafeUiActionAsync(() => ShowDeleteAlbumsConfirmAndExecuteAsync(albums), "删除专辑");
    }

    internal async void OnContextDeleteTracksClick(object sender, RoutedEventArgs e)
    {
        var targets = ResolveTargetTracksForAction(sender);
        await RunSafeUiActionAsync(() => ShowDeleteTracksConfirmAndExecuteAsync(targets), "删除曲目");
    }

    private void OnContextRemoveFromCurrentPlaylistClick(object sender, RoutedEventArgs e)
    {
        RemoveSelectedTracksFromCurrentPlaylist();
    }

    private async Task ShowDeleteTracksConfirmAndExecuteAsync(
        IReadOnlyList<TrackItem> tracks,
        bool preselectPermanent = false)
    {
        var valid = (tracks ?? [])
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.FullPath) && !t.TrackUid.StartsWith("unmatched:", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(t => t.TrackUid, StringComparer.Ordinal)
            .ToList();

        if (valid.Count == 0)
        {
            ViewModel.Notify("请先选择要删除的本地曲目。", "warning");
            return;
        }

        var preview = ViewModel.PreviewTrackDeletion(valid);
        var sampleLines = valid
            .Take(6)
            .Select(t => $"• {(string.IsNullOrWhiteSpace(t.ArtistsDisplay) ? t.Title : $"{t.ArtistsDisplay} — {t.Title}")}")
            .ToList();
        if (valid.Count > 6)
        {
            sampleLines.Add($"• ... 等共 {valid.Count} 首曲目");
        }

        string title = valid.Count == 1 ? $"删除曲目「{valid[0].Title}」？" : $"删除选中的 {valid.Count} 首曲目？";
        var (confirmed, permanent, cleanExclusive) = await ShowUnifiedDeleteConfirmDialogAsync(
            title: title,
            summaryLine: $"将删除 {valid.Count} 个本地音频文件（预计释放 {FormatBytesDisplay(preview.TotalBytes)}），并同步清理曲库索引、待审队列与手机发送队列。",
            sampleLines: sampleLines,
            exclusiveAlbumDirCount: preview.ExclusiveAlbumDirectories.Count,
            defaultCleanExclusive: false,
            preselectPermanent: preselectPermanent);

        if (!confirmed) return;

        var result = await ViewModel.DeleteTracksAsync(valid, permanent, cleanExclusive);
        ClearUiSelectionsAfterDeletion(result);
    }

    private async Task ShowDeleteAlbumsConfirmAndExecuteAsync(
        IReadOnlyList<EntityGroupItem> albums,
        bool preselectPermanent = false)
    {
        var validAlbums = (albums ?? [])
            .Where(a => a is not null && a.Tracks.Count > 0)
            .DistinctBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validAlbums.Count == 0)
        {
            ViewModel.Notify("请先选择要删除的专辑。", "warning");
            return;
        }

        var allAlbumTracks = validAlbums
            .SelectMany(a => a.Tracks)
            .Where(t => !string.IsNullOrWhiteSpace(t.FullPath) && !t.TrackUid.StartsWith("unmatched:", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(t => t.TrackUid, StringComparer.Ordinal)
            .ToList();

        if (allAlbumTracks.Count == 0)
        {
            ViewModel.Notify("所选专辑中没有可删除的本地音频文件。", "warning");
            return;
        }

        var preview = ViewModel.PreviewTrackDeletion(allAlbumTracks);
        var sampleLines = validAlbums
            .Take(6)
            .Select(a => $"• {a.Title}（{a.Tracks.Count} 首）")
            .ToList();
        if (validAlbums.Count > 6)
        {
            sampleLines.Add($"• ... 等共 {validAlbums.Count} 张专辑");
        }

        string title = validAlbums.Count == 1
            ? $"删除专辑「{validAlbums[0].Title}」？"
            : $"删除选中的 {validAlbums.Count} 张专辑？";

        var (confirmed, permanent, cleanExclusive) = await ShowUnifiedDeleteConfirmDialogAsync(
            title: title,
            summaryLine: $"将删除 {validAlbums.Count} 张专辑共 {allAlbumTracks.Count} 首本地音频（预计释放 {FormatBytesDisplay(preview.TotalBytes)}），并同步清理曲库索引、Quickplay 固定与手机发送队列。",
            sampleLines: sampleLines,
            exclusiveAlbumDirCount: preview.ExclusiveAlbumDirectories.Count,
            defaultCleanExclusive: preview.ExclusiveAlbumDirectories.Count > 0,
            preselectPermanent: preselectPermanent);

        if (!confirmed) return;

        var result = await ViewModel.DeleteAlbumsAsync(validAlbums, permanent, cleanExclusive);
        ClearUiSelectionsAfterDeletion(result);
    }

    private async Task<(bool Confirmed, bool PermanentDelete, bool CleanExclusiveFolders)> ShowUnifiedDeleteConfirmDialogAsync(
        string title,
        string summaryLine,
        IReadOnlyList<string> sampleLines,
        int exclusiveAlbumDirCount,
        bool defaultCleanExclusive,
        bool preselectPermanent)
    {
        var panel = new StackPanel { Spacing = 10, MaxWidth = 460 };

        panel.Children.Add(new TextBlock
        {
            Text = summaryLine,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        });

        panel.Children.Add(new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            BorderThickness = new Thickness(1),
            BorderBrush = ResolveBrush("ZuneHairlineBrush", Windows.UI.Color.FromArgb(0xFF, 0x44, 0x44, 0x44)),
            Background = ResolveBrush("ZuneSurfaceElevatedBrush", Windows.UI.Color.FromArgb(0x20, 0x80, 0x80, 0x80)),
            Child = new TextBlock
            {
                Text = string.Join(Environment.NewLine, sampleLines),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Foreground = ResolveBrush("ZuneInkSecondaryBrush", Windows.UI.Color.FromArgb(0xFF, 0x99, 0x99, 0x99)),
            },
        });

        CheckBox? cleanExclusiveCheckBox = null;
        if (exclusiveAlbumDirCount > 0)
        {
            cleanExclusiveCheckBox = new CheckBox
            {
                Content = $"同时回收独占专辑目录的封面/小册子及空目录（共 {exclusiveAlbumDirCount} 个目录）",
                IsChecked = defaultCleanExclusive,
                FontSize = 12,
            };
            panel.Children.Add(cleanExclusiveCheckBox);
        }

        var errorColor = RootWorkbench.ActualTheme == ElementTheme.Light
            ? Windows.UI.Color.FromArgb(0xFF, 0xB9, 0x1C, 0x1C)
            : Windows.UI.Color.FromArgb(0xFF, 0xF8, 0x71, 0x71);
        var permanentWarning = new TextBlock
        {
            Text = "警告：已开启永久删除，音频文件将直接从磁盘抹除且无法从回收站恢复！",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = new SolidColorBrush(errorColor),
            Visibility = preselectPermanent ? Visibility.Visible : Visibility.Collapsed,
        };

        var permanentCheckBox = new CheckBox
        {
            Content = "跳过回收站，直接永久删除（不可恢复）",
            IsChecked = preselectPermanent,
            FontSize = 12,
        };
        panel.Children.Add(permanentCheckBox);
        panel.Children.Add(permanentWarning);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = preselectPermanent ? "永久删除" : "移至回收站",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = RootWorkbench.ActualTheme,
        };

        void SyncPermanentUi()
        {
            bool perm = permanentCheckBox.IsChecked == true;
            dialog.PrimaryButtonText = perm ? "永久删除" : "移至回收站";
            permanentWarning.Visibility = perm ? Visibility.Visible : Visibility.Collapsed;
        }

        permanentCheckBox.Checked += (_, _) => SyncPermanentUi();
        permanentCheckBox.Unchecked += (_, _) => SyncPermanentUi();

        var res = await ShowDialogSafeAsync(dialog);
        return (
            Confirmed: res == ContentDialogResult.Primary,
            PermanentDelete: permanentCheckBox.IsChecked == true,
            CleanExclusiveFolders: cleanExclusiveCheckBox?.IsChecked == true);
    }

    private void ClearUiSelectionsAfterDeletion(Tonewise.SyncHost.Curation.LibraryDeletionResult result)
    {
        if (result.DeletedTrackUids.Count == 0 && result.AlreadyMissingTrackUids.Count == 0)
            return;

        TrackListView?.SelectedItems.Clear();
        AlbumsCoverGridView?.SelectedItems.Clear();
        ViewModel.SelectedAlbumCount = 0;

        var remaining = TrackListView?.SelectedItems.OfType<TrackItem>().ToList() ?? [];
        SyncInlineInspectorTargets(remaining);
    }

    private sealed record PlaylistPickerRow(
        PlaylistSummary Playlist,
        int ExistingMatchCount,
        int CandidateCount)
    {
        public string OverlapBadge => ExistingMatchCount <= 0
            ? ""
            : (ExistingMatchCount >= CandidateCount ? "已全部包含" : $"已含 {ExistingMatchCount}/{CandidateCount} 首");
    }

    private async Task ShowAddToPlaylistDialogAsync(
        IReadOnlyList<TrackItem> tracks,
        string? sourceDescription = null)
    {
        var validTracks = (tracks ?? [])
            .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Title))
            .DistinctBy(t => !string.IsNullOrWhiteSpace(t.TrackUid) ? $"uid:{t.TrackUid}" : $"meta:{t.ArtistsDisplay}|{t.Title}", StringComparer.Ordinal)
            .ToList();

        if (validTracks.Count == 0)
        {
            ViewModel.Notify("请先选择要添加到歌单的曲目或专辑。", "warning");
            return;
        }

        if (ViewModel.Playlists.Count == 0)
        {
            await ViewModel.RefreshPlaylistsAsync();
        }
        var currentPlaylists = ViewModel.Playlists.ToList();
        var allRows = currentPlaylists
            .Select(p => new PlaylistPickerRow(
                Playlist: p,
                ExistingMatchCount: 0,
                CandidateCount: validTracks.Count))
            .ToList();
        using var overlapCts = new CancellationTokenSource();

        var rootPanel = new StackPanel { Spacing = 10, Width = 440 };

        rootPanel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(sourceDescription)
                ? $"将已选的 {validTracks.Count} 首曲目添加到歌单"
                : $"将{sourceDescription}添加到歌单",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });

        var searchBox = new TextBox
        {
            PlaceholderText = "搜索歌单名称...",
            FontSize = 12,
        };
        rootPanel.Children.Add(searchBox);

        var playlistListView = new ListView
        {
            MaxHeight = 220,
            SelectionMode = ListViewSelectionMode.Single,
            IsDoubleTapEnabled = true,
        };
        rootPanel.Children.Add(playlistListView);

        var emptyHint = new TextBlock
        {
            Text = allRows.Count == 0 ? "当前暂无歌单，可在下方直接输入名称新建。" : "未找到匹配的歌单。",
            FontSize = 12,
            Foreground = ResolveBrush("ZuneInkSecondaryBrush", Windows.UI.Color.FromArgb(0xFF, 0x99, 0x99, 0x99)),
            Visibility = allRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        rootPanel.Children.Add(emptyHint);

        var newRowGrid = new Grid { ColumnSpacing = 8 };
        newRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        newRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var newNameBox = new TextBox
        {
            PlaceholderText = "或输入新歌单名称直接创建...",
            FontSize = 12,
        };
        Grid.SetColumn(newNameBox, 0);

        var createAndAddBtn = new Button
        {
            Content = "新建并添加",
            FontSize = 12,
            IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(createAndAddBtn, 1);
        newRowGrid.Children.Add(newNameBox);
        newRowGrid.Children.Add(createAndAddBtn);
        rootPanel.Children.Add(newRowGrid);

        var skipDuplicatesCheckBox = new CheckBox
        {
            Content = "跳过歌单中已存在的曲目",
            IsChecked = true,
            FontSize = 12,
        };
        rootPanel.Children.Add(skipDuplicatesCheckBox);

        var dialog = new ContentDialog
        {
            Title = "添加到歌单",
            Content = rootPanel,
            PrimaryButtonText = "添加到选中歌单",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            RequestedTheme = RootWorkbench.ActualTheme,
        };

        PlaylistPickerRow? doubleTappedRow = null;
        string? inlineCreateName = null;

        void RenderPlaylistItems(string filter)
        {
            playlistListView.Items.Clear();
            string q = (filter ?? "").Trim();
            var filtered = allRows
                .Where(r => string.IsNullOrEmpty(q) || r.Playlist.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();

            emptyHint.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            playlistListView.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var row in filtered)
            {
                var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(4, 4, 4, 4) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                grid.Children.Add(new TextBlock
                {
                    Text = row.Playlist.Name,
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                });

                var countTb = new TextBlock
                {
                    Text = row.Playlist.CountBadge,
                    FontSize = 11,
                    Foreground = ResolveBrush("ZuneInkSecondaryBrush", Windows.UI.Color.FromArgb(0xFF, 0x99, 0x99, 0x99)),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(countTb, 1);
                grid.Children.Add(countTb);

                if (!string.IsNullOrEmpty(row.OverlapBadge))
                {
                    var overlapTb = new TextBlock
                    {
                        Text = row.OverlapBadge,
                        FontSize = 11,
                        Foreground = ResolveBrush("ZuneAccentInkBrush", Windows.UI.Color.FromArgb(0xFF, 0xE5, 0x00, 0x6B)),
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(overlapTb, 2);
                    grid.Children.Add(overlapTb);
                }

                playlistListView.Items.Add(new ListViewItem
                {
                    Tag = row,
                    Content = grid,
                });
            }

            if (playlistListView.Items.Count > 0 && playlistListView.SelectedIndex < 0)
            {
                playlistListView.SelectedIndex = 0;
            }
            dialog.IsPrimaryButtonEnabled = playlistListView.SelectedItem is ListViewItem;
        }

        searchBox.TextChanged += (_, _) => RenderPlaylistItems(searchBox.Text);
        playlistListView.SelectionChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = playlistListView.SelectedItem is ListViewItem;
        };
        playlistListView.DoubleTapped += (_, _) =>
        {
            if (playlistListView.SelectedItem is ListViewItem { Tag: PlaylistPickerRow row })
            {
                doubleTappedRow = row;
                dialog.Hide();
            }
        };

        newNameBox.TextChanged += (_, _) =>
        {
            createAndAddBtn.IsEnabled = !string.IsNullOrWhiteSpace(newNameBox.Text);
        };
        void CommitInlineCreate()
        {
            string candidate = (newNameBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(candidate)) return;
            inlineCreateName = candidate;
            dialog.Hide();
        }
        createAndAddBtn.Click += (_, _) => CommitInlineCreate();
        newNameBox.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                args.Handled = true;
                CommitInlineCreate();
            }
        };

        RenderPlaylistItems("");
        _ = Task.Run(async () =>
        {
            try
            {
                var overlapMap = await ViewModel.CountTracksOverlapAcrossPlaylistsAsync(currentPlaylists, validTracks, overlapCts.Token);
                if (overlapCts.IsCancellationRequested || overlapMap.Count == 0)
                    return;

                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (overlapCts.IsCancellationRequested) return;
                    bool anyChanged = false;
                    for (int i = 0; i < allRows.Count; i++)
                    {
                        if (overlapMap.TryGetValue(allRows[i].Playlist.FilePath, out int cnt) && cnt > 0)
                        {
                            allRows[i] = allRows[i] with { ExistingMatchCount = cnt };
                            anyChanged = true;
                        }
                    }
                    if (anyChanged)
                    {
                        string? selectedPath = (playlistListView.SelectedItem as ListViewItem)?.Tag is PlaylistPickerRow sel
                            ? sel.Playlist.FilePath
                            : null;
                        RenderPlaylistItems(searchBox.Text);
                        if (!string.IsNullOrWhiteSpace(selectedPath))
                        {
                            foreach (var item in playlistListView.Items.OfType<ListViewItem>())
                            {
                                if (item.Tag is PlaylistPickerRow r
                                    && string.Equals(r.Playlist.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase))
                                {
                                    playlistListView.SelectedItem = item;
                                    break;
                                }
                            }
                        }
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Dialog closed before overlap scan finished
            }
            catch
            {
                // Non-fatal: overlap badge is purely informational
            }
        });

        ContentDialogResult dlgResult;
        try
        {
            dlgResult = await ShowDialogSafeAsync(dialog);
        }
        finally
        {
            overlapCts.Cancel();
        }
        bool skipDupes = skipDuplicatesCheckBox.IsChecked != false;

        if (!string.IsNullOrWhiteSpace(inlineCreateName))
        {
            var created = await ViewModel.CreatePlaylistWithTracksAsync(
                inlineCreateName,
                validTracks,
                skipDuplicates: skipDupes,
                navigateToPlaylist: false);
            ViewModel.Notify($"已创建歌单「{created.Name}」并添加 {created.TotalCount} 首曲目。", "success");
            return;
        }

        var chosenRow = doubleTappedRow
            ?? (dlgResult == ContentDialogResult.Primary
                ? (playlistListView.SelectedItem as ListViewItem)?.Tag as PlaylistPickerRow
                : null);

        if (chosenRow is null)
            return;

        var appendResult = await ViewModel.AddTracksToPlaylistAsync(validTracks, chosenRow.Playlist, skipDuplicates: skipDupes);
        if (appendResult.AddedCount > 0)
        {
            string skipInfo = appendResult.SkippedDuplicateCount > 0
                ? $"（跳过 {appendResult.SkippedDuplicateCount} 首重复）"
                : "";
            ShowUndoableNotification(
                $"已添加 {appendResult.AddedCount} 首曲目到歌单「{appendResult.PlaylistName}」{skipInfo}。",
                () => _ = RunSafeUiActionAsync(async () =>
                {
                    await ViewModel.RestorePlaylistEntriesInPlaceAsync(chosenRow.Playlist, appendResult.PreviousEntries);
                    ViewModel.Notify($"已撤销：恢复歌单「{appendResult.PlaylistName}」添加前状态。", "success");
                }, "撤销添加到歌单"),
                "success");
        }
        else
        {
            ViewModel.Notify($"所选 {validTracks.Count} 首曲目均已在歌单「{appendResult.PlaylistName}」中，无需重复添加。", "info");
        }
    }

    private static Brush ResolveBrush(string key, Windows.UI.Color fallback)
    {
        if (Application.Current?.Resources is { } res && res.TryGetValue(key, out object? val) && val is Brush brush)
        {
            return brush;
        }
        return new SolidColorBrush(fallback);
    }

    private static string FormatBytesDisplay(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.0} MB";
        double gb = mb / 1024.0;
        return $"{gb:0.00} GB";
    }
}
