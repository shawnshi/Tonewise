using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tonewise.Audio;
using Tonewise.Desktop.Models;
using Tonewise.Desktop.Services;
using Tonewise.Interop;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Export;
using Tonewise.SyncHost.Ledger;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public void LoadMusicFolder(string musicRoot)
    {
        _allTracks = _store.LoadFromMusicRoot(musicRoot).ToList();
        ApplyLoadedLibraryState(musicRoot);
    }

    public async Task LoadMusicFolderAsync(string musicRoot, CancellationToken ct = default)
    {
        _libraryHydrationCts?.Cancel();
        _libraryHydrationCts?.Dispose();
        var hydrationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _libraryHydrationCts = hydrationCts;

        StatusMessage = $"正在索引曲库：{musicRoot}";
        BeginBusy($"正在索引曲库 {musicRoot} ...");
        try
        {
            await _store.ScanAndBuildManifestIfMissingAsync(musicRoot, forceRebuild: false, fastMode: true, ct);
            var stage1 = await Task.Run(() =>
            {
                var loaded = _store.LoadFromMusicRoot(musicRoot).ToList();
                var byUid = loaded.ToDictionary(t => t.TrackUid, StringComparer.Ordinal);
                var seeds = loaded.Select(ToQuickplaySeed).ToList();
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var (hist, newest, redisc) = QuickplayAggregator.BuildAll(seeds, nowMs, 8);

                List<QuickplayTileItem> ConvertCards(IReadOnlyList<QuickplayCardSeed> src)
                {
                    var items = new List<QuickplayTileItem>(src.Count);
                    foreach (var s in src)
                    {
                        var tracks = s.TrackUids
                            .Select(u => byUid.TryGetValue(u, out var tr) ? tr : null)
                            .Where(tr => tr is not null)
                            .Cast<TrackItem>()
                            .ToList();
                        if (tracks.Count == 0) continue;
                        items.Add(new QuickplayTileItem(s.TileId, s.Kind, s.TargetKey, s.Title, s.Subtitle, s.BadgeText, s.CoverArtPath, tracks));
                    }
                    return items;
                }

                List<QuickplayPinRecord> rawPins = [];
                string? stateDbPath = string.IsNullOrWhiteSpace(_store.ManifestDbPath)
                    ? null
                    : DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
                if (!string.IsNullOrWhiteSpace(stateDbPath) && File.Exists(stateDbPath))
                {
                    rawPins = DesktopStateStore.ListQuickplayPins(stateDbPath).ToList();
                }

                QuickplayLookupIndex<TrackItem>? stageQuickplayIndex = rawPins.Count > 0
                    ? new QuickplayLookupIndex<TrackItem>(
                        loaded,
                        t => t.TrackUid,
                        t => t.Album,
                        t => t.WorkName,
                        t => t.Genre,
                        t => t.ArtistsDisplay,
                        t => t.ComposersDisplay,
                        t => t.ConductorsDisplay,
                        t => t.AlbumDirectory,
                        t => t.RelPath,
                        t => t.AlbumArtist)
                    : null;
                var prebuiltPins = new List<QuickplayTileItem>(rawPins.Count);
                bool hasPlaylistPins = false;
                foreach (var pin in rawPins)
                {
                    if (string.Equals(pin.Kind, "playlist", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPlaylistPins = true;
                        continue;
                    }
                    var matched = OrderTracksForPin(stageQuickplayIndex!.MatchTracks(pin), pin);
                    string? cover = !string.IsNullOrWhiteSpace(pin.CoverPath) && File.Exists(pin.CoverPath)
                        ? pin.CoverPath
                        : matched.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.CoverArtPath))?.CoverArtPath;
                    prebuiltPins.Add(new QuickplayTileItem(
                        pin.PinId, pin.Kind, pin.TargetKey, pin.Title, pin.Subtitle,
                        $"{matched.Count} 首", cover, matched, IsPinned: true));
                }

                return (
                    Tracks: loaded,
                    History: ConvertCards(hist),
                    Newest: ConvertCards(newest),
                    Rediscovery: ConvertCards(redisc),
                    Pins: prebuiltPins,
                    HasPlaylistPins: hasPlaylistPins);
            }, ct);

            ct.ThrowIfCancellationRequested();
            ApplyStage1LoadedLibrary(
                musicRoot,
                stage1.Tracks,
                stage1.History,
                stage1.Newest,
                stage1.Rediscovery,
                stage1.Pins);

            _ = HydrateSecondaryLibraryStateAsync(musicRoot, stage1.Tracks, stage1.HasPlaylistPins, hydrationCts.Token);
        }
        finally
        {
            EndBusy();
        }
    }

    private static QuickplayTrackSeed ToQuickplaySeed(TrackItem t) => new(
        t.TrackUid, t.Title, t.Album, t.ArtistsDisplay, t.WorkName, t.ConductorsDisplay,
        t.Rating, t.EffectivePlayCount, t.LastPlayedTsMs, t.MtimeMs, t.Year, t.CoverArtPath,
        t.DiscNumber, t.MovementNumber, t.TrackNumber, t.RelPath, t.AlbumArtist);

    private void ApplyStage1LoadedLibrary(
        string musicRoot,
        List<TrackItem> loaded,
        IReadOnlyList<QuickplayTileItem> history,
        IReadOnlyList<QuickplayTileItem> newlyAdded,
        IReadOnlyList<QuickplayTileItem> rediscovery,
        IReadOnlyList<QuickplayTileItem> pins)
    {
        _allTracks = loaded;
        MusicRootDisplayPath = musicRoot;
        IsViewingPlaylist = false;
        SelectedPlaylist = null;
        UpdateClassicalAdaptiveState();
        RefreshInboxAuditCounts();

        ReplaceCollection(QuickplayHistory, history);
        ReplaceCollection(QuickplayNewAlbums, newlyAdded);
        ReplaceCollection(QuickplayRediscovery, rediscovery);
        HasQuickplayHistory = QuickplayHistory.Count > 0;
        ReplaceCollection(QuickplayPins, pins);
        HasQuickplayPins = QuickplayPins.Count > 0;
        HasNoQuickplayPins = !HasQuickplayPins;
        _pendingQuickplaySnapshot = new QuickplayMaterializedSnapshot(
            history,
            newlyAdded,
            rediscovery,
            pins,
            _libraryDataVersion);
        _quickplayDirty = false;

        ReloadSessionSlots();
        RestoreSavedPlaybackSession(musicRoot);
        RefreshQuickplayDashboardTelemetry();
        RefreshSettingsRackAndStorageTelemetry();

        if (PrimaryNavId is "quickplay" or "now_playing")
        {
            UpdateNavigationState();
            CurrentViewHeader = "";
            ActiveFilterPillsSummary = "";
        }
        else
        {
            NavigateToPrimary(PrimaryNavId, SecondarySubTab);
        }

        LibraryLoaded?.Invoke();
        StatusMessage = $"已加载 {_allTracks.Count:N0} 首曲目（{musicRoot}）";
    }

    private async Task HydrateSecondaryLibraryStateAsync(
        string musicRoot,
        List<TrackItem> loaded,
        bool hasPlaylistPins,
        CancellationToken ct)
    {
        try
        {
            await Task.Yield();
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

            var secondary = await Task.Run(() =>
            {
                var refs = loaded.Select(t => new LocalLibraryTrackRef(
                    t.TrackUid, t.RelPath, t.FullPath, t.Title, t.ArtistsDisplay, t.Album,
                    t.DurationMs, t.SampleRateHz, t.ComposersDisplay, t.ConductorsDisplay,
                    t.WorkName, t.MovementName, t.AlbumArtist, t.Genre)).ToList();

                var plIndex = PlaylistTrackMatcher.BuildIndex(refs);
                var playlists = PlaylistStore.ListPlaylists(musicRoot, plIndex).ToList();

                int approvedCount = 0;
                int pendingCount = 0;
                IReadOnlyList<TagDiffProposal> pendingList = [];
                var diffStore = _store.GetStagingDiffStore();
                if (diffStore is not null)
                {
                    (approvedCount, pendingCount) = diffStore.GetPendingProposalCounts();
                    pendingList = diffStore.GetPendingProposals(limit: 300);
                }

                string? autoEqPath = null;
                string? endpointName = SelectedEndpoint?.FriendlyName;
                if (!string.IsNullOrWhiteSpace(endpointName)
                    && !_deviceDspProfiles.ContainsKey(GetCurrentDspProfileKey())
                    && !_usingExternalEqFile)
                {
                    autoEqPath = _engine.TryAutoLoadDeviceDspProfile(musicRoot, endpointName);
                }

                return (playlists, plIndex, approvedCount, pendingCount, pendingList, autoEqPath);
            }, ct);

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            if (!string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase)) return;

            string? prevPath = SelectedPlaylist?.FilePath;
            ReplaceCollection(Playlists, secondary.playlists);
            PlaylistsCountBadge = $"共 {Playlists.Count} 个歌单";
            if (!string.IsNullOrWhiteSpace(prevPath))
            {
                SelectedPlaylist = Playlists.FirstOrDefault(p =>
                    string.Equals(p.FilePath, prevPath, StringComparison.OrdinalIgnoreCase));
            }
            if (PrimaryNavId == "collection" && SecondarySubTab == "playlists")
            {
                var target = SelectedPlaylist ?? Playlists.FirstOrDefault();
                if (target is not null)
                {
                    LoadPlaylistTracksIntoView(target);
                }
            }
            BumpLibraryDataVersion();
            _cachedPlaylistLibraryIndex = secondary.plIndex;
            _cachedPlaylistLibraryIndexVersion = _libraryDataVersion;
            if (hasPlaylistPins || PrimaryNavId == "quickplay")
            {
                ScheduleQuickplayBackgroundMaterialize(immediate: true);
            }

            ApplyStagingSnapshot(secondary.approvedCount, secondary.pendingCount, secondary.pendingList);

            if (FilteredTracks.Count == 0 && _allTracks.Count > 0 && PrimaryNavId is "quickplay" or "now_playing")
            {
                ApplyFiveDimFilter();
                CurrentViewHeader = "";
                ActiveFilterPillsSummary = "";
            }

            if (secondary.autoEqPath is not null)
            {
                _eqProfile = _engine.ActiveProfile;
                _usingExternalEqFile = true;
                _activeEqFilePath = secondary.autoEqPath;
                ActiveEqSummary = $"Auto EQ: {Path.GetFileName(secondary.autoEqPath)}";
            }

            await Task.Delay(350, ct);
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

            SaveUserSettings();
            var oldHost = Interlocked.Exchange(ref _syncHost, null);
            bool wasHostRunning = oldHost is { IsRunning: true };
            StopPairingCodeRefreshTimer();
            _syncStore = new SyncOutboxAndPairingStore(musicRoot);
            ApplySyncPolicyToStore();
            if (oldHost is not null)
            {
                _ = RestartOrDisposeSyncHostAsync(oldHost, musicRoot, _syncStore, restart: wasHostRunning);
            }
            else if (_uiContext is not null && !_lanSyncManuallyStopped)
            {
                _ = EnsureLanSyncHostRunningAsync(silent: true);
            }
            if (_uiContext is not null)
            {
                EnsureUsbCoordinatorStarted();
            }
            RefreshLanSyncUiState();
            RestartLibraryFileWatcher(musicRoot);
            RefreshLastFmAuthStatus();

            if (_uiContext is not null && _autoSyncedLastFmRoots.Add(musicRoot))
            {
                string tonewiseDir = Path.Combine(musicRoot, ".tonewise");
                var lfmCfg = LastFmAccountConfig.Load(tonewiseDir);
                if (lfmCfg is not null
                    && !string.IsNullOrWhiteSpace(lfmCfg.ApiKey)
                    && !string.IsNullOrWhiteSpace(lfmCfg.Username))
                {
                    _ = AutoSyncLastFmOnLibraryLoadAsync();
                }
            }

            if (EnableAutoWatchLibrary && _uiContext is not null && !ct.IsCancellationRequested)
            {
                bool needsSync = await Task.Run(() => _store.HasPendingDiskChanges(musicRoot), ct);
                if (needsSync
                    && !ct.IsCancellationRequested
                    && Volatile.Read(ref _disposed) == 0
                    && Volatile.Read(ref _curationWriteInProgress) == 0
                    && string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase))
                {
                    var syncedTracks = await Task.Run(() =>
                    {
                        _store.ScanAndBuildManifestIfMissing(musicRoot, forceRebuild: true, fastMode: true);
                        return _store.LoadFromMusicRoot(musicRoot).ToList();
                    }, ct);
                    if (!ct.IsCancellationRequested
                        && Volatile.Read(ref _disposed) == 0
                        && string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        _allTracks = syncedTracks;
                        UpdateClassicalAdaptiveState();
                        RefreshInboxAuditCounts();
                        TriggerFilterRefresh();
                        RefreshPlaylists();
                        StatusMessage = $"启动增量巡检已同步曲库变化（当前共 {_allTracks.Count:N0} 首）。";
                    }
                }
            }
            if (_uiContext is not null && !ct.IsCancellationRequested)
            {
                _ = BackfillMissingReplayGainInBackgroundAsync(musicRoot, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled due to folder switch or shutdown
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("MainViewModel.HydrateSecondaryLibraryStateAsync", ex);
        }
    }

    private async Task BackfillMissingReplayGainInBackgroundAsync(string musicRoot, CancellationToken ct)
    {
        try
        {
            // Snapshot mutable UI collections on the calling UI thread before ConfigureAwait(false) hops to ThreadPool.
            string? manifestPath = _store.ManifestDbPath;
            if (string.IsNullOrWhiteSpace(manifestPath) || !string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase))
                return;

            var queuePriorityUids = PlaybackQueue.Select(t => t.TrackUid).ToHashSet(StringComparer.Ordinal);
            var candidates = _allTracks
                .Where(t => !t.ReplayGainTrackDb.HasValue
                            && !t.ReplayGainAlbumDb.HasValue
                            && !string.IsNullOrWhiteSpace(t.FullPath)
                            && !CueSheetParser.TryParseVirtualPath(t.FullPath, out _)
                            && !IsDsdAudioPath(t.FullPath))
                .OrderByDescending(t => queuePriorityUids.Contains(t.TrackUid))
                .ToList();
            if (candidates.Count == 0) return;

            await Task.Delay(900, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;
            if (!string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase)) return;

            string? stateDbPath = DesktopStateStore.ResolveStateDbPath(manifestPath);

            // Phase 1: Zero-decode harvest from existing 5D acoustic_features_cache
            var remaining = new List<TrackItem>(candidates.Count);
            if (!string.IsNullOrWhiteSpace(stateDbPath) && File.Exists(stateDbPath))
            {
                var allUids = candidates.Select(c => c.TrackUid).Distinct(StringComparer.Ordinal).ToList();
                var cachedMap = await Task.Run(
                    () => DesktopStateStore.LoadAcousticFeatureCache(stateDbPath, allUids, Acoustic5DInferenceService.Fast5DAnalysisVersion),
                    ct).ConfigureAwait(false);

                var cacheHarvest = new List<(string TrackUid, double RgDb, double? Peak)>();
                foreach (var tr in candidates)
                {
                    if (cachedMap.TryGetValue(tr.TrackUid, out var entry)
                        && (tr.MtimeMs <= 0 || entry.FileMtimeMs <= 0 || Math.Abs(entry.FileMtimeMs - tr.MtimeMs) <= 2000))
                    {
                        try
                        {
                            var dto = JsonSerializer.Deserialize<NativeAudioAnalysisDto>(entry.PayloadJson);
                            if (dto?.ReplayGainTrackDb is { } rg && float.IsFinite(rg))
                            {
                                double? pk = float.IsFinite(dto.PeakLinear) && dto.PeakLinear > 1e-6f ? dto.PeakLinear : null;
                                cacheHarvest.Add((tr.TrackUid, rg, pk));
                                continue;
                            }
                        }
                        catch { }
                    }
                    remaining.Add(tr);
                }

                if (cacheHarvest.Count > 0 && !ct.IsCancellationRequested && Volatile.Read(ref _curationWriteInProgress) == 0)
                {
                    int persisted = await Task.Run(() => _store.BackfillReplayGainBatch(cacheHarvest, manifestPath), ct).ConfigureAwait(false);
                    if (persisted >= 0)
                    {
                        var capturedHarvest = cacheHarvest;
                        PostToUi(() =>
                        {
                            if (Volatile.Read(ref _disposed) == 0
                                && string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase))
                            {
                                ApplyMeasuredReplayGainInMemory(capturedHarvest);
                            }
                        });
                    }
                }
            }
            else
            {
                remaining.AddRange(candidates);
            }

            // Phase 2: Gentle chunked multi-core BS.1770 fast measurement for remaining untagged tracks
            const int chunkSize = 16;
            for (int offset = 0; offset < remaining.Count; offset += chunkSize)
            {
                ct.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) != 0 || !string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase))
                    return;

                while (Volatile.Read(ref _curationWriteInProgress) != 0)
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }

                var chunk = remaining
                    .Skip(offset)
                    .Take(chunkSize)
                    .Where(t => LongPathHelper.FileExists(t.FullPath))
                    .ToList();
                if (chunk.Count == 0) continue;

                var ioPaths = chunk.Select(t => LongPathHelper.ToExtendedIfLong(t.FullPath)).ToList();
                var batchRes = await Task.Run(() => TonewiseCoreClient.AnalyzeAudio5DBatch(ioPaths), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;

                var byPath = new Dictionary<string, Batch5DAnalysisItemDto>(batchRes.Count, StringComparer.Ordinal);
                foreach (var item in batchRes)
                {
                    byPath[item.Path] = item;
                }

                var rgBatch = new List<(string TrackUid, double RgDb, double? Peak)>(chunk.Count);
                var cacheBatch = new List<DesktopStateStore.CachedAcousticFeatureEntry>(chunk.Count);
                for (int i = 0; i < chunk.Count; i++)
                {
                    var tr = chunk[i];
                    if (byPath.TryGetValue(ioPaths[i], out var item) && item.Analysis is { } dto)
                    {
                        if (dto.ReplayGainTrackDb is { } rg && float.IsFinite(rg))
                        {
                            double? pk = float.IsFinite(dto.PeakLinear) && dto.PeakLinear > 1e-6f ? dto.PeakLinear : null;
                            rgBatch.Add((tr.TrackUid, rg, pk));
                        }
                        if (!string.IsNullOrWhiteSpace(stateDbPath))
                        {
                            cacheBatch.Add(new DesktopStateStore.CachedAcousticFeatureEntry(
                                tr.TrackUid,
                                tr.MtimeMs,
                                Acoustic5DInferenceService.Fast5DAnalysisVersion,
                                JsonSerializer.Serialize(dto),
                                item.LyricsHint));
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(stateDbPath) && cacheBatch.Count > 0)
                {
                    await Task.Run(() => DesktopStateStore.UpsertAcousticFeatureCacheBatch(stateDbPath, cacheBatch), ct).ConfigureAwait(false);
                }
                if (rgBatch.Count > 0)
                {
                    while (Volatile.Read(ref _curationWriteInProgress) != 0)
                    {
                        await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                    int persisted = await Task.Run(() => _store.BackfillReplayGainBatch(rgBatch, manifestPath), ct).ConfigureAwait(false);
                    if (persisted >= 0)
                    {
                        var capturedBatch = rgBatch;
                        PostToUi(() =>
                        {
                            if (Volatile.Read(ref _disposed) == 0
                                && string.Equals(_store.MusicRoot, musicRoot, StringComparison.OrdinalIgnoreCase))
                            {
                                ApplyMeasuredReplayGainInMemory(capturedBatch);
                            }
                        });
                    }
                }

                await Task.Delay(120, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.WriteCrashLog("MainViewModel.BackfillMissingReplayGainInBackgroundAsync", ex);
        }
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        if (target is BulkObservableCollection<T> bulk)
        {
            bulk.ReplaceAll(items);
            return;
        }
        target.Clear();
        foreach (var item in items)
        {
            target.Add(item);
        }
    }

    public IReadOnlyList<TrackItem> SearchTracksQuick(string query, int maxResults = 8)
    {
        if (string.IsNullOrWhiteSpace(query) || maxResults <= 0) return [];
        string trimmed = query.Trim();
        var results = new List<TrackItem>(Math.Min(maxResults, 16));
        foreach (var track in _allTracks)
        {
            if (results.Count >= maxResults) break;
            bool hit = (track.Title?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false)
                || (track.ArtistsDisplay?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false)
                || (track.Album?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false)
                || (track.WorkName?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false)
                || (track.ComposersDisplay?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ?? false);
            if (hit) results.Add(track);
        }
        return results;
    }

    private void ApplyLoadedLibraryState(string musicRoot)
    {
        MusicRootDisplayPath = musicRoot;
        IsViewingPlaylist = false;
        SelectedPlaylist = null;
        UpdateClassicalAdaptiveState();
        RefreshInboxAuditCounts();
        ApplyFiveDimFilter();
        RefreshStagingProposals();
        ReloadSessionSlots();
        BumpLibraryDataVersion();
        RefreshPlaylists();
        RefreshQuickplayCollections();
        NavigateToPrimary(PrimaryNavId, SecondarySubTab, recordHistory: false, forceReload: true);

        if (!string.IsNullOrWhiteSpace(SelectedEndpoint?.FriendlyName))
        {
            string key = GetCurrentDspProfileKey();
            if (!_deviceDspProfiles.ContainsKey(key) && !_usingExternalEqFile)
            {
                string? autoEq = _engine.TryAutoLoadDeviceDspProfile(musicRoot, SelectedEndpoint.FriendlyName);
                if (autoEq is not null)
                {
                    _eqProfile = _engine.ActiveProfile;
                    _usingExternalEqFile = true;
                    _activeEqFilePath = autoEq;
                    ActiveEqSummary = $"Auto EQ: {Path.GetFileName(autoEq)}";
                }
            }
        }

        SaveUserSettings();
        var oldHost = Interlocked.Exchange(ref _syncHost, null);
        bool wasHostRunning = oldHost is { IsRunning: true };
        StopPairingCodeRefreshTimer();
        _syncStore = new SyncOutboxAndPairingStore(musicRoot);
        ApplySyncPolicyToStore();
        if (oldHost is not null)
        {
            _ = RestartOrDisposeSyncHostAsync(oldHost, musicRoot, _syncStore, restart: wasHostRunning);
        }
        else if (_uiContext is not null && !_lanSyncManuallyStopped)
        {
            _ = EnsureLanSyncHostRunningAsync(silent: true);
        }
        if (_uiContext is not null)
        {
            EnsureUsbCoordinatorStarted();
        }
        RefreshLanSyncUiState();
        StatusMessage = $"已加载 {_allTracks.Count:N0} 首曲目（{musicRoot}）";
        RestartLibraryFileWatcher(musicRoot);
        RestoreSavedPlaybackSession(musicRoot);
        RefreshLastFmAuthStatus();

        if (_uiContext is not null && _autoSyncedLastFmRoots.Add(musicRoot))
        {
            string tonewiseDir = Path.Combine(musicRoot, ".tonewise");
            var lfmCfg = LastFmAccountConfig.Load(tonewiseDir);
            if (lfmCfg is not null
                && !string.IsNullOrWhiteSpace(lfmCfg.ApiKey)
                && !string.IsNullOrWhiteSpace(lfmCfg.Username))
            {
                _ = AutoSyncLastFmOnLibraryLoadAsync();
            }
        }
    }

    private void TriggerFilterRefresh()
    {
        if (!_suppressFilterRefresh)
        {
            if (IsClassicalComposerViewVisible)
            {
                ApplyClassicalComposerFilter();
                CurrentViewHeader = ShowClassicalEnsembles
                    ? $"古典乐团 / 独奏 ({ClassicalComposers.Count} 组)"
                    : $"古典馆藏 ({ClassicalComposers.Count} 位作曲家)";
            }
            else if (IsEntityBrowserVisible)
            {
                RebuildEntityGroups();
            }
            else if (IsViewingPlaylist && SelectedPlaylist is not null && PrimaryNavId == "collection" && SecondarySubTab == "playlists")
            {
                LoadPlaylistTracksIntoView(SelectedPlaylist);
            }
            else
            {
                ApplyFiveDimFilter();
            }
        }
    }

    private void RunBatchFilterUpdate(Action update)
    {
        _suppressFilterRefresh = true;
        try
        {
            update();
        }
        finally
        {
            _suppressFilterRefresh = false;
        }
        UpdateFilterChipLabels();
        ApplyFiveDimFilter();
    }

    public IReadOnlyList<string> SelectedGenres => _selectedGenres;

    public IReadOnlyList<GenreFacetItem> GetAvailableGenreFacets() =>
        GenreFacetHelper.BuildFacets(_allTracks.Select(t => t.Genre));

    public bool IsGenreSelected(string? genre) =>
        !string.IsNullOrWhiteSpace(genre)
        && _selectedGenres.Any(g => string.Equals(g, genre.Trim(), StringComparison.OrdinalIgnoreCase));

    public void ToggleGenreFilter(string genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return;
        string clean = genre.Trim();
        int idx = _selectedGenres.FindIndex(g => string.Equals(g, clean, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _selectedGenres.RemoveAt(idx);
        }
        else
        {
            _selectedGenres.Add(clean);
        }
        UpdateFilterChipLabels();
        TriggerFilterRefresh();
    }

    public void SelectSingleGenreFilter(string genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return;
        string clean = genre.Trim();
        _selectedGenres.Clear();
        _selectedGenres.Add(clean);
        UpdateFilterChipLabels();
        TriggerFilterRefresh();
    }

    public void ClearGenreFilters()
    {
        if (_selectedGenres.Count == 0) return;
        _selectedGenres.Clear();
        UpdateFilterChipLabels();
        TriggerFilterRefresh();
    }

    public string CurrentVocalsOptionTag => ExcludeVocal ? "exclude_vocal" : FilterVocals;

    public void SetVocalsFilterOption(string? optionTag)
    {
        RunBatchFilterUpdate(() =>
        {
            switch (optionTag?.Trim().ToLowerInvariant())
            {
                case "exclude_vocal":
                    ExcludeVocal = true;
                    FilterVocals = "all";
                    break;
                case "instrumental":
                    ExcludeVocal = false;
                    FilterVocals = "instrumental";
                    break;
                case "vocal":
                    ExcludeVocal = false;
                    FilterVocals = "vocal";
                    break;
                case "unknown":
                    ExcludeVocal = false;
                    FilterVocals = "unknown";
                    break;
                default:
                    ExcludeVocal = false;
                    FilterVocals = "all";
                    break;
            }
        });
    }

    private void UpdateFilterChipLabels()
    {
        GenreFilterChipLabel = GenreFacetHelper.FormatGenreChipLabel(_selectedGenres);
        IsGenreFilterActive = _selectedGenres.Count > 0;

        SceneFilterChipLabel = FilterScene switch
        {
            "focus" => "场景: 专注",
            "coding" => "场景: 编程",
            "relax" => "场景: 放松",
            "energy" => "场景: 活力",
            "pop" => "场景: 流行",
            _ => "场景",
        };
        IsSceneFilterActive = !string.Equals(FilterScene, "all", StringComparison.OrdinalIgnoreCase);

        EnergyFilterChipLabel = FilterEnergy switch
        {
            "low" => "能量: 低",
            "medium" => "能量: 中",
            "high" => "能量: 高",
            _ => "能量",
        };
        IsEnergyFilterActive = !string.Equals(FilterEnergy, "all", StringComparison.OrdinalIgnoreCase);

        VocalsFilterChipLabel = ExcludeVocal
            ? "人声: 排除人声"
            : FilterVocals switch
            {
                "instrumental" => "人声: 纯器乐",
                "vocal" => "人声: 含人声",
                "unknown" => "人声: 未知",
                _ => "人声",
            };
        IsVocalsFilterActive = ExcludeVocal || !string.Equals(FilterVocals, "all", StringComparison.OrdinalIgnoreCase);

        TempoFilterChipLabel = string.Equals(FilterTempoBucket, "all", StringComparison.OrdinalIgnoreCase)
            ? "节奏"
            : $"节奏: {FilterTempoBucket}";
        IsTempoFilterActive = !string.Equals(FilterTempoBucket, "all", StringComparison.OrdinalIgnoreCase);

        MoodFilterChipLabel = FiveDimQueryBuilder.NormalizeMoodClusterId(FilterMoodCluster) switch
        {
            "calm_relaxed" => "情绪: 静谧松弛",
            "warm_romantic" => "情绪: 温暖浪漫",
            "deep_introspective" => "情绪: 深沉内省",
            "bright_joyful" => "情绪: 明快愉悦",
            "high_tension" => "情绪: 高张力振奋",
            _ => "情绪",
        };
        IsMoodFilterActive = !string.Equals(FilterMoodCluster, "all", StringComparison.OrdinalIgnoreCase);

        ArcFilterChipLabel = SelectedEnergyArc switch
        {
            "energy_asc" => "曲线: 能量渐强",
            "energy_desc_sleep" => "曲线: 助眠渐弱",
            "rediscovery_90d" => "曲线: 90天未听",
            "work_shuffle" => "曲线: 作品随机",
            _ => "曲线",
        };
        IsArcFilterActive = !string.Equals(SelectedEnergyArc, "flat", StringComparison.OrdinalIgnoreCase);

        TempoPassthroughChipLabel = ScenesTempoNullPassthrough ? "空Tempo: 透传" : "空Tempo: 严格";

        HasAnyActiveStripFilter =
            IsGenreFilterActive
            || IsSceneFilterActive
            || IsEnergyFilterActive
            || IsVocalsFilterActive
            || IsTempoFilterActive
            || IsMoodFilterActive
            || IsArcFilterActive
            || !ScenesTempoNullPassthrough;
    }

    [RelayCommand]
    public void ResetAllFilters()
    {
        RunBatchFilterUpdate(() =>
        {
            LibraryNavMode = "all";
            _selectedGenres.Clear();
            FilterScene = "all";
            FilterEnergy = "all";
            FilterVocals = "all";
            ExcludeVocal = false;
            FilterTempoBucket = "all";
            FilterMoodCluster = "all";
            SelectedEnergyArc = "flat";
            ScenesTempoNullPassthrough = true;
            SearchQuery = "";
            SearchBoxText = "";
        });
    }

    public void SetLibraryNavMode(string mode)
    {
        RunBatchFilterUpdate(() =>
        {
            LibraryNavMode = string.IsNullOrWhiteSpace(mode) ? "all" : mode;
        });
    }

    public void FilterByCreditEntity(string entityValue)
    {
        if (string.IsNullOrWhiteSpace(entityValue)) return;
        _suppressFilterRefresh = true;
        try
        {
            LibraryNavMode = "all";
            SearchQuery = entityValue.Trim();
            SearchBoxText = SearchQuery;
        }
        finally
        {
            _suppressFilterRefresh = false;
        }
        NavigateToPrimary("collection", "tracks");
    }

    public static bool ContainsCjk(string? text) => SearchQueryDslParser.ContainsCjk(text);

    private (long DataVersion, FiveDimTrackEntry<TrackItem>[] Entries)? _cachedFiveDimIndex;
    private long _searchSuggestionGen;

    private static string ResolveTrackAlbumScope(TrackItem t) =>
        WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.ConductorsDisplay, t.AlbumArtist);

    private static (string? WorkName, int? MovementNumber) ResolveTrackWorkAndMovement(TrackItem t) =>
        WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement(
            t.Title, t.WorkName, t.MovementName, t.MovementNumber, t.Genre, t.ComposersDisplay, t.ConductorsDisplay);

    private FiveDimTrackEntry<TrackItem>[] GetOrBuildFiveDimIndex()
    {
        if (_cachedFiveDimIndex is { } cached && cached.DataVersion == _libraryDataVersion)
        {
            return cached.Entries;
        }
        var built = FiveDimBitmaskEvaluator.BuildIndex(
            _allTracks,
            t => t.TrackUid,
            t => t.WorkName,
            t => t.Album,
            t => t.ConductorsDisplay,
            t => t.DjScene,
            t => t.DjVocals,
            t => t.DjEnergy,
            t => t.TempoBucket,
            t => t.Moods,
            t => t.Genre,
            t => t.DiscNumber,
            t => t.MovementNumber,
            t => t.TrackNumber,
            t => t.LastPlayedTsMs,
            getAlbumArtist: t => t.AlbumArtist,
            getTitle: t => t.Title,
            getMovementName: t => t.MovementName,
            getComposersDisplay: t => t.ComposersDisplay);
        _cachedFiveDimIndex = (_libraryDataVersion, built);
        return built;
    }

    public void UpdateSearchSuggestions(string? rawInput)
    {
        string input = (rawInput ?? "").Trim();
        long gen = Interlocked.Increment(ref _searchSuggestionGen);

        if (string.IsNullOrEmpty(input))
        {
            SearchSuggestions.ReplaceAll(
                SearchQueryDslParser.Presets.Take(6).Select(p => $"{p.Token} · {p.Description}"));
            return;
        }

        var presetHits = new List<string>(10);
        foreach (var (token, desc) in SearchQueryDslParser.Presets)
        {
            if (token.Contains(input, StringComparison.OrdinalIgnoreCase) ||
                desc.Contains(input, StringComparison.OrdinalIgnoreCase))
            {
                presetHits.Add($"{token} · {desc}");
                if (presetHits.Count >= 10)
                {
                    SearchSuggestions.ReplaceAll(presetHits);
                    return;
                }
            }
        }

        var allSnapshot = _allTracks.ToArray();
        var byUidSnapshot = GetTrackByUidMap();
        string? manifestPath = _store.ManifestDbPath;
        bool tryFts = !ContainsCjk(input) && input.Length >= 2 && !string.IsNullOrWhiteSpace(manifestPath);

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _searchSuggestionGen) != gen) return;
            var results = new List<string>(presetHits);
            var seen = new HashSet<string>(results, StringComparer.OrdinalIgnoreCase);

            void TryAdd(string label)
            {
                if (results.Count < 10 && seen.Add(label)) results.Add(label);
            }

            void CollectFromTrack(TrackItem t)
            {
                if (!string.IsNullOrWhiteSpace(t.WorkName) && t.WorkName.Contains(input, StringComparison.OrdinalIgnoreCase))
                    TryAdd($"Work: {t.WorkName}");
                if (!string.IsNullOrWhiteSpace(t.ComposersDisplay) && t.ComposersDisplay.Contains(input, StringComparison.OrdinalIgnoreCase))
                    TryAdd($"Composer: {t.ComposersDisplay.Split(',')[0].Trim()}");
                if (!string.IsNullOrWhiteSpace(t.ArtistsDisplay) && t.ArtistsDisplay.Contains(input, StringComparison.OrdinalIgnoreCase))
                    TryAdd($"Artist: {t.ArtistsDisplay}");
                if (!string.IsNullOrWhiteSpace(t.Album) && t.Album.Contains(input, StringComparison.OrdinalIgnoreCase))
                    TryAdd($"Album: {t.Album}");
                if (t.Title.Contains(input, StringComparison.OrdinalIgnoreCase))
                    TryAdd($"Track: {t.Title}");
            }

            if (tryFts)
            {
                var ftsUids = LibraryStore.SearchTrackUidsFts5(manifestPath!, input, limit: 200);
                if (Volatile.Read(ref _searchSuggestionGen) != gen) return;
                if (ftsUids is { Count: > 0 })
                {
                    foreach (string uid in ftsUids)
                    {
                        if (results.Count >= 10) break;
                        if (byUidSnapshot.TryGetValue(uid, out var matched)) CollectFromTrack(matched);
                    }
                }
            }

            if (results.Count < 10)
            {
                for (int i = 0; i < allSnapshot.Length && results.Count < 10; i++)
                {
                    if ((i & 511) == 0 && Volatile.Read(ref _searchSuggestionGen) != gen) return;
                    CollectFromTrack(allSnapshot[i]);
                }
            }

            if (Volatile.Read(ref _searchSuggestionGen) != gen) return;
            PostToUi(() =>
            {
                if (Volatile.Read(ref _searchSuggestionGen) != gen) return;
                SearchSuggestions.ReplaceAll(results);
            });
        });
    }

    public void ApplySearchSuggestionOrQuery(string? rawQuery, bool syncSearchBoxText = true)
    {
        string raw = rawQuery ?? "";
        if (syncSearchBoxText)
        {
            SearchBoxText = raw;
        }
        else
        {
            // Keep backing field in sync during live typing without triggering OneWay PropertyChanged push back into IME TextBox.
            SetSearchBoxTextSilent(raw);
        }
        var parsed = SearchQueryDslParser.Parse(raw);

        void CommitSearchNavTarget()
        {
            if (PrimaryNavId != "collection" || SecondarySubTab is not "scenes" and not "tracks")
            {
                PrimaryNavId = "collection";
                SecondarySubTab = "scenes";
                ScenesMode = "studio";
                RecordCurrentNavSubTab();
                UpdateNavigationState();
                NavigationSettled?.Invoke(PrimaryNavId, SecondarySubTab);
            }
            else if (SecondarySubTab == "scenes" && ScenesMode != "studio")
            {
                ScenesMode = "studio";
                UpdateNavigationState();
                NavigationSettled?.Invoke(PrimaryNavId, SecondarySubTab);
            }
        }

        switch (parsed.Kind)
        {
            case "scene":
                CommitSearchNavTarget();
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    FilterScene = parsed.Value;
                    SearchQuery = "";
                });
                break;

            case "vocals":
                CommitSearchNavTarget();
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    FilterVocals = parsed.Value;
                    ExcludeVocal = parsed.Value == "instrumental";
                    SearchQuery = "";
                });
                break;

            case "energy":
                CommitSearchNavTarget();
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    FilterEnergy = parsed.Value;
                    SearchQuery = "";
                });
                break;

            case "nav":
                SearchQuery = "";
                NavigateToPrimary(parsed.Value, parsed.SubTab);
                break;

            default:
                if (!string.IsNullOrWhiteSpace(parsed.Value)
                    && PrimaryNavId is "quickplay" or "now_playing" or "settings")
                {
                    PrimaryNavId = "collection";
                    SecondarySubTab = "tracks";
                    RecordCurrentNavSubTab();
                    UpdateNavigationState();
                    NavigationSettled?.Invoke(PrimaryNavId, SecondarySubTab);
                }
                SearchQuery = parsed.Value;
                break;
        }
    }

    public void NavigateBreadcrumbAt(int index)
    {
        if (index <= 0)
        {
            NavigateToPrimary(PrimaryNavId);
            return;
        }
        NavigateToPrimary(PrimaryNavId, SecondarySubTab);
    }

    [RelayCommand]
    public void ToggleSidebar() => IsSidebarExpanded = !IsSidebarExpanded;

    private readonly List<(string NavId, string SubTab, string? EntityKey)> _navBackStack = [];
    private readonly Dictionary<string, string> _lastSubTabByPrimary = new(StringComparer.OrdinalIgnoreCase);
    private long _libraryDataVersion;
    private string _lastCollectionDataKey = "";
    private string _cachedCollectionHeader = "";
    private string _cachedCollectionPills = "";
    private bool _quickplayDirty = true;
    private bool _hasCompletedInitialNavigation;
    private CancellationTokenSource? _quickplayBgCts;
    private QuickplayMaterializedSnapshot? _pendingQuickplaySnapshot;
    private QuickplayLookupIndex<TrackItem>? _cachedQuickplayIndex;
    private long _cachedQuickplayIndexVersion = -1;
    private readonly object _quickplayIndexLock = new();
    private readonly ConcurrentDictionary<string, (DateTime WriteUtc, IReadOnlyList<string> Uids)> _playlistPinUidsCache =
        new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, TrackItem>? _cachedTracksByUid;
    private long _cachedTracksByUidVersion = -1;
    private Dictionary<string, List<TrackItem>>? _cachedWorkNameIndex;
    private long _cachedWorkNameIndexVersion = -1;
    private readonly Dictionary<string, List<EntityGroupItem>> _entityGroupsCache = new(StringComparer.Ordinal);
    private long _entityGroupsCacheVersion = -1;
    private readonly object _inspectDebounceLock = new();
    private System.Threading.Timer? _inspectDebounceTimer;
    private CancellationTokenSource? _waveformLoadCts;

    private IReadOnlyDictionary<string, TrackItem> GetTrackByUidMap()
    {
        if (_cachedTracksByUid is not null && _cachedTracksByUidVersion == _libraryDataVersion)
        {
            return _cachedTracksByUid;
        }
        var map = new Dictionary<string, TrackItem>(_allTracks.Count, StringComparer.Ordinal);
        foreach (var t in _allTracks)
        {
            map[t.TrackUid] = t;
        }
        _cachedTracksByUid = map;
        _cachedTracksByUidVersion = _libraryDataVersion;
        return map;
    }

    private IReadOnlyDictionary<string, List<TrackItem>> GetWorkNameIndex()
    {
        if (_cachedWorkNameIndex is not null && _cachedWorkNameIndexVersion == _libraryDataVersion)
        {
            return _cachedWorkNameIndex;
        }
        var map = new Dictionary<string, List<TrackItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _allTracks)
        {
            if (string.IsNullOrWhiteSpace(t.WorkName)) continue;
            string key = t.WorkName.Trim();
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            list.Add(t);
        }
        _cachedWorkNameIndex = map;
        _cachedWorkNameIndexVersion = _libraryDataVersion;
        return map;
    }

    public long LastQuickplaySwitchMicroseconds { get; private set; }

    public event Action<string, string>? NavigationSettled;

    public void MarkQuickplayDirty()
    {
        _quickplayDirty = true;
        ScheduleQuickplayBackgroundMaterialize(immediate: false);
    }

    private void BumpLibraryDataVersion(bool structuralChange = true)
    {
        if (structuralChange)
        {
            _libraryDataVersion++;
        }
        _quickplayDirty = true;
        ScheduleQuickplayBackgroundMaterialize(immediate: false);
    }

    private void RecordCurrentNavSubTab()
    {
        if (!string.IsNullOrEmpty(PrimaryNavId) && !string.IsNullOrEmpty(SecondarySubTab))
        {
            _lastSubTabByPrimary[PrimaryNavId] = SecondarySubTab;
        }
    }

    private string BuildActiveCollectionDataKey() => string.Join("|",
        _libraryDataVersion,
        PrimaryNavId,
        SecondarySubTab,
        SearchQuery.Trim(),
        ShowAllPerformers,
        ShowClassicalEnsembles,
        AlbumSortMode,
        ScenesMode,
        SelectedPlaylist?.FilePath ?? "",
        LibraryNavMode,
        string.Join(",", _selectedGenres),
        FilterScene,
        FilterVocals,
        ExcludeVocal,
        FilterEnergy,
        FilterTempoBucket,
        FilterMoodCluster,
        SelectedEnergyArc,
        ScenesTempoNullPassthrough,
        TrackSortColumn,
        TrackSortAscending);

    [RelayCommand]
    public void ToggleInspector() => IsInspectorOpen = !IsInspectorOpen;

    public void NavigateToPrimary(string navId, string? subTab = null) =>
        NavigateToPrimary(navId, subTab, recordHistory: true, forceReload: false);

    private void NavigateToPrimary(string navId, string? subTab, bool recordHistory, bool forceReload = false)
    {
        string rawNav = (navId ?? "collection").Trim().ToLowerInvariant();
        string rawSub = (subTab ?? "").Trim().ToLowerInvariant();

        string normalized;
        string targetSubTab = rawSub;
        switch (rawNav)
        {
            case "quickplay":
            case "collection":
            case "studio":
            case "now_playing":
            case "settings":
                normalized = rawNav;
                break;
            case "library":
                normalized = "collection";
                if (string.IsNullOrEmpty(targetSubTab)) targetSubTab = "tracks";
                break;
            case "artists":
                normalized = "collection";
                if (rawSub == "all_performers") ShowAllPerformers = true;
                else if (rawSub == "album_artists") ShowAllPerformers = false;
                targetSubTab = rawSub == "conductors" ? "conductors" : (rawSub == "composers" ? "composers" : "artists");
                break;
            case "classical":
                normalized = "collection";
                if (rawSub == "ensembles") ShowClassicalEnsembles = true;
                else if (rawSub == "works") ShowClassicalEnsembles = false;
                targetSubTab = rawSub is "composers" or "conductors" ? rawSub : "classical";
                break;
            case "scenes":
                normalized = "collection";
                targetSubTab = "scenes";
                if (rawSub is "presets" or "autodj" or "studio" or "arc") ScenesMode = rawSub;
                break;
            case "playlists":
                normalized = "collection";
                targetSubTab = "playlists";
                break;
            case "inbox":
                normalized = "studio";
                targetSubTab = "inbox";
                break;
            case "sync":
                normalized = "studio";
                targetSubTab = rawSub is "lastfm" or "usb" ? rawSub : "sync";
                break;
            default:
                normalized = "collection";
                break;
        }

        if (string.Equals(targetSubTab, "folder", StringComparison.Ordinal))
        {
            targetSubTab = "folders";
        }
        if (normalized == "collection" && string.Equals(targetSubTab, "composers", StringComparison.OrdinalIgnoreCase))
        {
            targetSubTab = "classical";
        }

        if (string.IsNullOrEmpty(targetSubTab)
            && _lastSubTabByPrimary.TryGetValue(normalized, out var rememberedSubTab)
            && IsValidSubTab(normalized, rememberedSubTab))
        {
            targetSubTab = rememberedSubTab;
        }

        if (!IsValidSubTab(normalized, targetSubTab))
        {
            targetSubTab = GetDefaultSubTab(normalized);
        }

        if (!forceReload
            && _hasCompletedInitialNavigation
            && normalized == PrimaryNavId
            && targetSubTab == SecondarySubTab)
        {
            return;
        }

        if ((PrimaryNavId == "collection" || (PrimaryNavId == "studio" && SecondarySubTab == "inbox"))
            && !string.IsNullOrEmpty(_lastCollectionDataKey))
        {
            _cachedCollectionHeader = CurrentViewHeader;
            _cachedCollectionPills = ActiveFilterPillsSummary;
        }

        if (recordHistory
            && !string.IsNullOrEmpty(PrimaryNavId)
            && (normalized != PrimaryNavId || targetSubTab != SecondarySubTab))
        {
            if (_navBackStack.Count >= 40)
            {
                _navBackStack.RemoveAt(0);
            }
            _navBackStack.Add((PrimaryNavId, SecondarySubTab, SelectedEntityGroup?.Key));
        }

        long quickplayNavStart = normalized == "quickplay" ? Stopwatch.GetTimestamp() : 0L;
        if (normalized == "quickplay" && _pendingQuickplaySnapshot is { } readySnapshot)
        {
            ApplyQuickplaySnapshotDiff(readySnapshot);
        }

        PrimaryNavId = normalized;
        SecondarySubTab = targetSubTab;
        RecordCurrentNavSubTab();
        UpdateNavigationState();
        ApplyActiveNavigationData();
        UpdateCanNavigateBack();
        _hasCompletedInitialNavigation = true;
        if (normalized == "quickplay")
        {
            LastQuickplaySwitchMicroseconds =
                (long)((Stopwatch.GetTimestamp() - quickplayNavStart) * 1_000_000.0 / Stopwatch.Frequency);
        }
        NavigationSettled?.Invoke(PrimaryNavId, SecondarySubTab);
        if (normalized == "studio" && targetSubTab == "usb")
        {
            RefreshUsbExportPreviewTelemetry();
        }
        if (normalized == "studio" && targetSubTab is "sync" or "lastfm" or "usb"
            && _uiContext is not null && !_lanSyncManuallyStopped && _syncHost is not { IsRunning: true }
            && !string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            _ = EnsureLanSyncHostRunningAsync(silent: true);
        }
    }

    public void SelectSubTab(string subTabId)
    {
        NavigateToPrimary(PrimaryNavId, subTabId);
    }

    [RelayCommand]
    public void CloseSelectedAlbum()
    {
        SelectEntityGroup(null);
    }

    [RelayCommand]
    public void GoBack()
    {
        if (IsNavClassicalWorks && IsClassicalComposerDetailOpen)
        {
            CloseClassicalComposerDetail();
            return;
        }

        if (IsAlbumsGridMode && SelectedEntityGroup is not null)
        {
            CloseSelectedAlbum();
            return;
        }

        if (_navBackStack.Count == 0)
        {
            UpdateCanNavigateBack();
            return;
        }

        var prev = _navBackStack[^1];
        _navBackStack.RemoveAt(_navBackStack.Count - 1);
        NavigateToPrimary(prev.NavId, prev.SubTab, recordHistory: false);
        if (!string.IsNullOrEmpty(prev.EntityKey) && IsEntityBrowserVisible)
        {
            var match = CurrentEntityGroups.FirstOrDefault(
                g => string.Equals(g.Key, prev.EntityKey, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectEntityGroup(match);
            }
        }
        UpdateCanNavigateBack();
    }

    private void UpdateCanNavigateBack()
    {
        CanNavigateBack = _navBackStack.Count > 0
            || (IsAlbumsGridMode && SelectedEntityGroup is not null)
            || (IsNavClassicalWorks && IsClassicalComposerDetailOpen);
    }

    private sealed class PendingGroupSort(
        string subTab,
        bool showClassicalEnsembles,
        List<TrackItem> tracks,
        bool sortAlphabetical)
    {
        public bool IsSorted;
        public readonly string SubTab = subTab;
        public readonly bool ShowClassicalEnsembles = showClassicalEnsembles;
        public readonly List<TrackItem> Tracks = tracks;
        public readonly bool SortAlphabetical = sortAlphabetical;
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<EntityGroupItem, PendingGroupSort> _pendingGroupSorts = new();

    public void EnsureEntityGroupSorted(EntityGroupItem? group)
    {
        if (group is null) return;
        if (_pendingGroupSorts.TryGetValue(group, out var pending) && !pending.IsSorted)
        {
            pending.IsSorted = true;
            SortEntityGroupTracks(pending.SubTab, pending.ShowClassicalEnsembles, pending.Tracks, pending.SortAlphabetical);
        }
    }

    public void SelectEntityGroup(EntityGroupItem? group)
    {
        EnsureEntityGroupSorted(group);
        SelectedEntityGroup = group;
        HasSelectedEntityGroup = group is not null;
        IsAlbumsWallExpanded = IsAlbumsGridMode && group is null;
        IsTrackTableVisible = (IsNavCollection && !IsAlbumsWallExpanded && !IsClassicalComposerViewVisible)
            || (IsNavStudio && SecondarySubTab == "inbox");
        UpdateCanNavigateBack();
        if (group is not null)
        {
            FilteredTracks.ReplaceAll(group.Tracks);
            CurrentViewHeader = $"{group.Title} ({group.Tracks.Count} 首)";
            ActiveFilterPillsSummary = $"{PrimarySectionTitle} · {group.Subtitle}";
        }
        else
        {
            FilteredTracks.ReplaceAll([]);
            CurrentViewHeader = IsAlbumsGridMode ? $"{PrimarySectionTitle} · {CurrentEntityGroups.Count} 张专辑" : $"{PrimarySectionTitle} (0)";
            ActiveFilterPillsSummary = IsAlbumsGridMode ? "albums · 点击任意专辑封面查看曲目" : $"{PrimarySectionTitle} · 暂无匹配实体";
        }
        RefreshBreadcrumbs(group?.Title);
        RefreshLeftMasterIndexVisibility();
    }

    [RelayCommand]
    public void SnapshotSceneToPlaylist()
    {
        if (FilteredTracks.Count == 0)
        {
            StatusMessage = "当前场景筛选结果为空，无法固化为静态歌单。";
            return;
        }
        string name = PrimaryNavId == "collection" && SecondarySubTab == "scenes" && ScenesMode == "autodj"
            ? $"AutoDJ-{DateTime.Now:MMdd-HHmm}"
            : $"Scene-{(FilterScene == "all" ? "mix" : FilterScene)}-{DateTime.Now:MMdd-HHmm}";
        CreatePlaylist(name, seedWithCurrentFilteredTracks: true);
        StatusMessage = $"已将当前场景 ({FilteredTracks.Count} 首) 快照固化为静态歌单: {name}";
    }

    private readonly List<string> _recentAutoDjOpeners = new(8);

    [RelayCommand]
    public void GenerateAutoDjPlaylist()
    {
        var playable = _allTracks.Where(t => !string.IsNullOrWhiteSpace(t.FullPath)).ToList();
        if (playable.Count == 0)
        {
            Notify("请先打开包含本地曲目的音乐目录，再使用 AutoDJ。", "warning");
            return;
        }

        var candidates = playable
            .Select(t =>
            {
                var (effWork, effMov) = ResolveTrackWorkAndMovement(t);
                return new AutoDjTrackCandidate(
                    TrackUid: t.TrackUid,
                    Title: t.Title,
                    Artist: t.ArtistsDisplay,
                    EffectivePlayCount: t.EffectivePlayCount,
                    Rating: t.Rating,
                    TempoBpm: t.TempoBpm,
                    TempoBucket: t.TempoBucket,
                    DjEnergy: t.DjEnergy,
                    DjVocals: t.DjVocals,
                    DjScene: t.DjScene,
                    Moods: t.Moods,
                    LastPlayedTsMs: t.LastPlayedTsMs,
                    WorkKey: WorkAwareShuffleEngine.BuildWorkBlockKey(
                        effWork,
                        t.Album,
                        ResolveTrackAlbumScope(t)),
                    MovementNumber: effMov,
                    DiscNumber: t.DiscNumber,
                    TrackNumber: t.TrackNumber,
                    RelPath: t.RelPath);
            })
            .ToList();

        var recentOpeners = _recentAutoDjOpeners.Count > 0
            ? new HashSet<string>(_recentAutoDjOpeners, StringComparer.Ordinal)
            : null;
        var res = AutoDjPlaylistGenerator.Generate(
            candidates,
            DateTime.Now,
            targetCount: 50,
            recentOpenerUids: recentOpeners);
        if (res.OrderedTrackUids.Count > 0)
        {
            string opener = res.OrderedTrackUids[0];
            _recentAutoDjOpeners.RemoveAll(u => string.Equals(u, opener, StringComparison.Ordinal));
            _recentAutoDjOpeners.Insert(0, opener);
            if (_recentAutoDjOpeners.Count > 8)
            {
                _recentAutoDjOpeners.RemoveRange(8, _recentAutoDjOpeners.Count - 8);
            }
        }
        var byUid = playable.ToDictionary(t => t.TrackUid, StringComparer.Ordinal);
        var orderedTracks = new List<TrackItem>(res.OrderedTrackUids.Count);
        foreach (string uid in res.OrderedTrackUids)
        {
            if (byUid.TryGetValue(uid, out var item))
            {
                orderedTracks.Add(item);
            }
        }
        if (orderedTracks.Count == 0)
        {
            Notify("AutoDJ 未能匹配到可播放曲目。", "warning");
            return;
        }

        if (PrimaryNavId != "collection" || SecondarySubTab != "scenes" || ScenesMode != "autodj")
        {
            PrimaryNavId = "collection";
            SecondarySubTab = "scenes";
            ScenesMode = "autodj";
            RecordCurrentNavSubTab();
            UpdateNavigationState();
            NavigationSettled?.Invoke(PrimaryNavId, SecondarySubTab);
        }

        IsViewingPlaylist = false;
        SelectedPlaylist = null;

        IsShuffleEnabled = false;
        FilteredTracks.ReplaceAll(orderedTracks);
        CurrentViewHeader = $"AutoDJ · {res.Profile.PeriodLabel} ({orderedTracks.Count} 首)";
        ActiveFilterPillsSummary = $"常听 {res.FrequentCount} 首 (60%) · 探索 {res.DiscoveryCount} 首 (40%) · 邻曲最大差 {res.MaxAdjacentBpmDelta:0.#} BPM";
        AutoDjSummaryText = $"{res.SummaryText} · 仅载入临时播放列表（未自动保存为歌单）";
        UpdateScenesStudioAndArcTelemetry();

        PlayFromBrowseView(orderedTracks[0]);
        InspectTrack(orderedTracks[0]);
        Notify($"{res.SummaryText}（已载入播放列表，如需保存请点击「将当前结果保存为歌单」）", "success");
    }

    private static string GetDefaultSubTab(string navId) => ZuneNavigationRoutes.GetDefaultSubTab(navId);

    private static bool IsValidSubTab(string navId, string subTab) => ZuneNavigationRoutes.IsValidSubTab(navId, subTab);

    partial void OnScenesModeChanged(string value)
    {
        if (PrimaryNavId == "collection" && SecondarySubTab == "scenes")
        {
            UpdateNavigationState();
            if (value == "arc" && SelectedEnergyArc == "flat")
            {
                SelectedEnergyArc = "energy_asc";
            }
        }
    }

    partial void OnShowAllPerformersChanged(bool value)
    {
        if (PrimaryNavId == "collection" && SecondarySubTab == "artists")
        {
            RebuildEntityGroups();
        }
    }

    [RelayCommand]
    private void SetClassicalSubMode(string mode)
    {
        ShowClassicalEnsembles = string.Equals(mode, "ensembles", StringComparison.OrdinalIgnoreCase);
    }

    partial void OnShowClassicalEnsemblesChanged(bool value)
    {
        OnPropertyChanged(nameof(IsClassicalComposersMode));
        OnPropertyChanged(nameof(ClassicalJumpButtonText));
        OnPropertyChanged(nameof(ClassicalJumpMatrixHeader));
        CloseClassicalComposerDetail();
        IsClassicalJumpMatrixOpen = false;
        UpdateNavigationState();
        if (PrimaryNavId == "collection" && SecondarySubTab == "classical")
        {
            ApplyActiveNavigationData();
        }
    }

    public void SetScenesMode(string mode)
    {
        ScenesMode = mode is "autodj" or "studio" or "arc" ? mode : "presets";
    }

    public void SetNowPlayingPanelTab(string tab)
    {
        string norm = (tab ?? "upnext").Trim().ToLowerInvariant();
        IsNowPlayingUpNextTab = norm == "upnext";
        IsNowPlayingBookletTab = norm == "booklet";
        IsNowPlayingAlternatesTab = norm == "alternates";
        IsNowPlayingNotesTab = norm == "notes";
    }

    private void UpdateNavigationState()
    {
        IsNavQuickplay = PrimaryNavId == "quickplay";
        IsNavCollection = PrimaryNavId == "collection";
        IsNavStudio = PrimaryNavId == "studio";
        IsNavNowPlaying = PrimaryNavId == "now_playing";
        IsNavSettings = PrimaryNavId == "settings";

        IsQuickplayViewVisible = IsNavQuickplay;
        IsNowPlayingViewVisible = IsNavNowPlaying;
        IsCollectionOrStudioMainVisible = !IsNavQuickplay && !IsNavNowPlaying;

        IsNavLibrary = IsNavCollection && SecondarySubTab is "tracks" or "albums" or "genres" or "folders";
        IsNavArtists = IsNavCollection && SecondarySubTab == "artists";
        IsNavClassical = IsNavCollection && SecondarySubTab is "classical" or "composers" or "conductors";
        IsNavClassicalWorks = IsNavCollection && SecondarySubTab == "classical";
        IsClassicalComposerViewVisible = IsNavClassicalWorks;
        IsNavClassicalComposers = IsNavCollection && SecondarySubTab == "composers";
        IsNavClassicalConductors = IsNavCollection && SecondarySubTab == "conductors";
        IsNavScenes = IsNavCollection && SecondarySubTab == "scenes";
        IsNavPlaylists = IsNavCollection && SecondarySubTab == "playlists";
        IsNavInbox = IsNavStudio && SecondarySubTab == "inbox";
        IsNavSync = IsNavStudio && SecondarySubTab is "sync" or "lastfm" or "usb";

        bool entityMode = IsNavCollection && SecondarySubTab is "albums" or "artists" or "classical" or "composers" or "conductors" or "genres" or "folders";
        IsEntityBrowserVisible = entityMode && !IsNavClassicalWorks;
        IsAlbumsGridMode = IsNavCollection && SecondarySubTab == "albums";
        IsAlbumsWallExpanded = IsAlbumsGridMode && SelectedEntityGroup is null;
        IsScenesDeckVisible = IsNavCollection && SecondarySubTab == "scenes";
        IsScenesPresetSubTab = IsScenesDeckVisible && ScenesMode == "presets";
        IsScenesAutoDjSubTab = IsScenesDeckVisible && ScenesMode == "autodj";
        IsScenesStudioSubTab = IsScenesDeckVisible && ScenesMode == "studio";
        IsScenesArcSubTab = IsScenesDeckVisible && ScenesMode == "arc";
        IsPlaylistsDeckVisible = IsNavCollection && SecondarySubTab == "playlists";
        IsInboxAuditDeckVisible = IsNavStudio && SecondarySubTab == "inbox";
        IsSyncScrobbleViewVisible = IsNavStudio && SecondarySubTab is "sync" or "lastfm" or "usb";
        IsSettingsViewVisible = IsNavSettings;
        IsTrackTableVisible = (IsNavCollection && !IsAlbumsWallExpanded && !IsNavClassicalWorks)
            || (IsNavStudio && SecondarySubTab == "inbox");
        IsFiveDimFilterStripVisible = (IsNavCollection && SecondarySubTab == "tracks")
                                      || (IsNavCollection && SecondarySubTab == "scenes" && ScenesMode == "presets");
        UpdateFilterDrawerState();
        UpdateArcStateFlags();

        IsSyncLanSubTab = IsNavStudio && SecondarySubTab == "sync";
        IsSyncLastFmSubTab = IsNavStudio && SecondarySubTab == "lastfm";
        IsSyncUsbSubTab = IsNavStudio && SecondarySubTab == "usb";

        IsSettingsAudioSubTab = IsNavSettings && SecondarySubTab == "audio";
        IsSettingsStorageSubTab = IsNavSettings && SecondarySubTab == "storage";
        IsSettingsApisUiSubTab = IsNavSettings && SecondarySubTab == "apis_ui";
        if (IsNavSettings)
        {
            SettingsSectionSubtitle = SecondarySubTab switch
            {
                "storage" => "本地无损曲库目录、格式资产分布与实时文件监测",
                "apis_ui" => "双场纸墨色板、播放舞台碟面材质与全局键盘速查",
                _ => "64-bit 浮点声学信号机架、独占传输与响度校准",
            };
            RefreshSettingsRackAndStorageTelemetry();
        }

        PrimarySectionTitle = PrimaryNavId switch
        {
            "quickplay" => "quickplay",
            "collection" => "collection",
            "studio" => "studio",
            "now_playing" => "now playing",
            "settings" => "settings",
            _ => "Tonewise",
        };

        (string Id, string Label)[] defs = PrimaryNavId switch
        {
            "collection" => ZuneNavigationRoutes.CollectionSubTabs,
            "studio" =>
            [
                ("sync", "sync"),
                ("lastfm", "last.fm"),
                ("usb", "usb export"),
                ("inbox", "inbox"),
            ],
            "settings" =>
            [
                ("audio", "audio & dsp"),
                ("storage", "storage"),
                ("apis_ui", "appearance"),
            ],
            _ => [],
        };

        CurrentSubTabs.Clear();
        foreach (var (id, label) in defs)
        {
            CurrentSubTabs.Add(new SubTabOption(id, label, id == SecondarySubTab));
        }

        PrimaryViewSummary = defs.Length > 0 ? string.Join(" · ", defs.Select(d => d.Label)) : PrimarySectionTitle;
        RefreshBreadcrumbs();
        RefreshLeftMasterIndexVisibility();
        SubTabsChanged?.Invoke();
    }

    private void RefreshBreadcrumbs(string? activeEntity = null)
    {
        string subLabel = CurrentSubTabs.FirstOrDefault(sub => sub.IsActive)?.Label ?? SecondarySubTab;

        BreadcrumbItems.Clear();
        BreadcrumbItems.Add(PrimarySectionTitle);
        if (CurrentSubTabs.Count > 1)
        {
            BreadcrumbItems.Add(subLabel);
        }
        if (!string.IsNullOrWhiteSpace(activeEntity))
        {
            BreadcrumbItems.Add(activeEntity);
        }
        BreadcrumbTrail = string.Join("  ›  ", BreadcrumbItems);
    }

    private void ApplyActiveNavigationData()
    {
        if (PrimaryNavId == "quickplay")
        {
            if (_quickplayDirty)
            {
                ScheduleQuickplayBackgroundMaterialize(immediate: true);
            }
            CurrentViewHeader = "";
            ActiveFilterPillsSummary = "";
            return;
        }

        if (PrimaryNavId == "now_playing")
        {
            CurrentViewHeader = "";
            ActiveFilterPillsSummary = "";
            return;
        }

        if (PrimaryNavId == "settings" || (PrimaryNavId == "studio" && SecondarySubTab != "inbox"))
        {
            CurrentViewHeader = "";
            ActiveFilterPillsSummary = "";
            return;
        }

        string dataKey = BuildActiveCollectionDataKey();
        if (string.Equals(dataKey, _lastCollectionDataKey, StringComparison.Ordinal)
            && (!IsEntityBrowserVisible || CurrentEntityGroups.Count > 0 || _allTracks.Count == 0)
            && (!IsNavClassicalWorks || _allClassicalComposerNodes.Count > 0 || _allTracks.Count == 0))
        {
            CurrentViewHeader = _cachedCollectionHeader;
            ActiveFilterPillsSummary = _cachedCollectionPills;
            return;
        }

        if (PrimaryNavId == "collection" && SecondarySubTab == "playlists")
        {
            var target = SelectedPlaylist ?? Playlists.FirstOrDefault();
            if (target is not null)
            {
                LoadPlaylistTracksIntoView(target);
            }
            else
            {
                IsViewingPlaylist = false;
                FilteredTracks.ReplaceAll([]);
                CurrentViewHeader = "歌单工作区 (暂无 .m3u8 歌单，可新建或在线导入)";
                ActiveFilterPillsSummary = "Playlists · 支持 Spotify / Apple Music / Billboard / Kworb / TXT 导入";
            }
            _lastCollectionDataKey = BuildActiveCollectionDataKey();
            _cachedCollectionHeader = CurrentViewHeader;
            _cachedCollectionPills = ActiveFilterPillsSummary;
            return;
        }

        if (IsNavClassicalWorks)
        {
            IsViewingPlaylist = false;
            SelectedPlaylist = null;
            RebuildClassicalHierarchyIndex();
            CurrentViewHeader = ShowClassicalEnsembles
                ? $"古典乐团 / 独奏 ({ClassicalComposers.Count} 组)"
                : $"古典馆藏 ({ClassicalComposers.Count} 位作曲家)";
            ActiveFilterPillsSummary = ShowClassicalEnsembles
                ? "Classical · Ensemble / Soloist → Work → Recording → Movement"
                : "Classical · Composer → Work → Recording → Movement";
            RefreshBreadcrumbs(_selectedClassicalComposerNode?.DisplayLowercase);
            _lastCollectionDataKey = BuildActiveCollectionDataKey();
            _cachedCollectionHeader = CurrentViewHeader;
            _cachedCollectionPills = ActiveFilterPillsSummary;
            return;
        }

        if (IsEntityBrowserVisible)
        {
            IsViewingPlaylist = false;
            SelectedPlaylist = null;
            RebuildEntityGroups();
            _lastCollectionDataKey = BuildActiveCollectionDataKey();
            _cachedCollectionHeader = CurrentViewHeader;
            _cachedCollectionPills = ActiveFilterPillsSummary;
            return;
        }

        string nextMode = PrimaryNavId == "studio" && SecondarySubTab == "inbox"
            ? "audit_missing_scene"
            : "all";

        RunBatchFilterUpdate(() =>
        {
            LibraryNavMode = nextMode;
            if (PrimaryNavId == "collection" && SecondarySubTab == "scenes" && ScenesMode == "arc" && SelectedEnergyArc == "flat")
            {
                SelectedEnergyArc = "energy_asc";
            }
        });

        if (PrimaryNavId == "studio" && SecondarySubTab == "inbox")
        {
            RefreshInboxAuditCounts();
            RefreshStagingProposals();
        }

        _lastCollectionDataKey = BuildActiveCollectionDataKey();
        _cachedCollectionHeader = CurrentViewHeader;
        _cachedCollectionPills = ActiveFilterPillsSummary;
    }

    private void RebuildEntityGroups()
    {
        if (_allTracks.Count == 0)
        {
            CurrentEntityGroups.ReplaceAll([]);
            HasZeroEntityGroups = false;
            SelectEntityGroup(null);
            RebuildClassicalHierarchyIndex();
            return;
        }
        if ((PrimaryNavId, SecondarySubTab) == ("collection", "classical"))
        {
            RebuildClassicalHierarchyIndex();
        }

        string q = SearchQuery.Trim();
        if (_entityGroupsCacheVersion != _libraryDataVersion)
        {
            _entityGroupsCache.Clear();
            _entityGroupsCacheVersion = _libraryDataVersion;
        }
        bool isAlbumsTab = (PrimaryNavId, SecondarySubTab) == ("collection", "albums");
        string entityCacheKey = string.Join("|",
            PrimaryNavId,
            SecondarySubTab,
            ShowAllPerformers,
            ShowClassicalEnsembles,
            isAlbumsTab ? AlbumSortMode : "",
            q);
        string? prevKey = SelectedEntityGroup?.Key;
        if (_entityGroupsCache.TryGetValue(entityCacheKey, out var cachedGroups))
        {
            CurrentEntityGroups.ReplaceAll(cachedGroups);
            HasZeroEntityGroups = cachedGroups.Count == 0;
            var restoredCached = prevKey is not null
                ? CurrentEntityGroups.FirstOrDefault(g => string.Equals(g.Key, prevKey, StringComparison.OrdinalIgnoreCase))
                : null;
            bool landingOnAlbumsCached = IsAlbumsGridMode && restoredCached is null;
            SelectEntityGroup(landingOnAlbumsCached ? null : (restoredCached ?? CurrentEntityGroups.FirstOrDefault()));
            return;
        }
        var map = new Dictionary<string, (string Key, string Title, string Subtitle, List<TrackItem> Tracks)>(StringComparer.OrdinalIgnoreCase);

        void AddToBucket(string key, string subtitle, TrackItem track, string? titleOverride = null)
        {
            string cleanKey = string.IsNullOrWhiteSpace(key) ? "(未命名)" : key.Trim();
            string displayTitle = string.IsNullOrWhiteSpace(titleOverride) ? cleanKey : titleOverride.Trim();
            if (!string.IsNullOrWhiteSpace(q) &&
                !displayTitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !track.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!map.TryGetValue(cleanKey, out var bucket))
            {
                bucket = (cleanKey, displayTitle, subtitle, []);
                map[cleanKey] = bucket;
            }
            bucket.Tracks.Add(track);
        }

        foreach (var track in _allTracks)
        {
            switch ((PrimaryNavId, SecondarySubTab))
            {
                case ("collection", "albums"):
                {
                    string album = string.IsNullOrWhiteSpace(track.Album) ? "(未分配专辑)" : track.Album;
                    string sub = string.IsNullOrWhiteSpace(track.ArtistsDisplay) ? track.YearDisplay : $"{track.ArtistsDisplay} · {track.YearDisplay}";
                    AddToBucket(album, sub, track);
                    break;
                }
                case ("collection", "genres"):
                {
                    string genre = string.IsNullOrWhiteSpace(track.Genre) ? "(未标注流派)" : track.Genre;
                    AddToBucket(genre, "流派切片", track);
                    break;
                }
                case ("collection", "folders"):
                {
                    string folder = string.IsNullOrWhiteSpace(track.AlbumDirectory)
                        ? Path.GetDirectoryName(track.RelPath)?.Replace('\\', '/') ?? "(根目录)"
                        : track.AlbumDirectory.Replace('\\', '/');
                    if (string.IsNullOrWhiteSpace(folder)) folder = "(根目录)";
                    AddToBucket(folder, "物理存储目录", track);
                    break;
                }
                case ("collection", "artists"):
                {
                    if (ShowAllPerformers)
                    {
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (string name in SplitPerformers(track.ArtistsDisplay)
                                     .Concat(SplitComposers(track.ComposersDisplay))
                                     .Concat(SplitPerformers(track.ConductorsDisplay)))
                        {
                            if (seen.Add(name))
                            {
                                AddToBucket(name, "演职员", track);
                            }
                        }
                    }
                    else
                    {
                        foreach (string artist in SplitPerformers(track.ArtistsDisplay))
                        {
                            AddToBucket(artist, "专辑艺人", track);
                        }
                    }
                    break;
                }
                case ("collection", "classical"):
                {
                    if (!track.IsClassical) break;
                    if (ShowClassicalEnsembles)
                    {
                        foreach (string ensemble in SplitPerformers(track.ArtistsDisplay))
                        {
                            AddToBucket(ensemble, "乐团 / 独奏", track);
                        }
                    }
                    else
                    {
                        string work = !string.IsNullOrWhiteSpace(track.WorkName)
                            ? track.WorkName
                            : (!string.IsNullOrWhiteSpace(track.WorkDisplay) ? track.WorkDisplay : track.Album);
                        if (string.IsNullOrWhiteSpace(work)) break;
                        string sub = string.IsNullOrWhiteSpace(track.ComposersDisplay) ? track.ArtistsDisplay : track.ComposersDisplay;
                        string composerKey = SplitComposers(track.ComposersDisplay).FirstOrDefault()
                            ?? SplitPerformers(track.ArtistsDisplay).FirstOrDefault()
                            ?? "classical";
                        AddToBucket($"{composerKey}::{work}", string.IsNullOrWhiteSpace(sub) ? "古典作品" : sub, track, titleOverride: work);
                    }
                    break;
                }
                case ("collection", "composers"):
                {
                    foreach (string composer in SplitComposers(track.ComposersDisplay))
                    {
                        AddToBucket(composer, "作曲家", track);
                    }
                    break;
                }
                case ("collection", "conductors"):
                {
                    foreach (string conductor in SplitPerformers(track.ConductorsDisplay))
                    {
                        AddToBucket(conductor, "指挥家", track);
                    }
                    break;
                }
            }
        }

        bool sortAlphabetical = SecondarySubTab == "artists";
        IEnumerable<(string Key, string Title, string Subtitle, List<TrackItem> Tracks)> ordered;
        if (sortAlphabetical)
        {
            ordered = map.Values
                .OrderBy(v => v.Title.StartsWith('(') ? 1 : 0)
                .ThenBy(v => v.Title, StringComparer.CurrentCultureIgnoreCase);
        }
        else if (isAlbumsTab)
        {
            ordered = (AlbumSortMode ?? "count").ToLowerInvariant() switch
            {
                "title" => map.Values
                    .OrderBy(v => v.Title.StartsWith('(') ? 1 : 0)
                    .ThenBy(v => v.Title, StringComparer.CurrentCultureIgnoreCase),
                "artist" => map.Values
                    .OrderBy(v => v.Subtitle, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(v => v.Title, StringComparer.CurrentCultureIgnoreCase),
                "year" => map.Values
                    .OrderByDescending(v => v.Tracks.Max(t => t.Year ?? 0))
                    .ThenBy(v => v.Title, StringComparer.OrdinalIgnoreCase),
                "recent" => map.Values
                    .OrderByDescending(v => v.Tracks.Max(t => t.LastPlayedTsMs))
                    .ThenByDescending(v => v.Tracks.Max(t => t.Year ?? 0))
                    .ThenByDescending(v => v.Tracks.Count),
                _ => map.Values
                    .OrderByDescending(v => v.Tracks.Count)
                    .ThenBy(v => v.Title, StringComparer.OrdinalIgnoreCase),
            };
        }
        else
        {
            ordered = map.Values
                .OrderByDescending(v => v.Tracks.Count)
                .ThenBy(v => v.Title, StringComparer.OrdinalIgnoreCase);
        }

        bool isClassicalWorks = (PrimaryNavId, SecondarySubTab) == ("collection", "classical") && !ShowClassicalEnsembles;
        string subTabSnapshot = SecondarySubTab;
        bool showEnsemblesSnapshot = ShowClassicalEnsembles;
        var groups = new List<EntityGroupItem>(map.Count);
        foreach (var entry in ordered)
        {
            // Defer per-group track sorting until the group is actually selected or played (lazy O(k log k)).
            string badge = isClassicalWorks
                ? $"{entry.Tracks.Count} 轨 · {Math.Max(1, entry.Tracks.Select(t => WorkAwareShuffleEngine.BuildAlbumScope(t.Album, t.ConductorsDisplay)).Distinct(StringComparer.OrdinalIgnoreCase).Count())} 版"
                : $"{entry.Tracks.Count} 首";
            string? cover = entry.Tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.CoverArtPath))?.CoverArtPath;
            var groupItem = new EntityGroupItem(entry.Key, entry.Title, entry.Subtitle, badge, entry.Tracks, cover);
            _pendingGroupSorts.Add(groupItem, new PendingGroupSort(subTabSnapshot, showEnsemblesSnapshot, entry.Tracks, sortAlphabetical));
            groups.Add(groupItem);
        }
        if (_entityGroupsCache.Count >= 8)
        {
            _entityGroupsCache.Clear();
        }
        _entityGroupsCache[entityCacheKey] = groups;
        CurrentEntityGroups.ReplaceAll(groups);
        HasZeroEntityGroups = groups.Count == 0;

        var restored = prevKey is not null
            ? CurrentEntityGroups.FirstOrDefault(g => string.Equals(g.Key, prevKey, StringComparison.OrdinalIgnoreCase))
            : null;
        bool landingOnAlbumsWall = IsAlbumsGridMode && restored is null;
        SelectEntityGroup(landingOnAlbumsWall ? null : (restored ?? CurrentEntityGroups.FirstOrDefault()));
    }

    public static IReadOnlyList<string> SplitPerformers(string? raw) =>
        ArtistEntitySplitter.SplitPerformers(raw);

    public static IReadOnlyList<string> SplitComposers(string? raw) =>
        ArtistEntitySplitter.SplitComposers(raw);

    private void UpdateClassicalAdaptiveState()
    {
        int total = _allTracks.Count;
        HasNoLibraryTracks = total == 0;
        int classicalCount = total == 0 ? 0 : _allTracks.Count(t => t.IsClassical);
        double ratio = total > 0 ? (double)classicalCount / total : 0.0;
        ClassicalTrackRatio = ratio;
        ClassicalRatioText = $"{ratio:P1} ({classicalCount} / {total} 首 · ρ≥20% 自动展开)";
        ShowClassicalSidebarSubItems = AdaptiveClassicalHierarchyPolicy.ShouldShowSidebarSubItems(
            classicalCount,
            total,
            AlwaysExpandClassicalSubItems,
            IsSidebarExpanded
        );
    }

    private void UpdateInboxAuditBadge()
    {
        int stagingCount = Math.Max(_totalPendingStagingCount, StagingProposals.Count);
        int totalBadge = stagingCount + MissingTempoCount;
        InboxAuditBadgeCount = totalBadge;
        InboxAuditBadgeDisplayValue = Math.Min(999, totalBadge);
        HasInboxAuditBadge = totalBadge > 0;
        InboxAuditBadgeText = totalBadge > 999 ? "999+" : totalBadge.ToString();
    }

    public void RefreshInboxAuditCounts()
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var counts = InboxAuditEvaluator.ComputeCounts(
            _allTracks.Select(t => new InboxAuditTrackSeed(
                Genre: t.Genre,
                ComposersDisplay: t.ComposersDisplay,
                ConductorsDisplay: t.ConductorsDisplay,
                Album: t.Album,
                Publisher: t.Publisher,
                DjSceneCount: t.DjScene.Count,
                TempoBucket: t.TempoBucket,
                TempoBpm: t.TempoBpm,
                CoverArtPath: t.CoverArtPath,
                DjVocals: t.DjVocals,
                LastPlayedTsMs: t.LastPlayedTsMs)),
            nowMs);

        AuditMissingGenreLabel = $"缺流派 ({counts.MissingGenre})";
        AuditMissingComposerLabel = $"缺作曲 ({counts.MissingComposer})";
        AuditMissingConductorLabel = $"缺指挥 ({counts.MissingConductor})";
        AuditMissingAlbumLabel = $"缺专辑 ({counts.MissingAlbum})";
        AuditMissingPublisherLabel = $"缺厂牌 ({counts.MissingPublisher})";
        AuditMissingSceneLabel = $"缺场景 ({counts.MissingScene})";
        AuditMissingTempoLabel = $"缺节奏 ({counts.MissingTempo})";
        AuditMissingCoverLabel = $"缺封面 ({counts.MissingCover})";
        AuditMissingVocalsLabel = $"缺人声标签 ({counts.MissingVocals})";
        AuditRediscovery90dLabel = $"90天未听 ({counts.Rediscovery90d})";

        int totalTracks = _allTracks.Count;
        if (totalTracks <= 0)
        {
            LibraryHealthPercent = 100.0;
            LibraryHealthLabel = "馆藏完整度 —";
        }
        else
        {
            // Core metadata completeness across 6 universal fields (Genre, Album, Cover, Scene, Tempo, Vocals)
            long totalSlots = totalTracks * 6L;
            long missingSlots = (long)counts.MissingGenre
                + counts.MissingAlbum
                + counts.MissingCover
                + counts.MissingScene
                + counts.MissingTempo
                + counts.MissingVocals;
            double pct = Math.Clamp(100.0 * (totalSlots - Math.Min(totalSlots, missingSlots)) / totalSlots, 0.0, 100.0);
            if (missingSlots > 0 && pct > 99.9)
            {
                pct = 99.9;
            }
            LibraryHealthPercent = pct;
            LibraryHealthLabel = $"馆藏完整度 {pct:0.0}%";
        }
        RefreshUsbExportPreviewTelemetry();
        RefreshSettingsRackAndStorageTelemetry();
    }

    [RelayCommand]
    public void ActivateDtdDeepFocusScene()
    {
        if (PrimaryNavId != "collection" || SecondarySubTab is not "scenes" and not "tracks")
        {
            PrimaryNavId = "collection";
            SecondarySubTab = "scenes";
            ScenesMode = "presets";
            UpdateNavigationState();
        }
        RunBatchFilterUpdate(() =>
        {
            LibraryNavMode = "all";
            _selectedGenres.Clear();
            FilterScene = "focus";
            ExcludeVocal = true;
            FilterVocals = "all";
            FilterEnergy = "low";
            FilterTempoBucket = "all";
            FilterMoodCluster = "all";
            SelectedEnergyArc = "flat";
        });
        if (FilteredTracks.Count > 0) PlayFromBrowseView(FilteredTracks[0]);
    }

    [RelayCommand]
    public void ActivateDtdAfternoonRelaxScene()
    {
        if (PrimaryNavId != "collection" || SecondarySubTab is not "scenes" and not "tracks")
        {
            PrimaryNavId = "collection";
            SecondarySubTab = "scenes";
            ScenesMode = "presets";
            UpdateNavigationState();
        }
        RunBatchFilterUpdate(() =>
        {
            LibraryNavMode = "all";
            _selectedGenres.Clear();
            FilterScene = "relax";
            ExcludeVocal = false;
            FilterVocals = "vocal";
            FilterEnergy = "all";
            FilterTempoBucket = "all";
            FilterMoodCluster = "calm_relaxed";
            SelectedEnergyArc = "flat";
        });
        if (FilteredTracks.Count > 0) PlayFromBrowseView(FilteredTracks[0]);
    }

    [RelayCommand]
    public void ActivateDtdNightSleepScene()
    {
        if (PrimaryNavId != "collection" || SecondarySubTab is not "scenes" and not "tracks")
        {
            PrimaryNavId = "collection";
            SecondarySubTab = "scenes";
            ScenesMode = "presets";
            UpdateNavigationState();
        }
        RunBatchFilterUpdate(() =>
        {
            LibraryNavMode = "all";
            _selectedGenres.Clear();
            FilterScene = "all";
            ExcludeVocal = false;
            FilterVocals = "all";
            FilterEnergy = "all";
            FilterTempoBucket = "all";
            FilterMoodCluster = "all";
            SelectedEnergyArc = "energy_desc_sleep";
        });
        if (FilteredTracks.Count > 0) PlayFromBrowseView(FilteredTracks[0]);
    }

    [RelayCommand]
    public void ActivateClockQuickScene(string sceneId)
    {
        switch (sceneId?.Trim().ToLowerInvariant())
        {
            case "focus":
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    _selectedGenres.Clear();
                    FilterScene = "focus";
                    ExcludeVocal = true;
                    FilterVocals = "all";
                    FilterEnergy = "low";
                    FilterTempoBucket = "all";
                    FilterMoodCluster = "all";
                    SelectedEnergyArc = "flat";
                });
                break;
            case "coding":
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    _selectedGenres.Clear();
                    FilterScene = "coding";
                    ExcludeVocal = true;
                    FilterVocals = "all";
                    FilterEnergy = "all";
                    FilterTempoBucket = "all";
                    FilterMoodCluster = "all";
                    SelectedEnergyArc = "work_shuffle";
                });
                break;
            case "relax":
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    _selectedGenres.Clear();
                    FilterScene = "relax";
                    ExcludeVocal = false;
                    FilterVocals = "vocal";
                    FilterEnergy = "all";
                    FilterTempoBucket = "all";
                    FilterMoodCluster = "calm_relaxed";
                    SelectedEnergyArc = "flat";
                });
                break;
            case "sleep":
                RunBatchFilterUpdate(() =>
                {
                    LibraryNavMode = "all";
                    _selectedGenres.Clear();
                    FilterScene = "all";
                    ExcludeVocal = false;
                    FilterVocals = "all";
                    FilterEnergy = "all";
                    FilterTempoBucket = "all";
                    FilterMoodCluster = "all";
                    SelectedEnergyArc = "energy_desc_sleep";
                });
                break;
            default:
                return;
        }
        if (FilteredTracks.Count > 0) PlayFromBrowseView(FilteredTracks[0]);
    }

    public void ApplyFiveDimFilter()
    {
        IsViewingPlaylist = false;
        SelectedPlaylist = null;
        if (_allTracks.Count == 0)
        {
            FilteredTracks.ReplaceAll([]);
            MissingTempoCount = 0;
            HasMissingTempoBanner = false;
            MissingMetadataBannerText = "";
            CurrentViewHeader = "全量曲目表 (0)";
            ActiveFilterPillsSummary = "尚未加载本地曲库";
            InboxAuditResultSummaryText = "当前体检视图：全量曲目表 — 共 0 首";
            RefreshInboxAuditCounts();
            return;
        }

        if (IsInboxAuditDeckVisible || InboxAuditEvaluator.IsAuditOrRediscoveryMode(LibraryNavMode))
        {
            RefreshInboxAuditCounts();
        }

        int missingTempo = _allTracks.Count(t => t.TempoBucket is null && t.TempoBpm is null);
        MissingTempoCount = missingTempo;
        HasMissingTempoBanner = missingTempo > 0 && PrimaryNavId == "studio" && SecondarySubTab == "inbox";
        MissingMetadataBannerText = missingTempo > 0
            ? $"待回填 Tempo: {missingTempo} 首 · 已启用空值通配防漏筛"
            : "全库 Tempo 元数据已就绪";
        UpdateInboxAuditBadge();

        UpdateFilterChipLabels();
        var query = new FiveDimFilterQuery(
            Scene: FilterScene,
            Energy: FilterEnergy,
            Vocals: FilterVocals,
            ExcludeVocal: ExcludeVocal,
            TempoBucket: FilterTempoBucket,
            MoodCluster: FilterMoodCluster,
            SortArc: SelectedEnergyArc,
            TempoNullPassthrough: ScenesTempoNullPassthrough,
            Genres: _selectedGenres.Count > 0 ? _selectedGenres.ToArray() : null
        );

        IEnumerable<TrackItem> working;
        if (!FiveDimQueryBuilder.RequiresFilterOrSort(query))
        {
            working = _allTracks;
        }
        else
        {
            long nowDaysBase = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var index = GetOrBuildFiveDimIndex();
            var ordered = FiveDimBitmaskEvaluator.Evaluate(index, query, nowDaysBase, expandWholeWorks: true);
            if (string.Equals(query.SortArc, "work_shuffle", StringComparison.OrdinalIgnoreCase) && ordered.Count > 1)
            {
                var descriptors = ordered.Select(t =>
                {
                    var (effWork, effMov) = ResolveTrackWorkAndMovement(t);
                    return new ShuffleTrackDescriptor(
                        t.TrackUid,
                        t.Album,
                        effWork,
                        effMov,
                        t.RelPath,
                        ResolveTrackAlbumScope(t),
                        t.DiscNumber,
                        t.TrackNumber);
                }).ToList();
                int[] shuffledIdx = WorkAwareShuffleEngine.BuildWorkAwareOrder(descriptors, -1, _shuffleRandom);
                ordered = shuffledIdx.Select(i => ordered[i]).ToList();
            }
            working = ordered;
        }

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (string.Equals(LibraryNavMode, "classical", StringComparison.OrdinalIgnoreCase))
        {
            working = working.Where(t => t.IsClassical);
        }
        else if (InboxAuditEvaluator.IsAuditOrRediscoveryMode(LibraryNavMode))
        {
            var poolBeforeMode = working as List<TrackItem> ?? working.ToList();
            var modeMatches = poolBeforeMode.Where(t => InboxAuditEvaluator.MatchesMode(
                LibraryNavMode,
                t.Genre,
                t.ComposersDisplay,
                t.ConductorsDisplay,
                t.Album,
                t.Publisher,
                t.DjScene.Count,
                t.TempoBucket,
                t.TempoBpm,
                t.CoverArtPath,
                t.DjVocals,
                t.LastPlayedTsMs,
                nowMs)).ToList();
            if (string.Equals(LibraryNavMode, "rediscovery_90d", StringComparison.OrdinalIgnoreCase) && modeMatches.Count > 0)
            {
                var matchedWorkKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var matchedUids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var m in modeMatches)
                {
                    matchedUids.Add(m.TrackUid);
                    string? wk = BuildTrackWorkKey(m);
                    if (!string.IsNullOrEmpty(wk)) matchedWorkKeys.Add(wk);
                }
                if (matchedWorkKeys.Count > 0)
                {
                    foreach (var cand in poolBeforeMode)
                    {
                        if (matchedUids.Contains(cand.TrackUid)) continue;
                        string? wk = BuildTrackWorkKey(cand);
                        if (!string.IsNullOrEmpty(wk) && matchedWorkKeys.Contains(wk))
                        {
                            modeMatches.Add(cand);
                            matchedUids.Add(cand.TrackUid);
                        }
                    }
                    var blocks = GroupTracksIntoWorkBlocks(modeMatches);
                    var expanded = new List<TrackItem>(modeMatches.Count);
                    foreach (var blk in blocks)
                    {
                        if (blk.Count > 1) blk.Sort(CompareClassicalMovements);
                        expanded.AddRange(blk);
                    }
                    modeMatches = expanded;
                }
            }
            working = modeMatches;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            string q = SearchQuery.Trim();
            working = working.Where(t =>
                t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.ArtistsDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Album.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.ComposersDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.ConductorsDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.WorkName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Genre.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.DjScene.Any(s => s.Contains(q, StringComparison.OrdinalIgnoreCase))
                || t.Moods.Any(m => m.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        bool preserveSceneArc = FiveDimQueryBuilder.RequiresFilterOrSort(query)
                                && !string.Equals(query.SortArc, "flat", StringComparison.OrdinalIgnoreCase);
        if (!preserveSceneArc)
        {
            working = ApplyColumnSort(working);
        }
        FilteredTracks.ReplaceAll(working);
        HasNoLibraryTracks = _allTracks.Count == 0;
        HasZeroFilteredTracks = _allTracks.Count > 0 && FilteredTracks.Count == 0;

        string navLabel = LibraryNavMode switch
        {
            "classical" => "古典作品集",
            "rediscovery_90d" => "90天未听重温",
            "audit_missing_tempo" => "体检 · 缺失 Tempo",
            "audit_missing_scene" => "体检 · 缺失场景",
            "audit_missing_vocals" => "体检 · 缺失人声标签",
            "audit_missing_cover" => "体检 · 缺失封面",
            "audit_missing_genre" => "体检 · 缺失流派",
            "audit_missing_composer" => "体检 · 缺失作曲",
            "audit_missing_conductor" => "体检 · 缺失指挥",
            "audit_missing_album" => "体检 · 缺失专辑",
            "audit_missing_publisher" => "体检 · 缺失厂牌",
            _ => "全量曲目表",
        };
        CurrentViewHeader = $"{navLabel} ({FilteredTracks.Count} / {_allTracks.Count})";
        InboxAuditResultSummaryText = InboxAuditEvaluator.FormatResultSummary(LibraryNavMode, navLabel, FilteredTracks.Count, _allTracks.Count);

        var pills = new List<string>();
        if (_selectedGenres.Count > 0) pills.Add($"流派: {string.Join(", ", _selectedGenres)}");
        if (FilterScene != "all") pills.Add($"SCENE: {FilterScene}");
        if (ExcludeVocal) pills.Add("NOT vocal");
        else if (FilterVocals != "all") pills.Add($"VOCALS: {FilterVocals}");
        if (FilterEnergy != "all") pills.Add($"ENERGY: {FilterEnergy}");
        if (FilterTempoBucket != "all") pills.Add($"Tempo: {FilterTempoBucket}");
        if (FilterMoodCluster != "all") pills.Add($"Mood: {FilterMoodCluster}");
        if (!ScenesTempoNullPassthrough) pills.Add("严格校验Tempo非空");
        if (SelectedEnergyArc != "flat") pills.Add($"Arc: {SelectedEnergyArc}");
        if (!string.IsNullOrWhiteSpace(SearchQuery)) pills.Add($"检索: \"{SearchQuery.Trim()}\"");
        ActiveFilterPillsSummary = pills.Count > 0 ? string.Join(" · ", pills) : "";

        UpdateScenesStudioAndArcTelemetry();
        UpdateFilterDrawerState();
    }

    private void UpdateFilterDrawerState()
    {
        bool open = (PrimaryNavId == "collection" && SecondarySubTab == "scenes" && ScenesMode == "presets")
                    || (IsFiveDimFilterStripVisible && IsFilterStripExpanded);
        IsFilterDrawerOpen = open;
    }

    public IReadOnlyList<string> GetUniqueCoverArtPaths(int maxCount = 64) =>
        _allTracks
            .Select(t => t.CoverArtPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .Cast<string>()
            .ToList();

    public void RefreshQuickplayCollections() => RefreshQuickplayCollections(force: false);

    public void RefreshQuickplayCollections(bool force)
    {
        if (!force && PrimaryNavId != "quickplay")
        {
            _quickplayDirty = true;
            ScheduleQuickplayBackgroundMaterialize(immediate: false);
            return;
        }
        if (!force && !_quickplayDirty)
        {
            return;
        }
        if (_uiContext is not null && !force)
        {
            _quickplayDirty = true;
            ScheduleQuickplayBackgroundMaterialize(immediate: true);
            return;
        }

        _quickplayDirty = false;
        var tracksSnapshot = _allTracks.ToList();
        var playlistsSnapshot = Playlists.ToList();
        string? stateDbPath = string.IsNullOrWhiteSpace(_store.ManifestDbPath)
            ? null
            : DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
        var snapshot = MaterializeQuickplaySnapshot(
            tracksSnapshot,
            playlistsSnapshot,
            stateDbPath,
            _store.MusicRoot,
            _libraryDataVersion);
        _pendingQuickplaySnapshot = snapshot;
        ApplyQuickplaySnapshotDiff(snapshot);
    }

    private void ScheduleQuickplayBackgroundMaterialize(bool immediate)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (_uiContext is null)
        {
            if (immediate && PrimaryNavId == "quickplay")
            {
                RefreshQuickplayCollections(force: true);
            }
            return;
        }

        var nextCts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _quickplayBgCts, nextCts);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
            prevCts.Dispose();
        }
        var ct = nextCts.Token;

        var tracksSnapshot = _allTracks.ToList();
        var playlistsSnapshot = Playlists.ToList();
        string? stateDbPath = string.IsNullOrWhiteSpace(_store.ManifestDbPath)
            ? null
            : DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
        string? musicRoot = _store.MusicRoot;
        long dataVersion = _libraryDataVersion;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate)
                {
                    int coalesceMs = PrimaryNavId == "quickplay" ? 180 : 1200;
                    await Task.Delay(coalesceMs, ct).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

                var snapshot = MaterializeQuickplaySnapshot(
                    tracksSnapshot,
                    playlistsSnapshot,
                    stateDbPath,
                    musicRoot,
                    dataVersion);
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

                _pendingQuickplaySnapshot = snapshot;
                _quickplayDirty = false;

                if (PrimaryNavId == "quickplay" && _uiContext is not null)
                {
                    _uiContext.Post(_ =>
                    {
                        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested) return;
                        if (PrimaryNavId == "quickplay" && _pendingQuickplaySnapshot is { } latest)
                        {
                            ApplyQuickplaySnapshotDiff(latest);
                        }
                    }, null);
                }
            }
            catch (OperationCanceledException)
            {
                // Coalesced by a newer background materialization request.
            }
            catch (Exception ex)
            {
                App.WriteCrashLog("MainViewModel.ScheduleQuickplayBackgroundMaterialize", ex);
            }
        }, ct);
    }

    private QuickplayLookupIndex<TrackItem> GetOrBuildQuickplayIndex(
        IReadOnlyList<TrackItem> tracksSnapshot,
        long dataVersion)
    {
        lock (_quickplayIndexLock)
        {
            if (_cachedQuickplayIndex is not null && _cachedQuickplayIndexVersion == dataVersion)
            {
                return _cachedQuickplayIndex;
            }
            var built = new QuickplayLookupIndex<TrackItem>(
                tracksSnapshot,
                t => t.TrackUid,
                t => t.Album,
                t => t.WorkName,
                t => t.Genre,
                t => t.ArtistsDisplay,
                t => t.ComposersDisplay,
                t => t.ConductorsDisplay,
                t => t.AlbumDirectory,
                t => t.RelPath,
                t => t.AlbumArtist);
            _cachedQuickplayIndex = built;
            _cachedQuickplayIndexVersion = dataVersion;
            return built;
        }
    }

    private QuickplayMaterializedSnapshot MaterializeQuickplaySnapshot(
        IReadOnlyList<TrackItem> tracksSnapshot,
        IReadOnlyList<PlaylistSummary> playlistsSnapshot,
        string? stateDbPath,
        string? musicRoot,
        long dataVersion)
    {
        var index = GetOrBuildQuickplayIndex(tracksSnapshot, dataVersion);
        var seeds = new List<QuickplayTrackSeed>(tracksSnapshot.Count);
        for (int i = 0; i < tracksSnapshot.Count; i++)
        {
            seeds.Add(ToQuickplaySeed(tracksSnapshot[i]));
        }

        static List<QuickplayTileItem> ConvertCards(
            IReadOnlyList<QuickplayCardSeed> src,
            QuickplayLookupIndex<TrackItem> lookup)
        {
            var outList = new List<QuickplayTileItem>(src.Count);
            foreach (var s in src)
            {
                var tracks = new List<TrackItem>(s.TrackUids.Count);
                foreach (var u in s.TrackUids)
                {
                    if (lookup.TryGetByUid(u, out var tr))
                    {
                        tracks.Add(tr);
                    }
                }
                if (tracks.Count == 0) continue;
                outList.Add(new QuickplayTileItem(
                    s.TileId, s.Kind, s.TargetKey, s.Title, s.Subtitle, s.BadgeText, s.CoverArtPath, tracks));
            }
            return outList;
        }

        var (hist, newest, redisc) = QuickplayAggregator.BuildAll(
            seeds,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            8);
        var historyTiles = ConvertCards(hist, index);
        var newestTiles = ConvertCards(newest, index);
        var rediscTiles = ConvertCards(redisc, index);

        var pinTiles = new List<QuickplayTileItem>();
        if (!string.IsNullOrWhiteSpace(stateDbPath) && File.Exists(stateDbPath))
        {
            var pins = DesktopStateStore.ListQuickplayPins(stateDbPath);
            foreach (var pin in pins)
            {
                IReadOnlyList<TrackItem> tracks = ResolveTracksForPinIndexed(
                    pin, index, tracksSnapshot, playlistsSnapshot, musicRoot);
                string? cover = !string.IsNullOrWhiteSpace(pin.CoverPath)
                    ? pin.CoverPath
                    : tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.CoverArtPath))?.CoverArtPath;
                string badge = pin.Kind == "playlist" ? "歌单" : $"{tracks.Count} 首";
                pinTiles.Add(new QuickplayTileItem(
                    pin.PinId,
                    pin.Kind,
                    pin.TargetKey,
                    pin.Title,
                    pin.Subtitle,
                    badge,
                    cover,
                    tracks,
                    IsPinned: true));
            }
        }

        return new QuickplayMaterializedSnapshot(
            historyTiles,
            newestTiles,
            rediscTiles,
            pinTiles,
            dataVersion);
    }

    private void ApplyQuickplaySnapshotDiff(QuickplayMaterializedSnapshot snapshot)
    {
        QuickplayTileCollectionHelper.ApplyDiff(QuickplayHistory, snapshot.History);
        QuickplayTileCollectionHelper.ApplyDiff(QuickplayNewAlbums, snapshot.NewAlbums);
        QuickplayTileCollectionHelper.ApplyDiff(QuickplayRediscovery, snapshot.Rediscovery);
        HasQuickplayHistory = QuickplayHistory.Count > 0;
        QuickplayTileCollectionHelper.ApplyDiff(QuickplayPins, snapshot.Pins);
        HasQuickplayPins = QuickplayPins.Count > 0;
        HasNoQuickplayPins = !HasQuickplayPins;
        RefreshQuickplayDashboardTelemetry();
    }

    private IReadOnlyList<TrackItem> ResolveTracksForPinIndexed(
        QuickplayPinRecord pin,
        QuickplayLookupIndex<TrackItem> index,
        IReadOnlyList<TrackItem> tracksSnapshot,
        IReadOnlyList<PlaylistSummary> playlistsSnapshot,
        string? musicRoot)
    {
        if (string.Equals(pin.Kind, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            var pl = playlistsSnapshot.FirstOrDefault(p =>
                string.Equals(p.Name, pin.TargetKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.FilePath, pin.TargetKey, StringComparison.OrdinalIgnoreCase));
            if (pl is null || string.IsNullOrWhiteSpace(pl.FilePath) || !File.Exists(pl.FilePath))
            {
                return [];
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(pl.FilePath);
            if (!_playlistPinUidsCache.TryGetValue(pl.FilePath, out var cached) || cached.WriteUtc != writeUtc)
            {
                var plIndex = BuildPlaylistLibraryIndex();
                var doc = LoadPlaylistDocumentCached(pl.FilePath, plIndex, musicRoot ?? "", _libraryDataVersion);
                var uids = doc.Entries
                    .Where(e => e.IsLocalMatched && e.MatchedTrackUid is not null)
                    .Select(e => e.MatchedTrackUid!)
                    .ToList();
                cached = (writeUtc, uids);
                _playlistPinUidsCache[pl.FilePath] = cached;
            }

            var resolved = new List<TrackItem>(cached.Uids.Count);
            foreach (var uid in cached.Uids)
            {
                if (index.TryGetByUid(uid, out var tr))
                {
                    resolved.Add(tr);
                }
            }
            return resolved;
        }

        return OrderTracksForPin(index.MatchTracks(pin), pin);
    }

    private IReadOnlyList<TrackItem> ResolveTracksForPin(QuickplayPinRecord pin) =>
        ResolveTracksForPinIndexed(
            pin,
            GetOrBuildQuickplayIndex(_allTracks, _libraryDataVersion),
            _allTracks,
            Playlists,
            _store.MusicRoot);

    private static List<TrackItem> OrderTracksForPin(IEnumerable<TrackItem> matches, QuickplayPinRecord pin)
    {
        var list = matches.ToList();
        if (list.Count <= 1) return list;

        if (string.Equals(pin.Kind, "work", StringComparison.OrdinalIgnoreCase))
        {
            if (!pin.TargetKey.Contains("::", StringComparison.Ordinal))
            {
                // Legacy pure-workName pins keep only the primary recording block instead of queuing every conductor edition sequentially.
                string? firstKey = BuildTrackWorkKey(list[0]);
                if (!string.IsNullOrEmpty(firstKey))
                {
                    list = list
                        .Where(t => string.Equals(BuildTrackWorkKey(t), firstKey, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
            }
            list.Sort(CompareClassicalMovements);
            return list;
        }

        if (string.Equals(pin.Kind, "album", StringComparison.OrdinalIgnoreCase)
            || string.Equals(pin.Kind, "folder", StringComparison.OrdinalIgnoreCase))
        {
            list.Sort(CompareClassicalMovements);
        }
        return list;
    }

    private static int CompareClassicalMovements(TrackItem a, TrackItem b)
    {
        int da = a.DiscNumber > 0 ? a.DiscNumber : int.MaxValue;
        int db = b.DiscNumber > 0 ? b.DiscNumber : int.MaxValue;
        int cmp = da.CompareTo(db);
        if (cmp != 0) return cmp;
        int? movA = ResolveTrackWorkAndMovement(a).MovementNumber;
        int? movB = ResolveTrackWorkAndMovement(b).MovementNumber;
        int ma = movA is > 0 ? movA.Value : int.MaxValue;
        int mb = movB is > 0 ? movB.Value : int.MaxValue;
        cmp = ma.CompareTo(mb);
        if (cmp != 0) return cmp;
        int ta = a.TrackNumber > 0 ? a.TrackNumber : int.MaxValue;
        int tb = b.TrackNumber > 0 ? b.TrackNumber : int.MaxValue;
        cmp = ta.CompareTo(tb);
        if (cmp != 0) return cmp;
        return WorkAwareShuffleEngine.NaturalPathCompare(a.RelPath, b.RelPath);
    }

    private static void SortEntityGroupTracks(
        string subTab,
        bool showClassicalEnsembles,
        List<TrackItem> tracks,
        bool sortAlphabetical)
    {
        if (tracks.Count <= 1) return;

        bool isClassicalWorks = subTab == "classical" && !showClassicalEnsembles;
        if (isClassicalWorks)
        {
            tracks.Sort((a, b) =>
            {
                string scopeA = ResolveTrackAlbumScope(a);
                string scopeB = ResolveTrackAlbumScope(b);
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(scopeA, scopeB);
                return cmp != 0 ? cmp : CompareClassicalMovements(a, b);
            });
            return;
        }

        // Preserve contiguous work blocks across composers/conductors/artists/albums/folders instead of splitting movements alphabetically.
        var blocks = GroupTracksIntoWorkBlocks(tracks);
        foreach (var block in blocks)
        {
            if (block.Count > 1)
            {
                block.Sort(CompareClassicalMovements);
            }
        }

        if (sortAlphabetical)
        {
            blocks.Sort((a, b) =>
            {
                string labelA = string.IsNullOrWhiteSpace(a[0].WorkName) ? a[0].Title : a[0].WorkName;
                string labelB = string.IsNullOrWhiteSpace(b[0].WorkName) ? b[0].Title : b[0].WorkName;
                return StringComparer.CurrentCultureIgnoreCase.Compare(labelA, labelB);
            });
        }
        else if (subTab is "composers" or "conductors")
        {
            blocks.Sort((a, b) =>
            {
                string labelA = !string.IsNullOrWhiteSpace(a[0].WorkName) ? a[0].WorkName : a[0].Album;
                string labelB = !string.IsNullOrWhiteSpace(b[0].WorkName) ? b[0].WorkName : b[0].Album;
                int cmp = StringComparer.CurrentCultureIgnoreCase.Compare(labelA, labelB);
                if (cmp != 0) return cmp;
                string scopeA = ResolveTrackAlbumScope(a[0]);
                string scopeB = ResolveTrackAlbumScope(b[0]);
                cmp = StringComparer.OrdinalIgnoreCase.Compare(scopeA, scopeB);
                return cmp != 0 ? cmp : CompareClassicalMovements(a[0], b[0]);
            });
        }
        else if (subTab is "albums" or "folders")
        {
            blocks.Sort((a, b) => CompareClassicalMovements(a[0], b[0]));
        }

        tracks.Clear();
        foreach (var block in blocks)
        {
            tracks.AddRange(block);
        }
    }

    private static List<List<TrackItem>> GroupTracksIntoWorkBlocks(IReadOnlyList<TrackItem> tracks)
    {
        var blocks = new List<List<TrackItem>>(tracks.Count);
        var byWorkKey = new Dictionary<string, List<TrackItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
        {
            string? key = BuildTrackWorkKey(track);
            if (!string.IsNullOrEmpty(key))
            {
                if (!byWorkKey.TryGetValue(key, out var list))
                {
                    list = [];
                    byWorkKey[key] = list;
                    blocks.Add(list);
                }
                list.Add(track);
            }
            else
            {
                blocks.Add([track]);
            }
        }
        return blocks;
    }

    public void PlayQuickplayTile(QuickplayTileItem? tile)
    {
        if (tile is null) return;
        var tracks = tile.Tracks;
        if (tracks.Count == 0 && tile.IsPinned && !string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            var pins = DesktopStateStore.ListQuickplayPins(DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath));
            var match = pins.FirstOrDefault(p => p.PinId == tile.TileId);
            if (match is not null) tracks = ResolveTracksForPin(match);
        }

        var playable = tracks.Where(t => !string.IsNullOrWhiteSpace(t.FullPath)).ToList();
        if (playable.Count == 0)
        {
            Notify($"「{tile.Title}」暂无可播放本地曲目。", "warning");
            return;
        }

        if (tile.Kind == "work")
        {
            PlayClassicalRecording(playable, 0, tile.Title);
            return;
        }

        _playbackHistory.Clear();
        _djFreezeBackup = null;
        _currentFreezeToken = "";
        IsDjFreezeActive = false;
        RestoreGlobalShuffleIfLocked();
        PlaybackQueue.ReplaceAll(playable);
        _unshuffledQueueSnapshot = playable;
        if (IsShuffleEnabled && PlaybackQueue.Count > 1)
        {
            ApplyWorkAwareShuffleToQueue(playable[0]);
        }
        PlaybackQueueTitle = tile.Title;
        UpdatePlaybackQueueSummary();
        PlayTrack(PlaybackQueue[0]);
    }

    public void PinEntityGroupToQuickplay(EntityGroupItem? group)
    {
        if (group is null)
        {
            Notify("请先选择一个分组或专辑卡片。", "warning");
            return;
        }
        if (string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            Notify("请先打开本地曲库。", "warning");
            return;
        }

        string kind = SecondarySubTab switch
        {
            "albums" => "album",
            "folders" => "folder",
            "classical" when !ShowClassicalEnsembles => "work",
            "genres" => "genre",
            _ => "entity",
        };
        string targetKey = kind switch
        {
            "work" => group.Title,
            "album" when string.Equals(group.Key, "(未分配专辑)", StringComparison.Ordinal) => QuickplayPinMatcher.EmptyAlbumSentinel,
            _ => group.Key,
        };
        string pinId = $"{kind}::{targetKey.Trim().ToLowerInvariant()}";
        string? cover = group.CoverArtPath ?? group.Tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.CoverArtPath))?.CoverArtPath;

        string stateDbPath = DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
        DesktopStateStore.UpsertQuickplayPin(stateDbPath, new QuickplayPinRecord(
            PinId: pinId,
            Kind: kind,
            TargetKey: targetKey,
            Title: group.Title,
            Subtitle: group.Subtitle,
            CoverPath: cover,
            SortOrder: 0,
            PinnedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        _quickplayDirty = true;
        RefreshQuickplayCollections(force: PrimaryNavId == "quickplay");
        Notify($"已将「{group.Title}」固定到 quickplay。", "success");
    }

    public void PinPlaylistToQuickplay(PlaylistSummary? playlist)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            Notify("请先选择歌单。", "warning");
            return;
        }
        string pinId = $"playlist::{playlist.Name.Trim().ToLowerInvariant()}";
        string stateDbPath = DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
        DesktopStateStore.UpsertQuickplayPin(stateDbPath, new QuickplayPinRecord(
            PinId: pinId,
            Kind: "playlist",
            TargetKey: playlist.Name,
            Title: playlist.Name,
            Subtitle: playlist.CountBadge,
            CoverPath: null,
            SortOrder: 0,
            PinnedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        _quickplayDirty = true;
        RefreshQuickplayCollections(force: PrimaryNavId == "quickplay");
        Notify($"已将歌单「{playlist.Name}」固定到 quickplay。", "success");
    }

    [RelayCommand]
    public void PinCurrentTrackAlbumToQuickplay()
    {
        var track = CurrentTrack;
        if (track is null || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            Notify("当前无正在播放的曲目。", "warning");
            return;
        }
        bool useWork = track.IsClassical && !string.IsNullOrWhiteSpace(track.WorkName);
        bool hasAlbum = !string.IsNullOrWhiteSpace(track.Album);
        string kind = useWork ? "work" : (hasAlbum ? "album" : "track");
        string title = useWork ? track.WorkName : (hasAlbum ? track.Album : track.Title);
        string targetKey = kind switch
        {
            "work" => BuildTrackWorkKey(track) ?? title,
            "track" => track.TrackUid,
            _ => title,
        };
        string sub = string.IsNullOrWhiteSpace(track.ArtistsDisplay) ? track.ComposersDisplay : track.ArtistsDisplay;
        string pinId = $"{kind}::{targetKey.Trim().ToLowerInvariant()}";
        string stateDbPath = DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
        DesktopStateStore.UpsertQuickplayPin(stateDbPath, new QuickplayPinRecord(
            PinId: pinId,
            Kind: kind,
            TargetKey: targetKey,
            Title: title,
            Subtitle: sub,
            CoverPath: track.CoverArtPath,
            SortOrder: 0,
            PinnedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        _quickplayDirty = true;
        RefreshQuickplayCollections(force: PrimaryNavId == "quickplay");
        Notify($"已将「{title}」固定到 quickplay。", "success");
    }

    public void UnpinQuickplayItem(string? pinId)
    {
        if (string.IsNullOrWhiteSpace(pinId) || string.IsNullOrWhiteSpace(_store.ManifestDbPath)) return;
        string stateDbPath = DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
        if (DesktopStateStore.RemoveQuickplayPin(stateDbPath, pinId))
        {
            _quickplayDirty = true;
            RefreshQuickplayCollections(force: true);
            Notify("已从 quickplay 取消固定。", "info");
        }
    }

    [RelayCommand]
    private void ToggleFilterStrip()
    {
        IsFilterStripExpanded = !IsFilterStripExpanded;
        UpdateFilterDrawerState();
    }

    public void SetHasInlineTarget(bool hasTarget)
    {
        HasInspectedTrack = hasTarget || InspectedTrack is not null;
        HasNoInspectedTrack = !HasInspectedTrack;
    }

    public void ToggleTrackSort(string columnId)
    {
        if (string.IsNullOrWhiteSpace(columnId)) return;
        if (string.Equals(TrackSortColumn, columnId, StringComparison.OrdinalIgnoreCase))
        {
            TrackSortAscending = !TrackSortAscending;
        }
        else
        {
            TrackSortColumn = columnId;
            TrackSortAscending = !string.Equals(columnId, "playcount", StringComparison.OrdinalIgnoreCase);
        }
        UpdateSortHeaderLabels();
        FilteredTracks.ReplaceAll(ApplyColumnSort(FilteredTracks.ToList()));
    }

    private void UpdateSortHeaderLabels()
    {
        string Arrow(string col, string baseLabel) =>
            string.Equals(TrackSortColumn, col, StringComparison.OrdinalIgnoreCase)
                ? (TrackSortAscending ? $"{baseLabel} ↑" : $"{baseLabel} ↓")
                : baseLabel;

        HeaderTitleText = Arrow("title", "曲目 / 专辑");
        HeaderArtistText = Arrow("artist", "艺人");
        HeaderComposerText = Arrow("composer", "作曲 / 作品 · 指挥");
        HeaderYearText = Arrow("year", "年份");
        HeaderSceneText = Arrow("scene", "场景 · 情绪");
        HeaderEnergyText = Arrow("energy", "能量 · 节奏");
        HeaderPlayCountText = Arrow("playcount", "播放");
        HeaderDurationText = Arrow("duration", "时长");
    }

    private IEnumerable<TrackItem> ApplyColumnSort(IEnumerable<TrackItem> items)
    {
        var list = items.ToList();
        if (list.Count <= 1) return list;

        bool isDefaultSort = string.IsNullOrWhiteSpace(TrackSortColumn);
        int dir = isDefaultSort ? 1 : (TrackSortAscending ? 1 : -1);

        int CompareTrimmedStringsEmptyLast(string a, string b)
        {
            bool emptyA = a.Length == 0;
            bool emptyB = b.Length == 0;
            if (emptyA && emptyB) return 0;
            if (emptyA) return 1;
            if (emptyB) return -1;
            return dir * StringComparer.CurrentCultureIgnoreCase.Compare(a, b);
        }

        static int CompareNonNegativeEmptyLast(long a, long b, int sortDir)
        {
            bool zeroA = a <= 0;
            bool zeroB = b <= 0;
            if (zeroA && zeroB) return 0;
            if (zeroA) return 1;
            if (zeroB) return -1;
            return sortDir * a.CompareTo(b);
        }

        static double ScoreEnergyTempo(TrackItem t) =>
            t.TempoBpm is > 0
                ? t.TempoBpm.Value
                : (t.DjEnergy ?? "").ToLowerInvariant() switch
                {
                    "high" => 130.0,
                    "medium" => 95.0,
                    "low" => 65.0,
                    _ => -1.0,
                };

        var blocks = GroupTracksIntoWorkBlocks(list);
        foreach (var block in blocks)
        {
            if (block.Count > 1)
            {
                block.Sort(CompareClassicalMovements);
            }
        }

        if (isDefaultSort)
        {
            static string ResolvePrimaryArtistKey(TrackItem t)
            {
                if (!string.IsNullOrWhiteSpace(t.ArtistsDisplay)) return t.ArtistsDisplay.Trim();
                if (!string.IsNullOrWhiteSpace(t.AlbumArtist)) return t.AlbumArtist.Trim();
                if (!string.IsNullOrWhiteSpace(t.ConductorsDisplay)) return t.ConductorsDisplay.Trim();
                return (t.Album ?? "").Trim();
            }

            static string ResolveWorkOrAlbumKey(TrackItem t) =>
                !string.IsNullOrWhiteSpace(t.WorkName) ? t.WorkName.Trim() : (t.Album ?? "").Trim();

            var keyed = new (List<TrackItem> Block, string PrimaryArtist, string WorkOrAlbum, TrackItem Head)[blocks.Count];
            for (int i = 0; i < blocks.Count; i++)
            {
                var blk = blocks[i];
                var head = blk[0];
                keyed[i] = (blk, ResolvePrimaryArtistKey(head), ResolveWorkOrAlbumKey(head), head);
            }
            Array.Sort(keyed, (kx, ky) =>
            {
                int cmp = CompareTrimmedStringsEmptyLast(kx.PrimaryArtist, ky.PrimaryArtist);
                if (cmp != 0) return cmp;
                cmp = CompareTrimmedStringsEmptyLast(kx.WorkOrAlbum, ky.WorkOrAlbum);
                if (cmp != 0) return cmp;
                cmp = CompareClassicalMovements(kx.Head, ky.Head);
                return cmp != 0 ? cmp : StringComparer.CurrentCultureIgnoreCase.Compare(kx.Head.Title, ky.Head.Title);
            });
            for (int i = 0; i < keyed.Length; i++)
            {
                blocks[i] = keyed[i].Block;
            }
        }
        else
        {
            string col = TrackSortColumn.Trim().ToLowerInvariant();
            var keyed = new (List<TrackItem> Block, string StrKey, long NumKey, double DblKey, string TieTitle)[blocks.Count];
            for (int i = 0; i < blocks.Count; i++)
            {
                var blk = blocks[i];
                var x = blk[0];
                string strKey = "";
                long numKey = 0;
                double dblKey = -1.0;
                switch (col)
                {
                    case "title":
                        strKey = (x.Title ?? "").Trim();
                        break;
                    case "artist":
                        strKey = (x.ArtistsDisplay ?? "").Trim();
                        break;
                    case "composer":
                        strKey = (string.IsNullOrWhiteSpace(x.ComposersDisplay) ? x.WorkAndConductorSubline : x.ComposersDisplay).Trim();
                        break;
                    case "year":
                        numKey = x.Year ?? 0;
                        break;
                    case "scene":
                        strKey = (string.IsNullOrWhiteSpace(x.SceneBadge) ? x.MoodBadge : x.SceneBadge).Trim();
                        break;
                    case "energy":
                        dblKey = ScoreEnergyTempo(x);
                        break;
                    case "playcount":
                        numKey = x.EffectivePlayCount > 0 ? x.EffectivePlayCount * 10L + x.Rating : (x.Rating >= 5 ? 5L : 0L);
                        break;
                    case "duration":
                    {
                        long totalMs = 0;
                        for (int k = 0; k < blk.Count; k++) totalMs += blk[k].DurationMs;
                        numKey = totalMs;
                        break;
                    }
                }
                keyed[i] = (blk, strKey, numKey, dblKey, x.Title ?? "");
            }

            Array.Sort(keyed, (kx, ky) =>
            {
                int cmp = col switch
                {
                    "title" or "artist" or "composer" or "scene" => CompareTrimmedStringsEmptyLast(kx.StrKey, ky.StrKey),
                    "year" or "playcount" or "duration" => CompareNonNegativeEmptyLast(kx.NumKey, ky.NumKey, dir),
                    "energy" => (kx.DblKey < 0 && ky.DblKey < 0)
                        ? 0
                        : (kx.DblKey < 0 ? 1 : (ky.DblKey < 0 ? -1 : dir * kx.DblKey.CompareTo(ky.DblKey))),
                    _ => 0,
                };
                return cmp != 0 ? cmp : StringComparer.CurrentCultureIgnoreCase.Compare(kx.TieTitle, ky.TieTitle);
            });
            for (int i = 0; i < keyed.Length; i++)
            {
                blocks[i] = keyed[i].Block;
            }
        }

        var flattened = new List<TrackItem>(list.Count);
        foreach (var block in blocks)
        {
            flattened.AddRange(block);
        }
        return flattened;
    }

    private void UpdateScenesStudioAndArcTelemetry()
    {
        var clauses = new List<string>();
        if (_selectedGenres.Count > 0) clauses.Add($"genre IN [{string.Join(", ", _selectedGenres.Select(g => $"'{g}'"))}]");
        if (FilterScene != "all") clauses.Add($"scene = '{FilterScene}'");
        if (ExcludeVocal) clauses.Add("vocals != 'vocal'");
        else if (FilterVocals != "all") clauses.Add($"vocals = '{FilterVocals}'");
        if (FilterEnergy != "all") clauses.Add($"energy = '{FilterEnergy}'");
        if (FilterTempoBucket != "all") clauses.Add($"tempo = '{FilterTempoBucket}'");
        if (FilterMoodCluster != "all") clauses.Add($"mood ∈ {FilterMoodCluster}");
        string expr = clauses.Count > 0 ? string.Join(" AND ", clauses) : "ALL TRACKS (全库匹配)";
        ScenesRuleDslPreview = $"规则表达式: {expr}"
            + (ScenesTempoNullPassthrough ? " · Tempo IS NULL 放行" : " · 严格过滤空 Tempo")
            + $" · 命中 {FilteredTracks.Count} 首";

        int low = 0, med = 0, high = 0, unknown = 0;
        foreach (var t in FilteredTracks)
        {
            if (string.Equals(t.DjEnergy, "low", StringComparison.OrdinalIgnoreCase)) low++;
            else if (string.Equals(t.DjEnergy, "medium", StringComparison.OrdinalIgnoreCase)) med++;
            else if (string.Equals(t.DjEnergy, "high", StringComparison.OrdinalIgnoreCase)) high++;
            else unknown++;
        }
        ScenesEnergyDistributionText = $"当前队列能量构成: 低能量 {low} 首 · 中能量 {med} 首 · 高能量 {high} 首 · 待标注 {unknown} 首";
    }

    private void UpdateArcStateFlags()
    {
        IsArcFlat = string.Equals(SelectedEnergyArc, "flat", StringComparison.OrdinalIgnoreCase);
        IsArcAsc = string.Equals(SelectedEnergyArc, "energy_asc", StringComparison.OrdinalIgnoreCase);
        IsArcSleep = string.Equals(SelectedEnergyArc, "energy_desc_sleep", StringComparison.OrdinalIgnoreCase);
        IsArcRediscovery = string.Equals(SelectedEnergyArc, "rediscovery_90d", StringComparison.OrdinalIgnoreCase);
        IsArcWorkShuffle = string.Equals(SelectedEnergyArc, "work_shuffle", StringComparison.OrdinalIgnoreCase);
    }

    public void SetEnergyArc(string arcId)
    {
        SelectedEnergyArc = arcId switch
        {
            "energy_asc" or "energy_desc_sleep" or "rediscovery_90d" or "work_shuffle" => arcId,
            _ => "flat",
        };
    }

    [RelayCommand]
    private void PlayFilteredFromStart()
    {
        if (FilteredTracks.Count == 0)
        {
            Notify("当前结果集为空，无法播放。", "warning");
            return;
        }
        PlayFromBrowseView(FilteredTracks[0]);
    }

    public void InspectTrack(TrackItem? track)
    {
        InspectedTrack = track;
        HasInspectedTrack = track is not null;
        HasNoInspectedTrack = track is null;
        if (track is null)
        {
            InspectorHeaderTitle = "";
            InspectorHeaderSubtitle = "";
            InspectorHeaderSubline = "";
            CurrentBookletPath = null;
            HasBookletPdf = false;
            AlternateRecordings.Clear();
            HasAlternateRecordings = false;
            HasInspectedComposer = false;
            HasInspectedConductor = false;
            HasInspectedPublisher = false;
            CurrentBiographySummary = "选择任意曲目以查看本地古典乐章层级、演职员穿透与百科注释。";
            TrackChanged?.Invoke(null);
            return;
        }

        InspectorHeaderTitle = track.Title;
        InspectorHeaderSubtitle = track.ArtistsDisplay;
        InspectorHeaderSubline = track.ClassicalFourLevelSummary;
        CurrentBookletPath = track.BookletPdfPath;

        void CompleteTrackInspection()
        {
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(InspectedTrack, track)) return;
            HasBookletPdf = !string.IsNullOrWhiteSpace(track.BookletPdfPath) && File.Exists(track.BookletPdfPath);
            UpdateClassicalAndBiographyPanel(track);
            TrackChanged?.Invoke(track);
        }

        if (_uiContext is null)
        {
            CompleteTrackInspection();
            return;
        }

        lock (_inspectDebounceLock)
        {
            _inspectDebounceTimer?.Dispose();
            _inspectDebounceTimer = new System.Threading.Timer(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                _uiContext.Post(__ => CompleteTrackInspection(), null);
            }, null, 80, Timeout.Infinite);
        }
    }

    private void RestartLibraryFileWatcher(string? musicRoot)
    {
        Interlocked.Exchange(ref _libraryWatcher, null)?.Dispose();

        if (!EnableAutoWatchLibrary)
        {
            FileWatcherStatusText = "实时监测已关闭（可随时点击「重建曲库索引」手动同步）。";
            return;
        }
        if (string.IsNullOrWhiteSpace(musicRoot) || !LongPathHelper.DirectoryExists(musicRoot))
        {
            FileWatcherStatusText = "等待打开曲库后启动实时监测...";
            return;
        }

        try
        {
            _libraryWatcher = new LibraryFileWatcherService(musicRoot, changed => OnLibraryFilesChangedAsync(musicRoot, changed));
            FileWatcherStatusText = $"实时监测运行中（{musicRoot}）：自动同步新增、移动、重命名或删除的曲目与歌单。";
        }
        catch (Exception ex)
        {
            FileWatcherStatusText = $"实时监测启动失败：{ex.Message}";
        }
    }

    private async Task OnLibraryFilesChangedAsync(string expectedRoot, IReadOnlyList<string> changedPaths)
    {
        if (!EnableAutoWatchLibrary) return;
        if (IsBusy || Volatile.Read(ref _curationWriteInProgress) > 0)
        {
            _libraryWatcher?.RequeuePaths(changedPaths, 2500);
            return;
        }
        if (!string.Equals(_store.MusicRoot, expectedRoot, StringComparison.OrdinalIgnoreCase)) return;

        var loaded = await Task.Run(() =>
        {
            _store.ScanAndBuildManifestIfMissing(expectedRoot, forceRebuild: true, fastMode: true);
            return _store.LoadFromMusicRoot(expectedRoot).ToList();
        }).ConfigureAwait(false);

        void ApplyWatcherUiUpdate()
        {
            if (!EnableAutoWatchLibrary
                || Volatile.Read(ref _curationWriteInProgress) > 0
                || !string.Equals(_store.MusicRoot, expectedRoot, StringComparison.OrdinalIgnoreCase))
                return;

            _allTracks = loaded;
            BumpLibraryDataVersion();
            UpdateClassicalAdaptiveState();
            RefreshInboxAuditCounts();
            TriggerFilterRefresh();
            _ = RefreshStagingProposalsAsync(immediate: false);
            RefreshPlaylists();

            FileWatcherStatusText =
                $"实时监测运行中 · 最近自动同步 {DateTime.Now:HH:mm:ss}（捕获 {changedPaths.Count} 处变更，当前共 {_allTracks.Count:N0} 首）";
            StatusMessage = $"曲库文件自动监测：已同步 {changedPaths.Count} 处变更，当前共 {_allTracks.Count:N0} 首曲目。";
        }

        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
            _uiContext.Post(_ => ApplyWatcherUiUpdate(), null);
        else
            ApplyWatcherUiUpdate();
    }

}
