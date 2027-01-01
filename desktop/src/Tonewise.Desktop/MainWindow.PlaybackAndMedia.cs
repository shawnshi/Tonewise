using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Tonewise.Desktop.Models;
using Tonewise.Desktop.Motion;
using Tonewise.Desktop.Rendering;
using Tonewise.Desktop.Services;
using Tonewise.Desktop.ViewModels;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Ledger;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;

namespace Tonewise.Desktop;

public sealed partial class MainWindow : Window
{
    private void InitializeSmtc()
    {
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            if (hwnd != IntPtr.Zero)
            {
                try
                {
                    _smtc = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
                }
                catch
                {
                    _smtc = null;
                }
            }
            if (_smtc is null)
            {
                _smtcPlayer = new MediaPlayer();
                _smtcPlayer.CommandManager.IsEnabled = false;
                _smtc = _smtcPlayer.SystemMediaTransportControls;
            }
            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsNextEnabled = true;
            _smtc.IsPreviousEnabled = true;
            _smtc.ButtonPressed += (_, args) =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    switch (args.Button)
                    {
                        case SystemMediaTransportControlsButton.Play:
                            if (!ViewModel.IsPlaying) ViewModel.TogglePlayPauseCommand.Execute(null);
                            break;
                        case SystemMediaTransportControlsButton.Pause:
                            if (ViewModel.IsPlaying) ViewModel.TogglePlayPauseCommand.Execute(null);
                            break;
                        case SystemMediaTransportControlsButton.Next:
                            ViewModel.NextTrackCommand.Execute(null);
                            break;
                        case SystemMediaTransportControlsButton.Previous:
                            ViewModel.PreviousTrackCommand.Execute(null);
                            break;
                    }
                });
            };
            _smtc.PlaybackPositionChangeRequested += (_, args) =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ViewModel.PlaybackDurationSeconds > 0)
                    {
                        ViewModel.SeekToSeconds(args.RequestedPlaybackPosition.TotalSeconds);
                        SyncSmtcTimeline(force: true);
                    }
                });
            };
        }
        catch
        {
            // Headless or restricted environment without SMTC shell service
        }
    }

    private void SyncSmtcTimeline(bool force = false)
    {
        if (_smtc is null) return;
        if (!force && (DateTime.UtcNow - _lastSmtcTimelineUpdateUtc).TotalSeconds < 1.5) return;
        try
        {
            double dur = Math.Max(0.0, ViewModel.PlaybackDurationSeconds);
            double pos = Math.Clamp(ViewModel.PlaybackPositionSeconds, 0.0, dur);
            var props = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                EndTime = TimeSpan.FromSeconds(dur),
                MaxSeekTime = TimeSpan.FromSeconds(dur),
                Position = TimeSpan.FromSeconds(pos),
            };
            _smtc.UpdateTimelineProperties(props);
            _lastSmtcTimelineUpdateUtc = DateTime.UtcNow;
        }
        catch
        {
            // Non-fatal SMTC timeline fallback
        }
    }

    private void SyncSmtcPlaybackState()
    {
        if (_smtc is null) return;
        try
        {
            _smtc.PlaybackStatus = ViewModel.IsPlaying
                ? MediaPlaybackStatus.Playing
                : (ViewModel.CurrentTrack is null ? MediaPlaybackStatus.Closed : MediaPlaybackStatus.Paused);
            SyncSmtcTimeline(force: true);
        }
        catch
        {
            // Non-fatal SMTC state fallback
        }
    }

    private async Task UpdateSmtcMetadataAsync(TrackItem? track)
    {
        if (_smtc is null) return;
        SyncSmtcPlaybackState();
        if (track is null) return;
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            var (smtcTitle, smtcArtist) = WindowTitleFormatter.ResolveTrackDisplayParts(
                track.Title,
                track.ArtistsDisplay,
                track.IsClassical,
                track.WorkName,
                track.MovementName,
                track.MovementNumber,
                track.Album,
                track.ComposersDisplay,
                track.ConductorsDisplay,
                track.Year);
            updater.MusicProperties.Title = smtcTitle;
            updater.MusicProperties.Artist = smtcArtist;
            updater.MusicProperties.AlbumTitle = track.Album;
            bool hasCover = !string.IsNullOrWhiteSpace(track.CoverArtPath)
                && await Task.Run(() => File.Exists(track.CoverArtPath));
            if (hasCover && track.CoverArtPath is not null)
            {
                try
                {
                    var thumbFile = await StorageFile.GetFileFromPathAsync(track.CoverArtPath);
                    if (ViewModel.CurrentTrack?.TrackUid == track.TrackUid)
                    {
                        updater.Thumbnail = RandomAccessStreamReference.CreateFromFile(thumbFile);
                    }
                }
                catch
                {
                    updater.Thumbnail = null;
                }
            }
            else
            {
                updater.Thumbnail = null;
            }
            if (ViewModel.CurrentTrack?.TrackUid != track.TrackUid) return;
            updater.Update();
        }
        catch
        {
            // Non-fatal metadata update error
        }
    }

    private async Task LoadBookletForTrackAsync(TrackItem? track)
    {
        string? pdfPath = track?.BookletPdfPath;
        bool exists = !string.IsNullOrWhiteSpace(pdfPath)
            && await Task.Run(() => File.Exists(pdfPath));
        if (!exists || string.IsNullOrWhiteSpace(pdfPath))
        {
            _bookletDoc = null;
            _loadedBookletPath = null;
            BookletPageImage.Source = null;
            BookletPageStatusText.Text = "数字册页";
            return;
        }
        if (string.Equals(_loadedBookletPath, pdfPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(pdfPath);
            _bookletDoc = await PdfDocument.LoadFromFileAsync(file);
            _loadedBookletPath = pdfPath;
            _bookletPageIndex = 0;
            await RenderCurrentBookletPageAsync();
        }
        catch
        {
            _bookletDoc = null;
            _loadedBookletPath = null;
            BookletPageStatusText.Text = "数字册页暂不可用";
        }
    }

    private async Task LoadPlayingBookletForTrackAsync(TrackItem? track)
    {
        string? pdfPath = track?.BookletPdfPath;
        bool exists = !string.IsNullOrWhiteSpace(pdfPath)
            && await Task.Run(() => File.Exists(pdfPath));
        if (!exists || string.IsNullOrWhiteSpace(pdfPath))
        {
            _playingBookletDoc = null;
            _loadedPlayingBookletPath = null;
            if (NowPlayingBookletImage is not null) NowPlayingBookletImage.Source = null;
            if (NowPlayingBookletStatusText is not null) NowPlayingBookletStatusText.Text = "数字册页";
            return;
        }
        if (string.Equals(_loadedPlayingBookletPath, pdfPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var file = await StorageFile.GetFileFromPathAsync(pdfPath);
            _playingBookletDoc = await PdfDocument.LoadFromFileAsync(file);
            _loadedPlayingBookletPath = pdfPath;
            _playingBookletPageIndex = 0;
            await RenderCurrentPlayingBookletPageAsync();
        }
        catch
        {
            _playingBookletDoc = null;
            _loadedPlayingBookletPath = null;
            if (NowPlayingBookletStatusText is not null) NowPlayingBookletStatusText.Text = "数字册页暂不可用";
        }
    }

    private async Task RenderCurrentBookletPageAsync()
    {
        if (_bookletDoc is null || _bookletDoc.PageCount == 0) return;
        int pageCount = (int)_bookletDoc.PageCount;
        _bookletPageIndex = Math.Clamp(_bookletPageIndex, 0, pageCount - 1);

        var bmp = await RenderPdfPageToBitmapAsync(_bookletDoc, (uint)_bookletPageIndex, 1080);
        BookletPageImage.Source = bmp;
        BookletPageStatusText.Text = $"数字册页 · 第 {_bookletPageIndex + 1} / {pageCount} 页";
    }

    private async Task RenderCurrentPlayingBookletPageAsync()
    {
        if (_playingBookletDoc is null || _playingBookletDoc.PageCount == 0) return;
        int pageCount = (int)_playingBookletDoc.PageCount;
        _playingBookletPageIndex = Math.Clamp(_playingBookletPageIndex, 0, pageCount - 1);

        var bmp = await RenderPdfPageToBitmapAsync(_playingBookletDoc, (uint)_playingBookletPageIndex, 1400);
        if (NowPlayingBookletImage is not null) NowPlayingBookletImage.Source = bmp;
        if (NowPlayingBookletStatusText is not null) NowPlayingBookletStatusText.Text = $"第 {_playingBookletPageIndex + 1} / {pageCount} 页";
    }

    private static async Task<BitmapImage> RenderPdfPageToBitmapAsync(PdfDocument doc, uint pageIndex, uint destinationWidth)
    {
        using var page = doc.GetPage(pageIndex);
        using var stream = new InMemoryRandomAccessStream();
        var opts = new PdfPageRenderOptions();
        if (page.Size.Width > 0 && destinationWidth > 0)
        {
            double scale = destinationWidth / page.Size.Width;
            opts.DestinationWidth = destinationWidth;
            opts.DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * scale));
        }
        await page.RenderToStreamAsync(stream, opts);
        stream.Seek(0);
        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        return bmp;
    }

    private async void OnBookletPrevClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_bookletDoc is null || _bookletPageIndex <= 0) return;
            _bookletPageIndex--;
            await RenderCurrentBookletPageAsync();
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnBookletPrevClick", ex);
        }
    }

    private async void OnBookletNextClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_bookletDoc is null || _bookletPageIndex + 1 >= (int)_bookletDoc.PageCount) return;
            _bookletPageIndex++;
            await RenderCurrentBookletPageAsync();
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnBookletNextClick", ex);
        }
    }

    private async void OnPlayingBookletPrevClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_playingBookletDoc is null || _playingBookletPageIndex <= 0) return;
            _playingBookletPageIndex--;
            await RenderCurrentPlayingBookletPageAsync();
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnPlayingBookletPrevClick", ex);
        }
    }

    private async void OnPlayingBookletNextClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_playingBookletDoc is null || _playingBookletPageIndex + 1 >= (int)_playingBookletDoc.PageCount) return;
            _playingBookletPageIndex++;
            await RenderCurrentPlayingBookletPageAsync();
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnPlayingBookletNextClick", ex);
        }
    }

    internal async void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            _folderLoadCts?.Cancel();
            _folderLoadCts?.Dispose();
            var cts = new CancellationTokenSource();
            _folderLoadCts = cts;
            await ViewModel.LoadMusicFolderAsync(folder.Path, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another folder open or window close
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnOpenFolderClick", ex);
            ViewModel.StatusMessage = $"Failed to load folder: {ex.Message}";
        }
    }

    internal async void OnLoadEqClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ViewModel.HasCustomBuiltInEqDraft)
            {
                var confirm = new ContentDialog
                {
                    Title = "覆盖当前自定义内置 EQ？",
                    Content = "当前内置 10 段均衡或前级增益处于 Custom 修改状态，导入 Equalizer APO 配置将替换当前 Layer A 曲线。",
                    PrimaryButtonText = "继续导入",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    RequestedTheme = RootWorkbench?.ActualTheme ?? ElementTheme.Default,
                };
                if (await ShowDialogSafeAsync(confirm) != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".txt");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                ViewModel.LoadEqualizerApoFile(file.Path);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnLoadEqClick", ex);
            ViewModel.Notify($"加载 EQ 配置失败：{ex.Message}", "error");
        }
    }

    internal async void OnImportAutoEqRuleApoClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".txt");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                ViewModel.ImportApoToSelectedAutoEqRule(file.Path);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnImportAutoEqRuleApoClick", ex);
            ViewModel.Notify($"导入规则 EQ 失败：{ex.Message}", "error");
        }
    }

    internal async void OnLoadFirClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".wav");
            picker.FileTypeFilter.Add(".sofa");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                ViewModel.LoadFirImpulseFile(file.Path);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnLoadFirClick", ex);
            ViewModel.Notify($"加载 FIR 脉冲失败：{ex.Message}", "error");
        }
    }

    internal async void OnLastFmSetupClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var saved = ViewModel.GetSavedLastFmConfig();
            var apiKeyBox = new TextBox
            {
                Header = "Last.fm API Key",
                PlaceholderText = "32 位 Web API Key (last.fm/api/account)",
                Text = saved?.ApiKey ?? "",
            };
            var secretBox = new PasswordBox
            {
                Header = "Shared Secret (API Secret)",
                PlaceholderText = "双向读写推送必填（Scrobble / Loved / 浏览器 OAuth）",
                Password = saved?.ApiSecret ?? "",
            };
            var userBox = new TextBox
            {
                Header = "Last.fm 用户名",
                PlaceholderText = "使用浏览器授权时可留空自动识别",
                Text = saved?.Username ?? "",
            };

            string? pendingToken = null;
            var oauthStatusText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(saved?.SessionKey)
                    ? "推荐使用浏览器一键授权（兼容二步验证与谷歌登录），即可自动推送播放记录与 Loved tracks。"
                    : "当前已配置 SessionKey（读写已就绪）。若推送异常，可重新执行浏览器授权刷新会话。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Application.Current.Resources.TryGetValue("ZuneInkSecondaryBrush", out object? secBrush) && secBrush is Brush b
                    ? b
                    : new SolidColorBrush(Color.FromArgb(0xFF, 0x88, 0x88, 0x88)),
            };

            var openBrowserAuthBtn = new Button
            {
                Content = "1. 打开浏览器授权 (推荐)",
            };
            openBrowserAuthBtn.Click += async (_, _) =>
            {
                string k = apiKeyBox.Text.Trim();
                string s = secretBox.Password.Trim();
                if (string.IsNullOrWhiteSpace(k) || string.IsNullOrWhiteSpace(s))
                {
                    oauthStatusText.Text = "请先填写上方的 API Key 与 Shared Secret。";
                    return;
                }
                try
                {
                    openBrowserAuthBtn.IsEnabled = false;
                    oauthStatusText.Text = "正在向 Last.fm 申请授权令牌…";
                    var client = new LastFmWebApiClient();
                    var (token, url) = await client.RequestAuthTokenAsync(k, s);
                    pendingToken = token;
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                    oauthStatusText.Text = "已在浏览器打开 Last.fm 授权页面：点击「Yes, allow access」后，回到本窗口点击下方「保存 / 完成授权并同步」。";
                }
                catch (Exception ex)
                {
                    oauthStatusText.Text = $"申请浏览器授权失败：{ex.Message}";
                }
                finally
                {
                    openBrowserAuthBtn.IsEnabled = true;
                }
            };

            var passwordBox = new PasswordBox
            {
                Header = "备选：密码登录或手动 SessionKey（无需浏览器）",
                PlaceholderText = "留空则保留当前 SessionKey 或仅只读拉取",
            };
            var rawSessionCheck = new CheckBox
            {
                Content = "上述输入框填写的是已有 SessionKey 原文",
                IsChecked = false,
            };
            var fallbackExpander = new Expander
            {
                Header = "备选方式：密码登录 / 手动 SessionKey",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new StackPanel
                {
                    Spacing = 8,
                    Children = { passwordBox, rawSessionCheck },
                },
            };

            var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
            panel.Children.Add(apiKeyBox);
            panel.Children.Add(secretBox);
            panel.Children.Add(userBox);
            panel.Children.Add(openBrowserAuthBtn);
            panel.Children.Add(oauthStatusText);
            panel.Children.Add(fallbackExpander);

            var dialog = new ContentDialog
            {
                Title = "配置并授权 Last.fm",
                Content = panel,
                PrimaryButtonText = "保存 / 完成授权并同步",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootWorkbench.XamlRoot,
                RequestedTheme = RootWorkbench.ActualTheme,
            };

            if (await ShowDialogSafeAsync(dialog) == ContentDialogResult.Primary)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(pendingToken) && string.IsNullOrWhiteSpace(passwordBox.Password))
                    {
                        var client = new LastFmWebApiClient();
                        var (sk, returnedUser) = await client.ExchangeAuthTokenForSessionAsync(
                            apiKeyBox.Text.Trim(),
                            secretBox.Password.Trim(),
                            pendingToken);
                        string finalUser = !string.IsNullOrWhiteSpace(returnedUser) ? returnedUser : userBox.Text.Trim();
                        await ViewModel.SaveLastFmSessionAndSyncAsync(apiKeyBox.Text, secretBox.Password, finalUser, sk);
                    }
                    else
                    {
                        await ViewModel.ConfigureAndSyncLastFmAsync(
                            apiKeyBox.Text,
                            secretBox.Password,
                            userBox.Text,
                            passwordBox.Password,
                            isRawSessionKey: rawSessionCheck.IsChecked == true);
                    }
                }
                catch (Exception ex)
                {
                    ViewModel.Notify($"Last.fm 配置或同步失败：{ex.Message}", "error");
                }
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnLastFmSetupClick", ex);
            ViewModel.Notify($"打开 Last.fm 配置窗口失败：{ex.Message}", "error");
        }
    }

    internal async void OnExportUsbCarClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                ViewModel.ExportFilteredToUsb(folder.Path);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnExportUsbCarClick", ex);
            ViewModel.Notify($"导出至 USB 失败：{ex.Message}", "error");
        }
    }

    private void ToggleOledWidget()
    {
        if (_oledWidget is not null)
        {
            _oledWidget.Close();
            return;
        }
        _oledWidget = new DeskClockWidgetWindow(ViewModel);
        _oledWidget.Closed += (_, _) => _oledWidget = null;
        _oledWidget.Activate();
    }

    private void OnOpenOledWidgetClick(object sender, RoutedEventArgs e)
    {
        if (_oledWidget is null)
        {
            _oledWidget = new DeskClockWidgetWindow(ViewModel);
            _oledWidget.Closed += (_, _) => _oledWidget = null;
        }
        _oledWidget.Activate();
    }

    private void OnTrackClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            ViewModel.PlayTrack(track);
        }
    }

    private void OnSwitchAlternateRecordingClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string uid })
        {
            var match = ViewModel.AlternateRecordings.FirstOrDefault(t => t.TrackUid == uid);
            if (match is not null) ViewModel.SwitchAlternateRecording(match);
        }
    }

    internal void OnRestoreSessionSlotClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slotIdx } btn)
        {
            ZuneMotionHelper.PulseScale(btn, 0.96f);
            ViewModel.RestoreSessionSlot(slotIdx);
        }
    }

    internal void OnSaveSessionSlotClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int slotIdx })
        {
            ViewModel.SaveCurrentToSessionSlot(slotIdx);
        }
    }


    private void UpdateSignalPurityDotBrush()
    {
        if (SignalPurityDot is null) return;
        string tokenKey = ViewModel.SignalPurityColorHex switch
        {
            "#A855F7" => "ZuneStatusPurpleBrush",
            "#38BDF8" => "ZuneStatusInfoBrush",
            "#F59E0B" => "ZuneStatusWarnBrush",
            _ => "ZuneStatusSuccessBrush",
        };
        string themeKey = _accessibilitySettings.HighContrast
            ? "HighContrast"
            : (RootWorkbench?.ActualTheme == ElementTheme.Light ? "Light" : "Default");
        foreach (var dict in Application.Current.Resources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? tdObj)
                && tdObj is ResourceDictionary td
                && td.TryGetValue(tokenKey, out object? brushObj)
                && brushObj is Brush themedBrush)
            {
                SignalPurityDot.Fill = themedBrush;
                return;
            }
        }
        bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
        var fallback = ViewModel.SignalPurityColorHex switch
        {
            "#A855F7" => isLight ? Color.FromArgb(0xFF, 0x7E, 0x22, 0xCE) : Color.FromArgb(0xFF, 0xC0, 0x84, 0xFC),
            "#38BDF8" => isLight ? Color.FromArgb(0xFF, 0x1D, 0x4E, 0xD8) : Color.FromArgb(0xFF, 0x60, 0xA5, 0xFA),
            "#F59E0B" => isLight ? Color.FromArgb(0xFF, 0xB4, 0x53, 0x09) : Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B),
            _ => isLight ? Color.FromArgb(0xFF, 0x04, 0x78, 0x57) : Color.FromArgb(0xFF, 0x34, 0xD3, 0x99),
        };
        SignalPurityDot.Fill = new SolidColorBrush(fallback);
    }

    private void OnNavModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
        {
            ViewModel.SetLibraryNavMode(mode);
            SyncActiveInboxAuditButtons();
        }
    }

    private void SyncSubSelectorBarItems()
    {
        if (SubPivotBar is null) return;
        bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
        var ui = _accessibilitySettings.HighContrast ? new Windows.UI.ViewManagement.UISettings() : null;
        var activeBrush = ui is not null
            ? new SolidColorBrush(ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground))
            : new SolidColorBrush(isLight ? Color.FromArgb(0xFF, 0x00, 0x00, 0x00) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var inactiveBrush = ui is not null
            ? new SolidColorBrush(ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Foreground))
            : new SolidColorBrush(isLight ? Color.FromArgb(0xFF, 0x59, 0x59, 0x59) : Color.FromArgb(0xFF, 0xA3, 0xA3, 0xA3));
        var accentBrush = ui is not null
            ? new SolidColorBrush(ui.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent))
            : new SolidColorBrush(Color.FromArgb(0xFF, _currentAccentInkRgb.R, _currentAccentInkRgb.G, _currentAccentInkRgb.B));

        var tabs = ViewModel.CurrentSubTabs;
        if (tabs.Count == 0)
        {
            // Keep existing collection/studio buttons intact while SubPivotBar's parent Border is Collapsed.
            return;
        }
        bool canReuseInPlace = SubPivotBar.Children.Count == tabs.Count;
        if (canReuseInPlace)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                if (SubPivotBar.Children[i] is not Button existingBtn || existingBtn.Tag as string != tabs[i].Id)
                {
                    canReuseInPlace = false;
                    break;
                }
            }
        }

        if (canReuseInPlace)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                var opt = tabs[i];
                if (SubPivotBar.Children[i] is Button btn)
                {
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, opt.Label);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(btn, opt.IsActive ? "已选中" : "未选中");
                    if (btn.Content is StackPanel stack && stack.Children.Count >= 2)
                    {
                        if (stack.Children[0] is TextBlock lbl)
                        {
                            lbl.Text = opt.Label;
                            lbl.FontWeight = opt.IsActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
                            lbl.Foreground = opt.IsActive ? activeBrush : inactiveBrush;
                        }
                        if (stack.Children[1] is Microsoft.UI.Xaml.Shapes.Rectangle bar)
                        {
                            bar.Fill = accentBrush;
                            bar.Visibility = opt.IsActive ? Visibility.Visible : Visibility.Collapsed;
                        }
                    }
                }
            }
            return;
        }

        SubPivotBar.Children.Clear();
        foreach (var opt in tabs)
        {
            var label = new TextBlock
            {
                Text = opt.Label,
                FontSize = 14,
                FontWeight = opt.IsActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                Foreground = opt.IsActive ? activeBrush : inactiveBrush,
            };

            var stack = new StackPanel { Spacing = 3 };
            stack.Children.Add(label);
            stack.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Height = 2,
                Fill = accentBrush,
                Visibility = opt.IsActive ? Visibility.Visible : Visibility.Collapsed,
            });

            var btn = new Button
            {
                Tag = opt.Id,
                Padding = new Thickness(0, 4, 0, 2),
                MinHeight = 28,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = stack,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, opt.Label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(btn, opt.IsActive ? "已选中" : "未选中");
            btn.Click += (_, _) => ViewModel.SelectSubTab(opt.Id);
            SubPivotBar.Children.Add(btn);
        }
    }

    internal void OnPrimaryNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string spec } && !string.IsNullOrWhiteSpace(spec))
        {
            if (string.Equals(spec, "settings", StringComparison.OrdinalIgnoreCase) && ViewModel.IsNavSettings)
            {
                ViewModel.ExitSettingsOrGoBack();
                return;
            }
            string[] parts = spec.Split(':', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2)
                ViewModel.NavigateToPrimary(parts[0], parts[1]);
            else
                ViewModel.NavigateToPrimary(spec);
        }
    }

    private void OnQuickplayNavLinkClick(object sender, RoutedEventArgs e) => OnPrimaryNavClick(sender, e);

    internal void OnScenesModeSwitchClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string mode } && !string.IsNullOrWhiteSpace(mode))
        {
            ViewModel.SetScenesMode(mode);
        }
    }

    private void OnNowPlayingPanelTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tab } && !string.IsNullOrWhiteSpace(tab))
        {
            ViewModel.SetNowPlayingPanelTab(tab);
        }
    }

    private void OnTransportCoverClick(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToPrimary("now_playing");
    }

    private void OnQuickplayPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (QuickplayScrollViewer is null) return;
        var props = e.GetCurrentPoint(QuickplayScrollViewer).Properties;
        if (props.IsHorizontalMouseWheel || QuickplayScrollViewer.ScrollableWidth <= 0) return;
        if (QuickplayScrollViewer.ScrollableHeight > 4 && (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) != CoreVirtualKeyStates.Down)
        {
            // When viewport height clips columns vertically, allow natural vertical scroll unless Shift is held
            return;
        }
        int delta = props.MouseWheelDelta;
        if (delta == 0) return;
        double target = Math.Clamp(
            QuickplayScrollViewer.HorizontalOffset - delta * 1.15,
            0.0,
            QuickplayScrollViewer.ScrollableWidth);
        QuickplayScrollViewer.ChangeView(target, null, null, disableAnimation: true);
        e.Handled = true;
    }

    private QuickplayTileItem? _rightClickedQuickplayTile;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _quickplayClickDebounceTimer;
    private QuickplayTileItem? _pendingQuickplayInspectTile;
    private long _lastQuickplayDoubleTapTickMs;

    private void CancelPendingQuickplayInspectTimer()
    {
        _pendingQuickplayInspectTile = null;
        if (_quickplayClickDebounceTimer is { IsRunning: true } timer)
        {
            timer.Stop();
        }
    }

    private void OnQuickplayTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: QuickplayTileItem tile } el) return;
        if (Environment.TickCount64 - _lastQuickplayDoubleTapTickMs < 360)
        {
            CancelPendingQuickplayInspectTimer();
            return;
        }

        ZuneMotionHelper.PulseScale(el, 0.97f);
        if (sender is Control { FocusState: FocusState.Keyboard })
        {
            CancelPendingQuickplayInspectTimer();
            ViewModel.InspectOrOpenQuickplayTile(tile);
            return;
        }

        _pendingQuickplayInspectTile = tile;
        if (_quickplayClickDebounceTimer is null)
        {
            _quickplayClickDebounceTimer = DispatcherQueue.CreateTimer();
            _quickplayClickDebounceTimer.IsRepeating = false;
            _quickplayClickDebounceTimer.Interval = TimeSpan.FromMilliseconds(210);
            _quickplayClickDebounceTimer.Tick += (_, _) =>
            {
                var pending = _pendingQuickplayInspectTile;
                _pendingQuickplayInspectTile = null;
                if (pending is not null && Environment.TickCount64 - _lastQuickplayDoubleTapTickMs >= 210)
                {
                    ViewModel.InspectOrOpenQuickplayTile(pending);
                }
            };
        }
        else
        {
            _quickplayClickDebounceTimer.Stop();
        }
        _quickplayClickDebounceTimer.Start();
    }

    private void OnQuickplayTileDirectPlayClick(object sender, RoutedEventArgs e)
    {
        CancelPendingQuickplayInspectTimer();
        if (sender is FrameworkElement { DataContext: QuickplayTileItem tile } el)
        {
            ZuneMotionHelper.PulseScale(el, 0.92f);
            ViewModel.PlayQuickplayTile(tile);
        }
    }

    private void OnQuickplayTileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        CancelPendingQuickplayInspectTimer();
        _lastQuickplayDoubleTapTickMs = Environment.TickCount64;
        if ((sender as FrameworkElement)?.DataContext is QuickplayTileItem tile)
        {
            e.Handled = true;
            ViewModel.PlayQuickplayTile(tile);
        }
    }

    private void OnQuickplayPinFlyoutOpening(object sender, object e)
    {
        if (sender is MenuFlyout flyout)
        {
            AttachFlyoutBaseThemeSync(flyout);
            _rightClickedQuickplayTile = (flyout.Target as FrameworkElement)?.DataContext as QuickplayTileItem
                ?? _rightClickedQuickplayTile;
        }
    }

    private void OnContextInspectQuickplayTileClick(object sender, RoutedEventArgs e)
    {
        var tile = ResolveQuickplayTileFromMenuSender(sender);
        _rightClickedQuickplayTile = null;
        if (tile is not null) ViewModel.InspectOrOpenQuickplayTile(tile);
    }

    private void OnQuickplayTileRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is Control { ContextFlyout: { } ctxFlyout })
        {
            AttachFlyoutBaseThemeSync(ctxFlyout);
        }
        _rightClickedQuickplayTile = (sender as FrameworkElement)?.DataContext as QuickplayTileItem
            ?? (e.OriginalSource as FrameworkElement)?.DataContext as QuickplayTileItem;
    }

    private void OnContextPlayQuickplayTileClick(object sender, RoutedEventArgs e)
    {
        var tile = ResolveQuickplayTileFromMenuSender(sender);
        _rightClickedQuickplayTile = null;
        if (tile is not null) ViewModel.PlayQuickplayTile(tile);
    }

    private void OnContextUnpinQuickplayTileClick(object sender, RoutedEventArgs e)
    {
        string? pinId = (sender as FrameworkElement)?.Tag as string
            ?? _rightClickedQuickplayTile?.TileId
            ?? ((sender as FrameworkElement)?.DataContext as QuickplayTileItem)?.TileId;
        _rightClickedQuickplayTile = null;
        if (!string.IsNullOrWhiteSpace(pinId)) ViewModel.UnpinQuickplayItem(pinId);
    }

    private void OnQuickplayTileDirectUnpinClick(object sender, RoutedEventArgs e)
    {
        string? pinId = (sender as FrameworkElement)?.Tag as string
            ?? ((sender as FrameworkElement)?.DataContext as QuickplayTileItem)?.TileId;
        if (!string.IsNullOrWhiteSpace(pinId)) ViewModel.UnpinQuickplayItem(pinId);
    }

    private QuickplayTileItem? ResolveQuickplayTileFromMenuSender(object sender)
    {
        if (_rightClickedQuickplayTile is not null) return _rightClickedQuickplayTile;
        if ((sender as FrameworkElement)?.DataContext is QuickplayTileItem ctxTile) return ctxTile;
        if ((sender as FrameworkElement)?.Tag is string tileId && !string.IsNullOrWhiteSpace(tileId))
        {
            return ViewModel.QuickplayPins.FirstOrDefault(p =>
                string.Equals(p.TileId, tileId, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    private void OnPinSelectedEntityGroupToQuickplayClick(object sender, RoutedEventArgs e)
    {
        ViewModel.PinEntityGroupToQuickplay(ViewModel.SelectedEntityGroup);
    }

    private void OnContextPinEntityGroupToQuickplayClick(object sender, RoutedEventArgs e)
    {
        var group = _rightClickedEntityGroup ?? ViewModel.SelectedEntityGroup;
        _rightClickedEntityGroup = null;
        ViewModel.PinEntityGroupToQuickplay(group);
    }

    private void OnPinPlaylistToQuickplayClick(object sender, RoutedEventArgs e)
    {
        ViewModel.PinPlaylistToQuickplay(ViewModel.SelectedPlaylist);
    }

    private void OnContextPinPlaylistToQuickplayClick(object sender, RoutedEventArgs e)
    {
        var pl = _rightClickedPlaylist ?? (sender as FrameworkElement)?.DataContext as PlaylistSummary ?? ViewModel.SelectedPlaylist;
        _rightClickedPlaylist = null;
        ViewModel.PinPlaylistToQuickplay(pl);
    }

    private void OnEntityCoverListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer?.ContentTemplateRoot is not FrameworkElement root) return;
        if (root.Tag is not Image img)
        {
            img = (root.FindName("EntityCoverImage") as Image) ?? FindDescendantImage(root);
            if (img is null) return;
            root.Tag = img;
        }
        if (args.InRecycleQueue)
        {
            img.Source = null;
            if (root.FindName("EntityCoverHoverScrim") is UIElement scrim) scrim.Opacity = 0;
            if (root.FindName("EntityQuickPlayButton") is UIElement qp) { qp.Opacity = 0; qp.IsHitTestVisible = false; }
            return;
        }
        if (args.Phase == 0)
        {
            img.Source = null;
            if (root.FindName("EntityCoverHoverScrim") is UIElement scrim) scrim.Opacity = 0;
            if (root.FindName("EntityQuickPlayButton") is UIElement qp) { qp.Opacity = 0; qp.IsHitTestVisible = false; }
            args.RegisterUpdateCallback(OnEntityCoverListContainerContentChanging);
            return;
        }
        if (args.Phase == 1)
        {
            img.Source = args.Item is EntityGroupItem group
                ? GetOrCreateRowCoverBitmap(group.CoverArtPath, decodeWidth: ComputeHiDpiDecodeWidth(148, 180, 360))
                : null;
        }
    }

    // ---------------- Now Playing Mosaic & Idle Auto-Fade ----------------

    private async Task PrewarmNowPlayingMosaicAsync()
    {
        _mosaicPrewarmCts?.Cancel();
        _mosaicPrewarmCts?.Dispose();
        var cts = new CancellationTokenSource();
        _mosaicPrewarmCts = cts;
        try
        {
            await Task.Delay(1200, cts.Token);
            if (!cts.Token.IsCancellationRequested && !_mosaicRenderer.HasCovers)
            {
                RefreshNowPlayingMosaic();
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation on folder switch or window close
        }
    }

    private void RefreshNowPlayingMosaic()
    {
        var covers = ViewModel.GetUniqueCoverArtPaths(64);
        _mosaicRenderer.UpdateCoversAsync(covers, () =>
        {
            DispatcherQueue.TryEnqueue(() => NowPlayingMosaicCanvas?.Invalidate());
        });
        NowPlayingMosaicCanvas?.Invalidate();
    }

    private static readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibilitySettings = new();

    private bool _isNowPlayingDrawerHovered;

    private void OnPaintNowPlayingMosaic(object? sender, SKPaintGLSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (_accessibilitySettings.HighContrast)
        {
            SyncMosaicRenderLoop();
            return;
        }
        bool isDark = RootWorkbench?.ActualTheme != ElementTheme.Light;
        string mode = ViewModel.EffectiveNowPlayingBackdropMode;

        if (string.Equals(mode, NowPlayingBackdropModeCodec.ModePure, StringComparison.Ordinal))
        {
            _mosaicRenderer.RenderAmbientBackdrop(canvas, e.Info.Width, e.Info.Height, isDark, _latestRawCoverSeedRgb, pureCanvas: true);
        }
        else if (string.Equals(mode, NowPlayingBackdropModeCodec.ModeAmbient, StringComparison.Ordinal))
        {
            _mosaicRenderer.RenderAmbientBackdrop(canvas, e.Info.Width, e.Info.Height, isDark, _latestRawCoverSeedRgb, pureCanvas: false);
            if (_mosaicRenderer.IsAmbientTransitioning && !_mosaicAnimTimer.IsEnabled && ZuneMotionHelper.IsMotionEnabled())
            {
                _lastMosaicTickTimestamp = Stopwatch.GetTimestamp();
                _mosaicAnimTimer.Start();
            }
        }
        else
        {
            _mosaicRenderer.Render(canvas, e.Info.Width, e.Info.Height, isDark, _currentAccentRgb);
        }
    }

    private void SyncMosaicRenderLoop()
    {
        bool isMosaicMode = string.Equals(ViewModel.EffectiveNowPlayingBackdropMode, NowPlayingBackdropModeCodec.ModeMosaic, StringComparison.Ordinal);
        bool animateMosaic = _isWindowVisibleAndNotMinimized
            && ViewModel.IsNowPlayingViewVisible
            && ZuneMotionHelper.IsMotionEnabled()
            && !_accessibilitySettings.HighContrast
            && ((ViewModel.IsPlaying && isMosaicMode && _mosaicRenderer.HasCovers) || _mosaicRenderer.IsAmbientTransitioning);
        if (animateMosaic)
        {
            if (!_mosaicAnimTimer.IsEnabled)
            {
                _lastMosaicTickTimestamp = Stopwatch.GetTimestamp();
                _mosaicAnimTimer.Start();
            }
        }
        else if (_mosaicAnimTimer.IsEnabled)
        {
            _mosaicAnimTimer.Stop();
        }
    }

    private void OnNowPlayingStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncNowPlayingVinylHostSize();
    }

    private void SyncNowPlayingVinylHostSize()
    {
        double stageW = NowPlayingStage?.ActualWidth > 0 ? NowPlayingStage.ActualWidth : 1280.0;
        double stageH = NowPlayingStage?.ActualHeight > 0 ? NowPlayingStage.ActualHeight : 640.0;

        if (ViewModel.IsNowPlayingQueueOpen)
        {
            double leftW = Math.Max(360.0, stageW - 440.0);
            double vinylH = Math.Clamp(Math.Min(stageH * 0.54, leftW * 0.44), 260.0, 380.0);
            double vinylW = Math.Clamp(vinylH * 1.56, 390.0, Math.Min(580.0, leftW * 0.62));
            if (NowPlayingVinylHost is not null)
            {
                NowPlayingVinylHost.Width = vinylW;
                NowPlayingVinylHost.Height = vinylH;
            }
            if (NowPlayingCoverHost is not null)
            {
                double coverSide = Math.Clamp(Math.Min(stageH * 0.48, leftW * 0.36), 220.0, 310.0);
                NowPlayingCoverHost.Width = coverSide;
                NowPlayingCoverHost.Height = coverSide;
            }
            if (NowPlayingHeroGrid is not null)
            {
                NowPlayingHeroGrid.ColumnSpacing = 28;
            }
            if (NowPlayingCreditsHost is not null)
            {
                NowPlayingCreditsHost.Width = Math.Clamp(leftW - vinylW - 44.0, 290.0, 440.0);
            }
        }
        else
        {
            double vinylSide = Math.Clamp(Math.Min(stageH * 0.78, stageW * 0.44), 380.0, 620.0);
            if (NowPlayingVinylHost is not null)
            {
                NowPlayingVinylHost.Width = vinylSide;
                NowPlayingVinylHost.Height = vinylSide;
            }
            if (NowPlayingCoverHost is not null)
            {
                double coverSide = Math.Clamp(Math.Min(stageH * 0.66, stageW * 0.36), 320.0, 480.0);
                NowPlayingCoverHost.Width = coverSide;
                NowPlayingCoverHost.Height = coverSide;
            }
            if (NowPlayingHeroGrid is not null)
            {
                NowPlayingHeroGrid.ColumnSpacing = stageW >= 1400.0 ? 76 : (stageW >= 1100.0 ? 52 : 36);
            }
            if (NowPlayingCreditsHost is not null)
            {
                NowPlayingCreditsHost.Width = Math.Clamp(stageW - vinylSide - 160.0, 380.0, 560.0);
            }
        }

        NowPlayingVinylCanvas?.Invalidate();
    }

    private void OnOpenNowPlayingPanelDirectTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tab })
        {
            ViewModel.SetNowPlayingPanelTab(tab);
            if (!ViewModel.IsNowPlayingQueueOpen)
            {
                ViewModel.IsNowPlayingQueueOpen = true;
            }
        }
    }

    private void OnPaintNowPlayingVinyl(object? sender, SKPaintGLSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        _vinylRenderer.SetTrackProgress((float)ViewModel.PlaybackProgress);

        bool isDark = RootWorkbench?.ActualTheme != ElementTheme.Light;
        float scale = (float)GetCurrentRasterScale();
        var layoutMode = ViewModel.IsNowPlayingQueueOpen
            ? VinylTurntableRenderer.VinylLayoutMode.HalfEjectedSleeve
            : VinylTurntableRenderer.VinylLayoutMode.FullTurntable;
        _vinylRenderer.Render(
            canvas,
            e.Info.Width,
            e.Info.Height,
            scale,
            layoutMode,
            ViewModel.ResolvedVinylStyle,
            _latestRawCoverSeedRgb,
            isDark,
            _accessibilitySettings.HighContrast);
    }

    private void SyncVinylRenderLoop()
    {
        bool motionEnabled = ZuneMotionHelper.IsMotionEnabled();
        bool shouldRun = _isWindowVisibleAndNotMinimized
            && ViewModel.IsNowPlayingViewVisible
            && ViewModel.IsNowPlayingVinylMode
            && !_accessibilitySettings.HighContrast
            && _vinylRenderer.NeedsAnimation(ViewModel.IsPlaying, motionEnabled);

        if (shouldRun)
        {
            if (!_isVinylRenderingSubscribed)
            {
                _lastVinylTickTimestamp = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnVinylCompositionRendering;
                _isVinylRenderingSubscribed = true;
            }
        }
        else if (_isVinylRenderingSubscribed)
        {
            CompositionTarget.Rendering -= OnVinylCompositionRendering;
            _isVinylRenderingSubscribed = false;
        }
    }

    private void OnVinylCompositionRendering(object? sender, object e)
    {
        bool motionEnabled = ZuneMotionHelper.IsMotionEnabled();
        if (!_isWindowVisibleAndNotMinimized
            || !ViewModel.IsNowPlayingViewVisible
            || !ViewModel.IsNowPlayingVinylMode
            || _accessibilitySettings.HighContrast)
        {
            SyncVinylRenderLoop();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        long prev = _lastVinylTickTimestamp;
        double rawDt = prev > 0 ? (double)(now - prev) / Stopwatch.Frequency : 0.016;
        // Pace to ~60 fps max (never 120-240 fps) to cut GPU/power draw without losing silky tonearm motion.
        if (prev > 0 && rawDt < 0.0158)
        {
            return;
        }
        _lastVinylTickTimestamp = now;
        double dt = Math.Clamp(rawDt, 0.0, 0.05);

        _vinylRenderer.SetTrackProgress((float)ViewModel.PlaybackProgress);
        bool keepGoing = _vinylRenderer.AdvanceFrame(dt, ViewModel.IsPlaying, motionEnabled);
        if (NowPlayingVinylCanvas is { ActualWidth: > 0, ActualHeight: > 0 })
        {
            NowPlayingVinylCanvas.Invalidate();
        }
        if (!keepGoing)
        {
            SyncVinylRenderLoop();
        }
    }

    private void OnNowPlayingVinylTapped(object sender, TappedRoutedEventArgs e)
    {
        RestoreNowPlayingChrome();
        ViewModel.TogglePlayPauseCommand.Execute(null);
        SyncVinylRenderLoop();
        e.Handled = true;
    }

    private void OnSelectVinylFinishClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItemBase { Tag: string styleKey })
        {
            ViewModel.SetVinylFinishStyleCommand.Execute(styleKey);
        }
    }

    private void OnNowPlayingStagePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        NotifyZenPointerActivity();
        if (!ViewModel.IsNowPlayingVinylMode || !ZuneMotionHelper.IsMotionEnabled() || _accessibilitySettings.HighContrast)
        {
            return;
        }
        if (NowPlayingStage is null || NowPlayingStage.ActualWidth <= 0 || NowPlayingStage.ActualHeight <= 0)
        {
            return;
        }
        var pt = e.GetCurrentPoint(NowPlayingStage).Position;
        double nx = (pt.X / NowPlayingStage.ActualWidth) * 2.0 - 1.0;
        double ny = (pt.Y / NowPlayingStage.ActualHeight) * 2.0 - 1.0;
        _vinylRenderer.SetPointerParallaxTarget((float)VinylMaterialMath.ComputePointerParallaxDeg(nx, ny));
        SyncVinylRenderLoop();
    }

    private void OnNowPlayingStagePointerExited(object sender, PointerRoutedEventArgs e)
    {
        _vinylRenderer.ResetPointerParallax();
        SyncVinylRenderLoop();
    }

    private async Task ApplyDynamicAccentFromCoverAsync(string? coverArtPath)
    {
        var prev = _dynamicAccentCts;
        var cts = new CancellationTokenSource();
        _dynamicAccentCts = cts;
        CancellationToken token = cts.Token;
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
            prev.Dispose();
        }

        bool isDark = ResolveEffectiveIsDarkTheme();
        (byte R, byte G, byte B) targetRgb = isDark
            ? ZuneColorMath.DefaultDarkAccentRgb
            : ZuneColorMath.DefaultLightAccentRgb;
        (byte R, byte G, byte B)? rawSeed = null;

        bool needCoverSample = ViewModel.EnableDynamicCoverAccent || ViewModel.IsNowPlayingVinylMode;
        if (needCoverSample && !string.IsNullOrWhiteSpace(coverArtPath))
        {
            try
            {
                var (raw, clamped) = await Task.Run(() => ExtractCoverSeedAndClampedAccent(coverArtPath, isDark), token);
                if (token.IsCancellationRequested || !ReferenceEquals(_dynamicAccentCts, cts))
                {
                    return;
                }
                rawSeed = raw;
                if (ViewModel.EnableDynamicCoverAccent && clamped.HasValue)
                {
                    targetRgb = clamped.Value;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch
            {
                // Keep default Zune magenta fallback
            }
        }

        if (token.IsCancellationRequested || !ReferenceEquals(_dynamicAccentCts, cts)) return;
        _latestRawCoverSeedRgb = rawSeed;
        ApplyResolvedAccentRgb(targetRgb, isDark);
        NowPlayingVinylCanvas?.Invalidate();
    }

    internal static ((byte R, byte G, byte B)? RawSeed, (byte R, byte G, byte B)? ClampedAccent) ExtractCoverSeedAndClampedAccent(
        string coverArtPath,
        bool isDark)
    {
        if (!File.Exists(coverArtPath)) return (null, null);
        using var raw = Rendering.ZuneMosaicRenderer.DecodeScaledBitmap(coverArtPath, 48);
        if (raw is null || raw.Width <= 0 || raw.Height <= 0) return (null, null);

        const int sampleDim = 24;
        using var small = new SKBitmap(sampleDim, sampleDim, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(small))
        using (var rawImg = SKImage.FromBitmap(raw))
        {
            canvas.DrawImage(
                rawImg,
                new SKRect(0, 0, raw.Width, raw.Height),
                new SKRect(0, 0, sampleDim, sampleDim),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        }

        var pixels = new (byte R, byte G, byte B)[sampleDim * sampleDim];
        int k = 0;
        for (int y = 0; y < sampleDim; y++)
        {
            for (int x = 0; x < sampleDim; x++)
            {
                var px = small.GetPixel(x, y);
                pixels[k++] = (px.Red, px.Green, px.Blue);
            }
        }

        var dominant = ZuneColorMath.SelectDominantVibrantRgb(pixels);
        var clamped = dominant is { } rgb
            ? ZuneColorMath.ClampAccentForTheme(rgb.R, rgb.G, rgb.B, isDark)
            : ((byte R, byte G, byte B)?)null;
        return (dominant, clamped);
    }

    private void OnNowPlayingPointerActivity(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsNowPlayingViewVisible) return;
        if (RootWorkbench is not null && RootWorkbench.ActualHeight > 120)
        {
            double y = e.GetCurrentPoint(RootWorkbench).Position.Y;
            // Ignore pointer sweeps over the bottom transport strip so volume/seek adjustments don't flash top header
            if (y > RootWorkbench.ActualHeight - 76) return;
        }
        RestoreNowPlayingChrome();
    }

    private void RestoreNowPlayingChrome()
    {
        _lastNowPlayingActivityUtc = DateTime.UtcNow;
        if (_isNowPlayingChromeFaded && TopHeaderContainer is not null)
        {
            _isNowPlayingChromeFaded = false;
            TopHeaderContainer.IsHitTestVisible = true;
            ZuneMotionHelper.AnimateOpacity(TopHeaderContainer, 1.0f, durationMs: 120);
        }
    }

    private void UpdateNowPlayingChromeAutoFade()
    {
        if (TopHeaderContainer is null) return;
        if (ViewModel.IsNowPlayingViewVisible && ViewModel.IsPlaying && !_isNowPlayingDrawerHovered)
        {
            if (!_isNowPlayingChromeFaded && (DateTime.UtcNow - _lastNowPlayingActivityUtc).TotalSeconds >= 4.0)
            {
                _isNowPlayingChromeFaded = true;
                TopHeaderContainer.IsHitTestVisible = false;
                ZuneMotionHelper.AnimateOpacity(TopHeaderContainer, 0.0f, durationMs: 320);
            }
        }
        else if (_isNowPlayingChromeFaded)
        {
            RestoreNowPlayingChrome();
        }
    }

    private void OnNowPlayingDrawerPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isNowPlayingDrawerHovered = true;
        RestoreNowPlayingChrome();
    }

    private void OnNowPlayingDrawerPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isNowPlayingDrawerHovered = false;
        _lastNowPlayingActivityUtc = DateTime.UtcNow;
    }

    private void OnNowPlayingLoveClick(object sender, RoutedEventArgs e)
    {
        ZuneMotionHelper.PulseScale(NowPlayingLoveIcon, 0.84f);
    }

    private void OnNowPlayingMovementChipClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is NowPlayingMovementItem item)
        {
            ViewModel.JumpToWorkMovement(item);
        }
    }

    private void OnNowPlayingMicroTagClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not NowPlayingMicroTagItem tag) return;
        if (tag.Kind is "scene" or "mood")
        {
            ViewModel.ApplySearchSuggestionOrQuery(tag.Payload, syncSearchBoxText: true);
            ViewModel.NavigateToPrimary("collection", "tracks");
        }
        else
        {
            OnTransportTrackInfoClick(sender, e);
        }
    }

    private void OnScrollToCurrentQueueTrackClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentTrack is null || NowPlayingUpNextListView is null) return;
        var match = ViewModel.PlaybackQueue.FirstOrDefault(t =>
            string.Equals(t.TrackUid, ViewModel.CurrentTrack.TrackUid, StringComparison.Ordinal));
        if (match is not null)
        {
            NowPlayingUpNextListView.ScrollIntoView(match);
        }
    }


    private void OnOpenAcousticRackClick(object sender, RoutedEventArgs e)
    {
        AcousticRackFlyout.ShowAt(SignalPathRackButton);
    }

    private void OnOpenPlaybackQueueClick(object sender, RoutedEventArgs e)
    {
        PlaybackQueueFlyout.ShowAt(PlaybackQueueButton);
        RefreshQueuePlayingHighlights();
        if (ViewModel.CurrentTrack is not null && PlaybackQueueListView is not null)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    var match = ViewModel.PlaybackQueue.FirstOrDefault(t =>
                        string.Equals(t.TrackUid, ViewModel.CurrentTrack?.TrackUid, StringComparison.Ordinal));
                    if (match is not null) PlaybackQueueListView.ScrollIntoView(match);
                }
                catch { }
            });
        }
    }

    private void OnQuickQueueSlotChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int slotIndex })
        {
            ViewModel.QuickSwitchOrSaveSessionSlot(slotIndex);
            RefreshQueuePlayingHighlights();
        }
    }

    private void OnPlaybackQueueDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        ViewModel.OnPlaybackQueueReordered();
        RefreshQueuePlayingHighlights();
    }

    private void OnQueueListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem container)
        {
            ApplyQueueRowHighlight(container, args.Item as TrackItem);
        }
    }

    private SolidColorBrush? _cachedQueueAccentBrush;
    private (byte R, byte G, byte B) _cachedQueueAccentRgb;
    private SolidColorBrush? _cachedQueueNormalBrush;
    private ElementTheme _cachedQueueNormalTheme;

    private void RefreshQueuePlayingHighlights()
    {
        void HighlightList(ListView? listView)
        {
            if (listView is null) return;
            int count = ViewModel.PlaybackQueue.Count;
            if (count == 0) return;

            int first = 0;
            int last = count - 1;
            if (listView.ItemsPanelRoot is ItemsStackPanel panel && panel.FirstVisibleIndex >= 0 && panel.LastVisibleIndex >= panel.FirstVisibleIndex)
            {
                first = Math.Max(0, panel.FirstVisibleIndex - 2);
                last = Math.Min(count - 1, panel.LastVisibleIndex + 2);
            }

            for (int i = first; i <= last; i++)
            {
                if (listView.ContainerFromIndex(i) is ListViewItem container)
                {
                    ApplyQueueRowHighlight(container, ViewModel.PlaybackQueue[i]);
                }
            }
        }
        HighlightList(PlaybackQueueListView);
        HighlightList(NowPlayingUpNextListView);
    }

    private void ApplyQueueRowHighlight(ListViewItem container, TrackItem? track)
    {
        if (container.ContentTemplateRoot is not FrameworkElement root) return;
        bool isPlayingRow = track is not null
            && ViewModel.CurrentTrack is not null
            && string.Equals(track.TrackUid, ViewModel.CurrentTrack.TrackUid, StringComparison.Ordinal);

        if (root.FindName("QueuePlayingGlyph") is FrameworkElement glyph)
        {
            glyph.Visibility = isPlayingRow ? Visibility.Visible : Visibility.Collapsed;
        }
        if (root.FindName("QueuePlayingBar") is FrameworkElement bar)
        {
            bar.Visibility = isPlayingRow ? Visibility.Visible : Visibility.Collapsed;
        }
        if (root.FindName("QueueTitleText") is TextBlock titleText)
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
                if (_cachedQueueAccentBrush is null || _cachedQueueAccentRgb != _currentAccentInkRgb)
                {
                    _cachedQueueAccentRgb = _currentAccentInkRgb;
                    _cachedQueueAccentBrush = new SolidColorBrush(Color.FromArgb(0xFF, _currentAccentInkRgb.R, _currentAccentInkRgb.G, _currentAccentInkRgb.B));
                }
                titleText.Foreground = _cachedQueueAccentBrush;
            }
            else
            {
                ElementTheme theme = RootWorkbench?.ActualTheme ?? ElementTheme.Default;
                if (_cachedQueueNormalBrush is null || _cachedQueueNormalTheme != theme)
                {
                    _cachedQueueNormalTheme = theme;
                    bool isLight = theme == ElementTheme.Light;
                    _cachedQueueNormalBrush = new SolidColorBrush(isLight
                        ? Color.FromArgb(0xFF, 0x00, 0x00, 0x00)
                        : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
                }
                titleText.Foreground = _cachedQueueNormalBrush;
            }
        }
    }

    private void SyncWindowTaskbarTitle()
    {
        var track = ViewModel.CurrentTrack;
        string nextTitle = track is null
            ? "Tonewise"
            : WindowTitleFormatter.FormatTaskbarWindowTitle(
                track.Title,
                track.ArtistsDisplay,
                track.IsClassical,
                track.WorkName,
                track.MovementName,
                track.MovementNumber,
                track.Album,
                track.ComposersDisplay,
                track.ConductorsDisplay,
                track.Year,
                ViewModel.IsPlaying);

        if (!string.Equals(Title, nextTitle, StringComparison.Ordinal))
        {
            Title = nextTitle;
        }
    }

    private bool _nowPlayingArtworkDirty;

    private void FlushDeferredNowPlayingVisuals()
    {
        if (!_nowPlayingArtworkDirty) return;
        _nowPlayingArtworkDirty = false;
        string? coverPath = ViewModel.CurrentTrack?.CoverArtPath;
        UpdateCoverArtImage(NowPlayingCoverImage, coverPath, decodeWidth: ComputeHiDpiDecodeWidth(420, 480, 960));
        _vinylRenderer.UpdateCoverAsync(coverPath, () =>
            DispatcherQueue?.TryEnqueue(() => NowPlayingVinylCanvas?.Invalidate()));
        _ = LoadPlayingBookletForTrackAsync(ViewModel.CurrentTrack);
    }

    private void SyncCurrentTrackVisuals()
    {
        SyncWindowTaskbarTitle();
        string? uid = ViewModel.CurrentTrack?.TrackUid;
        string? coverPath = ViewModel.CurrentTrack?.CoverArtPath;
        if (!string.Equals(_lastUiCurrentTrackUid, uid, StringComparison.Ordinal))
        {
            _lastUiCurrentTrackUid = uid;
            UpdateCoverArtImage(TransportCoverImage, coverPath);
            if (ViewModel.IsNowPlayingViewVisible)
            {
                _nowPlayingArtworkDirty = false;
                UpdateCoverArtImage(NowPlayingCoverImage, coverPath, decodeWidth: ComputeHiDpiDecodeWidth(420, 480, 960));
                if (NowPlayingCoverImage is not null)
                {
                    ZuneMotionHelper.PlayCrossfadeSwap(NowPlayingCoverImage, durationMs: 180);
                }
                _vinylRenderer.UpdateCoverAsync(coverPath, () =>
                    DispatcherQueue?.TryEnqueue(() => NowPlayingVinylCanvas?.Invalidate()));
                _ = LoadPlayingBookletForTrackAsync(ViewModel.CurrentTrack);
                NowPlayingMosaicCanvas?.Invalidate();
                NowPlayingVinylCanvas?.Invalidate();
            }
            else
            {
                _nowPlayingArtworkDirty = true;
            }
            RefreshQueuePlayingHighlights();
            RefreshTrackListPlayingHighlights();
            _ = ApplyDynamicAccentFromCoverAsync(coverPath);
            _ = UpdateSmtcMetadataAsync(ViewModel.CurrentTrack);
        }
        else if (ViewModel.IsNowPlayingViewVisible)
        {
            _vinylRenderer.UpdateCoverAsync(coverPath, () =>
                DispatcherQueue?.TryEnqueue(() => NowPlayingVinylCanvas?.Invalidate()));
        }
        else
        {
            _nowPlayingArtworkDirty = true;
        }
    }

    private void SyncInspectedTrackVisuals()
    {
        string? inspUid = ViewModel.InspectedTrack?.TrackUid;
        if (!string.Equals(_lastUiInspectedTrackUid, inspUid, StringComparison.Ordinal))
        {
            _lastUiInspectedTrackUid = inspUid;
            UpdateCoverArtImage(InspectedCoverImage, ViewModel.InspectedTrack?.CoverArtPath);
            _ = LoadBookletForTrackAsync(ViewModel.InspectedTrack);
        }
        var selected =
            ViewModel.IsNavClassicalWorks && ViewModel.IsClassicalComposerDetailOpen
                ? ViewModel.GetSelectedClassicalTracks()
                : TrackListView.SelectedItems.OfType<TrackItem>().ToList();
        if (selected.Count <= 1)
        {
            SyncInlineInspectorTargets(ViewModel.InspectedTrack is null ? [] : [ViewModel.InspectedTrack]);
        }
    }

    private async Task HandleTrackChangedEventAsync()
    {
        try
        {
            string? curUid = ViewModel.CurrentTrack?.TrackUid;
            string? inspUid = ViewModel.InspectedTrack?.TrackUid;
            bool currentChanged = !string.Equals(_lastUiCurrentTrackUid, curUid, StringComparison.Ordinal);
            bool inspectedChanged = !string.Equals(_lastUiInspectedTrackUid, inspUid, StringComparison.Ordinal);

            if (currentChanged)
            {
                _lastUiCurrentTrackUid = curUid;
                SyncWindowTaskbarTitle();
                UpdateCoverArtImage(TransportCoverImage, ViewModel.CurrentTrack?.CoverArtPath);
                UpdateCoverArtImage(NowPlayingCoverImage, ViewModel.CurrentTrack?.CoverArtPath, decodeWidth: ComputeHiDpiDecodeWidth(420, 480, 960));
                if (ViewModel.IsNowPlayingViewVisible && NowPlayingCoverImage is not null)
                {
                    ZuneMotionHelper.PlayCrossfadeSwap(NowPlayingCoverImage, durationMs: 180);
                }
                _vinylRenderer.UpdateCoverAsync(ViewModel.CurrentTrack?.CoverArtPath, () =>
                    DispatcherQueue?.TryEnqueue(() => NowPlayingVinylCanvas?.Invalidate()));
                RefreshQueuePlayingHighlights();
                RefreshTrackListPlayingHighlights();
                await ApplyDynamicAccentFromCoverAsync(ViewModel.CurrentTrack?.CoverArtPath);
                await UpdateSmtcMetadataAsync(ViewModel.CurrentTrack);
                await LoadPlayingBookletForTrackAsync(ViewModel.CurrentTrack);
            }
            if (inspectedChanged)
            {
                _lastUiInspectedTrackUid = inspUid;
                UpdateCoverArtImage(InspectedCoverImage, ViewModel.InspectedTrack?.CoverArtPath);
                await LoadBookletForTrackAsync(ViewModel.InspectedTrack);
            }
            UpdateMainWindowTimers();
            if (currentChanged && ViewModel.IsNowPlayingViewVisible)
            {
                NowPlayingMosaicCanvas?.Invalidate();
                NowPlayingVinylCanvas?.Invalidate();
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("MainWindow.TrackChanged", ex);
        }
    }

    private void EndSeekDragCommit()
    {
        if (!_isSeekDragging) return;
        _isSeekDragging = false;
        if (SeekSlider is null || ViewModel.PlaybackDurationSeconds <= 0) return;
        ViewModel.SeekToSeconds(SeekSlider.Value);
        _lastWaveformProgress = ViewModel.PlaybackProgress;
        WaveformCanvas?.Invalidate();
        SyncSmtcTimeline(force: true);
    }

    internal void OnClassicalContextFlyoutOpening(object sender, object e)
    {
        if (sender is not CommandBarFlyout flyout) return;
        object? ctx = (flyout.Target as FrameworkElement)?.DataContext
                      ?? (flyout.Target as FrameworkElement)?.Tag;
        if (ctx is null) return;
        foreach (var cmd in flyout.PrimaryCommands)
        {
            if (cmd is FrameworkElement fe) fe.Tag = ctx;
        }
        foreach (var cmd in flyout.SecondaryCommands)
        {
            if (cmd is FrameworkElement fe) fe.Tag = ctx;
        }
    }

    private void OnAlbumSortSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: ComboBoxItem { Tag: string mode } } && !string.IsNullOrWhiteSpace(mode))
        {
            ViewModel.AlbumSortMode = mode;
        }
    }

    private void OnTransportTrackInfoClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentTrack is null) return;
        ViewModel.InspectTrack(ViewModel.CurrentTrack);
        SetInspectorOpen(true);
    }

    private void OnTransportArtistClick(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToCurrentTrackArtist();
    }

    private void OnTransportComposerClick(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToCurrentTrackComposer();
    }

    private void OnTransportConductorClick(object sender, RoutedEventArgs e)
    {
        ViewModel.NavigateToCurrentTrackConductor();
    }

    private void OnPlayQueueTrackClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrackItem track)
        {
            ViewModel.PlayQueueItem(track);
        }
    }

    private void OnRemoveQueueTrackClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrackItem track)
        {
            ViewModel.RemoveQueueItem(track);
        }
    }

    internal void OnSelectEnergyArcClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string arcId } && !string.IsNullOrWhiteSpace(arcId))
        {
            ViewModel.SetEnergyArc(arcId);
        }
    }

    public Windows.UI.Text.FontWeight FilterChipFontWeight(bool isActive) =>
        isActive ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;

    private static void SyncRadioMenuFlyoutSelection(object sender, string currentTag)
    {
        if (sender is not MenuFlyout flyout) return;
        foreach (var item in flyout.Items)
        {
            if (item is RadioMenuFlyoutItem radio && radio.Tag is string tag)
            {
                radio.IsChecked = string.Equals(tag, currentTag, StringComparison.OrdinalIgnoreCase);
            }
        }
    }


    private async void OnOpenBookletTheaterClick(object sender, RoutedEventArgs e)
    {
        await OpenBookletTheaterAsync(
            _bookletDoc,
            _bookletPageIndex,
            $"数字册页剧场 · {ViewModel.InspectedTrack?.Album ?? "Booklet"}",
            async idx =>
            {
                _bookletPageIndex = idx;
                await RenderCurrentBookletPageAsync();
            });
    }

    private async void OnOpenPlayingBookletTheaterClick(object sender, RoutedEventArgs e)
    {
        await OpenBookletTheaterAsync(
            _playingBookletDoc,
            _playingBookletPageIndex,
            $"数字册页剧场 · {ViewModel.CurrentTrack?.Album ?? "Booklet"}",
            async idx =>
            {
                _playingBookletPageIndex = idx;
                await RenderCurrentPlayingBookletPageAsync();
            });
    }

    private async Task OpenBookletTheaterAsync(
        PdfDocument? doc,
        int initialPageIndex,
        string title,
        Func<int, Task> syncPageAsync)
    {
        await RunSafeUiActionAsync(async () =>
        {
            if (doc is null || doc.PageCount == 0) return;

            int count = (int)doc.PageCount;
            int currentIdx = Math.Clamp(initialPageIndex, 0, count - 1);
            bool spreadMode = false;
            bool fullscreenMode = false;

            var leftImg = new Image { Stretch = Stretch.Uniform };
            var rightImg = new Image { Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
            var pageRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            pageRow.Children.Add(leftImg);
            pageRow.Children.Add(rightImg);

            var zoomScroller = new ScrollViewer
            {
                ZoomMode = ZoomMode.Enabled,
                MinZoomFactor = 0.5f,
                MaxZoomFactor = 4.0f,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = pageRow,
            };

            var viewerBorder = new Border
            {
                Background = Application.Current.Resources.TryGetValue("ZuneSurfaceSubtleBrush", out object? sb) && sb is Brush bgBrush
                    ? bgBrush
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                CornerRadius = new CornerRadius(0),
                Padding = new Thickness(6),
                MaxHeight = 620,
                Child = zoomScroller,
            };

            var status = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

            async Task RenderModalPageAsync()
            {
                currentIdx = Math.Clamp(currentIdx, 0, count - 1);
                leftImg.Source = await RenderPdfPageToBitmapAsync(doc, (uint)currentIdx, spreadMode ? 1200u : 1800u);
                if (spreadMode && currentIdx + 1 < count)
                {
                    rightImg.Source = await RenderPdfPageToBitmapAsync(doc, (uint)(currentIdx + 1), 1200u);
                    rightImg.Visibility = Visibility.Visible;
                    status.Text = $"第 {currentIdx + 1}–{currentIdx + 2} / {count} 页（双页对开）";
                }
                else
                {
                    rightImg.Source = null;
                    rightImg.Visibility = Visibility.Collapsed;
                    status.Text = $"第 {currentIdx + 1} / {count} 页";
                }
            }

            async Task StepPageAsync(int delta)
            {
                int step = spreadMode ? delta * 2 : delta;
                int next = Math.Clamp(currentIdx + step, 0, count - 1);
                if (next == currentIdx) return;
                currentIdx = next;
                await RenderModalPageAsync();
                await syncPageAsync(currentIdx);
            }

            var prevBtn = new Button { Content = "上一页 (←)", Padding = new Thickness(10, 4, 10, 4) };
            prevBtn.Click += async (_, _) => await RunSafeUiActionAsync(() => StepPageAsync(-1), "数字册页上一页");

            var nextBtn = new Button { Content = "下一页 (→)", Padding = new Thickness(10, 4, 10, 4) };
            nextBtn.Click += async (_, _) => await RunSafeUiActionAsync(() => StepPageAsync(1), "数字册页下一页");

            var spreadToggle = new ToggleButton { Content = "双页对开", Padding = new Thickness(10, 4, 10, 4) };
            spreadToggle.Click += async (_, _) =>
            {
                spreadMode = spreadToggle.IsChecked == true;
                await RunSafeUiActionAsync(RenderModalPageAsync, "切换双页对开");
            };

            var zoom100Btn = new Button { Content = "100%", Padding = new Thickness(8, 4, 8, 4) };
            zoom100Btn.Click += (_, _) => zoomScroller.ChangeView(null, null, 1.0f);
            var zoom150Btn = new Button { Content = "150%", Padding = new Thickness(8, 4, 8, 4) };
            zoom150Btn.Click += (_, _) => zoomScroller.ChangeView(null, null, 1.5f);
            var zoom200Btn = new Button { Content = "200%", Padding = new Thickness(8, 4, 8, 4) };
            zoom200Btn.Click += (_, _) => zoomScroller.ChangeView(null, null, 2.0f);

            var dialog = new ContentDialog
            {
                Title = title,
                CloseButtonText = "关闭",
                RequestedTheme = RootWorkbench.ActualTheme,
                XamlRoot = RootWorkbench.XamlRoot,
            };
            dialog.Resources["ContentDialogMaxWidth"] = 980.0;

            var fullscreenToggle = new ToggleButton { Content = "大屏展开", Padding = new Thickness(10, 4, 10, 4) };
            fullscreenToggle.Click += (_, _) =>
            {
                fullscreenMode = fullscreenToggle.IsChecked == true;
                dialog.Resources["ContentDialogMaxWidth"] = fullscreenMode ? 1560.0 : 980.0;
                viewerBorder.MaxHeight = fullscreenMode ? 840 : 620;
            };

            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            controls.Children.Add(prevBtn);
            controls.Children.Add(nextBtn);
            controls.Children.Add(spreadToggle);
            controls.Children.Add(zoom100Btn);
            controls.Children.Add(zoom150Btn);
            controls.Children.Add(zoom200Btn);
            controls.Children.Add(fullscreenToggle);
            controls.Children.Add(status);

            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(controls);
            body.Children.Add(viewerBorder);
            body.KeyDown += async (_, args) =>
            {
                if (args.Key is VirtualKey.Left or VirtualKey.PageUp)
                {
                    args.Handled = true;
                    await RunSafeUiActionAsync(() => StepPageAsync(-1), "数字册页上一页");
                }
                else if (args.Key is VirtualKey.Right or VirtualKey.PageDown)
                {
                    args.Handled = true;
                    await RunSafeUiActionAsync(() => StepPageAsync(1), "数字册页下一页");
                }
            };

            await RenderModalPageAsync();
            dialog.Content = body;
            await ShowDialogSafeAsync(dialog);
        }, "打开数字册页剧场");
    }

    private void OnRejectProposalClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string pid })
        {
            ViewModel.RejectProposal(pid);
        }
    }

    private void OnApproveProposalClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string pid })
        {
            ViewModel.ApproveProposal(pid, approved: true);
        }
    }

    private void OnTogglePlayShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextInputFocused()) return;
        ViewModel.TogglePlayPauseCommand.Execute(null);
        args.Handled = true;
    }

    private void OnCodingQuickSceneShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.ActivateCodingQuickSceneCommand.Execute(null);
        args.Handled = true;
    }

    private void OnPrevTrackShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextInputFocused()) return;
        ViewModel.PreviousTrackCommand.Execute(null);
        args.Handled = true;
    }

    private void OnNextTrackShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (IsTextInputFocused()) return;
        ViewModel.NextTrackCommand.Execute(null);
        args.Handled = true;
    }

    private void OnWaveformPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        double width = WaveformCanvas.ActualWidth;
        if (width <= 0) return;
        double x = e.GetCurrentPoint(WaveformCanvas).Position.X;
        ViewModel.SeekFraction(Math.Clamp(x / width, 0.0, 1.0));
        WaveformCanvas.Invalidate();
    }

    private void OnPaintWaveform(object? sender, SKPaintGLSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        int w = e.Info.Width;
        int h = e.Info.Height;
        double hoverFraction = _seekHoverFraction;
        canvas.Clear(SKColors.Transparent);

        if (w <= 0 || h <= 0) return;

        float[]? envelope = ViewModel.CurrentWaveform;
        int count = envelope?.Length ?? 150;
        float step = w / (float)count;
        float barW = Math.Clamp(step * 0.58f, 1.5f, 4f);
        float centerY = h / 2f;
        double effectiveProgress =
            (_isSeekDragging && SeekSlider is not null && SeekSlider.Maximum > 0)
                ? Math.Clamp(SeekSlider.Value / SeekSlider.Maximum, 0.0, 1.0)
                : Math.Clamp(ViewModel.PlaybackProgress, 0.0, 1.0);
        float progressX = (float)(effectiveProgress * w);
        bool highContrast = _accessibilitySettings.HighContrast;
        var activePaint = _activeBarPaint;
        SKPaint? hcActivePaint = null;
        SKPaint? hcInactivePaint = null;
        if (highContrast)
        {
            bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
            hcActivePaint = new SKPaint
            {
                Color = isLight ? SKColors.Black : SKColors.White,
                Style = SKPaintStyle.Fill,
                IsAntialias = false,
            };
            hcInactivePaint = new SKPaint
            {
                Color = isLight ? new SKColor(0x55, 0x55, 0x55) : new SKColor(0xA0, 0xA0, 0xA0),
                Style = SKPaintStyle.Fill,
                IsAntialias = false,
            };
            activePaint = hcActivePaint;
        }
        try
        {
            for (int i = 0; i < count; i++)
            {
                float amp = envelope is not null ? Math.Clamp(envelope[i], 0.05f, 1f) : 0.18f;
                float halfH = Math.Max(2f, amp * (h * 0.44f));
                float cx = (i + 0.5f) * step;
                var rect = new SKRect(cx - barW / 2f, centerY - halfH, cx + barW / 2f, centerY + halfH);
                canvas.DrawRect(rect, cx <= progressX ? activePaint : (hcInactivePaint ?? InactiveBarPaint));
            }

            if (hoverFraction >= 0.0 && hoverFraction <= 1.0)
            {
                bool isLightHover = RootWorkbench?.ActualTheme == ElementTheme.Light;
                float hoverX = (float)(hoverFraction * w);
                _waveformHoverPaint ??= new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false };
                _waveformHoverPaint.Color = isLightHover ? new SKColor(0x00, 0x00, 0x00, 0x78) : new SKColor(0xFF, 0xFF, 0xFF, 0x88);
                canvas.DrawRect(new SKRect(hoverX - 0.75f, 2f, hoverX + 0.75f, h - 2f), _waveformHoverPaint);
            }

            if (progressX > 0 && progressX < w)
            {
                canvas.DrawRect(new SKRect(0, h - 2f, progressX, h), activePaint);
                canvas.DrawRect(new SKRect(progressX - 1f, 0, progressX + 1f, h), activePaint);
                canvas.DrawRect(new SKRect(progressX - 2.5f, 0, progressX + 2.5f, 2.5f), activePaint);
            }
        }
        finally
        {
            hcActivePaint?.Dispose();
            hcInactivePaint?.Dispose();
        }
    }

    private SKPaint? _waveformHoverPaint;
    private SKTypeface? _cachedDspLabelTypeface;
    private SKFont? _cachedDspLabelFont;
    private float _cachedDspScale;
    private SKPaint? _cachedDspLabelPaint;
    private SKPaint? _cachedDspGridPaint;
    private SKPaint? _cachedDspZeroPaint;
    private SKPaint? _cachedDspAreaFillPaint;
    private SKPaint? _cachedDspLayerAPaint;
    private SKPaint? _cachedDspCombinedPaint;
    private SKPaint? _cachedDspNodePaint;
    private SKPathEffect? _cachedDspDashEffect;

    internal void DisposeCachedSkiaResources()
    {
        _waveformHoverPaint?.Dispose();
        _waveformHoverPaint = null;
        _cachedDspLabelFont?.Dispose();
        _cachedDspLabelFont = null;
        _cachedDspScale = 0f;
        _cachedDspLabelTypeface?.Dispose();
        _cachedDspLabelTypeface = null;
        _cachedDspLabelPaint?.Dispose();
        _cachedDspLabelPaint = null;
        _cachedDspGridPaint?.Dispose();
        _cachedDspGridPaint = null;
        _cachedDspZeroPaint?.Dispose();
        _cachedDspZeroPaint = null;
        _cachedDspAreaFillPaint?.Dispose();
        _cachedDspAreaFillPaint = null;
        _cachedDspLayerAPaint?.Dispose();
        _cachedDspLayerAPaint = null;
        _cachedDspCombinedPaint?.Dispose();
        _cachedDspCombinedPaint = null;
        _cachedDspNodePaint?.Dispose();
        _cachedDspNodePaint = null;
        _cachedDspDashEffect?.Dispose();
        _cachedDspDashEffect = null;
    }

    internal void OnPaintDspResponse(object? sender, SKPaintGLSurfaceEventArgs e)
    {
        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        int w = e.Info.Width;
        int h = e.Info.Height;
        if (w <= 16 || h <= 16) return;

        float scale = (float)Math.Clamp(GetCurrentRasterScale(), 1.0, 4.0);
        bool isLight = RootWorkbench?.ActualTheme == ElementTheme.Light;
        bool isBypassed = ViewModel.IsDspEnabled && ViewModel.IsGainMatchedBypass;
        var (_, layerADb, combinedDb) = ViewModel.GetDspFrequencyResponseCurve(128);

        float padLeft = 36f * scale;
        float padRight = 14f * scale;
        float padTop = 12f * scale;
        float padBottom = 20f * scale;
        float plotW = Math.Max(8f, w - padLeft - padRight);
        float plotH = Math.Max(8f, h - padTop - padBottom);

        float dbToY(double db)
        {
            double clamped = Math.Clamp(db, -15.0, 15.0);
            return padTop + (float)(plotH * (15.0 - clamped) / 30.0);
        }

        _cachedDspGridPaint ??= new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = false };
        _cachedDspGridPaint.StrokeWidth = Math.Max(1f, 1f * scale);
        _cachedDspGridPaint.Color = isLight ? new SKColor(0x00, 0x00, 0x00, 0x1A) : new SKColor(0xFF, 0xFF, 0xFF, 0x18);
        var gridPaint = _cachedDspGridPaint;

        _cachedDspZeroPaint ??= new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = false };
        _cachedDspZeroPaint.StrokeWidth = 1.25f * scale;
        _cachedDspZeroPaint.Color = isLight ? new SKColor(0x00, 0x00, 0x00, 0x42) : new SKColor(0xFF, 0xFF, 0xFF, 0x40);
        var zeroPaint = _cachedDspZeroPaint;

        _cachedDspLabelTypeface ??= SKTypeface.FromFamilyName("Cascadia Mono");
        if (_cachedDspLabelFont is null || Math.Abs(_cachedDspScale - scale) > 0.01f)
        {
            _cachedDspLabelFont?.Dispose();
            _cachedDspLabelFont = new SKFont(_cachedDspLabelTypeface, 10f * scale);
            _cachedDspDashEffect?.Dispose();
            _cachedDspDashEffect = SKPathEffect.CreateDash([6f * scale, 4f * scale], 0f);
            _cachedDspScale = scale;
        }
        _cachedDspLabelPaint ??= new SKPaint { IsAntialias = true };
        var labelFont = _cachedDspLabelFont;
        var labelPaint = _cachedDspLabelPaint;
        labelPaint.Color = isLight ? new SKColor(0x00, 0x00, 0x00, 0x8C) : new SKColor(0xFF, 0xFF, 0xFF, 0x88);

        foreach (double refDb in new[] { 12.0, 6.0, -6.0, -12.0 })
        {
            float y = dbToY(refDb);
            canvas.DrawLine(padLeft, y, padLeft + plotW, y, gridPaint);
            string lbl = refDb > 0 ? $"+{refDb:0}" : $"{refDb:0}";
            canvas.DrawText(lbl, padLeft - 5f * scale, y + 3.5f * scale, SKTextAlign.Right, labelFont, labelPaint);
        }
        float zeroY = dbToY(0.0);
        canvas.DrawLine(padLeft, zeroY, padLeft + plotW, zeroY, zeroPaint);
        canvas.DrawText("0 dB", padLeft - 5f * scale, zeroY + 3.5f * scale, SKTextAlign.Right, labelFont, labelPaint);

        double minLog = Math.Log10(20.0);
        double maxLog = Math.Log10(20000.0);
        var freqMarkers = new (double Hz, string Label)[]
        {
            (31.0, "31"),
            (62.0, "62"),
            (125.0, "125"),
            (250.0, "250"),
            (500.0, "500"),
            (1000.0, "1k"),
            (2000.0, "2k"),
            (4000.0, "4k"),
            (8000.0, "8k"),
            (16000.0, "16k"),
        };

        foreach (var (hz, label) in freqMarkers)
        {
            float fx = padLeft + (float)((Math.Log10(hz) - minLog) / (maxLog - minLog) * plotW);
            canvas.DrawLine(fx, padTop, fx, padTop + plotH, gridPaint);
            canvas.DrawText(label, fx, h - 5f * scale, SKTextAlign.Center, labelFont, labelPaint);
        }

        var accent = _currentAccentInkRgb;
        byte curveAlpha = isBypassed ? (byte)0x52 : (byte)0xFF;
        _cachedDspAreaFillPaint ??= new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        _cachedDspAreaFillPaint.Color = new SKColor(accent.R, accent.G, accent.B, isBypassed ? (byte)12 : (isLight ? (byte)32 : (byte)44));
        var areaFillPaint = _cachedDspAreaFillPaint;
        if (layerADb.Length >= 2)
        {
            using var areaBuilder = new SKPathBuilder();
            areaBuilder.MoveTo(padLeft, zeroY);
            for (int i = 0; i < layerADb.Length; i++)
            {
                float x = padLeft + (float)i / (layerADb.Length - 1) * plotW;
                areaBuilder.LineTo(x, dbToY(layerADb[i]));
            }
            areaBuilder.LineTo(padLeft + plotW, zeroY);
            areaBuilder.Close();
            using var areaPath = areaBuilder.Detach();
            canvas.DrawPath(areaPath, areaFillPaint);
        }

        _cachedDspLayerAPaint ??= new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        _cachedDspLayerAPaint.StrokeWidth = 2.2f * scale;
        _cachedDspLayerAPaint.Color = new SKColor(accent.R, accent.G, accent.B, curveAlpha);
        var layerAPaint = _cachedDspLayerAPaint;

        _cachedDspCombinedPaint ??= new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
        _cachedDspCombinedPaint.StrokeWidth = 1.8f * scale;
        _cachedDspCombinedPaint.PathEffect = _cachedDspDashEffect;
        byte combAlpha = isBypassed ? (byte)0x48 : (isLight ? (byte)0xD8 : (byte)0xCC);
        _cachedDspCombinedPaint.Color = isLight ? new SKColor(0x14, 0x14, 0x13, combAlpha) : new SKColor(0xF5, 0xF5, 0xF7, combAlpha);
        var combinedPaint = _cachedDspCombinedPaint;

        void DrawCurve(double[] dbArr, SKPaint paint)
        {
            if (dbArr.Length < 2) return;
            using var pathBuilder = new SKPathBuilder();
            for (int i = 0; i < dbArr.Length; i++)
            {
                float x = padLeft + (float)i / (dbArr.Length - 1) * plotW;
                float y = dbToY(dbArr[i]);
                if (i == 0) pathBuilder.MoveTo(x, y);
                else pathBuilder.LineTo(x, y);
            }
            using var path = pathBuilder.Detach();
            canvas.DrawPath(path, paint);
        }

        DrawCurve(layerADb, layerAPaint);
        DrawCurve(combinedDb, combinedPaint);

        double[] activeCurve = ViewModel.IsRackAutoEqVisible ? combinedDb : layerADb;
        if (activeCurve.Length >= 2)
        {
            _cachedDspNodePaint ??= new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
            _cachedDspNodePaint.Color = new SKColor(accent.R, accent.G, accent.B, curveAlpha);
            float radius = 3.0f * scale;
            foreach (var (hz, _) in freqMarkers)
            {
                double frac = Math.Clamp((Math.Log10(hz) - minLog) / (maxLog - minLog), 0.0, 1.0);
                int idx = Math.Clamp((int)Math.Round(frac * (activeCurve.Length - 1)), 0, activeCurve.Length - 1);
                float nx = padLeft + (float)(frac * plotW);
                float ny = dbToY(activeCurve[idx]);
                canvas.DrawCircle(nx, ny, radius, _cachedDspNodePaint);
            }
        }

        if (isBypassed)
        {
            labelPaint.Color = new SKColor(accent.R, accent.G, accent.B, 0xEE);
            canvas.DrawText("A/B BYPASS · 原声直通对比中", padLeft + plotW - 4f * scale, padTop + 12f * scale, SKTextAlign.Right, labelFont, labelPaint);
        }
    }

    internal async void OnContextEnrichClassicalWorkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var targets = ResolveClassicalBoundItem<ClassicalWorkViewItem>(sender)?.SelectedRecordingTracks
                ?? ViewModel.GetSelectedClassicalTracks();
            if (targets.Count > 0)
            {
                await ViewModel.EnrichClassicalTracksAsync(targets);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnContextEnrichClassicalWorkClick", ex);
        }
    }

    internal async void OnContextRenumberClassicalWorkClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var targets = ResolveClassicalBoundItem<ClassicalWorkViewItem>(sender)?.SelectedRecordingTracks
                ?? ViewModel.GetSelectedClassicalTracks();
            if (targets.Count > 0)
            {
                await ViewModel.RenumberClassicalWorkMovementsAsync(targets);
            }
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("OnContextRenumberClassicalWorkClick", ex);
        }
    }
}
