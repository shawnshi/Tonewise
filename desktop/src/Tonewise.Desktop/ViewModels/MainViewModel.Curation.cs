using System.Collections.ObjectModel;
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
    [RelayCommand]
    private async Task RunFillMissingScanAsync()
    {
        if (_allTracks.Count == 0)
        {
            StatusMessage = "请先打开曲库，再扫描规则缺口。";
            return;
        }
        BeginBusy("正在扫描曲库元数据缺口 (Fill-Missing)...");
        try
        {
            var snapshot = _allTracks.ToList();
            int added = await Task.Run(() => _store.ScanMissingMetadataAndEnqueue(snapshot));
            RefreshStagingProposals();
            Notify($"扫描完成：新增 {added} 条待审提案。", "success");
        }
        catch (Exception ex)
        {
            Notify($"扫描规则缺口失败: {ex.Message}", "error");
        }
        finally
        {
            EndBusy();
        }
    }

    private sealed record CurationUndoRecord(
        IReadOnlyList<string> BatchIds,
        IReadOnlyList<string> TrackUids,
        IReadOnlyDictionary<string, Dictionary<string, string?>> ForwardUpdatesByTrack,
        string Description);

    private readonly List<string> _lastCommitBatchIds = [];
    private readonly Stack<CurationUndoRecord> _undoStack = new();
    private readonly Stack<CurationUndoRecord> _redoStack = new();
    private readonly SemaphoreSlim _curationWriteGate = new(1, 1);
    private int _curationWriteInProgress;
    private CancellationTokenSource? _stagingRefreshCts;
    private const int MaxCurationUndoDepth = 50;

    public bool CanUndoCuration => _undoStack.Count > 0;
    public bool CanRedoCuration => _redoStack.Count > 0;

    public event Action? TracksUpdatingInPlace;
    public event Action<IReadOnlyCollection<string>>? TracksUpdatedInPlace;

    private void PushUndoRecord(CurationUndoRecord record)
    {
        if (record.BatchIds.Count == 0 || record.TrackUids.Count == 0) return;
        _undoStack.Push(record);
        while (_undoStack.Count > MaxCurationUndoDepth)
        {
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = MaxCurationUndoDepth - 1; i >= 0; i--)
            {
                _undoStack.Push(items[i]);
            }
        }
        _redoStack.Clear();
        NotifyUndoRedoStateChanged();
    }

    private void NotifyUndoRedoStateChanged()
    {
        OnPropertyChanged(nameof(CanUndoCuration));
        OnPropertyChanged(nameof(CanRedoCuration));
    }

    private IDisposable? SuppressWatcherForUids(IReadOnlyCollection<string> uids)
    {
        if (_libraryWatcher is null) return null;
        var uidSet = uids as HashSet<string> ?? new HashSet<string>(uids, StringComparer.Ordinal);
        var paths = _allTracks
            .Where(t => uidSet.Contains(t.TrackUid) && !string.IsNullOrWhiteSpace(t.FullPath))
            .Select(t => t.FullPath);
        _libraryWatcher.SuppressPathsTemporarily(paths, 5000);
        return _libraryWatcher.SuspendWatching();
    }

    private string[] GetPlayingPathsToSuspend(IReadOnlyCollection<string> uids)
    {
        if (CurrentTrack is null || string.IsNullOrWhiteSpace(CurrentTrack.FullPath)) return [];
        foreach (string uid in uids)
        {
            if (string.Equals(uid, CurrentTrack.TrackUid, StringComparison.Ordinal))
            {
                return [CurrentTrack.FullPath];
            }
        }
        return [];
    }

    public (int ApprovedCount, int PendingCount) GetStagingCounts() =>
        _store.GetStagingDiffStore()?.GetPendingProposalCounts() ?? (0, 0);

    public int GetHighConfidencePendingCount() =>
        _store.GetStagingDiffStore()?.CountPendingAtOrAbove(0.80) ?? 0;

    [RelayCommand]
    private async Task CommitStagingBatchAsync()
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null)
        {
            StatusMessage = "请先加载含 .tonewise/manifest.db 的音乐目录。";
            return;
        }
        if (IsBusy)
        {
            Notify("已有后台任务在执行，请等待完成或取消后再提交。", "warning");
            return;
        }

        var (approvedCount, pendingCount) = await Task.Run(() => diffStore.GetPendingProposalCounts());
        if (approvedCount == 0 && pendingCount == 0)
        {
            Notify("待审队列为空，没有可应用的变更。", "warning");
            return;
        }

        // Approved present: drain ALL explicitly approved items batch-by-batch (up to 500 proposals / 25 files per batch).
        // None approved: apply a single bounded batch of up to 200 high-confidence (>=80%) items.
        bool approvedMode = approvedCount > 0;
        double threshold = approvedMode ? 1.01 : 0.80;
        int maxProps = approvedMode ? 500 : 200;
        const int maxFiles = 25;
        int maxIterations = approvedMode ? Math.Max(1, approvedCount) : 1;

        var token = BeginBusy(
            approvedMode ? $"正在应用 {approvedCount} 条已批准变更..." : "未批准单条，正在应用最多 200 条高置信度变更...",
            indeterminate: false,
            cancellable: approvedMode && approvedCount > maxFiles);

        int committedTotal = 0;
        int filesTotal = 0;
        int batchIndex = 0;
        var batchIds = new List<string>();
        var committedUidSet = new HashSet<string>(StringComparer.Ordinal);
        var physicalFailures = new List<string>();
        bool cancelled = false;
        bool gateHeld = false;
        try
        {
            await _curationWriteGate.WaitAsync(token);
            Interlocked.Increment(ref _curationWriteInProgress);
            gateHeld = true;

            while (batchIndex < maxIterations)
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var candidateUids = await Task.Run(() => diffStore.GetCommitCandidateTrackUids(threshold, maxProps));
                if (candidateUids.Count == 0) break;

                double pct = approvedMode ? Math.Min(99.0, 100.0 * committedTotal / Math.Max(1, approvedCount)) : 0.0;
                ReportBusyProgress(pct, $"正在应用第 {batchIndex + 1} 批变更（已完成 {committedTotal}/{approvedCount} 条）...");

                var suspendPaths = CurrentTrack is not null
                    && !string.IsNullOrWhiteSpace(CurrentTrack.FullPath)
                    && candidateUids.Contains(CurrentTrack.TrackUid, StringComparer.Ordinal)
                        ? new[] { CurrentTrack.FullPath }
                        : Array.Empty<string>();

                CurationCommitResult result;
                using (SuppressWatcherForUids(candidateUids))
                using (_engine.SuspendIfPlayingFile(suspendPaths))
                {
                    result = await Task.Run(() => diffStore.CommitApprovedBatch(
                        customBatchId: null,
                        autoApproveThreshold: threshold,
                        maxProposals: maxProps,
                        maxPhysicalFiles: maxFiles));
                }

                if (result.PhysicalWriteFailures is { Count: > 0 })
                {
                    physicalFailures.AddRange(result.PhysicalWriteFailures);
                }
                if (result.CommittedCount == 0) break;
                committedTotal += result.CommittedCount;
                filesTotal += result.PhysicalFilesUpdated;
                batchIds.Add(result.BatchId);
                LastCommittedBatchId = result.BatchId;

                if (!string.IsNullOrWhiteSpace(_store.MusicRoot))
                {
                    var uidsToRefresh = result.CommittedTrackUids is { Count: > 0 } ? result.CommittedTrackUids : candidateUids;
                    foreach (string uid in uidsToRefresh) committedUidSet.Add(uid);
                    string root = _store.MusicRoot;
                    var refreshedMap = await Task.Run(() => _store.LoadTracksByUids(root, uidsToRefresh));
                    RefreshTracksFromPartialMap(refreshedMap);
                }
                batchIndex++;
            }
            ReportBusyProgress(100.0);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            RefreshStagingProposals();
            Notify($"应用变更失败（已完成 {committedTotal} 条）: {ex.Message}", "error");
            EndBusy();
            return;
        }
        finally
        {
            if (gateHeld)
            {
                Interlocked.Decrement(ref _curationWriteInProgress);
                _curationWriteGate.Release();
            }
        }

        if (batchIds.Count > 0)
        {
            _lastCommitBatchIds.Clear();
            _lastCommitBatchIds.AddRange(batchIds);
            PushUndoRecord(new CurationUndoRecord(
                batchIds.ToList(),
                committedUidSet.ToList(),
                new Dictionary<string, Dictionary<string, string?>>(),
                $"应用待审队列 ({committedTotal} 条)"));
        }
        RefreshStagingProposals();
        EndBusy();

        if (physicalFailures.Count > 0)
        {
            Notify($"部分物理文件写入失败（已保留待审状态，成功 {committedTotal} 条）：{physicalFailures[0]}", "warning");
        }
        else if (committedTotal == 0)
        {
            Notify("没有可应用的变更：请先批准至少一条提案。", "warning");
        }
        else if (cancelled)
        {
            Notify($"已取消：完成 {batchIds.Count} 批，应用 {committedTotal} 条变更（写回 {filesTotal} 个文件）。可「撤回上一批次」整体回滚。", "warning");
        }
        else
        {
            Notify($"已应用 {committedTotal} 条变更，共 {batchIds.Count} 批（写回 {filesTotal} 个文件）。", "success");
        }
    }

    [RelayCommand]
    private async Task ApproveAllHighConfidenceAsync()
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null) return;
        int approved = await Task.Run(() => diffStore.ApproveAllHighConfidence(0.80));
        RefreshStagingProposals();
        if (approved > 0)
            Notify($"已批准 {approved} 条高置信度 (≥80%) 提案，点击「应用已批准的变更」开始分批写入。", "success");
        else
            Notify("当前没有置信度 ≥80% 的待审提案。", "warning");
    }

    [RelayCommand]
    private async Task ClearPendingStagingAsync()
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null) return;
        int removed = await Task.Run(() => diffStore.ClearPendingProposals());
        RefreshStagingProposals();
        Notify($"已清除 {removed} 条待审/已驳回提案（已批准的提案保留）。", "success");
    }

    [RelayCommand]
    private async Task RollbackLastBatchAsync()
    {
        if (_undoStack.Count > 0)
        {
            await UndoLastCurationAsync();
            return;
        }
        var diffStore = _store.GetStagingDiffStore();
        var ids = _lastCommitBatchIds.Count > 0
            ? _lastCommitBatchIds.ToList()
            : (string.IsNullOrWhiteSpace(LastCommittedBatchId) ? [] : new List<string> { LastCommittedBatchId });
        if (diffStore is null || ids.Count == 0)
        {
            Notify("没有可撤回的变更批次。", "warning");
            return;
        }

        int restored = 0;
        var affectedUids = new HashSet<string>(StringComparer.Ordinal);
        var suspendPaths = CurrentTrack is not null && !string.IsNullOrWhiteSpace(CurrentTrack.FullPath)
            ? new[] { CurrentTrack.FullPath }
            : Array.Empty<string>();
        await _curationWriteGate.WaitAsync();
        Interlocked.Increment(ref _curationWriteInProgress);
        try
        {
            using (_libraryWatcher?.SuspendWatching())
            using (_engine.SuspendIfPlayingFile(suspendPaths))
            {
                var rollbackResults = await Task.Run(() =>
                {
                    var list = new List<RollbackBatchResult>(ids.Count);
                    for (int i = ids.Count - 1; i >= 0; i--)
                    {
                        list.Add(diffStore.RollbackBatchDetailed(ids[i]));
                    }
                    return list;
                });
                foreach (var r in rollbackResults)
                {
                    restored += r.RolledBackCount;
                    foreach (string uid in r.AffectedTrackUids) affectedUids.Add(uid);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _curationWriteInProgress);
            _curationWriteGate.Release();
        }
        _lastCommitBatchIds.Clear();
        LastCommittedBatchId = null;
        if (!string.IsNullOrWhiteSpace(_store.MusicRoot) && affectedUids.Count > 0)
        {
            string root = _store.MusicRoot;
            var uidList = affectedUids.ToList();
            var refreshedMap = await Task.Run(() => _store.LoadTracksByUids(root, uidList));
            ApplyRefreshedTracksInPlace(refreshedMap, editedFields: null);
        }
        await RefreshStagingProposalsAsync();
        Notify($"已撤回 {ids.Count} 个批次共 {restored} 项标签变更。", "success");
    }

    [RelayCommand]
    public async Task UndoLastCurationAsync()
    {
        if (_undoStack.Count == 0)
        {
            if (_lastCommitBatchIds.Count > 0 || !string.IsNullOrWhiteSpace(LastCommittedBatchId))
            {
                await RollbackLastBatchAsync();
            }
            else
            {
                StatusMessage = "没有可撤销的元数据修改。";
            }
            return;
        }

        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot)) return;

        var record = _undoStack.Pop();
        NotifyUndoRedoStateChanged();

        int restored = 0;
        var affectedUids = new HashSet<string>(record.TrackUids, StringComparer.Ordinal);
        var mergedForward = new Dictionary<string, Dictionary<string, string?>>(StringComparer.Ordinal);

        await _curationWriteGate.WaitAsync();
        Interlocked.Increment(ref _curationWriteInProgress);
        try
        {
            using (SuppressWatcherForUids(record.TrackUids))
            using (_engine.SuspendIfPlayingFile(GetPlayingPathsToSuspend(record.TrackUids)))
            {
                var rollbackResults = await Task.Run(() =>
                {
                    var list = new List<RollbackBatchResult>(record.BatchIds.Count);
                    for (int i = record.BatchIds.Count - 1; i >= 0; i--)
                    {
                        list.Add(diffStore.RollbackBatchDetailed(record.BatchIds[i]));
                    }
                    return list;
                });

                foreach (var r in rollbackResults)
                {
                    restored += r.RolledBackCount;
                    foreach (string uid in r.AffectedTrackUids) affectedUids.Add(uid);
                    foreach (var (uid, fwd) in r.ForwardUpdatesByTrack)
                    {
                        if (!mergedForward.TryGetValue(uid, out var existing))
                        {
                            existing = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                            mergedForward[uid] = existing;
                        }
                        foreach (var (k, v) in fwd) existing[k] = v;
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _curationWriteInProgress);
            _curationWriteGate.Release();
        }

        if (restored > 0)
        {
            var finalForward = mergedForward.Count > 0 ? mergedForward : record.ForwardUpdatesByTrack;
            _redoStack.Push(record with
            {
                TrackUids = affectedUids.ToList(),
                ForwardUpdatesByTrack = finalForward,
            });
            NotifyUndoRedoStateChanged();

            string root = _store.MusicRoot;
            var refreshedMap = await Task.Run(() => _store.LoadTracksByUids(root, affectedUids.ToList()));
            ApplyRefreshedTracksInPlace(refreshedMap, editedFields: null);
            _ = RefreshStagingProposalsAsync();
            StatusMessage = $"已撤销：{record.Description}（恢复 {restored} 项字段）";
            Notify(StatusMessage, "info");
        }
        else
        {
            StatusMessage = "当前批次已不可撤回。";
        }
    }

    [RelayCommand]
    public async Task RedoLastCurationAsync()
    {
        if (_redoStack.Count == 0)
        {
            StatusMessage = "没有可重做的元数据修改。";
            return;
        }

        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot)) return;

        var record = _redoStack.Pop();
        NotifyUndoRedoStateChanged();

        var newBatchIds = new List<string>();
        var affectedUids = new HashSet<string>(StringComparer.Ordinal);
        int committed = 0;

        await _curationWriteGate.WaitAsync();
        Interlocked.Increment(ref _curationWriteInProgress);
        try
        {
            using (SuppressWatcherForUids(record.TrackUids))
            using (_engine.SuspendIfPlayingFile(GetPlayingPathsToSuspend(record.TrackUids)))
            {
                var results = await Task.Run(() =>
                {
                    var list = new List<CurationCommitResult>();
                    // Group tracks sharing identical field updates into single batches to preserve undo granularity
                    var groups = StagingDiffStore.GroupForwardUpdatesBySignature(record.ForwardUpdatesByTrack);
                    foreach (var (groupUids, groupUpdates) in groups)
                    {
                        list.Add(diffStore.ApplyDirectCuratedEdits(groupUids, groupUpdates, batchPrefix: "batch-redo"));
                    }
                    return list;
                });

                foreach (var r in results)
                {
                    if (r.CommittedCount > 0)
                    {
                        committed += r.CommittedCount;
                        newBatchIds.Add(r.BatchId);
                        if (r.CommittedTrackUids is not null)
                        {
                            foreach (string uid in r.CommittedTrackUids) affectedUids.Add(uid);
                        }
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _curationWriteInProgress);
            _curationWriteGate.Release();
        }

        if (newBatchIds.Count > 0)
        {
            LastCommittedBatchId = newBatchIds[^1];
            _undoStack.Push(record with
            {
                BatchIds = newBatchIds,
                TrackUids = affectedUids.ToList(),
            });
            NotifyUndoRedoStateChanged();

            string root = _store.MusicRoot;
            var refreshedMap = await Task.Run(() => _store.LoadTracksByUids(root, affectedUids.ToList()));
            ApplyRefreshedTracksInPlace(refreshedMap, editedFields: null);
            _ = RefreshStagingProposalsAsync();
            StatusMessage = $"已重做：{record.Description}（重新应用 {committed} 项字段）";
            Notify(StatusMessage, "info");
        }
    }

    private void RefreshTracksFromPartialMap(
        IReadOnlyDictionary<string, TrackItem> refreshedMap,
        IReadOnlyCollection<string>? editedFields = null)
    {
        ApplyRefreshedTracksInPlace(refreshedMap, editedFields);
    }

    private void ApplyRefreshedTracksInPlace(
        IReadOnlyDictionary<string, TrackItem> refreshedMap,
        IReadOnlyCollection<string>? editedFields)
    {
        if (refreshedMap.Count == 0) return;

        string? inspectedUid = InspectedTrack?.TrackUid;

        for (int i = 0; i < _allTracks.Count; i++)
        {
            if (refreshedMap.TryGetValue(_allTracks[i].TrackUid, out var updatedItem))
            {
                _allTracks[i] = updatedItem;
            }
        }
        for (int i = 0; i < PlaybackQueue.Count; i++)
        {
            if (refreshedMap.TryGetValue(PlaybackQueue[i].TrackUid, out var updatedQ))
            {
                PlaybackQueue[i] = updatedQ;
            }
        }
        bool isDbOnlyMetadataEdit = editedFields is { Count: > 0 }
            && !StagingDiffStore.RequiresPhysicalFileSuspension(editedFields);
        if (CurrentTrack is not null && refreshedMap.TryGetValue(CurrentTrack.TrackUid, out var refreshedCurrent))
        {
            CurrentTrack = refreshedCurrent;
        }
        if (!isDbOnlyMetadataEdit)
        {
            UpdateClassicalAdaptiveState();
            if (PrimaryNavId == "studio" && SecondarySubTab == "inbox")
            {
                RefreshInboxAuditCounts();
            }
            RefreshNowPlayingClassicalActions();
        }
        BumpLibraryDataVersion(structuralChange: !isDbOnlyMetadataEdit);

        if (isDbOnlyMetadataEdit)
        {
            ReplaceFilteredTracksInPlace(refreshedMap);
        }
        else if (IsNavClassicalWorks)
        {
            RebuildClassicalHierarchyIndex();
        }
        else if (IsEntityBrowserVisible)
        {
            if (RequiresEntityGroupRebuild(editedFields))
            {
                TracksUpdatingInPlace?.Invoke();
                try
                {
                    RebuildEntityGroups();
                }
                finally
                {
                    TracksUpdatedInPlace?.Invoke(refreshedMap.Keys.ToList());
                }
            }
            else
            {
                ReplaceFilteredTracksInPlace(refreshedMap);
            }
        }
        else if (CanUpdateFilteredTracksInPlace(editedFields))
        {
            ReplaceFilteredTracksInPlace(refreshedMap);
        }
        else if (IsViewingPlaylist && SelectedPlaylist is not null && PrimaryNavId == "collection" && SecondarySubTab == "playlists")
        {
            LoadPlaylistTracksIntoView(SelectedPlaylist);
        }
        else
        {
            ApplyFiveDimFilter();
        }

        if (inspectedUid is not null && refreshedMap.TryGetValue(inspectedUid, out var refreshedInspected))
        {
            InspectTrack(refreshedInspected);
        }
    }

    private void ReplaceFilteredTracksInPlace(IReadOnlyDictionary<string, TrackItem> refreshedMap)
    {
        TracksUpdatingInPlace?.Invoke();
        var updatedUids = new List<string>(refreshedMap.Count);
        for (int i = 0; i < FilteredTracks.Count; i++)
        {
            if (refreshedMap.TryGetValue(FilteredTracks[i].TrackUid, out var updated))
            {
                FilteredTracks[i] = updated;
                updatedUids.Add(updated.TrackUid);
            }
        }
        TracksUpdatedInPlace?.Invoke(updatedUids);
    }

    internal bool CanUpdateFilteredTracksInPlace(IReadOnlyCollection<string>? editedFields)
    {
        if (IsViewingPlaylist && PrimaryNavId == "collection" && SecondarySubTab == "playlists")
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            return false;
        }
        if (LibraryNavMode != "all")
        {
            return false;
        }
        if (!string.Equals(FilterScene, "all", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(FilterVocals, "all", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(FilterEnergy, "all", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(FilterTempoBucket, "all", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(FilterMoodCluster, "all", StringComparison.OrdinalIgnoreCase)
            || _selectedGenres.Count > 0
            || ExcludeVocal
            || !string.Equals(SelectedEnergyArc, "flat", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (editedFields is null || string.IsNullOrWhiteSpace(TrackSortColumn))
        {
            return string.IsNullOrWhiteSpace(TrackSortColumn);
        }
        return !SortColumnAffectedByFields(TrackSortColumn, editedFields);
    }

    private static bool SortColumnAffectedByFields(string sortColumn, IReadOnlyCollection<string> editedFields)
    {
        var norm = editedFields.Select(f => f.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        return sortColumn.Trim().ToLowerInvariant() switch
        {
            "title" => norm.Contains("title") || norm.Contains("album"),
            "artist" => norm.Contains("artists_json") || norm.Contains("artist"),
            "composer" => norm.Contains("composers_json") || norm.Contains("composer") || norm.Contains("conductors_json") || norm.Contains("conductor") || norm.Contains("work_name"),
            "year" => norm.Contains("year"),
            "scene" => norm.Contains("dj_scene_json") || norm.Contains("dj_scene") || norm.Contains("mood_json") || norm.Contains("mood"),
            "energy" => norm.Contains("dj_energy") || norm.Contains("tempo_bpm") || norm.Contains("tempo_bucket"),
            "playcount" => false,
            "duration" => false,
            _ => true,
        };
    }

    private static bool RequiresEntityGroupRebuild(IReadOnlyCollection<string>? editedFields)
    {
        if (editedFields is null) return true;
        foreach (string f in editedFields)
        {
            string k = f.Trim().ToLowerInvariant();
            if (k is "artists_json" or "artist" or "album" or "genre" or "composers_json" or "composer" or "conductors_json" or "conductor" or "work_name")
                return true;
        }
        return false;
    }

    public void ApproveProposal(string proposalId, bool approved)
    {
        _store.GetStagingDiffStore()?.SetProposalApproval(proposalId, approved);
        RefreshStagingProposals();
    }

    [RelayCommand]
    private async Task RebuildLibraryManifestAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            StatusMessage = "请先打开曲库。";
            return;
        }
        string root = _store.MusicRoot;
        StatusMessage = $"正在扫描曲库：{root}";
        BeginBusy($"正在重建本地指纹库 {root} ...");
        try
        {
            using var _watchGuard = _libraryWatcher?.SuspendWatching();
            await _store.ScanAndBuildManifestIfMissingAsync(root, forceRebuild: true, fastMode: true);
            _allTracks = await Task.Run(() => _store.LoadFromMusicRoot(root).ToList());
            UpdateClassicalAdaptiveState();
            RefreshInboxAuditCounts();
            RefreshPlaylists();
            TriggerFilterRefresh();
            RefreshStagingProposals();
            RefreshSettingsRackAndStorageTelemetry();
            StatusMessage = $"已重建指纹库并索引 {_allTracks.Count:N0} 首曲目。";
            Notify($"曲库索引重建完成：共 {_allTracks.Count:N0} 首曲目。", "success");
        }
        catch (Exception ex)
        {
            StatusMessage = $"重建指纹库失败：{ex.Message}";
            Notify(StatusMessage, "error");
        }
        finally
        {
            EndBusy();
        }
    }

    private FolderOrganizePlan? _pendingOrganizePlan;

    public async Task<FolderOrganizeSummary?> PreviewOrganizeLibraryFoldersAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            StatusMessage = "请先打开曲库。";
            Notify("请先打开曲库，再执行文件夹整理。", "warning");
            return null;
        }

        string root = _store.MusicRoot;
        string dbPath = _store.ManifestDbPath;
        var plan = await Task.Run(() => LibraryFolderOrganizerService.BuildOrganizePlan(root, dbPath));
        _pendingOrganizePlan = plan;
        return plan.Summary;
    }

    [RelayCommand]
    private async Task OrganizeLibraryFoldersAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            StatusMessage = "请先打开曲库。";
            Notify("请先打开曲库，再执行文件夹整理。", "warning");
            return;
        }
        if (IsBusy)
        {
            Notify("已有后台任务在执行，请等待完成后再执行文件夹整理。", "warning");
            return;
        }

        string root = _store.MusicRoot;
        string dbPath = _store.ManifestDbPath;
        FolderOrganizePlan? cachedPlan = Interlocked.Exchange(ref _pendingOrganizePlan, null);

        BeginBusy("正在按 <Album Artist>\\<Album>\\<Disc-Track#> <Title> 整理曲库文件夹...");
        try
        {
            using var _watchGuard = _libraryWatcher?.SuspendWatching();

            string normRoot = LongPathHelper.StripExtendedPrefix(Path.GetFullPath(root)).TrimEnd('\\', '/');
            long currentDbMtimeTicks = 0;
            try { currentDbMtimeTicks = File.GetLastWriteTimeUtc(dbPath).Ticks; } catch { }

            bool canReusePlan = cachedPlan is not null
                && string.Equals(cachedPlan.MusicRoot, normRoot, StringComparison.OrdinalIgnoreCase)
                && string.Equals(cachedPlan.ManifestDbPath, dbPath, StringComparison.OrdinalIgnoreCase)
                && (DateTime.UtcNow - cachedPlan.CreatedUtc) < TimeSpan.FromSeconds(60)
                && cachedPlan.ManifestMtimeUtcTicks == currentDbMtimeTicks;

            var plan = canReusePlan
                ? cachedPlan!
                : await Task.Run(() => LibraryFolderOrganizerService.BuildOrganizePlan(root, dbPath));

            var execRes = await Task.Run(() =>
            {
                using var _ = plan.PlannedMoves.Count > 0
                    ? _engine.SuspendIfPlayingFile(plan.PlannedMoves.Select(m => m.SourceFull))
                    : null;
                return LibraryFolderOrganizerService.ExecuteOrganizePlan(plan);
            });

            var res = execRes.Summary;
            PlaylistBatchRematchSummary rematchSummary = new(0, 0, 0, 0, 0, 0);

            if (res.MovedCount > 0 || res.StaleRemovedCount > 0)
            {
                var currentSnapshot = _allTracks;
                var removedSet = new HashSet<string>(execRes.RemovedStaleUids, StringComparer.Ordinal);
                var movedByUid = execRes.AppliedMoves.ToDictionary(m => m.Uid, StringComparer.Ordinal);

                var patchedTracks = await Task.Run(() =>
                {
                    var targetAssets = new Dictionary<string, (string? Cover, string? Booklet)>(StringComparer.OrdinalIgnoreCase);
                    var assetCacheRows = new List<(string AlbumDir, long DirMtimeMs, string? CoverPath, string? BookletPath)>();

                    foreach (var move in execRes.AppliedMoves)
                    {
                        if (string.IsNullOrWhiteSpace(move.TargetDir) || targetAssets.ContainsKey(move.TargetDir))
                            continue;
                        var assets = LibraryStore.DiscoverAlbumAssets(move.TargetDir, root);
                        targetAssets[move.TargetDir] = assets;
                        if (assets.Cover is not null || assets.Booklet is not null)
                        {
                            long dirMt = 0;
                            try
                            {
                                string ioDir = LongPathHelper.ToExtendedIfLong(move.TargetDir);
                                if (Directory.Exists(ioDir))
                                    dirMt = new DateTimeOffset(Directory.GetLastWriteTimeUtc(ioDir)).ToUnixTimeMilliseconds();
                            }
                            catch { }
                            assetCacheRows.Add((move.TargetDir, dirMt, assets.Cover, assets.Booklet));
                        }
                    }

                    if (assetCacheRows.Count > 0)
                    {
                        try
                        {
                            string stateDbPath = DesktopStateStore.ResolveStateDbPath(dbPath);
                            DesktopStateStore.UpsertAlbumAssetCache(stateDbPath, assetCacheRows);
                        }
                        catch { }
                    }

                    var nextList = new List<TrackItem>(currentSnapshot.Count);
                    foreach (var track in currentSnapshot)
                    {
                        if (removedSet.Contains(track.TrackUid))
                            continue;

                        if (movedByUid.TryGetValue(track.TrackUid, out var move))
                        {
                            targetAssets.TryGetValue(move.TargetDir, out var assets);
                            string updatedArtist = string.IsNullOrWhiteSpace(track.AlbumArtist)
                                ? move.NewAlbumArtist
                                : track.AlbumArtist;
                            nextList.Add(track with
                            {
                                RelPath = move.TargetRelPosix,
                                FullPath = move.TargetFull,
                                AlbumDirectory = move.TargetDir,
                                AlbumArtist = updatedArtist,
                                CoverArtPath = assets.Cover ?? track.CoverArtPath,
                                BookletPdfPath = assets.Booklet ?? track.BookletPdfPath,
                            });
                        }
                        else
                        {
                            nextList.Add(track);
                        }
                    }

                    nextList.Sort(static (a, b) =>
                    {
                        int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Album, b.Album);
                        return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.RelPath, b.RelPath);
                    });
                    return nextList;
                });

                _allTracks = patchedTracks;
                if (CurrentTrack is not null && movedByUid.ContainsKey(CurrentTrack.TrackUid))
                {
                    var rebound = _allTracks.FirstOrDefault(t => string.Equals(t.TrackUid, CurrentTrack.TrackUid, StringComparison.Ordinal));
                    if (rebound is not null)
                    {
                        CurrentTrack = rebound;
                    }
                }

                var libRefs = GetLibraryRefs();
                rematchSummary = await Task.Run(() => PlaylistStore.RematchAllPlaylists(root, libRefs));
                BumpLibraryDataVersion();
                UpdateClassicalAdaptiveState();
                RefreshPlaylists();
                TriggerFilterRefresh();
                RefreshStagingProposals();
            }

            string rematchNote = rematchSummary.PlaylistsUpdated > 0
                ? $"，同步修复 {rematchSummary.PlaylistsUpdated} 个歌单（新匹配 +{rematchSummary.NewlyMatchedCount}，路径修复 {rematchSummary.PathRepairedCount}）"
                : "";
            StorageOrganizeStatus =
                $"整理完成：检查 {res.TotalChecked:N0} 首，迁移规范 {res.MovedCount:N0} 首（收敛超长路径 {res.LongPathFixedCount:N0} 首），清理失效索引 {res.StaleRemovedCount:N0} 条，已规范跳过 {res.SkippedCount:N0} 首{rematchNote}。";
            StatusMessage = StorageOrganizeStatus;
            Notify(StorageOrganizeStatus, res.MovedCount > 0 || res.StaleRemovedCount > 0 || rematchSummary.PlaylistsUpdated > 0 ? "success" : "info");
        }
        catch (Exception ex)
        {
            StorageOrganizeStatus = $"文件夹整理失败：{ex.Message}";
            StatusMessage = StorageOrganizeStatus;
            Notify(StorageOrganizeStatus, "error");
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand]
    private async Task FetchMissingCoversForLibraryAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || _allTracks.Count == 0)
        {
            StatusMessage = "请先打开曲库，再补全缺失封面。";
            return;
        }
        if (IsBusy)
        {
            Notify("已有后台任务在执行，请等待完成后再抓取封面。", "warning");
            return;
        }

        string root = _store.MusicRoot;
        string tonewiseDir = Path.Combine(root, ".tonewise");
        string? lfmApiKey = LastFmAccountConfig.Load(tonewiseDir)?.ApiKey;
        var coverService = new CoverArtWaterfallService();
        var trackSnapshot = _allTracks.ToList();
        var token = BeginBusy("正在扫描曲库缺失封面专辑...", indeterminate: true, cancellable: true);
        BatchCoverFetchSummary summary;
        try
        {
            var albumRequests = await Task.Run(() => BuildMissingAlbumCoverRequests(trackSnapshot), token);
            if (albumRequests.Count == 0)
            {
                Notify("当前曲库所有专辑目录均已有封面，无需抓取。", "info");
                return;
            }

            ReportBusyProgress(0.0, $"正在并发补全 {albumRequests.Count} 张专辑缺失封面（内嵌提取 + 多源检索）...");
            var progress = new Progress<(int Done, int Total, int Saved)>(p =>
                ReportBusyProgress(100.0 * p.Done / Math.Max(1, p.Total),
                    $"正在补全专辑封面 ({p.Done}/{p.Total}) · 已保存 {p.Saved} 张"));

            summary = await coverService.FetchMissingCoversBatchAsync(
                albumRequests,
                lastFmApiKey: lfmApiKey,
                maxConcurrency: 8,
                progress: progress,
                ct: token);

            if (summary.SavedAlbumDirectories.Count > 0)
            {
                await ApplySavedAlbumCoversIncrementallyAsync(root, summary.SavedAlbumDirectories);
            }
            string summaryMsg = $"封面补全完成：新增 {summary.ExtractedEmbeddedCount + summary.DownloadedOnlineCount} 张（内嵌零延迟提取 {summary.ExtractedEmbeddedCount} · 在线高清下载 {summary.DownloadedOnlineCount} · 已有跳过 {summary.SkippedAlreadyHadCover}）。";
            StatusMessage = summaryMsg;
            Notify(summaryMsg, summary.ExtractedEmbeddedCount + summary.DownloadedOnlineCount > 0 ? "success" : "info");
        }
        catch (OperationCanceledException)
        {
            Notify("已取消专辑封面抓取。", "info");
        }
        catch (Exception ex)
        {
            Notify($"封面抓取失败: {ex.Message}", "error");
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand]
    private async Task EnrichLibraryCoversAndBiosAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || _allTracks.Count == 0)
        {
            StatusMessage = "请先打开曲库，再抓取封面与传记。";
            return;
        }
        if (IsBusy)
        {
            Notify("已有后台任务在执行，请等待完成后再抓取封面与传记。", "warning");
            return;
        }

        string root = _store.MusicRoot;
        string tonewiseDir = Path.Combine(root, ".tonewise");
        string? lfmApiKey = LastFmAccountConfig.Load(tonewiseDir)?.ApiKey;
        var coverService = new CoverArtWaterfallService();
        var encService = _store.GetEncyclopediaService()
                         ?? new EncyclopediaService(Path.Combine(tonewiseDir, "encyclopedia.db"));

        StatusMessage = "正在并发抓取缺失的专辑封面与人物传记…";
        int coversSaved = 0;
        int biosCached = 0;
        var enrichToken = BeginBusy("正在并发抓取缺失封面与人物传记...", indeterminate: false, cancellable: true);
        var enrichSnapshot = _allTracks.ToList();
        IReadOnlyList<string> savedDirs = [];
        string? enrichError = null;

        try
        {
            var albumRequests = await Task.Run(() => BuildMissingAlbumCoverRequests(enrichSnapshot), enrichToken);
            var missingEntities = await Task.Run(() =>
            {
                var list = new List<(string EntityType, string EntityName)>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in enrichSnapshot)
                {
                    enrichToken.ThrowIfCancellationRequested();
                    string entityType = t.IsClassical && !string.IsNullOrWhiteSpace(t.ComposersDisplay)
                        ? EncyclopediaEntityType.Composer
                        : EncyclopediaEntityType.Artist;
                    string rawEntity = t.IsClassical && !string.IsNullOrWhiteSpace(t.ComposersDisplay)
                        ? t.ComposersDisplay
                        : (t.ArtistsDisplay ?? "");
                    string? firstPart = rawEntity
                        .Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(firstPart) || !seen.Add($"{entityType}:{firstPart}"))
                        continue;

                    string entityName = firstPart;
                    if (encService.GetBiography(entityType, entityName) is null)
                    {
                        list.Add((entityType, entityName));
                    }
                }
                return list;
            }, enrichToken);

            int totalUnits = Math.Max(1, albumRequests.Count + missingEntities.Count);
            int doneCovers = 0;
            int doneBios = 0;
            long lastProgressTickMs = 0;

            void UpdateCombinedProgress(bool force = false)
            {
                int totalDone = Volatile.Read(ref doneCovers) + Volatile.Read(ref doneBios);
                if (!force && totalDone < totalUnits)
                {
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref lastProgressTickMs);
                    if (now - prev < 80 || Interlocked.CompareExchange(ref lastProgressTickMs, now, prev) != prev)
                        return;
                }
                ReportBusyProgress(100.0 * totalDone / totalUnits,
                    $"并发补全封面与传记 ({totalDone}/{totalUnits}) · 封面 +{Volatile.Read(ref coversSaved)} · 传记 +{Volatile.Read(ref biosCached)}");
            }

            if (albumRequests.Count > 0)
            {
                var covProgress = new Progress<(int Done, int Total, int Saved)>(p =>
                {
                    Volatile.Write(ref doneCovers, p.Done);
                    Volatile.Write(ref coversSaved, p.Saved);
                    UpdateCombinedProgress(force: p.Done >= p.Total);
                });
                var covSummary = await coverService.FetchMissingCoversBatchAsync(
                    albumRequests,
                    lastFmApiKey: lfmApiKey,
                    maxConcurrency: 8,
                    progress: covProgress,
                    ct: enrichToken);
                savedDirs = covSummary.SavedAlbumDirectories;
                coversSaved = covSummary.ExtractedEmbeddedCount + covSummary.DownloadedOnlineCount;
            }

            if (missingEntities.Count > 0)
            {
                using var bioGate = new SemaphoreSlim(6, 6);
                var bioTasks = new Task[missingEntities.Count];
                for (int i = 0; i < missingEntities.Count; i++)
                {
                    var (eType, eName) = missingEntities[i];
                    bioTasks[i] = Task.Run(async () =>
                    {
                        await bioGate.WaitAsync(enrichToken).ConfigureAwait(false);
                        try
                        {
                            enrichToken.ThrowIfCancellationRequested();
                            var bio = await encService.FetchAndCacheBiographyAsync(eType, eName, null, lfmApiKey, ct: enrichToken).ConfigureAwait(false);
                            if (bio is not null) Interlocked.Increment(ref biosCached);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            // Isolate single entity lookup failures so batch completion continues safely
                        }
                        finally
                        {
                            bioGate.Release();
                            int bDone = Interlocked.Increment(ref doneBios);
                            UpdateCombinedProgress(force: bDone >= missingEntities.Count);
                        }
                    }, enrichToken);
                }
                await Task.WhenAll(bioTasks);
            }

            if (savedDirs.Count > 0)
            {
                await ApplySavedAlbumCoversIncrementallyAsync(root, savedDirs);
            }
            else
            {
                RefreshInboxAuditCounts();
                ApplyFiveDimFilter();
            }
            if (CurrentTrack is not null)
            {
                var refreshed = _allTracks.FirstOrDefault(x => x.TrackUid == CurrentTrack.TrackUid);
                if (refreshed is not null) UpdateClassicalAndBiographyPanel(refreshed);
            }
        }
        catch (OperationCanceledException)
        {
            if (savedDirs.Count > 0)
            {
                await ApplySavedAlbumCoversIncrementallyAsync(root, savedDirs);
            }
        }
        catch (Exception ex)
        {
            enrichError = ex.Message;
        }
        finally
        {
            bool enrichCancelled = enrichToken.IsCancellationRequested;
            EndBusy();
            if (!string.IsNullOrWhiteSpace(enrichError))
            {
                StatusMessage = $"封面与传记抓取失败: {enrichError}";
                Notify(StatusMessage, "error");
            }
            else
            {
                StatusMessage = enrichCancelled
                    ? $"已取消抓取: {coversSaved} 张封面已保存, {biosCached} 条传记已缓存。"
                    : $"并发抓取完成：新增 {coversSaved} 张封面，缓存 {biosCached} 条传记。";
                Notify(StatusMessage, enrichCancelled ? "warning" : "success");
            }
        }
    }

    private static List<AlbumCoverRequest> BuildMissingAlbumCoverRequests(IReadOnlyList<TrackItem> tracks)
    {
        var grouped = new Dictionary<string, (string Dir, string Artist, string Album, List<string> AudioPaths)>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks)
        {
            if (string.IsNullOrWhiteSpace(t.AlbumDirectory)) continue;
            string dirKey = t.AlbumDirectory.TrimEnd('\\', '/');
            if (!grouped.TryGetValue(dirKey, out var entry))
            {
                entry = (t.AlbumDirectory, t.AlbumArtist is { Length: > 0 } ? t.AlbumArtist : t.ArtistsDisplay, t.Album, new List<string>(2));
                grouped[dirKey] = entry;
            }
            if (entry.AudioPaths.Count < 2 && !string.IsNullOrWhiteSpace(t.FullPath))
            {
                entry.AudioPaths.Add(t.FullPath);
            }
        }

        var missing = new List<AlbumCoverRequest>(grouped.Count);
        foreach (var (_, entry) in grouped)
        {
            if (!Directory.Exists(LongPathHelper.ToExtendedIfLong(entry.Dir)))
                continue;
            if (CoverArtWaterfallService.HasExistingFolderCover(entry.Dir))
                continue;

            missing.Add(new AlbumCoverRequest(
                AlbumDirectory: entry.Dir,
                Artist: entry.Artist,
                Album: entry.Album,
                SampleAudioPaths: entry.AudioPaths));
        }
        return missing;
    }

    private async Task ApplySavedAlbumCoversIncrementallyAsync(string musicRoot, IReadOnlyList<string> savedAlbumDirs)
    {
        if (savedAlbumDirs.Count == 0) return;
        var trackSnapshot = _allTracks.ToList();
        var resolvedCoverByDir = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assetCacheEntries = new List<(string AlbumDir, long DirMtimeMs, string? CoverPath, string? BookletPath)>(savedAlbumDirs.Count);

        await Task.Run(() =>
        {
            foreach (string dir in savedAlbumDirs)
            {
                string normDir = dir.TrimEnd('\\', '/');
                string? coverPath = CoverArtWaterfallService.FindExistingFolderCover(dir);
                if (!string.IsNullOrWhiteSpace(coverPath))
                {
                    resolvedCoverByDir[normDir] = coverPath;
                    long dirMt = 0;
                    try { dirMt = new DateTimeOffset(new DirectoryInfo(LongPathHelper.ToExtendedIfLong(dir)).LastWriteTimeUtc).ToUnixTimeMilliseconds(); } catch { }
                    string? booklet = trackSnapshot.FirstOrDefault(t =>
                        string.Equals((t.AlbumDirectory ?? "").TrimEnd('\\', '/'), normDir, StringComparison.OrdinalIgnoreCase))?.BookletPdfPath;
                    assetCacheEntries.Add((normDir, dirMt, coverPath, booklet));
                }
            }

            if (assetCacheEntries.Count > 0 && !string.IsNullOrWhiteSpace(_store.ManifestDbPath))
            {
                try
                {
                    string stateDbPath = DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath);
                    DesktopStateStore.UpsertAlbumAssetCache(stateDbPath, assetCacheEntries);
                }
                catch
                {
                    // Non-fatal cache sync
                }
            }
        });

        if (resolvedCoverByDir.Count == 0) return;

        for (int i = 0; i < _allTracks.Count; i++)
        {
            var tr = _allTracks[i];
            if (string.IsNullOrWhiteSpace(tr.AlbumDirectory)) continue;
            string normDir = tr.AlbumDirectory.TrimEnd('\\', '/');
            if (resolvedCoverByDir.TryGetValue(normDir, out string? coverPath))
            {
                _allTracks[i] = tr with { CoverArtPath = coverPath };
            }
        }

        CoverArtImageCache.Clear();
        BumpLibraryDataVersion();
        RefreshInboxAuditCounts();
        ApplyFiveDimFilter();
    }

    private static bool HasMissingBasicMetadata(TrackItem t) =>
        string.IsNullOrWhiteSpace(t.ArtistsDisplay)
        || string.IsNullOrWhiteSpace(t.AlbumArtist)
        || string.IsNullOrWhiteSpace(t.Album)
        || t.Year is null or <= 0
        || string.IsNullOrWhiteSpace(t.Genre)
        || string.IsNullOrWhiteSpace(t.Publisher)
        || string.IsNullOrWhiteSpace(t.CoverArtPath)
        || ((t.IsClassical || TrackItem.IsClassicalGenre(t.Genre))
            && (string.IsNullOrWhiteSpace(t.ComposersDisplay) || string.IsNullOrWhiteSpace(t.WorkName)));

    private static bool HasMissing5DTags(TrackItem t) =>
        !t.TempoBpm.HasValue
        || string.IsNullOrWhiteSpace(t.TempoBucket)
        || string.IsNullOrWhiteSpace(t.DjVocals)
        || string.Equals(t.DjVocals, "unknown", StringComparison.OrdinalIgnoreCase)
        || string.IsNullOrWhiteSpace(t.DjEnergy)
        || t.Moods.Count == 0
        || t.DjScene.Count == 0;

    [RelayCommand]
    private async Task FetchMissingBasicInfoForCurrentListAsync()
    {
        if (FilteredTracks.Count == 0)
        {
            Notify("当前列表为空，无可补全曲目。", "warning");
            return;
        }

        var missingOnly = FilteredTracks.Where(HasMissingBasicMetadata).ToList();
        if (missingOnly.Count == 0)
        {
            Notify("当前列表所有曲目的基础信息与封面均已完整。", "info");
            return;
        }
        const int maxBatch = 1500;
        if (missingOnly.Count > maxBatch)
        {
            Notify($"当前列表共 {missingOnly.Count} 首缺失基础信息，本次优先处理前 {maxBatch} 首；完成后可再次点击继续。", "info");
        }
        var targets = missingOnly.Take(maxBatch).ToList();
        await FetchMissingBasicInfoForTracksAsync(targets);
    }

    [RelayCommand]
    private async Task FetchMissing5DTagsForCurrentListAsync()
    {
        if (FilteredTracks.Count == 0)
        {
            Notify("当前列表为空，无可分析曲目。", "warning");
            return;
        }

        var missingOnly = FilteredTracks.Where(HasMissing5DTags).ToList();
        if (missingOnly.Count == 0)
        {
            Notify("当前列表所有曲目的五维标签均已完整。", "info");
            return;
        }
        const int maxBatch = 2000;
        if (missingOnly.Count > maxBatch)
        {
            Notify($"当前列表共 {missingOnly.Count} 首缺失五维标签，本次优先处理前 {maxBatch} 首。", "info");
        }
        var targets = missingOnly.Take(maxBatch).ToList();
        await FetchMissing5DTagsForTracksAsync(targets);
    }

    private readonly BasicMetadataLookupService _basicLookupService = new();

    private static BasicMetadataQuery ToBasicMetadataQuery(TrackItem t) =>
        new(
            TrackUid: t.TrackUid,
            FullPath: t.FullPath,
            RelPath: t.RelPath,
            Title: t.Title,
            Artists: t.ArtistsDisplay,
            Album: t.Album,
            Composers: t.ComposersDisplay,
            Conductors: t.ConductorsDisplay,
            WorkName: t.WorkName,
            MovementName: t.MovementName,
            Genre: t.Genre,
            Year: t.Year,
            Publisher: t.Publisher,
            DurationMs: t.DurationMs,
            AlbumDirectory: t.AlbumDirectory,
            CoverArtPath: t.CoverArtPath,
            AlbumArtist: t.AlbumArtist,
            DiscNumber: t.DiscNumber,
            TrackNumber: t.TrackNumber,
            MovementNumber: t.MovementNumber);

    public async Task FetchMissingBasicInfoForTracksAsync(IReadOnlyList<TrackItem> targets)
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            Notify("请先加载含 .tonewise/manifest.db 的音乐目录。", "warning");
            return;
        }
        if (targets.Count == 0)
        {
            Notify("请先选择至少一首曲目。", "warning");
            return;
        }

        var token = BeginBusy($"正在获取 {targets.Count} 首曲目缺失的基础信息...", indeterminate: targets.Count <= 1, cancellable: targets.Count > 1);
        string tonewiseDir = Path.Combine(_store.MusicRoot, ".tonewise");
        string? lfmApiKey = LastFmAccountConfig.Load(tonewiseDir)?.ApiKey;
        var lookupService = _basicLookupService;
        int proposedTracks = 0;
        int enqueuedTotal = 0;
        int coversSaved = 0;
        var coverUpdatedUids = new List<string>();
        var proposals = new List<TagDiffProposal>();

        try
        {
            var targetQueries = targets.Select(ToBasicMetadataQuery).ToList();
            var libraryContextQueries = _allTracks.Count > targets.Count
                ? _allTracks.Select(ToBasicMetadataQuery).ToList()
                : targetQueries;

            var progress = targets.Count > 1
                ? new Progress<(int Done, int Total)>(p =>
                    ReportBusyProgress(100.0 * p.Done / Math.Max(1, p.Total), $"正在多源共识检索基础信息 ({p.Done}/{p.Total})..."))
                : null;

            var outcomes = await lookupService.ResolveBatchWithConsensusAsync(
                targetQueries,
                fullLibraryContext: libraryContextQueries,
                musicRoot: _store.MusicRoot,
                lastFmApiKey: lfmApiKey,
                acoustIdApiKey: null,
                stateDbPath: !string.IsNullOrWhiteSpace(_store.ManifestDbPath) ? DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath) : null,
                progress: progress,
                ct: token);

            var trackByUid = targets.ToDictionary(t => t.TrackUid, StringComparer.Ordinal);
            foreach (var outcome in outcomes)
            {
                if (!trackByUid.TryGetValue(outcome.TrackUid, out var t)) continue;
                if (outcome.SavedCover)
                {
                    coversSaved++;
                    coverUpdatedUids.Add(t.TrackUid);
                }

                bool trackHasProposal = false;
                foreach (var (field, suggestion) in outcome.Suggestions)
                {
                    if (string.IsNullOrWhiteSpace(suggestion.Value)) continue;
                    string? originalValue = GetOriginalProposalValue(t, field);
                    var proposal = StagingDiffStore.TryCreateProposal(
                        trackUid: t.TrackUid,
                        fieldName: field,
                        originalValue: originalValue,
                        suggestedValue: suggestion.Value,
                        confidence: suggestion.Confidence,
                        sourceTag: suggestion.SourceTag);
                    if (proposal is not null)
                    {
                        proposals.Add(proposal);
                        trackHasProposal = true;
                    }
                }
                if ((t.TempoBpm is null or <= 0)
                    && !outcome.Suggestions.ContainsKey("tempo_bpm")
                    && outcome.OnlineBpm is double onlineBpm and >= 40.0 and <= 240.0)
                {
                    var bpmProposal = StagingDiffStore.TryCreateProposal(
                        trackUid: t.TrackUid,
                        fieldName: "tempo_bpm",
                        originalValue: GetOriginalProposalValue(t, "tempo_bpm"),
                        suggestedValue: onlineBpm.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                        confidence: 0.78,
                        sourceTag: "basic_lookup:online_bpm");
                    if (bpmProposal is not null)
                    {
                        proposals.Add(bpmProposal);
                        trackHasProposal = true;
                    }
                }
                if (trackHasProposal) proposedTracks++;
            }

            if (proposals.Count > 0)
            {
                enqueuedTotal = await Task.Run(() => diffStore.EnqueueProposals(proposals), token);
            }
            if (coverUpdatedUids.Count > 0)
            {
                CoverArtImageCache.Clear();
                string root = _store.MusicRoot;
                var refreshedMap = await Task.Run(() => _store.LoadTracksByUids(root, coverUpdatedUids));
                RefreshTracksFromPartialMap(refreshedMap);
            }
        }
        catch (OperationCanceledException)
        {
            if (proposals.Count > 0)
            {
                enqueuedTotal = await Task.Run(() => diffStore.EnqueueProposals(proposals));
            }
            await RefreshStagingProposalsAsync();
            Notify($"已取消检索（已生成 {enqueuedTotal} 条待审建议，保存封面 {coversSaved} 张）。", "warning");
            EndBusy();
            return;
        }
        catch (Exception ex)
        {
            Notify($"获取基础信息失败: {ex.Message}", "error");
            EndBusy();
            return;
        }

        await RefreshStagingProposalsAsync();
        EndBusy();
        if (enqueuedTotal > 0 || coversSaved > 0)
        {
            Notify($"已生成 {enqueuedTotal} 条基础信息建议（涉及 {proposedTracks} 首曲目）进入待审队列，请审阅后应用（新增封面 {coversSaved} 张）。", "success");
        }
        else
        {
            Notify("未检测到可补全的新增基础信息（当前字段已完整或暂未匹配到云端/目录条目）。", "info");
        }
    }

    public async Task FetchMissing5DTagsForTracksAsync(IReadOnlyList<TrackItem> targets)
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            Notify("请先加载含 .tonewise/manifest.db 的音乐目录。", "warning");
            return;
        }
        if (targets.Count == 0)
        {
            Notify("请先选择至少一首曲目。", "warning");
            return;
        }

        var token = BeginBusy($"正在极速分析 {targets.Count} 首曲目缺失的五维标签...", indeterminate: targets.Count <= 1, cancellable: targets.Count > 1);
        int proposedTracks = 0;
        int enqueuedTotal = 0;
        int zeroDecodeCount = 0;
        int cacheHitCount = 0;
        int fastDecodedCount = 0;
        var proposals = new List<TagDiffProposal>();
        string? stateDbPath = !string.IsNullOrWhiteSpace(_store.ManifestDbPath)
            ? DesktopStateStore.ResolveStateDbPath(_store.ManifestDbPath)
            : null;

        try
        {
            var allUids = targets.Select(t => t.TrackUid).Distinct(StringComparer.Ordinal).ToList();

            // 1. Batch-load SQLite acoustic feature cache & online 5D hints (0ms network)
            var acousticCache = stateDbPath is not null
                ? await Task.Run(() => DesktopStateStore.LoadAcousticFeatureCache(stateDbPath, allUids, Acoustic5DInferenceService.Fast5DAnalysisVersion), token)
                : new Dictionary<string, DesktopStateStore.CachedAcousticFeatureEntry>(StringComparer.Ordinal);

            var onlineHintsByUid = new Dictionary<string, (double? Bpm, IReadOnlyList<string>? Tags)>(StringComparer.Ordinal);
            if (stateDbPath is not null)
            {
                var hintKeys = allUids.Select(u => $"track_5d_hints:{u}").ToList();
                var rawHints = await Task.Run(() => DesktopStateStore.LoadMetadataLookupCacheBatch(stateDbPath, hintKeys, 30L * 24 * 3600 * 1000, 24L * 3600 * 1000), token);
                foreach (string uid in allUids)
                {
                    if (rawHints.TryGetValue($"track_5d_hints:{uid}", out var h) && !h.IsNegative && !string.IsNullOrWhiteSpace(h.PayloadJson))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(h.PayloadJson);
                            double? obpm = doc.RootElement.TryGetProperty("bpm", out var bEl) && bEl.ValueKind == JsonValueKind.Number ? bEl.GetDouble() : null;
                            var otags = doc.RootElement.TryGetProperty("tags", out var tEl) && tEl.ValueKind == JsonValueKind.Array
                                ? tEl.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                                : null;
                            onlineHintsByUid[uid] = (obpm, otags);
                        }
                        catch { }
                    }
                }
            }

            // 2. Classify tracks into Tier-0 (zero-decode deterministic), Tier-1 (cache hit), and Tier-2 (needs Rust fast batch DSP)
            var analysisByUid = new Dictionary<string, NativeAudioAnalysisDto?>(targets.Count, StringComparer.Ordinal);
            var lyricsByUid = new Dictionary<string, string?>(targets.Count, StringComparer.Ordinal);
            var decodedFlagByUid = new Dictionary<string, bool>(targets.Count, StringComparer.Ordinal);
            var needDecodeTracks = new List<TrackItem>();

            foreach (var t in targets)
            {
                bool missBpm = !t.TempoBpm.HasValue;
                bool missBucket = string.IsNullOrWhiteSpace(t.TempoBucket);
                bool missVocals = string.IsNullOrWhiteSpace(t.DjVocals) || string.Equals(t.DjVocals, "unknown", StringComparison.OrdinalIgnoreCase);
                bool missEnergy = string.IsNullOrWhiteSpace(t.DjEnergy);
                bool missMoods = t.Moods.Count == 0;
                bool missScene = t.DjScene.Count == 0;

                if (Acoustic5DInferenceService.CanDerive5DWithoutAudioDecode(
                    missBpm, missBucket, missVocals, missEnergy, missMoods, missScene,
                    t.TempoBpm, t.DjVocals, t.DjEnergy, t.Moods.Count))
                {
                    analysisByUid[t.TrackUid] = null;
                    lyricsByUid[t.TrackUid] = null;
                    decodedFlagByUid[t.TrackUid] = true; // Deterministic mathematical derivation retains full confidence
                    zeroDecodeCount++;
                    continue;
                }

                if (acousticCache.TryGetValue(t.TrackUid, out var cached)
                    && (t.MtimeMs <= 0 || cached.FileMtimeMs <= 0 || Math.Abs(cached.FileMtimeMs - t.MtimeMs) <= 2000))
                {
                    try
                    {
                        var dto = JsonSerializer.Deserialize<NativeAudioAnalysisDto>(cached.PayloadJson);
                        if (dto is not null)
                        {
                            analysisByUid[t.TrackUid] = dto;
                            lyricsByUid[t.TrackUid] = cached.LyricsHint ?? CueSheetAndSiblingResolver.DetectSidecarLrcHint(t.FullPath);
                            decodedFlagByUid[t.TrackUid] = true;
                            cacheHitCount++;
                            continue;
                        }
                    }
                    catch { }
                }

                if (!string.IsNullOrWhiteSpace(t.FullPath) && LongPathHelper.FileExists(t.FullPath))
                {
                    needDecodeTracks.Add(t);
                }
                else
                {
                    analysisByUid[t.TrackUid] = null;
                    lyricsByUid[t.TrackUid] = null;
                    decodedFlagByUid[t.TrackUid] = false;
                }
            }

            // 3. Execute Tier-2 Rust Rayon multi-core windowed 5D DSP in responsive chunks & persist to cache
            int completedTotal = zeroDecodeCount + cacheHitCount;
            if (targets.Count > 1)
            {
                ReportBusyProgress(100.0 * completedTotal / targets.Count,
                    $"五维快速命中 {completedTotal}/{targets.Count}（零解码 {zeroDecodeCount} · 缓存 {cacheHitCount}）...");
            }

            int chunkSize = Math.Clamp(Environment.ProcessorCount * 2, 8, 32);
            for (int offset = 0; offset < needDecodeTracks.Count; offset += chunkSize)
            {
                token.ThrowIfCancellationRequested();
                var chunk = needDecodeTracks.GetRange(offset, Math.Min(chunkSize, needDecodeTracks.Count - offset));
                var ioPaths = chunk.Select(c => LongPathHelper.ToExtendedIfLong(c.FullPath)).ToList();

                var batchResults = await Task.Run(() => TonewiseCoreClient.AnalyzeAudio5DBatch(ioPaths), token);
                var byPath = new Dictionary<string, Batch5DAnalysisItemDto>(batchResults.Count, StringComparer.Ordinal);
                foreach (var br in batchResults)
                {
                    byPath[br.Path] = br;
                }

                var toCache = new List<DesktopStateStore.CachedAcousticFeatureEntry>(chunk.Count);
                for (int j = 0; j < chunk.Count; j++)
                {
                    var tr = chunk[j];
                    string ioPath = ioPaths[j];
                    if (byPath.TryGetValue(ioPath, out var item) && item.Analysis is not null)
                    {
                        analysisByUid[tr.TrackUid] = item.Analysis;
                        string? sidecarLrc = CueSheetAndSiblingResolver.DetectSidecarLrcHint(tr.FullPath);
                        lyricsByUid[tr.TrackUid] = !string.IsNullOrWhiteSpace(item.LyricsHint) ? item.LyricsHint : sidecarLrc;
                        decodedFlagByUid[tr.TrackUid] = true;
                        fastDecodedCount++;

                        if (stateDbPath is not null)
                        {
                            toCache.Add(new DesktopStateStore.CachedAcousticFeatureEntry(
                                tr.TrackUid,
                                tr.MtimeMs,
                                Acoustic5DInferenceService.Fast5DAnalysisVersion,
                                JsonSerializer.Serialize(item.Analysis),
                                item.LyricsHint));
                        }
                    }
                    else
                    {
                        analysisByUid[tr.TrackUid] = null;
                        lyricsByUid[tr.TrackUid] = null;
                        decodedFlagByUid[tr.TrackUid] = false;
                    }
                }

                if (stateDbPath is not null && toCache.Count > 0)
                {
                    await Task.Run(() => DesktopStateStore.UpsertAcousticFeatureCacheBatch(stateDbPath, toCache), token);
                }

                completedTotal += chunk.Count;
                if (targets.Count > 1)
                {
                    ReportBusyProgress(Math.Min(98.0, 100.0 * completedTotal / targets.Count),
                        $"Rust 多核声学 5D 解码 ({completedTotal}/{targets.Count}) · 已解 {fastDecodedCount} 首...");
                }
            }

            // 4. Opportunistically backfill measured BS.1770 ReplayGain for any untagged tracks decoded above
            var rgBackfill = new List<(string TrackUid, double RgDb, double? Peak)>();
            foreach (var t in targets)
            {
                if (!t.ReplayGainTrackDb.HasValue
                    && !CueSheetParser.TryParseVirtualPath(t.FullPath, out _)
                    && analysisByUid.TryGetValue(t.TrackUid, out var dto)
                    && dto?.ReplayGainTrackDb is { } rg
                    && float.IsFinite(rg))
                {
                    double? pk = float.IsFinite(dto.PeakLinear) && dto.PeakLinear > 1e-6f ? dto.PeakLinear : null;
                    rgBackfill.Add((t.TrackUid, rg, pk));
                }
            }
            string? targetManifestPath = _store.ManifestDbPath;
            if (rgBackfill.Count > 0 && !string.IsNullOrWhiteSpace(targetManifestPath) && Volatile.Read(ref _curationWriteInProgress) == 0)
            {
                int persisted = await Task.Run(() => _store.BackfillReplayGainBatch(rgBackfill, targetManifestPath), token);
                if (persisted >= 0 && string.Equals(_store.ManifestDbPath, targetManifestPath, StringComparison.OrdinalIgnoreCase))
                {
                    ApplyMeasuredReplayGainInMemory(rgBackfill);
                }
            }

            // 5. Multi-modal batch inference with intra-album coherence
            var inferInputs = new List<(Track5DContext Context, NativeAudioAnalysisDto? Analysis, string? AlbumDirectory)>(targets.Count);
            foreach (var t in targets)
            {
                bool isClassical = TrackItem.IsClassicalGenre(t.Genre) || t.IsClassical;
                onlineHintsByUid.TryGetValue(t.TrackUid, out var oh);
                var ctx = new Track5DContext(
                    TrackUid: t.TrackUid,
                    AudioFilePath: t.FullPath,
                    Title: t.Title,
                    Artists: t.ArtistsDisplay,
                    Album: t.Album,
                    Genre: t.Genre,
                    WorkName: t.WorkName,
                    MovementName: t.MovementName,
                    IsClassicalHint: isClassical,
                    ExistingBpm: t.TempoBpm,
                    ReplayGainTrackDb: t.ReplayGainTrackDb,
                    EmbeddedLyricsHint: lyricsByUid.GetValueOrDefault(t.TrackUid),
                    SidecarLrcHint: null,
                    OnlineBpm: oh.Bpm,
                    OnlineTags: oh.Tags);
                inferInputs.Add((ctx, analysisByUid.GetValueOrDefault(t.TrackUid), t.AlbumDirectory));
            }

            var inferredByUid = await Task.Run(() => Acoustic5DInferenceService.InferBatch5DWithAlbumCoherence(inferInputs), token);

            foreach (var t in targets)
            {
                if (!inferredByUid.TryGetValue(t.TrackUid, out var inferred)) continue;
                bool decodedFromAudio = decodedFlagByUid.GetValueOrDefault(t.TrackUid);

                var fieldProposals = new List<(string Field, string Value, double Conf, string Source)>();
                if (!t.TempoBpm.HasValue && inferred.TempoBpm is > 0)
                {
                    fieldProposals.Add(("tempo_bpm", inferred.TempoBpm.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), inferred.TempoConfidence, decodedFromAudio ? "acoustic:5d_tempo" : "prior:5d_tempo"));
                }
                if (string.IsNullOrWhiteSpace(t.TempoBucket))
                {
                    string? bucket = inferred.TempoBucket ?? Acoustic5DInferenceService.MapBpmToTempoBucket(t.TempoBpm);
                    if (!string.IsNullOrWhiteSpace(bucket))
                        fieldProposals.Add(("tempo_bucket", bucket, inferred.TempoConfidence > 0 ? inferred.TempoConfidence : 0.85, decodedFromAudio ? "acoustic:5d_tempo" : "prior:5d_tempo"));
                }
                if (string.IsNullOrWhiteSpace(t.DjVocals) || string.Equals(t.DjVocals, "unknown", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(inferred.DjVocals)
                        && !string.Equals(inferred.DjVocals.Trim(), "unknown", StringComparison.OrdinalIgnoreCase))
                        fieldProposals.Add(("dj_vocals", inferred.DjVocals, inferred.VocalsConfidence, decodedFromAudio ? "acoustic:5d_vocals" : "prior:5d_vocals"));
                }
                if (string.IsNullOrWhiteSpace(t.DjEnergy)
                    && !string.IsNullOrWhiteSpace(inferred.DjEnergy)
                    && !string.Equals(inferred.DjEnergy.Trim(), "unknown", StringComparison.OrdinalIgnoreCase))
                {
                    fieldProposals.Add(("dj_energy", inferred.DjEnergy, inferred.EnergyConfidence, decodedFromAudio ? "acoustic:5d_energy" : "prior:5d_energy"));
                }
                if (t.Moods.Count == 0 && inferred.Moods.Count > 0)
                {
                    fieldProposals.Add(("mood_json", JsonSerializer.Serialize(inferred.Moods), inferred.MoodConfidence, decodedFromAudio ? "acoustic:5d_mood" : "prior:5d_mood"));
                }
                if (t.DjScene.Count == 0)
                {
                    var scenes = inferred.DjScenes.Count > 0
                        ? inferred.DjScenes
                        : Acoustic5DInferenceService.DeriveDjScenesDeterministic(
                            fieldProposals.FirstOrDefault(x => x.Field == "dj_vocals").Value ?? t.DjVocals,
                            fieldProposals.FirstOrDefault(x => x.Field == "dj_energy").Value ?? t.DjEnergy,
                            fieldProposals.FirstOrDefault(x => x.Field == "tempo_bucket").Value ?? t.TempoBucket,
                            t.Moods.Count > 0 ? t.Moods : inferred.Moods);
                    if (scenes.Count > 0)
                        fieldProposals.Add(("dj_scene_json", JsonSerializer.Serialize(scenes), inferred.SceneConfidence > 0 ? inferred.SceneConfidence : 0.80, decodedFromAudio ? "acoustic:5d_scene" : "prior:5d_scene"));
                }

                bool trackHasProposal = false;
                foreach (var (field, suggested, conf, src) in fieldProposals)
                {
                    if (string.IsNullOrWhiteSpace(suggested)) continue;
                    string? originalValue = GetOriginalProposalValue(t, field);
                    double finalConf = decodedFromAudio ? Math.Clamp(conf, 0.55, 0.97) : Math.Min(conf, 0.65);
                    var proposal = StagingDiffStore.TryCreateProposal(
                        trackUid: t.TrackUid,
                        fieldName: field,
                        originalValue: originalValue,
                        suggestedValue: suggested,
                        confidence: finalConf,
                        sourceTag: src);
                    if (proposal is not null)
                    {
                        proposals.Add(proposal);
                        trackHasProposal = true;
                    }
                }
                if (trackHasProposal) proposedTracks++;
            }

            if (proposals.Count > 0)
            {
                enqueuedTotal = await Task.Run(() => diffStore.EnqueueProposals(proposals), token);
            }
        }
        catch (OperationCanceledException)
        {
            if (proposals.Count > 0)
            {
                enqueuedTotal = await Task.Run(() => diffStore.EnqueueProposals(proposals));
            }
            await RefreshStagingProposalsAsync();
            Notify($"已取消分析（已生成 {enqueuedTotal} 条五维待审建议）。", "warning");
            EndBusy();
            return;
        }
        catch (Exception ex)
        {
            Notify($"获取五维标签失败: {ex.Message}", "error");
            EndBusy();
            return;
        }

        await RefreshStagingProposalsAsync();
        EndBusy();
        if (enqueuedTotal > 0)
        {
            Notify($"完成 {targets.Count} 首分析（零解码秒出 {zeroDecodeCount} · 缓存命中 {cacheHitCount} · 极速解码 {fastDecodedCount}），生成 {enqueuedTotal} 条五维建议（涉及 {proposedTracks} 首）进入待审队列。", "success");
        }
        else
        {
            Notify("选中曲目的五维标签已完整，无需新增。", "info");
        }
    }

    private static string? GetOriginalProposalValue(TrackItem t, string field) => field switch
    {
        "artists_json" => t.ArtistsDisplay,
        "album_artist" => t.AlbumArtist,
        "album" => t.Album,
        "year" => t.Year?.ToString(),
        "genre" => t.Genre,
        "publisher" => t.Publisher,
        "composers_json" => t.ComposersDisplay,
        "conductors_json" => t.ConductorsDisplay,
        "work_name" => t.WorkName,
        "movement_name" => t.MovementName,
        "disc_number" => t.DiscNumber > 0 ? t.DiscNumber.ToString() : null,
        "track_number" => t.TrackNumber > 0 ? t.TrackNumber.ToString() : null,
        "movement_number" => t.MovementNumber > 0 ? t.MovementNumber.ToString() : null,
        "tempo_bpm" => t.TempoBpm?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
        "tempo_bucket" => t.TempoBucket,
        "dj_vocals" => t.DjVocals,
        "dj_energy" => t.DjEnergy,
        "mood_json" => t.Moods.Count > 0 ? JsonSerializer.Serialize(t.Moods) : "[]",
        "dj_scene_json" => t.DjScene.Count > 0 ? JsonSerializer.Serialize(t.DjScene) : "[]",
        _ => null,
    };

    private static Acoustic5DResult Infer5DFromTrackMetadata(TrackItem t, bool isClassical) =>
        Acoustic5DInferenceService.Infer5DFromSignals(
            new Track5DContext(
                TrackUid: t.TrackUid,
                Title: t.Title,
                Artists: t.ArtistsDisplay,
                Album: t.Album,
                Genre: t.Genre,
                WorkName: t.WorkName,
                MovementName: t.MovementName,
                IsClassicalHint: isClassical,
                ExistingBpm: t.TempoBpm,
                ReplayGainTrackDb: t.ReplayGainTrackDb),
            analysis: null);

    public string ExportFilteredToUsb(string usbRootDir)
    {
        var exportTracks = FilteredTracks
            .Select(t => new UsbExportTrack(t.TrackUid, t.FullPath, t.Title, t.ArtistsDisplay, t.Album, t.DurationMs, t.CoverArtPath))
            .ToList();
        string name = FilterScene == "all" ? "Tonewise-Export" : $"Tonewise-{FilterScene}";
        var summary = UsbCarExporter.ExportPlaylistToUsb(name, exportTracks, usbRootDir);
        StatusMessage = $"已导出到 USB：{summary.ExportedTracks} 首曲目、{summary.ExportedCovers} 张封面 → {summary.PlaylistM3u8Path}";
        return summary.PlaylistM3u8Path;
    }

    private void RefreshStagingProposals()
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null)
        {
            ApplyStagingSnapshot(0, 0, []);
            return;
        }

        var (approvedCount, pendingCount) = diffStore.GetPendingProposalCounts();
        var pendingList = diffStore.GetPendingProposals(limit: 300);
        ApplyStagingSnapshot(approvedCount, pendingCount, pendingList);
    }

    private void ApplyStagingSnapshot(int approvedCount, int pendingCount, IReadOnlyList<TagDiffProposal> pendingList)
    {
        StagingProposals.Clear();
        StagingProposalItems.Clear();
        _totalPendingStagingCount = approvedCount + pendingCount;

        var trackMap = _allTracks.ToDictionary(t => t.TrackUid, StringComparer.Ordinal);
        var viewItems = new List<StagingProposalViewItem>(pendingList.Count);
        foreach (var p in pendingList)
        {
            StagingProposals.Add(p);
            string trackLabel = trackMap.TryGetValue(p.TrackUid, out var tr)
                ? (string.IsNullOrWhiteSpace(tr.ArtistsDisplay) ? tr.Title : $"{tr.Title} · {tr.ArtistsDisplay}")
                : p.TrackUid;
            string origLabel = FormatProposalValueDisplay(p.OriginalValue);
            string suggestedLabel = FormatProposalValueDisplay(p.SuggestedValue);
            string statusTag = p.Status == ProposalStatus.Approved ? $"[已批准] {p.SourceTag}" : p.SourceTag;
            viewItems.Add(new StagingProposalViewItem(
                ProposalId: p.ProposalId,
                TrackUid: p.TrackUid,
                TrackDisplay: trackLabel,
                FieldName: FormatProposalFieldLabel(p.FieldName),
                ValueTransition: $"{origLabel} → {suggestedLabel}",
                SourceBadge: $"{statusTag} ({p.Confidence:P0})",
                Status: p.Status,
                OriginalDisplay: origLabel,
                SuggestedDisplay: suggestedLabel,
                ConfidenceFraction: p.Confidence,
                ConfidenceText: $"{p.Confidence:P0}",
                SourceOnlyLabel: statusTag
            ));
        }
        StagingProposalItems.ReplaceAll(viewItems);
        HasStagingProposals = _totalPendingStagingCount > 0;
        StagingSummaryText = _totalPendingStagingCount > viewItems.Count
            ? $"待审队列：已批准 {approvedCount:N0} 条 / 共 {_totalPendingStagingCount:N0} 条（列表仅显示优先的前 {viewItems.Count} 条）"
            : $"待审队列：已批准 {approvedCount:N0} 条 / 待审 {pendingCount:N0} 条";
        UpdateInboxAuditBadge();
    }

    private static string FormatProposalFieldLabel(string? fieldName) => (fieldName ?? "").Trim().ToLowerInvariant() switch
    {
        "mood_json" or "mood" => "情绪",
        "dj_scene_json" or "dj_scene" => "场景",
        "dj_energy" => "能量",
        "dj_vocals" => "人声",
        "tempo_bpm" => "BPM",
        "tempo_bucket" => "节奏",
        "genre" => "流派",
        "album" => "专辑",
        "album_artist" => "专辑艺人",
        "disc_number" => "碟号",
        "track_number" => "音轨号",
        "year" => "年份",
        "publisher" => "厂牌",
        "artists_json" => "艺人",
        "composers_json" => "作曲",
        "conductors_json" => "指挥",
        "work_name" => "作品",
        "movement_name" => "乐章",
        "movement_number" => "乐章号",
        _ => fieldName ?? "",
    };

    private static string FormatProposalValueDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "未设置";
        string trimmed = raw.Trim();
        if (trimmed == "[]") return "未设置";
        if (trimmed.StartsWith('['))
        {
            try
            {
                var arr = JsonSerializer.Deserialize<List<string>>(trimmed);
                if (arr is null || arr.Count == 0) return "未设置";
                return string.Join(" · ", arr.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            catch
            {
                // Fall back to trimmed raw text if not valid JSON array
            }
        }
        return trimmed;
    }

    public void RejectProposal(string proposalId)
    {
        _store.GetStagingDiffStore()?.SetProposalApproval(proposalId, approved: false);
        RefreshStagingProposals();
    }

    private async Task RefreshStagingProposalsAsync(bool immediate = true)
    {
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null)
        {
            RefreshStagingProposals();
            return;
        }
        var nextCts = new CancellationTokenSource();
        var ct = nextCts.Token;
        var prevCts = Interlocked.Exchange(ref _stagingRefreshCts, nextCts);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
            prevCts.Dispose();
        }

        try
        {
            if (!immediate)
            {
                await Task.Delay(250, ct);
            }
            if (ct.IsCancellationRequested) return;

            var trackMap = GetTrackByUidMap();
            var (approvedCount, pendingCount, proposals, viewItems) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var (appCnt, pendCnt) = diffStore.GetPendingProposalCounts();
                var list = diffStore.GetPendingProposals(limit: 300).ToList();
                var items = new List<StagingProposalViewItem>(list.Count);
                foreach (var p in list)
                {
                    string trackLabel = trackMap.TryGetValue(p.TrackUid, out var tr)
                        ? (string.IsNullOrWhiteSpace(tr.ArtistsDisplay) ? tr.Title : $"{tr.Title} · {tr.ArtistsDisplay}")
                        : p.TrackUid;
                    string origLabel = FormatProposalValueDisplay(p.OriginalValue);
                    string suggestedLabel = FormatProposalValueDisplay(p.SuggestedValue);
                    string statusTag = p.Status == ProposalStatus.Approved ? $"[已批准] {p.SourceTag}" : p.SourceTag;
                    items.Add(new StagingProposalViewItem(
                        ProposalId: p.ProposalId,
                        TrackUid: p.TrackUid,
                        TrackDisplay: trackLabel,
                        FieldName: FormatProposalFieldLabel(p.FieldName),
                        ValueTransition: $"{origLabel} → {suggestedLabel}",
                        SourceBadge: $"{statusTag} ({p.Confidence:P0})",
                        Status: p.Status,
                        OriginalDisplay: origLabel,
                        SuggestedDisplay: suggestedLabel,
                        ConfidenceFraction: p.Confidence,
                        ConfidenceText: $"{p.Confidence:P0}",
                        SourceOnlyLabel: statusTag
                    ));
                }
                return (appCnt, pendCnt, list, items);
            }, ct);

            if (ct.IsCancellationRequested) return;

            StagingProposals.Clear();
            foreach (var p in proposals) StagingProposals.Add(p);
            StagingProposalItems.ReplaceAll(viewItems);
            _totalPendingStagingCount = approvedCount + pendingCount;
            HasStagingProposals = _totalPendingStagingCount > 0;
            StagingSummaryText = _totalPendingStagingCount > viewItems.Count
                ? $"待审队列：已批准 {approvedCount:N0} 条 / 共 {_totalPendingStagingCount:N0} 条（列表仅显示优先的前 {viewItems.Count} 条）"
                : $"待审队列：已批准 {approvedCount:N0} 条 / 待审 {pendingCount:N0} 条";
            UpdateInboxAuditBadge();
        }
        catch (OperationCanceledException)
        {
            // Coalesced by a newer staging proposal refresh request.
        }
    }

    public Task ApplyLexiconTagsToTracks(IReadOnlyList<TrackItem> tracks, IReadOnlyDictionary<string, string?> updates) =>
        ApplyLexiconTagsToTracksAsync(tracks, updates);

    public async Task<bool> ApplyLexiconTagsToTracksAsync(
        IReadOnlyList<TrackItem> tracks,
        IReadOnlyDictionary<string, string?> updates,
        bool pushUndo = true)
    {
        if (tracks.Count == 0 || updates.Count == 0) return false;
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null)
        {
            StatusMessage = "请先加载含 .tonewise/manifest.db 的音乐目录。";
            return false;
        }

        var uids = tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.FullPath) && !t.TrackUid.StartsWith("unmatched:", StringComparison.Ordinal))
            .Select(t => t.TrackUid)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (uids.Count == 0)
        {
            StatusMessage = "所选条目未匹配本地曲库，无法写入标签。";
            return false;
        }

        var prevLovedByUid = tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.TrackUid))
            .GroupBy(t => t.TrackUid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().IsLoved, StringComparer.Ordinal);
        var updatesSnapshot = new Dictionary<string, string?>(updates, StringComparer.Ordinal);
        var trackSnapshot = tracks.ToList();
        string? root = _store.MusicRoot;

        bool requiresPhysicalSuspend = StagingDiffStore.RequiresPhysicalFileSuspension(updatesSnapshot.Keys);
        await _curationWriteGate.WaitAsync();
        Interlocked.Increment(ref _curationWriteInProgress);
        CurationCommitResult result;
        IReadOnlyDictionary<string, TrackItem> refreshedMap = new Dictionary<string, TrackItem>();
        try
        {
            var byUid = GetTrackByUidMap();
            var suspendPaths = requiresPhysicalSuspend ? GetPlayingPathsToSuspend(uids) : [];
            var watchPaths = new List<string>(uids.Count);
            if (requiresPhysicalSuspend)
            {
                foreach (string uid in uids)
                {
                    if (byUid.TryGetValue(uid, out var tr) && !string.IsNullOrWhiteSpace(tr.FullPath))
                    {
                        watchPaths.Add(tr.FullPath);
                    }
                }
                _libraryWatcher?.SuppressPathsTemporarily(watchPaths, 8000);
            }
            using (requiresPhysicalSuspend ? SuppressWatcherForUids(uids) : null)
            {
                try
                {
                    (result, refreshedMap) = await Task.Run(() =>
                    {
                        using (requiresPhysicalSuspend ? _engine.SuspendIfPlayingFile(suspendPaths) : null)
                        {
                            var commitRes = diffStore.ApplyDirectCuratedEdits(uids, updatesSnapshot);
                            IReadOnlyDictionary<string, TrackItem> reloaded = new Dictionary<string, TrackItem>();
                            if (commitRes.CommittedCount > 0 && !string.IsNullOrWhiteSpace(root))
                            {
                                reloaded = _store.LoadTracksByUids(root, uids);
                            }
                            return (commitRes, reloaded);
                        }
                    });
                }
                finally
                {
                    if (requiresPhysicalSuspend)
                    {
                        _libraryWatcher?.SuppressPathsTemporarily(watchPaths, 8000);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _curationWriteInProgress);
            _curationWriteGate.Release();
        }

        if (result.CommittedCount > 0)
        {
            LastCommittedBatchId = result.BatchId;
            if (pushUndo)
            {
                var fwd = new Dictionary<string, Dictionary<string, string?>>(uids.Count, StringComparer.Ordinal);
                foreach (string uid in uids)
                {
                    fwd[uid] = new Dictionary<string, string?>(updatesSnapshot, StringComparer.OrdinalIgnoreCase);
                }
                string desc = uids.Count == 1
                    ? $"编辑「{trackSnapshot[0].Title}」"
                    : $"批量编辑 {uids.Count} 首曲目";
                PushUndoRecord(new CurationUndoRecord([result.BatchId], uids, fwd, desc));
            }

            if (!string.IsNullOrWhiteSpace(root))
            {
                string tonewiseDir = Path.Combine(root, ".tonewise");
                if (updatesSnapshot.TryGetValue("rating", out string? rawRating))
                {
                    bool newLoved = int.TryParse(rawRating?.Trim(), out int rv) && rv >= 5;
                    bool queuedAnyLoveChange = false;
                    foreach (var tr in trackSnapshot)
                    {
                        if (string.IsNullOrWhiteSpace(tr.TrackUid) || !uids.Contains(tr.TrackUid, StringComparer.Ordinal)) continue;
                        bool oldLoved = prevLovedByUid.TryGetValue(tr.TrackUid, out bool prev) && prev;
                        if (oldLoved != newLoved)
                        {
                            LastFmLedgerService.EnqueueLoveChange(
                                tonewiseDir,
                                tr.TrackUid,
                                tr.ArtistsDisplay,
                                tr.Title,
                                newLoved);
                            queuedAnyLoveChange = true;
                        }
                    }
                    if (queuedAnyLoveChange)
                    {
                        FlushPendingLoveOpsInBackground(root);
                    }
                }

                ApplyRefreshedTracksInPlace(refreshedMap, updatesSnapshot.Keys.ToList());
            }
        }

        if (PrimaryNavId == "studio" && SecondarySubTab == "inbox")
        {
            await RefreshStagingProposalsAsync();
        }
        else
        {
            _ = RefreshStagingProposalsAsync(immediate: false);
        }

        if (result.PhysicalWriteFailures is { Count: > 0 })
        {
            StatusMessage = $"部分物理文件写入失败 ({result.PhysicalWriteFailures.Count} 个)：{result.PhysicalWriteFailures[0]}";
            Notify(StatusMessage, "warning");
            return false;
        }
        if (result.CommittedCount == 0)
        {
            StatusMessage = "未能写入任何元数据修改。";
            Notify(StatusMessage, "warning");
            return false;
        }
        StatusMessage = $"元数据编辑已写入 {uids.Count} 首曲目 ({result.CommittedCount} 项字段 · 物理文件更新 {result.PhysicalFilesUpdated} 个 · 批次 {result.BatchId})";
        return true;
    }

    public async Task<DuplicateAuditReport?> AnalyzeLibraryDuplicatesAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            StatusMessage = "请先打开曲库。";
            Notify("请先打开曲库，再检查重复曲目。", "warning");
            return null;
        }
        if (IsBusy)
        {
            Notify("已有后台任务在执行，请等待完成后再扫描重复曲目。", "warning");
            return null;
        }

        string root = _store.MusicRoot;
        string dbPath = _store.ManifestDbPath;
        BeginBusy("正在扫描分析曲库重复曲目...");
        try
        {
            return await Task.Run(() => LibraryDuplicateAuditService.AnalyzeLibraryDuplicates(root, dbPath));
        }
        catch (Exception ex)
        {
            StatusMessage = $"重复曲目分析失败：{ex.Message}";
            Notify(StatusMessage, "error");
            return null;
        }
        finally
        {
            EndBusy();
        }
    }

    public async Task<(int IndexedDeleted, int DiskCopiesDeleted, int FailedCount)> ExecuteDuplicateCleanupAsync(
        IReadOnlyList<DuplicateTrackEntry> selectedEntries,
        bool permanentDelete,
        CancellationToken ct = default)
    {
        if (selectedEntries is null || selectedEntries.Count == 0)
            return (0, 0, 0);

        string? root = _store.MusicRoot;
        string? dbPath = _store.ManifestDbPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            Notify("请先打开曲库后再执行清理。", "warning");
            return (0, 0, selectedEntries.Count);
        }

        var tracksByUid = _allTracks
            .Where(t => !string.IsNullOrWhiteSpace(t.TrackUid))
            .GroupBy(t => t.TrackUid, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var indexedToDelete = new List<TrackItem>();
        var unindexedRelPaths = new List<string>();
        foreach (var entry in selectedEntries)
        {
            if (entry.IsUnindexedDiskCopy)
            {
                if (!string.IsNullOrWhiteSpace(entry.RelPath))
                    unindexedRelPaths.Add(entry.RelPath);
            }
            else if (tracksByUid.TryGetValue(entry.TrackUid, out var track))
            {
                indexedToDelete.Add(track);
            }
        }

        int indexedDeleted = 0;
        int diskCopiesDeleted = 0;
        int failedCount = 0;

        if (indexedToDelete.Count > 0)
        {
            var delRes = await DeleteTracksAsync(
                indexedToDelete,
                permanentDelete: permanentDelete,
                cleanExclusiveAlbumFolders: false,
                ct: ct);
            indexedDeleted = delRes.DeletedTrackUids.Count + delRes.AlreadyMissingTrackUids.Count;
            failedCount += delRes.Failures.Count;
        }

        if (unindexedRelPaths.Count > 0)
        {
            bool gateHeld = false;
            BeginBusy(permanentDelete
                ? $"正在永久删除 {unindexedRelPaths.Count} 个未入库重复副本..."
                : $"正在将 {unindexedRelPaths.Count} 个未入库重复副本移至回收站...");
            try
            {
                await _curationWriteGate.WaitAsync(ct);
                Interlocked.Increment(ref _curationWriteInProgress);
                gateHeld = true;

                using (_libraryWatcher?.SuspendWatching())
                {
                    var diskRes = await Task.Run(
                        () => LibraryDuplicateAuditService.DeleteUnindexedDuplicateFiles(
                            root,
                            dbPath,
                            unindexedRelPaths,
                            permanentDelete),
                        ct);
                    diskCopiesDeleted = diskRes.RemovedRelPaths.Count;
                    failedCount += diskRes.Failures.Count;

                    if (indexedToDelete.Count == 0)
                    {
                        if (diskRes.Failures.Count == 0)
                        {
                            string verb = permanentDelete ? "永久删除" : "移至回收站";
                            Notify($"已将 {diskCopiesDeleted} 个未入库重复文件{verb}。", "success");
                        }
                        else
                        {
                            Notify($"部分未入库重复文件清理失败：{diskRes.Failures[0].Reason}", "warning");
                        }
                    }
                }
            }
            finally
            {
                if (gateHeld)
                {
                    Interlocked.Decrement(ref _curationWriteInProgress);
                    _curationWriteGate.Release();
                }
                EndBusy();
            }
        }

        if (indexedToDelete.Count > 0 && unindexedRelPaths.Count > 0)
        {
            string verb = permanentDelete ? "永久删除" : "移至回收站";
            string failNote = failedCount > 0 ? $"，{failedCount} 个失败" : "";
            Notify($"重复项清理完成：已{verb} {indexedDeleted} 首索引曲目 + {diskCopiesDeleted} 个未入库副本{failNote}。",
                failedCount == 0 ? "success" : "warning");
        }

        return (indexedDeleted, diskCopiesDeleted, failedCount);
    }

    public async Task<OggConversionPlanPreview?> PreviewOggToFlacConversionAsync()
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            StatusMessage = "请先打开曲库。";
            Notify("请先打开曲库，再扫描 OGG 曲目。", "warning");
            return null;
        }

        string root = _store.MusicRoot;
        string dbPath = _store.ManifestDbPath;
        return await Task.Run(() => OggToFlacConversionService.AnalyzeOggTracks(root, dbPath));
    }

    public async Task<OggConversionResult?> ExecuteOggToFlacConversionAsync(
        IReadOnlyCollection<string> selectedTrackUids,
        bool permanentDeleteOriginal)
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || string.IsNullOrWhiteSpace(_store.ManifestDbPath))
        {
            StatusMessage = "请先打开曲库。";
            Notify("请先打开曲库，再执行 OGG 转 FLAC。", "warning");
            return null;
        }
        if (selectedTrackUids is null || selectedTrackUids.Count == 0)
        {
            Notify("未选择需要转换的 OGG 曲目。", "warning");
            return null;
        }
        if (IsBusy)
        {
            Notify("已有后台任务在执行，请等待完成后再执行格式转换。", "warning");
            return null;
        }

        string root = _store.MusicRoot;
        string dbPath = _store.ManifestDbPath;
        var uidSet = selectedTrackUids as HashSet<string> ?? new HashSet<string>(selectedTrackUids, StringComparer.Ordinal);
        string? oldCurrentUid = CurrentTrack is not null && uidSet.Contains(CurrentTrack.TrackUid)
            ? CurrentTrack.TrackUid
            : null;

        ReleasePlaybackHandlesForDeletedTracks(uidSet);

        var pathsToSuppress = _allTracks
            .Where(t => uidSet.Contains(t.TrackUid) && !string.IsNullOrWhiteSpace(t.FullPath))
            .SelectMany(t =>
            {
                string flacTarget = t.FullPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                    ? t.FullPath[..^4] + ".flac"
                    : t.FullPath + ".flac";
                return new[] { t.FullPath, flacTarget };
            })
            .ToList();

        var token = BeginBusy($"正在转换 {uidSet.Count} 首 OGG 曲目为 FLAC...", indeterminate: false, cancellable: true);
        var syncStore = EnsureSyncStore();
        bool gateHeld = false;
        OggConversionResult result;
        try
        {
            await _curationWriteGate.WaitAsync(token);
            Interlocked.Increment(ref _curationWriteInProgress);
            gateHeld = true;

            var progress = new Progress<OggConversionProgress>(p =>
            {
                double pct = p.TotalCount > 0 ? Math.Min(99.0, 100.0 * p.CompletedCount / p.TotalCount) : 0.0;
                string name = string.IsNullOrWhiteSpace(p.CurrentRelPath) ? "" : Path.GetFileName(p.CurrentRelPath);
                ReportBusyProgress(pct, $"OGG → FLAC ({p.CompletedCount}/{p.TotalCount}) {name}");
            });

            using (_libraryWatcher?.SuspendWatching())
            {
                result = await Task.Run(
                    () => OggToFlacConversionService.ConvertOggTracks(
                        musicRoot: root,
                        manifestDbPath: dbPath,
                        selectedTrackUids: uidSet,
                        permanentDeleteOriginal: permanentDeleteOriginal,
                        syncStore: syncStore,
                        progress: progress,
                        cancellationToken: token),
                    token);
            }

            _libraryWatcher?.SuppressPathsTemporarily(pathsToSuppress, durationMs: 5000);
            ReportBusyProgress(100.0);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "已取消 OGG → FLAC 转换。";
            Notify(StatusMessage, "info");
            return null;
        }
        catch (Exception ex)
        {
            StatusMessage = $"OGG 转 FLAC 失败：{ex.Message}";
            Notify(StatusMessage, "error");
            return null;
        }
        finally
        {
            if (gateHeld)
            {
                Interlocked.Decrement(ref _curationWriteInProgress);
                _curationWriteGate.Release();
            }
            EndBusy();
        }

        if (result.Converted.Count > 0)
        {
            _allTracks = await Task.Run(() => _store.LoadFromMusicRoot(root).ToList());
            var libRefs = GetLibraryRefs();
            var rematchSummary = await Task.Run(() => PlaylistStore.RematchAllPlaylists(root, libRefs));

            if (!string.IsNullOrWhiteSpace(oldCurrentUid))
            {
                var mapped = result.Converted.FirstOrDefault(c => string.Equals(c.OldTrackUid, oldCurrentUid, StringComparison.Ordinal));
                if (mapped is not null)
                {
                    var rebound = _allTracks.FirstOrDefault(t => string.Equals(t.TrackUid, mapped.NewTrackUid, StringComparison.Ordinal));
                    if (rebound is not null)
                    {
                        CurrentTrack = rebound;
                    }
                }
            }

            BumpLibraryDataVersion();
            UpdateClassicalAdaptiveState();
            RefreshInboxAuditCounts();
            RefreshPlaylists();
            TriggerFilterRefresh();
            RefreshStagingProposals();
            RefreshLanSyncUiState();
            ScheduleQuickplayBackgroundMaterialize(immediate: true);

            string playlistNote = rematchSummary.PlaylistsUpdated > 0
                ? $"，同步更新 {rematchSummary.PlaylistsUpdated} 个歌单路径"
                : "";
            string failNote = result.SkippedOrFailed.Count > 0
                ? $"；跳过/失败 {result.SkippedOrFailed.Count} 首（{result.SkippedOrFailed[0].Reason}）"
                : "";
            string cancelNote = result.WasCancelled ? "（用户取消前已完成部分转换）" : "";
            string oldMb = $"{result.TotalSourceBytesReplaced / (1024.0 * 1024.0):F1} MB";
            string newMb = $"{result.TotalFlacBytesWritten / (1024.0 * 1024.0):F1} MB";
            StorageOrganizeStatus =
                $"OGG → FLAC 完成：成功转换 {result.Converted.Count} 首（{oldMb} → {newMb}）{playlistNote}{failNote}{cancelNote}。";
            StatusMessage = StorageOrganizeStatus;
            Notify(StorageOrganizeStatus, result.SkippedOrFailed.Count == 0 ? "success" : "warning");
        }
        else if (result.SkippedOrFailed.Count > 0)
        {
            StorageOrganizeStatus = $"OGG → FLAC 未完成：{result.SkippedOrFailed[0].Reason}";
            StatusMessage = StorageOrganizeStatus;
            Notify(StorageOrganizeStatus, "warning");
        }

        return result;
    }

}
