using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Tonewise.Desktop.Models;
using Tonewise.Desktop.Motion;
using Tonewise.Desktop.Services;
using Tonewise.SyncHost.Workbench;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI;

namespace Tonewise.Desktop;

public sealed partial class MainWindow : Window
{
    private Controls.SettingsPanelView? _settingsPanelView;
    private Controls.ClassicalCollectionView? _classicalCollectionView;
    private Controls.CommandPaletteView? _commandPaletteView;

    private void InitializeLazyPanelHosts()
    {
        if (ScenesDeckHost is not null)
        {
            ScenesDeckHost.ContentFactory = () => new Controls.ScenesDeckView(this);
            if (ScenesDeckHost.IsActive) ScenesDeckHost.EnsureRealized();
        }
        if (FilterDrawerHost is not null)
        {
            FilterDrawerHost.ContentFactory = () => new Controls.FilterDrawerView(this);
            if (FilterDrawerHost.IsActive) FilterDrawerHost.EnsureRealized();
        }
        if (SyncScrobbleHost is not null)
        {
            SyncScrobbleHost.ContentFactory = () => new Controls.SyncScrobblePanelView(this);
            if (SyncScrobbleHost.IsActive) SyncScrobbleHost.EnsureRealized();
        }
        if (SettingsPanelHost is not null)
        {
            SettingsPanelHost.ContentFactory = () =>
            {
                var view = new Controls.SettingsPanelView(this);
                _settingsPanelView = view;
                return view;
            };
            if (SettingsPanelHost.IsActive) SettingsPanelHost.EnsureRealized();
        }
        if (ClassicalCollectionHost is not null)
        {
            ClassicalCollectionHost.ContentFactory = () =>
            {
                var view = new Controls.ClassicalCollectionView(this);
                _classicalCollectionView = view;
                return view;
            };
            if (ClassicalCollectionHost.IsActive) ClassicalCollectionHost.EnsureRealized();
        }
        if (CommandPaletteOverlay is not null)
        {
            CommandPaletteOverlay.ContentFactory = () =>
            {
                var view = new Controls.CommandPaletteView(this);
                _commandPaletteView = view;
                return view;
            };
            if (CommandPaletteOverlay.IsActive) CommandPaletteOverlay.EnsureRealized();
        }
    }

