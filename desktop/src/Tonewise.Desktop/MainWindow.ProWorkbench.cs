using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Tonewise.Desktop.Models;
using Tonewise.Desktop.Motion;
using Tonewise.SyncHost.Workbench;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Tonewise.Desktop;

public sealed partial class MainWindow : Window
{
    private const double DefaultMasterIndexWidth = 252.0;
    private const double DefaultInspectorWidth = 360.0;
    private const double DefaultNowPlayingQueueWidth = 380.0;

    private void InitializeProWorkbenchChrome()
    {
        ApplyPersistedPaneWidths();
        ApplyStudioSlateBackdropIfEnabled();
        ApplyQuickplayBentoBreakpoint(RootWorkbench?.ActualWidth > 0 ? RootWorkbench.ActualWidth : 1440);
        ViewModel.ProWorkbenchStateChanged += () =>
        {
            DispatcherQueue?.TryEnqueue(() =>
            {
                ApplyPersistedPaneWidths();
                ApplyStudioSlateBackdropIfEnabled();
                ApplyTrackRowDensityVisuals();
                SyncNowPlayingTextScrimBrush();
            });
        };
        ViewModel.RefreshLeftMasterIndexVisibility();
        ViewModel.RefreshSignalPathGraph();
        ViewModel.RefreshQuickplayDashboardTelemetry();
        Closed += (_, _) => CancelPendingQuickplayInspectTimer();
    }

    private void ApplyPersistedPaneWidths()
    {
        if (MasterIndexColumn is not null)
        {
            MasterIndexColumn.Width = ViewModel.IsLeftMasterIndexVisible
                ? new GridLength(Math.Clamp(ViewModel.MasterIndexPaneWidth, 196.0, 380.0))
                : new GridLength(0);
        }
        if (InspectorSplitView is not null)
        {
            InspectorSplitView.OpenPaneLength = Math.Clamp(ViewModel.InspectorPaneWidth, 296.0, 520.0);
        }
        if (NowPlayingQueuePanel is not null)
        {
            NowPlayingQueuePanel.Width = Math.Clamp(ViewModel.NowPlayingQueueWidth, 310.0, 520.0);
        }
    }

