using Tonewise.Desktop.Models;
using Tonewise.Desktop.Services;
using Tonewise.SyncHost.Curation;

namespace Tonewise.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public LibraryDeletionPlanPreview PreviewTrackDeletion(IReadOnlyList<TrackItem> tracks)
    {
        if (string.IsNullOrWhiteSpace(_store.MusicRoot) || tracks is null || tracks.Count == 0)
            return new LibraryDeletionPlanPreview(0, 0, [], []);

        var candidates = BuildDeletionCandidates(tracks);
        return LibraryDeletionService.AnalyzeDeletionPlan(_store.MusicRoot, candidates);
    }

    public Task<LibraryDeletionResult> DeleteAlbumsAsync(
        IReadOnlyList<EntityGroupItem> albums,
        bool permanentDelete,
        bool cleanExclusiveAlbumFolders,
        IFileTrashProvider? trashProvider = null,
        CancellationToken ct = default)
    {
        var tracks = (albums ?? [])
            .SelectMany(a => a.Tracks)
            .Where(t => !string.IsNullOrWhiteSpace(t.TrackUid))
            .DistinctBy(t => t.TrackUid, StringComparer.Ordinal)
            .ToList();

        var albumKeys = (albums ?? [])
            .Select(a => a.Key)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return DeleteTracksAsync(
            tracks,
            permanentDelete,
            cleanExclusiveAlbumFolders,
            deletedAlbumKeys: albumKeys,
            trashProvider: trashProvider,
            ct: ct);
    }

    public async Task<LibraryDeletionResult> DeleteTracksAsync(
        IReadOnlyList<TrackItem> tracks,
        bool permanentDelete,
        bool cleanExclusiveAlbumFolders,
        IReadOnlyList<string>? deletedAlbumKeys = null,
        IFileTrashProvider? trashProvider = null,
        CancellationToken ct = default)
    {
        string? musicRoot = _store.MusicRoot;
        if (string.IsNullOrWhiteSpace(musicRoot))
        {
            Notify("请先打开曲库后再执行删除。", "warning");
            return new LibraryDeletionResult([], [], [], [], 0, 0, 0, 0, 0);
        }

        var candidates = BuildDeletionCandidates(tracks ?? []);
        if (candidates.Count == 0)
        {
            Notify("所选条目中没有可删除的本地音频文件。", "warning");
            return new LibraryDeletionResult([], [], [], [], 0, 0, 0, 0, 0);
        }

        var targetUids = candidates
            .Select(c => c.TrackUid)
            .ToHashSet(StringComparer.Ordinal);

        ReleasePlaybackHandlesForDeletedTracks(targetUids);
        if (cleanExclusiveAlbumFolders)
        {
            CoverArtImageCache.Clear();
        }

        var syncStore = EnsureSyncStore();
        var options = new LibraryDeletionOptions(
            PermanentDelete: permanentDelete,
            CleanExclusiveAlbumFolders: cleanExclusiveAlbumFolders,
            AlbumKeysToCleanOutbox: deletedAlbumKeys);

        var pathsToSuppress = candidates
            .Select(c => c.FullPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();

        bool gateHeld = false;
        LibraryDeletionResult result;
        BeginBusy(permanentDelete ? $"正在永久删除 {candidates.Count} 首曲目..." : $"正在将 {candidates.Count} 首曲目移至回收站...");
        try
        {
            await _curationWriteGate.WaitAsync(ct);
            Interlocked.Increment(ref _curationWriteInProgress);
            gateHeld = true;

            using (_libraryWatcher?.SuspendWatching())
            {
                result = await Task.Run(() => LibraryDeletionService.ExecuteDeletion(
                    musicRoot,
                    _store.ManifestDbPath,
                    candidates,
                    options,
                    trashProvider,
                    syncStore), ct);
            }

            _libraryWatcher?.SuppressPathsTemporarily(pathsToSuppress, durationMs: 5000);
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

        var removedSet = result.DeletedTrackUids
            .Concat(result.AlreadyMissingTrackUids)
            .ToHashSet(StringComparer.Ordinal);

        if (removedSet.Count > 0)
        {
            _allTracks.RemoveAll(t => removedSet.Contains(t.TrackUid));
            if (InspectedTrack is not null && removedSet.Contains(InspectedTrack.TrackUid))
            {
                InspectTrack(null);
            }
            PruneClassicalSelection(removedSet);
            BumpLibraryDataVersion();
            UpdateClassicalAdaptiveState();
            RefreshInboxAuditCounts();
            TriggerFilterRefresh();
            RefreshStagingProposals();
            RefreshPlaylists();
            RefreshLanSyncUiState();
            ScheduleQuickplayBackgroundMaterialize(immediate: true);
        }

        string modeVerb = permanentDelete ? "永久删除" : "移至回收站";
        int succeededCount = result.DeletedTrackUids.Count;
        int missingCount = result.AlreadyMissingTrackUids.Count;
        int failedCount = result.Failures.Count;

        if (failedCount == 0)
        {
            string missingNote = missingCount > 0 ? $"（含 {missingCount} 首已缺失文件清理）" : "";
            string dirNote = result.RemovedDirectories.Count > 0 ? $"，清理 {result.RemovedDirectories.Count} 个目录" : "";
            Notify($"已将 {succeededCount} 首曲目{modeVerb}{missingNote}{dirNote}。", "success");
        }
        else if (succeededCount > 0 || missingCount > 0)
        {
            string firstReason = result.Failures[0].Reason;
            Notify(
                $"部分完成：已处理 {succeededCount + missingCount} 首，{failedCount} 首失败（{firstReason}）。失败曲目已保留在曲库中。",
                "warning");
        }
        else
        {
            Notify($"删除失败：{result.Failures[0].Reason}", "error");
        }

        return result;
    }

    private static List<LibraryDeletionCandidate> BuildDeletionCandidates(IReadOnlyList<TrackItem> tracks)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<LibraryDeletionCandidate>(tracks.Count);
        foreach (var t in tracks)
        {
            if (t is null || string.IsNullOrWhiteSpace(t.TrackUid) || string.IsNullOrWhiteSpace(t.FullPath))
                continue;
            if (t.TrackUid.StartsWith("unmatched:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seen.Add(t.TrackUid))
                continue;

            list.Add(new LibraryDeletionCandidate(
                TrackUid: t.TrackUid,
                RelPath: t.RelPath,
                FullPath: t.FullPath,
                Album: t.Album));
        }
        return list;
    }
}