    private void OnRootWorkbenchDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        if (e.DragUIOverride is { } ui)
        {
            ui.Caption = "拖入播放音频或加载音乐目录";
            ui.IsCaptionVisible = true;
            ui.IsGlyphVisible = true;
        }
        e.Handled = true;
    }

    private async void OnRootWorkbenchDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var audioPaths = new List<string>();
            var folders = new List<StorageFolder>();
            foreach (IStorageItem item in items)
            {
                if (item is StorageFile file && LibraryStore.IsSupportedAudioPath(file.Path))
                {
                    audioPaths.Add(file.Path);
                }
                else if (item is StorageFolder folder && !string.IsNullOrWhiteSpace(folder.Path))
                {
                    folders.Add(folder);
                }
            }

            if (audioPaths.Count > 0)
            {
                ViewModel.PlayDroppedAudioFiles(audioPaths);
                e.Handled = true;
            }
            else if (folders.Count > 0)
            {
                _folderLoadCts?.Cancel();
                _folderLoadCts?.Dispose();
                var cts = new CancellationTokenSource();
                _folderLoadCts = cts;
                e.Handled = true;
                await ViewModel.LoadMusicFolderAsync(folders[0].Path, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by another folder open or window close
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnRootWorkbenchDrop", ex);
            ViewModel.StatusMessage = $"拖放加载失败：{ex.Message}";
        }
        finally
        {
            deferral.Complete();
        }
    }

    private readonly BulkObservableCollection<CommandPaletteEntry> _commandPaletteItems = [];
    private readonly Dictionary<string, TrackItem> _commandPaletteTrackMap = new(StringComparer.Ordinal);
    private List<CommandPaletteEntry>? _staticCommandPaletteEntries;
    private DispatcherTimer? _commandPaletteDebounceTimer;
    private string _pendingCommandPaletteQuery = "";
    private bool _commandPaletteItemsBound;
    private TranslateTransform? _seekHoverPillTransform;
    private long _lastSeekWaveformInvalidateTickMs;
    private int _lastSeekHoverSec = -1;
    private SolidColorBrush? _cachedRowPlayingTintBrush;
    private (byte R, byte G, byte B, bool IsLight) _cachedRowPlayingTintKey;

    private void HandleSeekSliderPointerMovedFast(PointerRoutedEventArgs e)
    {
        if (SeekHoverTimePill is null || SeekHoverTimeText is null || SeekSlider is null) return;
        double dur = ViewModel.PlaybackDurationSeconds;
        double w = WaveformCanvas?.ActualWidth > 4 ? WaveformCanvas.ActualWidth : SeekSlider.ActualWidth;
        if (dur <= 0 || w <= 4)
        {
            SeekHoverTimePill.Visibility = Visibility.Collapsed;
            return;
        }
        double x = WaveformCanvas is not null
            ? Math.Clamp(e.GetCurrentPoint(WaveformCanvas).Position.X, 0.0, w)
            : Math.Clamp(e.GetCurrentPoint(SeekSlider).Position.X, 0.0, w);
        _seekHoverFraction = x / w;
        long nowMs = Environment.TickCount64;
        if (nowMs - _lastSeekWaveformInvalidateTickMs >= 16)
        {
            _lastSeekWaveformInvalidateTickMs = nowMs;
            WaveformCanvas?.Invalidate();
        }
        double sec = Math.Clamp(_seekHoverFraction * dur, 0.0, dur);
        int wholeSec = (int)sec;
        if (wholeSec != _lastSeekHoverSec)
        {
            _lastSeekHoverSec = wholeSec;
            var span = TimeSpan.FromSeconds(wholeSec);
            SeekHoverTimeText.Text = span.TotalHours >= 1.0 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss");
        }
        double pillW = SeekHoverTimePill.ActualWidth > 12 ? SeekHoverTimePill.ActualWidth : 58.0;
        double leftOffset = Math.Clamp(x - pillW * 0.5 + 4.0, 0.0, Math.Max(0.0, w - pillW + 4.0));
        if (_seekHoverPillTransform is null)
        {
            _seekHoverPillTransform = new TranslateTransform();
            SeekHoverTimePill.RenderTransform = _seekHoverPillTransform;
        }
        _seekHoverPillTransform.X = leftOffset;
        if (SeekHoverTimePill.Visibility != Visibility.Visible)
        {
            SeekHoverTimePill.Visibility = Visibility.Visible;
        }
    }

    private string ThemeToggleGlyph(string appTheme) =>
        ResolveEffectiveIsDarkTheme() ? "\uE706" : "\uE708";

    private string ThemeToggleTooltip(string appTheme) =>
        ResolveEffectiveIsDarkTheme()
            ? "切换至浅色纸质主题 (Ctrl+Shift+T)"
            : "切换至 OLED 深色主题 (Ctrl+Shift+T)";

    private Brush GetRowPlayingTintBrush()
    {
        if (_accessibilitySettings.HighContrast)
        {
            return new SolidColorBrush(Colors.Transparent);
        }

        bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
        var key = (_currentAccentInkRgb.R, _currentAccentInkRgb.G, _currentAccentInkRgb.B, isLight);
        if (_cachedRowPlayingTintBrush is null || _cachedRowPlayingTintKey != key)
        {
            _cachedRowPlayingTintKey = key;
            byte alpha = isLight ? (byte)0x12 : (byte)0x1A;
            _cachedRowPlayingTintBrush = new SolidColorBrush(
                Color.FromArgb(alpha, key.R, key.G, key.B));
        }
        return _cachedRowPlayingTintBrush;
    }

    // ---------------- Quick Theme Toggle (Ctrl+Shift+T) ----------------

    private void OnToggleThemeShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleAppThemeQuick();
    }

    private void OnToggleThemeQuickClick(object sender, RoutedEventArgs e) =>
        ToggleAppThemeQuick();

    private void ToggleAppThemeQuick()
    {
        bool currentlyDark = ResolveEffectiveIsDarkTheme();
        ViewModel.AppTheme = currentlyDark ? "light" : "dark";
        ZuneMotionHelper.PulseScale(ThemeQuickToggleButton, 0.86f);
        ViewModel.Notify(currentlyDark ? "已切换至浅色纸质主题。" : "已切换至 OLED 深色主题。", "info");
    }

    // ---------------- Locate Current Playing Track (Ctrl+L) ----------------

    private void OnLocatePlayingTrackShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        LocateCurrentPlayingTrack();
    }

    private void OnLocatePlayingTrackClick(object sender, RoutedEventArgs e) =>
        LocateCurrentPlayingTrack();

    private void LocateCurrentPlayingTrack()
    {
        var current = ViewModel.CurrentTrack;
        if (current is null)
        {
            ViewModel.Notify("当前未在播放曲目。", "info");
            return;
        }

        if (!ViewModel.FilteredTracks.Any(t => string.Equals(t.TrackUid, current.TrackUid, StringComparison.Ordinal)))
        {
            ViewModel.ResetAllFilters();
        }

        ViewModel.NavigateToPrimary("collection", "songs");
        DispatcherQueue?.TryEnqueue(() =>
        {
            var matched = ViewModel.FilteredTracks.FirstOrDefault(t => string.Equals(t.TrackUid, current.TrackUid, StringComparison.Ordinal));
            if (matched is null || TrackListView is null) return;

            TrackListView.SelectedItem = matched;
            TrackListView.ScrollIntoView(matched, ScrollIntoViewAlignment.Leading);
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (TrackListView.ContainerFromItem(matched) is ListViewItem container)
                {
                    ZuneMotionHelper.PlayHighlightPulse(container);
                }
            });
        });
    }

    // ---------------- Global Command Palette (Ctrl+E) ----------------

    private void OnOpenCommandPaletteShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (CommandPaletteOverlay?.IsActive == true)
        {
            CloseCommandPalette();
        }
        else
        {
            OpenCommandPalette("> ");
        }
    }

    private void OnOpenCommandPaletteClick(object sender, RoutedEventArgs e)
    {
        if (CommandPaletteOverlay?.IsActive == true)
        {
            CloseCommandPalette();
        }
        else
        {
            OpenCommandPalette();
        }
    }

    private void OpenCommandPalette(string initialQuery = "")
    {
        if (CommandPaletteOverlay is null) return;
        CommandPaletteOverlay.IsActive = true;
        CommandPaletteOverlay.EnsureRealized();
        if (_commandPaletteView is null) return;

        _commandPaletteView.ApplyInitialQuery(initialQuery);
        RefreshCommandPaletteItems(initialQuery);
        ZuneMotionHelper.PlayCrossfadeSwap(_commandPaletteView.Card, durationMs: 140);
        DispatcherQueue?.TryEnqueue(() => _commandPaletteView?.FocusSearchBox());
    }

    internal void CloseCommandPalette(bool restoreFocus = true)
    {
        if (CommandPaletteOverlay is null) return;
        CommandPaletteOverlay.IsActive = false;
        if (restoreFocus)
        {
            RootWorkbench?.Focus(FocusState.Programmatic);
        }
    }

    internal void OnCommandPaletteSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _pendingCommandPaletteQuery = _commandPaletteView?.SearchBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(_pendingCommandPaletteQuery))
        {
            _commandPaletteDebounceTimer?.Stop();
            RefreshCommandPaletteItems("");
            return;
        }
        if (_commandPaletteDebounceTimer is null)
        {
            _commandPaletteDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _commandPaletteDebounceTimer.Tick += (_, _) =>
            {
                _commandPaletteDebounceTimer.Stop();
                RefreshCommandPaletteItems(_pendingCommandPaletteQuery);
            };
        }
        _commandPaletteDebounceTimer.Stop();
        _commandPaletteDebounceTimer.Start();
    }

    internal void OnCommandPaletteSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var listView = _commandPaletteView?.ListView;
        if (listView is null) return;

        if (e.Key == VirtualKey.Escape)
        {
            CloseCommandPalette();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Down)
        {
            int count = _commandPaletteItems.Count;
            if (count > 0)
            {
                int next = Math.Min(count - 1, Math.Max(0, listView.SelectedIndex + 1));
                listView.SelectedIndex = next;
                listView.ScrollIntoView(_commandPaletteItems[next]);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Up)
        {
            int count = _commandPaletteItems.Count;
            if (count > 0)
            {
                int prev = Math.Max(0, listView.SelectedIndex - 1);
                listView.SelectedIndex = prev;
                listView.ScrollIntoView(_commandPaletteItems[prev]);
            }
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter)
        {
            var selected = listView.SelectedItem as CommandPaletteEntry
                ?? (_commandPaletteItems.Count > 0 ? _commandPaletteItems[0] : null);
            bool shiftDown = (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
            if (selected is not null)
            {
                e.Handled = true;
                ExecuteCommandPaletteEntry(selected, enqueueNext: shiftDown);
            }
        }
    }

    internal void OnCommandPaletteItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CommandPaletteEntry entry)
        {
            ExecuteCommandPaletteEntry(entry);
        }
    }

    private void RefreshCommandPaletteItems(string query)
    {
        var listView = _commandPaletteView?.ListView;
        if (listView is null) return;

        var parsed = OmniboxQueryParser.Parse(query);
        var candidates = BuildCommandPaletteEntries(query);
        IReadOnlyList<CommandPaletteEntry> ranked;
        if (parsed.IsCommandMode)
        {
            var commandOnly = candidates
                .Where(c => c.Kind != "track" && c.Kind != "facet_apply")
                .ToList();
            ranked = CommandPaletteMatcher.FilterAndRank(commandOnly, parsed.FreeText, maxResults: 18);
        }
        else if (parsed.HasStructuredFacets)
        {
            var facetList = new List<CommandPaletteEntry>();
            facetList.Add(new CommandPaletteEntry(
                Id: "facet:apply",
                Category: "结构化筛选",
                Title: $"在曲库中筛选：{query.Trim()}",
                Subtitle: "回车直达 collection 并应用所选条件",
                ShortcutHint: "Enter 应用",
                IconGlyph: "\uE71C",
                SearchKeywords: query,
                Kind: "facet_apply",
                Payload: query.Trim()));
            facetList.AddRange(candidates.Where(c => c.Kind == "track").Take(12));
            ranked = facetList;
        }
        else
        {
            ranked = CommandPaletteMatcher.FilterAndRank(candidates, query, maxResults: 18);
        }

        _commandPaletteItems.ReplaceAll(ranked);
        if (!_commandPaletteItemsBound)
        {
            listView.ItemsSource = _commandPaletteItems;
            _commandPaletteItemsBound = true;
        }
        if (_commandPaletteItems.Count > 0)
        {
            listView.SelectedIndex = 0;
        }
    }

    private List<CommandPaletteEntry> BuildCommandPaletteEntries(string query)
    {
        _staticCommandPaletteEntries ??=
        [
            new("nav.quickplay", "导航视图", "前往 quickplay 速播全景", "固定馆藏 / 时段 AutoDJ / 历史与唤醒", "Alt+1", "\uE80F", "quickplay home pins autodj"),
            new("nav.collection.albums", "导航视图", "前往 collection · albums 封面墙", "零圆角高清专辑封面画廊", "Alt+2", "\uE93C", "collection albums gallery 封面墙 专辑"),
            new("nav.collection.songs", "导航视图", "前往 collection · songs 曲目表", "8列无边框排序与五维筛选表", "Alt+2", "\uE8FD", "collection songs tracks 曲目表 歌曲"),
            new("nav.collection.classical", "导航视图", "前往 collection · classical 古典馆藏", "作曲家 -> 作品 -> 录音版本 -> 乐章", "Alt+2", "\uE8D6", "classical composer work movement 古典 作曲家"),
            new("nav.now_playing", "导航视图", "前往 now playing 沉浸画廊", "唱片舞台 / 指挥笔记 / 乐章条", "Alt+3", "\uE93E", "now playing disc stage gallery 正在播放 唱片"),
            new("nav.studio.inbox", "导航视图", "前往 studio · inbox 入库审校", "缺口扫描 / 元数据补全 / 重复检测", "Alt+4", "\uE8F1", "studio inbox audit 入库 审校"),
            new("nav.studio.sync", "导航视图", "前往 studio · sync 跨端接力", "LAN/ADB 同步 / Last.fm / USB 导出", "Alt+4", "\uE895", "sync lan adb usb lastfm 同步"),
            new("nav.settings", "导航视图", "前往设置 · 音频输出与库维护", "WASAPI / DSP / 存储 / 外观主题", "Ctrl+,", "\uE713", "settings audio dsp storage theme 设置"),

            new("play.locate", "播控定位", "定位当前播放曲目", "自动跳转曲目表并高亮脉冲滚动", "Ctrl+L", "\uE81D", "locate current playing scroll 定位 正在播放"),
            new("play.toggle", "播控与舞台", "播放 / 暂停", "空格或 Ctrl+P 切换播控", "Space", "\uE768", "play pause toggle 播放 暂停"),
            new("play.next", "播控与舞台", "下一首", "切至播放队列中的下一曲", "Ctrl+→", "\uE893", "next track skip 下一首"),
            new("play.prev", "播控与舞台", "上一首", "回到上一首曲目", "Ctrl+←", "\uE892", "previous track back 上一首"),
            new("play.love", "播控与舞台", "切换当前曲目喜爱状态", "红心收藏并实时推送 Last.fm", "", "\uEB52", "love heart favorite lastfm 喜爱 收藏"),
            new("play.vinyl", "播控与舞台", "切换唱片舞台 / 封面画框", "在旋转唱片舞台与极简方封之间切换", "V", "\uE93E", "disc stage cover 唱片 舞台"),

            new("scene.autodj", "一键场景", "生成时段智能 AutoDJ 混音", "60% 常听 + 40% 唤醒 · 节奏平滑衔接", "", "\uE945", "autodj smart mix mixtape 智能 推荐"),
            new("scene.focus", "一键场景", "开启「深度专注」模式", "纯器乐 · 低能量 · 无歌词干扰", "", "\uE708", "focus instrumental calm 深度专注 器乐"),
            new("scene.coding", "一键场景", "开启「心流编程」混音", "排除人声 · 稳定节拍", "Ctrl+Shift+K", "\uE943", "coding flow instrumental 心流 编程"),
            new("scene.relax", "一键场景", "开启「午后休憩」氛围", "温暖放松 · 舒缓过渡", "", "\uE706", "relax afternoon warm 午后 休憩"),
            new("scene.sleep", "一键场景", "开启「深夜助眠」模式", "能量阶梯递减", "", "\uE708", "sleep night lullaby 深夜 助眠"),

            new("tool.organize", "工坊极速工具", "执行曲库「文件夹整理」", "极速规划并按 专辑艺人/专辑/碟轨号 归档", "", "\uE8B7", "organize folder tidy path 文件夹 整理 规范"),
            new("tool.covers", "工坊极速工具", "极速补全曲库缺失封面", "优先零延迟内嵌提取，再并发多源抓取封面", "", "\uEB9F", "cover art missing extract 封面 专辑封面"),
            new("tool.basic", "工坊极速工具", "补全当前列表缺失基础信息", "专辑优先整轨传播 + 持久化缓存", "", "\uE946", "basic metadata enrich 基础信息 补全"),
            new("tool.5d", "工坊极速工具", "补全当前列表缺失五维标签", "零解码先验 + Fast5D Rayon 并发推理", "", "\uE8EC", "5d tags acoustic bpm mood 五维 标签"),
            new("tool.dup", "工坊极速工具", "检查曲库重复曲目", "精确音频指纹与元数据高度疑似审计", "", "\uE8C8", "duplicate audit dedup 重复 曲目 去重"),
            new("tool.ogg", "工坊极速工具", "OGG 无损转封装为 FLAC…", "批量转换并安全替换原文件及歌单引用", "", "\uE8AB", "ogg flac convert transcode 转换 转码"),
            new("ui.theme", "界面偏好", "快速切换深色 / 浅色主题", "在 OLED 纯黑与浅色纸质美学间即时切换", "Ctrl+Shift+T", "\uE790", "theme light dark mode 主题 深色 浅色 亮色 暗色"),
            new("ui.inspector", "界面偏好", "展开 / 收起右侧属性检查器", "实时检视技术规格与批量元数据编辑", "Ctrl+I", "\uE8A0", "inspector panel drawer 属性 检查器"),
            new("ui.oled", "界面偏好", "打开 OLED 副屏挂钟", "极简低烧屏常亮桌面声学挂件", "Ctrl+Alt+M", "\uE7F4", "oled clock widget 副屏 挂钟"),
            new("ui.shortcuts", "界面偏好", "查看全局快捷键一览", "显示全部键盘加速键清单", "F1", "\uE897", "shortcuts keyboard help 快捷键 帮助"),
        ];

        var parsed = OmniboxQueryParser.Parse(query);
        string trimmed = parsed.FreeText;
        var list = new List<CommandPaletteEntry>(_staticCommandPaletteEntries.Count + (trimmed.Length >= 2 || parsed.HasStructuredFacets ? 12 : 0));
        foreach (var entry in _staticCommandPaletteEntries)
        {
            if (entry.Id == "play.toggle")
            {
                list.Add(entry with
                {
                    Title = ViewModel.IsPlaying ? "暂停当前播放" : "继续播放当前曲目",
                    Subtitle = ViewModel.CurrentTrack?.Title ?? "空格或 Ctrl+P 切换播控",
                    IconGlyph = ViewModel.IsPlaying ? "\uE769" : "\uE768",
                });
            }
            else
            {
                list.Add(entry);
            }
        }
        if (!parsed.IsCommandMode && (trimmed.Length >= 2 || parsed.HasStructuredFacets))
        {
            _commandPaletteTrackMap.Clear();
            string trackSearch = parsed.HasStructuredFacets
                ? string.Join(' ', new[] { parsed.FreeText, parsed.ComposerFilter }.Where(s => !string.IsNullOrWhiteSpace(s)))
                : trimmed;
            if (trackSearch.Length >= 2)
            {
                foreach (var track in ViewModel.SearchTracksQuick(trackSearch, maxResults: 10))
                {
                    string entryId = "track:" + track.TrackUid;
                    _commandPaletteTrackMap[entryId] = track;
                    list.Add(new CommandPaletteEntry(
                        Id: entryId,
                        Category: track.IsClassical ? "古典曲目" : "直达曲目",
                        Title: string.IsNullOrWhiteSpace(track.Title) ? "(未命名曲目)" : track.Title,
                        Subtitle: $"{track.ArtistsDisplay} · {track.Album}".Trim(' ', '·'),
                        ShortcutHint: "Enter 播放",
                        IconGlyph: "\uE8D6",
                        SearchKeywords: $"{track.Title} {track.ArtistsDisplay} {track.Album} {track.ComposersDisplay}",
                        Kind: "track",
                        Payload: track.TrackUid));
                }
            }
        }

        return list;
    }

    private void ExecuteCommandPaletteEntry(CommandPaletteEntry entry, bool enqueueNext = false)
    {
        CloseCommandPalette(restoreFocus: false);

        if (entry.Kind == "facet_apply")
        {
            ApplyOmniboxFacetQuery(entry.Payload ?? "");
            return;
        }

        if (entry.Kind == "track" && _commandPaletteTrackMap.TryGetValue(entry.Id, out var matchedTrack))
        {
            if (enqueueNext)
            {
                ViewModel.EnqueueTrackNext(matchedTrack);
            }
            else
            {
                ViewModel.PlayTrack(matchedTrack);
            }
            return;
        }

        switch (entry.Id)
        {
            case "nav.quickplay":
                ViewModel.NavigateToPrimary("quickplay");
                break;
            case "nav.collection.albums":
                ViewModel.NavigateToPrimary("collection", "albums");
                break;
            case "nav.collection.songs":
                ViewModel.NavigateToPrimary("collection", "songs");
                break;
            case "nav.collection.classical":
                ViewModel.NavigateToPrimary("collection", "classical");
                break;
            case "nav.now_playing":
                ViewModel.NavigateToPrimary("now_playing");
                break;
            case "nav.studio.inbox":
                ViewModel.NavigateToPrimary("studio", "inbox");
                break;
            case "nav.studio.sync":
                ViewModel.NavigateToPrimary("studio", "sync");
                break;
            case "nav.settings":
                ViewModel.NavigateToPrimary("settings", "audio");
                break;
            case "play.locate":
                LocateCurrentPlayingTrack();
                break;
            case "play.toggle":
                ViewModel.TogglePlayPauseCommand.Execute(null);
                break;
            case "play.next":
                ViewModel.NextTrackCommand.Execute(null);
                break;
            case "play.prev":
                ViewModel.PreviousTrackCommand.Execute(null);
                break;
            case "play.love":
                ViewModel.ToggleCurrentTrackLovedCommand.Execute(null);
                break;
            case "play.vinyl":
                ViewModel.ToggleNowPlayingStageMode();
                break;
            case "scene.autodj":
                ViewModel.GenerateAutoDjPlaylist();
                break;
            case "scene.focus":
                ViewModel.ActivateDtdDeepFocusScene();
                break;
            case "scene.coding":
                ViewModel.ActivateCodingQuickScene();
                break;
            case "scene.relax":
                ViewModel.ActivateDtdAfternoonRelaxScene();
                break;
            case "scene.sleep":
                ViewModel.ActivateDtdNightSleepScene();
                break;
            case "tool.organize":
                OnOrganizeLibraryFoldersClick(this, new RoutedEventArgs());
                break;
            case "tool.covers":
                ViewModel.FetchMissingCoversForLibraryCommand.Execute(null);
                break;
            case "tool.basic":
                ViewModel.FetchMissingBasicInfoForCurrentListCommand.Execute(null);
                break;
            case "tool.5d":
                ViewModel.FetchMissing5DTagsForCurrentListCommand.Execute(null);
                break;
            case "tool.dup":
                OnCheckDuplicatesClick(this, new RoutedEventArgs());
                break;
            case "tool.ogg":
                OnConvertOggToFlacClick(this, new RoutedEventArgs());
                break;
            case "ui.theme":
                ToggleAppThemeQuick();
                break;
            case "ui.inspector":
                ViewModel.ToggleInspector();
                break;
            case "ui.oled":
                OnOpenOledWidgetClick(this, new RoutedEventArgs());
                break;
            case "ui.shortcuts":
                _ = ShowKeyboardShortcutsDialogAsync();
                break;
        }
    }

    // ---------------- Track Row Hover Quick Actions ----------------

    private void SetTrackRowHoverVisible(object sender, bool visible)
    {
        if (sender is not FrameworkElement root) return;
        var refs = GetOrCreateTrackRowRefs(root);
        float targetOpacity = visible ? 1.0f : 0.0f;
        if (refs.CoverPlayOverlay is { } coverOverlay)
        {
            ZuneMotionHelper.AnimateOpacity(coverOverlay, targetOpacity, durationMs: 110);
            coverOverlay.IsHitTestVisible = visible;
        }
        if (refs.HoverActionsPanel is { } actionsPanel)
        {
            ZuneMotionHelper.AnimateOpacity(actionsPanel, targetOpacity, durationMs: 110);
            actionsPanel.IsHitTestVisible = visible;
        }
    }

    private void ResetTrackRowHoverInstant(FrameworkElement root)
    {
        var refs = GetOrCreateTrackRowRefs(root);
        if (refs.CoverPlayOverlay is { } coverOverlay)
        {
            coverOverlay.Opacity = 0.0;
            coverOverlay.IsHitTestVisible = false;
        }
        if (refs.HoverActionsPanel is { } actionsPanel)
        {
            actionsPanel.Opacity = 0.0;
            actionsPanel.IsHitTestVisible = false;
        }
    }

    private void OnTrackRowPointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetTrackRowHoverVisible(sender, visible: true);

    private void OnTrackRowPointerExited(object sender, PointerRoutedEventArgs e) =>
        SetTrackRowHoverVisible(sender, visible: false);

    private void OnRowQuickPlayClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrackItem track) return;
        if (sender is FrameworkElement fe) ZuneMotionHelper.PulseScale(fe, 0.88f);
        ViewModel.PlayFromBrowseView(track);
    }

    private readonly HashSet<Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase> _syncedFlyoutBases = [];

    internal void AttachFlyoutBaseThemeSync(Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase? flyout)
    {
        if (flyout is null) return;
        ElementTheme desiredTheme = RootWorkbench?.RequestedTheme ?? ElementTheme.Default;
        if (flyout is MenuFlyout mf)
        {
            if (_syncedFlyoutBases.Add(flyout))
            {
                mf.Opening += (s, _) =>
                {
                    if (s is MenuFlyout openMf)
                    {
                        var t = RootWorkbench?.RequestedTheme ?? ElementTheme.Default;
                        foreach (var item in openMf.Items) item.RequestedTheme = t;
                    }
                };
            }
            foreach (var item in mf.Items) item.RequestedTheme = desiredTheme;
        }
        else if (flyout is CommandBarFlyout cbf)
        {
            if (_syncedFlyoutBases.Add(flyout))
            {
                cbf.Opening += (s, _) =>
                {
                    if (s is CommandBarFlyout openCbf)
                    {
                        var t = RootWorkbench?.RequestedTheme ?? ElementTheme.Default;
                        foreach (var item in openCbf.PrimaryCommands.OfType<FrameworkElement>()) item.RequestedTheme = t;
                        foreach (var item in openCbf.SecondaryCommands.OfType<FrameworkElement>()) item.RequestedTheme = t;
                    }
                };
            }
            foreach (var item in cbf.PrimaryCommands.OfType<FrameworkElement>()) item.RequestedTheme = desiredTheme;
            foreach (var item in cbf.SecondaryCommands.OfType<FrameworkElement>()) item.RequestedTheme = desiredTheme;
        }
    }

    private void AttachAllContextFlyoutThemeSync()
    {
        AttachFlyoutThemeSync(LexiconTagMatrixFlyout);
        AttachFlyoutThemeSync(StudioAutocompleteFlyout);
        AttachFlyoutThemeSync(StudioMaintenanceFlyout);
        AttachFlyoutThemeSync(AcousticRackFlyout);
        AttachFlyoutThemeSync(PlaybackQueueFlyout);
        AttachFlyoutBaseThemeSync(TrackListView?.ContextFlyout);
        AttachFlyoutBaseThemeSync(AlbumsCoverGridView?.ContextFlyout);
        AttachFlyoutBaseThemeSync(EntityBrowserListView?.ContextFlyout);
        AttachFlyoutBaseThemeSync(PlaylistsListView?.ContextFlyout);
        AttachFlyoutBaseThemeSync(NowPlayingCoverFlyout);
        AttachFlyoutBaseThemeSync(NowPlayingVinylFlyout);
        AttachFlyoutBaseThemeSync(NowPlayingVinylFinishPickerFlyout);
    }

    private async void OnRowInlineLoveClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrackItem track) return;
        if (sender is FrameworkElement fe) ZuneMotionHelper.PulseScale(fe, 0.84f);
        await ViewModel.ToggleLovedForTracksAsync(new[] { track });
    }

    private void OnRowQuickEnqueueNextClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TrackItem track) return;
        if (sender is FrameworkElement fe) ZuneMotionHelper.PulseScale(fe, 0.88f);
        ViewModel.EnqueueTrackNext(track);
    }

    // ---------------- Transport Dock & Quickplay Context Polish ----------------

    private void OnTransportCoverPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (TransportCoverHoverOverlay is not null)
        {
            ZuneMotionHelper.AnimateOpacity(TransportCoverHoverOverlay, 1.0f, durationMs: 120);
        }
    }

    private void OnTransportCoverPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (TransportCoverHoverOverlay is not null)
        {
            ZuneMotionHelper.AnimateOpacity(TransportCoverHoverOverlay, 0.0f, durationMs: 120);
        }
    }

    private void OnWaveformHostPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!_accessibilitySettings.HighContrast && WaveformHostBorder is not null)
        {
            WaveformHostBorder.BorderBrush = GetCachedAccentBorderBrush();
        }
    }

    private void OnWaveformHostPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_accessibilitySettings.HighContrast && WaveformHostBorder is not null)
        {
            WaveformHostBorder.BorderBrush = GetCachedHairlineBorderBrush();
        }
    }

    private void OnTransportVolumePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsSoftwareVolumeControlEnabled) return;
        int delta = e.GetCurrentPoint(sender as UIElement).Properties.MouseWheelDelta;
        if (delta == 0) return;

        double step = delta > 0 ? 4.0 : -4.0;
        ViewModel.VolumePercent = Math.Clamp(Math.Round(ViewModel.VolumePercent + step), 0, 100);
        e.Handled = true;
    }

    private void OnContextLocateQuickplayTileClick(object sender, RoutedEventArgs e)
    {
        var tile = _rightClickedQuickplayTile ?? (sender as FrameworkElement)?.DataContext as QuickplayTileItem;
        _rightClickedQuickplayTile = null;
        if (tile is null) return;

        ViewModel.NavigateToPrimary("collection", "songs");
        if (!string.IsNullOrWhiteSpace(tile.Title))
        {
            ViewModel.ApplySearchSuggestionOrQuery(tile.Title);
        }
    }
}