    internal Brush? ResolveActiveThemeBrush(string brushKey)
    {
        string themeKey = _accessibilitySettings.HighContrast
            ? "HighContrast"
            : (ResolveEffectiveIsDarkTheme() ? "Default" : "Light");

        if (Application.Current?.Resources.MergedDictionaries is { } merged)
        {
            foreach (var dict in merged)
            {
                if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? dictObj)
                    && dictObj is ResourceDictionary themeDict
                    && themeDict.TryGetValue(brushKey, out object? b)
                    && b is Brush resolved)
                {
                    return resolved;
                }
            }
        }
        return Application.Current?.Resources.TryGetValue(brushKey, out object? fallback) == true
            ? fallback as Brush
            : null;
    }

    internal void ApplyStudioSlateBackdropIfEnabled()
    {
        if (RootWorkbench is null) return;
        bool isDark = ResolveEffectiveIsDarkTheme();
        if (_accessibilitySettings.HighContrast || !isDark || !ViewModel.UseStudioSlateDark)
        {
            RootWorkbench.ClearValue(Panel.BackgroundProperty);
            SyncNowPlayingHeaderBackdrop();
            return;
        }

        Brush? resolvedSlate = ResolveActiveThemeBrush("ZuneStudioSlateCanvasBrush");
        RootWorkbench.Background = resolvedSlate ?? new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x09, 0x09, 0x0B));
        SyncNowPlayingHeaderBackdrop();
    }

    private void ApplyTrackRowDensityToRoot(FrameworkElement root)
    {
        string density = ViewModel.TrackRowDensity;
        Thickness pad = density switch
        {
            "compact" => new Thickness(6, 2, 6, 2),
            "comfortable" => new Thickness(6, 10, 6, 10),
            _ => new Thickness(6, 6, 6, 6),
        };
        if (root.FindName("RowContentGrid") is Grid grid)
        {
            grid.Padding = pad;
        }
        if (root.FindName("RowCoverBorder") is Border coverBorder)
        {
            if (string.Equals(density, "compact", StringComparison.OrdinalIgnoreCase))
            {
                coverBorder.Visibility = Visibility.Collapsed;
            }
            else
            {
                coverBorder.Visibility = Visibility.Visible;
                double size = string.Equals(density, "comfortable", StringComparison.OrdinalIgnoreCase) ? 48.0 : 36.0;
                coverBorder.Width = size;
                coverBorder.Height = size;
            }
        }
    }

    private void ApplyTrackRowDensityVisuals()
    {
        if (TrackListView is null) return;
        int total = TrackListView.Items.Count;
        for (int i = 0; i < total; i++)
        {
            if (TrackListView.ContainerFromIndex(i) is ListViewItem { ContentTemplateRoot: FrameworkElement root })
            {
                ApplyTrackRowDensityToRoot(root);
            }
        }
        TrackListView.InvalidateMeasure();
    }

    // ---------------- Resizable Splitters ----------------

    private void OnMasterIndexSplitterDragDelta(object sender, double deltaX)
    {
        double next = Math.Clamp(ViewModel.MasterIndexPaneWidth + deltaX, 196.0, 380.0);
        ViewModel.MasterIndexPaneWidth = next;
        if (MasterIndexColumn is not null && ViewModel.IsLeftMasterIndexVisible)
        {
            MasterIndexColumn.Width = new GridLength(next);
        }
    }

    private void OnMasterIndexSplitterReset(object sender, EventArgs e)
    {
        ViewModel.MasterIndexPaneWidth = DefaultMasterIndexWidth;
        if (MasterIndexColumn is not null && ViewModel.IsLeftMasterIndexVisible)
        {
            MasterIndexColumn.Width = new GridLength(DefaultMasterIndexWidth);
        }
    }

    private void OnInspectorSplitterDragDelta(object sender, double deltaX)
    {
        // Right pane grows when dragging left (negative deltaX)
        double next = Math.Clamp(ViewModel.InspectorPaneWidth - deltaX, 296.0, 520.0);
        ViewModel.InspectorPaneWidth = next;
        if (InspectorSplitView is not null)
        {
            InspectorSplitView.OpenPaneLength = next;
        }
    }

    private void OnInspectorSplitterReset(object sender, EventArgs e)
    {
        ViewModel.InspectorPaneWidth = DefaultInspectorWidth;
        if (InspectorSplitView is not null)
        {
            InspectorSplitView.OpenPaneLength = DefaultInspectorWidth;
        }
    }

    private void OnNowPlayingQueueSplitterDragDelta(object sender, double deltaX)
    {
        double next = Math.Clamp(ViewModel.NowPlayingQueueWidth - deltaX, 310.0, 520.0);
        ViewModel.NowPlayingQueueWidth = next;
        if (NowPlayingQueuePanel is not null)
        {
            NowPlayingQueuePanel.Width = next;
        }
    }

    private void OnNowPlayingQueueSplitterReset(object sender, EventArgs e)
    {
        ViewModel.NowPlayingQueueWidth = DefaultNowPlayingQueueWidth;
        if (NowPlayingQueuePanel is not null)
        {
            NowPlayingQueuePanel.Width = DefaultNowPlayingQueueWidth;
        }
    }

    // ---------------- Responsive Quickplay Bento Breakpoints ----------------

    private void ApplyQuickplayBentoBreakpoint(double width)
    {
        if (QuickplaySonicStageGrid is not null && QuickplayAutoDjHeroPane is not null && QuickplayScenesCard is not null)
        {
            if (width < 1120)
            {
                QuickplaySonicStageCol1.Width = new GridLength(0);
                Grid.SetRow(QuickplayAutoDjHeroPane, 0);
                Grid.SetColumn(QuickplayAutoDjHeroPane, 0);
                Grid.SetRow(QuickplayScenesCard, 1);
                Grid.SetColumn(QuickplayScenesCard, 0);
            }
            else
            {
                QuickplaySonicStageCol1.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(QuickplayAutoDjHeroPane, 0);
                Grid.SetColumn(QuickplayAutoDjHeroPane, 0);
                Grid.SetRow(QuickplayScenesCard, 0);
                Grid.SetColumn(QuickplayScenesCard, 1);
            }
        }

        if (QuickplayBentoGrid is not null && QuickplayPinsCard is not null && QuickplayHistoryCard is not null)
        {
            if (width < 1180)
            {
                QuickplayBentoCol1.Width = new GridLength(0);
                Grid.SetRow(QuickplayPinsCard, 0);
                Grid.SetColumn(QuickplayPinsCard, 0);
                Grid.SetRow(QuickplayHistoryCard, 1);
                Grid.SetColumn(QuickplayHistoryCard, 0);
            }
            else
            {
                QuickplayBentoCol1.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(QuickplayPinsCard, 0);
                Grid.SetColumn(QuickplayPinsCard, 0);
                Grid.SetRow(QuickplayHistoryCard, 0);
                Grid.SetColumn(QuickplayHistoryCard, 1);
            }
        }

        if (QuickplayDiscoveryGrid is not null && QuickplayNewCard is not null && QuickplayRediscoveryPane is not null)
        {
            if (width < 1180)
            {
                QuickplayDiscoveryCol1.Width = new GridLength(0);
                Grid.SetRow(QuickplayNewCard, 0);
                Grid.SetColumn(QuickplayNewCard, 0);
                Grid.SetRow(QuickplayRediscoveryPane, 1);
                Grid.SetColumn(QuickplayRediscoveryPane, 0);
            }
            else
            {
                QuickplayDiscoveryCol1.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetRow(QuickplayNewCard, 0);
                Grid.SetColumn(QuickplayNewCard, 0);
                Grid.SetRow(QuickplayRediscoveryPane, 0);
                Grid.SetColumn(QuickplayRediscoveryPane, 1);
            }
        }
    }

    // ---------------- Omnibox Structured Facet Application ----------------

    private void ApplyOmniboxFacetQuery(string rawQuery)
    {
        var parsed = OmniboxQueryParser.Parse(rawQuery);
        if (!string.IsNullOrEmpty(parsed.MissingFacet))
        {
            string mode = parsed.MissingFacet switch
            {
                "cover" => "audit_missing_cover",
                "genre" => "audit_missing_genre",
                "composer" => "audit_missing_composer",
                "conductor" => "audit_missing_conductor",
                "album" => "audit_missing_album",
                "scene" => "audit_missing_scene",
                "tempo" or "bpm" => "audit_missing_tempo",
                "vocals" => "audit_missing_vocals",
                _ => "audit_missing_genre",
            };
            ViewModel.NavigateToPrimary("studio", "inbox");
            ViewModel.SetLibraryNavMode(mode);
            return;
        }

        ViewModel.NavigateToPrimary("collection", "songs");
        if (!string.IsNullOrEmpty(parsed.SceneFilter))
        {
            ViewModel.FilterScene = parsed.SceneFilter;
        }
        if (!string.IsNullOrEmpty(parsed.ComposerFilter))
        {
            ViewModel.SearchQuery = parsed.ComposerFilter;
        }
        else if (!string.IsNullOrEmpty(parsed.FreeText))
        {
            ViewModel.SearchQuery = parsed.FreeText;
        }
        else if (!string.IsNullOrEmpty(parsed.FormatFilter))
        {
            ViewModel.SearchQuery = parsed.FormatFilter;
        }
        ViewModel.Notify($"已应用 Omnibox 筛选：{rawQuery}", "info");
    }

    // ---------------- Toolbar / Pro Actions ----------------

    private void OnToggleMasterIndexClick(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleMasterIndexPane();
        ApplyPersistedPaneWidths();
    }

    private void OnCycleTrackRowDensityClick(object sender, RoutedEventArgs e)
    {
        ViewModel.CycleTrackRowDensity();
    }

    private void OnCycleTrackRowDensityShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.CycleTrackRowDensity();
    }

    private void OnColumnPresetMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string preset })
        {
            ViewModel.ApplyColumnPreset(preset);
        }
    }

    private void OnPlaySelectedAlbumBannerClick(object sender, RoutedEventArgs e) =>
        ViewModel.PlaySelectedAlbumFromStart();

    private void OnOpenQuickplayResumeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentTrack is not null)
        {
            if (!ViewModel.IsPlaying)
            {
                ViewModel.TogglePlayPauseCommand.Execute(null);
            }
            else
            {
                ViewModel.NavigateToPrimary("now_playing");
            }
        }
        else if (ViewModel.QuickplayHistory.Count > 0)
        {
            ViewModel.PlayQuickplayTile(ViewModel.QuickplayHistory[0]);
        }
    }

    private void OnRelayCardPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SessionRelayCardItem relay } fe)
        {
            ZuneMotionHelper.PulseScale(fe, 0.97f);
            if (relay.IsPopulated)
            {
                ViewModel.RestoreSessionSlot(relay.SlotIndex);
            }
            else
            {
                ViewModel.SaveCurrentToSessionSlot(relay.SlotIndex);
            }
        }
    }

    // ---------------- Keyboard Pro Triage (1-5 Rating, /, [, Y/N Inbox) ----------------

    private bool TryHandleProWorkbenchKeyDown(KeyRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement(RootWorkbench.XamlRoot);
        if (focused is TextBox or PasswordBox or AutoSuggestBox or NumberBox)
        {
            return false;
        }

        if (e.Key == VirtualKey.F11)
        {
            OnToggleTheaterFullscreen();
            return true;
        }

        if (e.Key == VirtualKey.Escape && _isTheaterFullscreen)
        {
            ExitTheaterFullscreen();
            return true;
        }

        if (e.Key == VirtualKey.Escape && ViewModel.IsSettingsViewVisible)
        {
            ViewModel.ExitSettingsOrGoBack();
            return true;
        }

        if (e.Key == (VirtualKey)191 /* '/' */)
        {
            if (GlobalSearchBox is not null)
            {
                GlobalSearchBox.Focus(FocusState.Keyboard);
                return true;
            }
        }

        if (e.Key == (VirtualKey)219 /* '[' */ && !ViewModel.IsNowPlayingViewVisible)
        {
            ViewModel.ToggleMasterIndexPane();
            ApplyPersistedPaneWidths();
            return true;
        }

        if (e.Key == VirtualKey.B && ViewModel.IsNowPlayingViewVisible && ViewModel.HasBookletPdf)
        {
            ViewModel.ToggleNowPlayingBookletStage();
            return true;
        }

        // Quick 1-5 (and 0 clear) star rating in track table
        if (ViewModel.IsTrackTableVisible && TrackListView is not null && TrackListView.SelectedItems.Count > 0)
        {
            int? rating = e.Key switch
            {
                VirtualKey.Number0 => 0,
                VirtualKey.Number1 => 1,
                VirtualKey.Number2 => 2,
                VirtualKey.Number3 => 3,
                VirtualKey.Number4 => 4,
                VirtualKey.Number5 => 5,
                _ => null,
            };
            if (rating.HasValue)
            {
                var targets = TrackListView.SelectedItems.OfType<TrackItem>().ToList();
                ViewModel.RateTracksQuick(targets, rating.Value);
                return true;
            }
        }

        // Studio Inbox keyboard diff triage (Y = approve next unapproved, N = reject next unapproved)
        if (ViewModel.IsInboxAuditDeckVisible && ViewModel.StagingProposalItems.Count > 0)
        {
            if (e.Key == VirtualKey.Y)
            {
                var next = Tonewise.Desktop.ViewModels.MainViewModel.SelectNextUnapprovedProposal(ViewModel.StagingProposalItems);
                if (next is not null)
                {
                    ViewModel.ApproveProposal(next.ProposalId, approved: true);
                    return true;
                }
            }
            if (e.Key == VirtualKey.N)
            {
                var next = Tonewise.Desktop.ViewModels.MainViewModel.SelectNextUnapprovedProposal(ViewModel.StagingProposalItems);
                if (next is not null)
                {
                    ViewModel.RejectProposal(next.ProposalId);
                    return true;
                }
            }
        }

        return false;
    }

    // ---------------- Drag-to-Outbox / Drag-to-Playlist ----------------

    private void OnTrackListDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var ids = e.Items.OfType<TrackItem>().Select(t => t.TrackUid).Where(id => !string.IsNullOrEmpty(id)).ToList();
        if (ids.Count == 0) return;
        e.Data.SetText("tonewise-tracks:" + string.Join(',', ids));
        e.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    internal void OnSyncOutboxDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            if (e.DragUIOverride is { } ui)
            {
                ui.Caption = "松开加入手机同步队列";
                ui.IsCaptionVisible = true;
            }
            e.Handled = true;
        }
    }

    internal async void OnSyncOutboxDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.Text)) return;
        try
        {
            string payload = await e.DataView.GetTextAsync();
            if (!payload.StartsWith("tonewise-tracks:", StringComparison.Ordinal)) return;
            var uids = payload["tonewise-tracks:".Length..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
            var matched = ViewModel.FilteredTracks.Where(t => uids.Contains(t.TrackUid)).ToList();
            if (matched.Count > 0)
            {
                ViewModel.AddTracksToOutboxByDrop(matched);
                e.Handled = true;
            }
        }
        catch
        {
            // Ignore malformed external drag text
        }
    }
}
