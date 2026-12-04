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
    public IReadOnlyList<LocalLibraryTrackRef> GetLibraryRefs() =>
        _allTracks.Select(t => new LocalLibraryTrackRef(
            t.TrackUid,
            t.RelPath,
            t.FullPath,
            t.Title,
            t.ArtistsDisplay,
            t.Album,
            t.DurationMs,
            t.SampleRateHz,
            t.ComposersDisplay,
            t.ConductorsDisplay,
            t.WorkName,
            t.MovementName,
            t.AlbumArtist,
            t.Genre
        )).ToList();

    public IReadOnlyList<TrackItem> SearchLibraryTracks(string query, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return _allTracks.Take(limit).ToList();
        }
        string q = query.Trim();
        return _allTracks
            .Where(t =>
                t.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.ArtistsDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.Album.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(limit)
            .ToList();
    }

    public PlaylistEntry ToPlaylistEntry(TrackItem track) =>
        string.IsNullOrWhiteSpace(track.RelPath)
            ? new PlaylistEntry(null, track.Title, track.ArtistsDisplay, track.Album, track.DurationMs, false, null)
            : new PlaylistEntry(track.RelPath, track.Title, track.ArtistsDisplay, track.Album, track.DurationMs, true, track.TrackUid);

    private readonly Dictionary<string, (DateTime WriteUtc, long Length, long DataVersion, PlaylistSummary Summary)> _playlistSummaryCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime WriteUtc, long Length, long DataVersion, PlaylistDocument Doc)> _playlistDocumentCache =
        new(StringComparer.OrdinalIgnoreCase);

    private PlaylistDocument LoadPlaylistDocumentCached(
        string filePath,
        PlaylistTrackMatcher.LibraryIndex index,
        string? musicRoot,
        long dataVersion)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return PlaylistStore.LoadPlaylist(filePath, index, musicRoot);
        }

        try
        {
            var fi = new FileInfo(filePath);
            if (fi.Exists)
            {
                DateTime writeUtc = fi.LastWriteTimeUtc;
                long len = fi.Length;
                if (_playlistDocumentCache.TryGetValue(filePath, out var cached)
                    && cached.WriteUtc == writeUtc
                    && cached.Length == len
                    && cached.DataVersion == dataVersion)
                {
                    return cached.Doc;
                }
                var loaded = PlaylistStore.LoadPlaylist(filePath, index, musicRoot);
                _playlistDocumentCache[filePath] = (writeUtc, len, dataVersion, loaded);
                int matched = loaded.Entries.Count(e => e.IsLocalMatched);
                _playlistSummaryCache[filePath] = (writeUtc, len, dataVersion, new PlaylistSummary(filePath, loaded.Name, filePath, loaded.Entries.Count, matched));
                return loaded;
            }
        }
        catch
        {
            // Fall back to direct load below
        }

        return PlaylistStore.LoadPlaylist(filePath, index, musicRoot);
    }

    private IReadOnlyList<PlaylistSummary> ListPlaylistsCached(
        string? musicRoot,
        PlaylistTrackMatcher.LibraryIndex index,
        long dataVersion)
    {
        string dir = PlaylistStore.GetPlaylistsDirectory(musicRoot);
        if (!Directory.Exists(dir)) return [];

        var files = Directory.EnumerateFiles(dir, "*.m3u8")
            .Concat(Directory.EnumerateFiles(dir, "*.m3u"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var summaries = new List<PlaylistSummary>(files.Count);
        foreach (string file in files)
        {
            try
            {
                var fi = new FileInfo(file);
                if (!fi.Exists) continue;
                DateTime writeUtc = fi.LastWriteTimeUtc;
                long len = fi.Length;
                if (_playlistSummaryCache.TryGetValue(file, out var cached)
                    && cached.WriteUtc == writeUtc
                    && cached.Length == len
                    && cached.DataVersion == dataVersion)
                {
                    summaries.Add(cached.Summary);
                    continue;
                }

                var doc = PlaylistStore.LoadPlaylist(file, index, musicRoot);
                int matched = doc.Entries.Count(e => e.IsLocalMatched);
                var summary = new PlaylistSummary(file, doc.Name, file, doc.Entries.Count, matched);
                _playlistSummaryCache[file] = (writeUtc, len, dataVersion, summary);
                _playlistDocumentCache[file] = (writeUtc, len, dataVersion, doc);
                summaries.Add(summary);
            }
            catch
            {
                // Skip unreadable/corrupt playlist file
            }
        }
        return summaries.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public PlaylistDocument LoadPlaylistDocument(PlaylistSummary summary) =>
        LoadPlaylistDocumentCached(summary.FilePath, BuildPlaylistLibraryIndex(), _store.MusicRoot, _libraryDataVersion);

    public void RefreshPlaylists()
    {
        string? prevPath = SelectedPlaylist?.FilePath;
        Playlists.Clear();
        foreach (var p in ListPlaylistsCached(_store.MusicRoot, BuildPlaylistLibraryIndex(), _libraryDataVersion))
        {
            Playlists.Add(p);
        }
        PlaylistsCountBadge = $"共 {Playlists.Count} 个歌单";
        if (!string.IsNullOrWhiteSpace(prevPath))
        {
            SelectedPlaylist = Playlists.FirstOrDefault(p =>
                string.Equals(p.FilePath, prevPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void SelectPlaylist(PlaylistSummary? playlist)
    {
        if (playlist is null)
        {
            NavigateToPrimary("collection", "tracks");
            return;
        }

        SelectedPlaylist = playlist;
        if (PrimaryNavId != "collection" || SecondarySubTab != "playlists")
        {
            PrimaryNavId = "collection";
            SecondarySubTab = "playlists";
            UpdateNavigationState();
        }
        LoadPlaylistTracksIntoView(playlist);
    }

    private void LoadPlaylistTracksIntoView(PlaylistSummary playlist)
    {
        var doc = LoadPlaylistDocumentCached(playlist.FilePath, BuildPlaylistLibraryIndex(), _store.MusicRoot, _libraryDataVersion);
        var byUid = GetTrackByUidMap();

        var loaded = new List<TrackItem>(doc.Entries.Count);
        for (int i = 0; i < doc.Entries.Count; i++)
        {
            var entry = doc.Entries[i];
            if (entry.IsLocalMatched && entry.MatchedTrackUid is not null && byUid.TryGetValue(entry.MatchedTrackUid, out var localTrack))
            {
                loaded.Add(localTrack);
            }
            else
            {
                loaded.Add(new TrackItem(
                    TrackUid: $"unmatched:{i}",
                    AudioFrameBlake3Hex: "",
                    RelPath: "",
                    FullPath: "",
                    Title: entry.Title,
                    Album: entry.Album ?? "",
                    ArtistsDisplay: entry.Artist,
                    ComposersDisplay: "",
                    ConductorsDisplay: "",
                    WorkDisplay: "",
                    Genre: "",
                    Year: null,
                    SampleRateHz: 0,
                    DurationMs: entry.DurationMs,
                    ReplayGainTrackDb: null,
                    DjScene: [],
                    DjVocals: null,
                    DjEnergy: null,
                    TempoBpm: null,
                    TempoBucket: null,
                    Moods: [],
                    Rating: 0,
                    LastPlayedTsMs: 0
                ));
            }
        }
        FilteredTracks.ReplaceAll(loaded);

        SelectedPlaylist = playlist;
        IsViewingPlaylist = true;
        RefreshBreadcrumbs(doc.Name);
        int localCount = doc.Entries.Count(e => e.IsLocalMatched);
        CurrentViewHeader = $"歌单: {doc.Name} ({doc.Entries.Count} 首 · {localCount} 本地)";
        ActiveFilterPillsSummary = $"歌单视图 · {doc.Name} · 本地匹配 {localCount} / {doc.Entries.Count}";
        StatusMessage = $"正在查看歌单 '{doc.Name}'：{doc.Entries.Count} 首（本地匹配 {localCount} 首，当前后台播放队列不受影响）。";
    }

    [RelayCommand]
    public void SaveCurrentPlaylistOrder()
    {
        if (!IsViewingPlaylist || SelectedPlaylist is null)
        {
            StatusMessage = "请先在歌单工作区选择一个歌单再保存拖拽排序。";
            return;
        }
        var updatedEntries = FilteredTracks.Select(ToPlaylistEntry).ToList();
        SaveEditedPlaylist(SelectedPlaylist, SelectedPlaylist.Name, updatedEntries);
        StatusMessage = $"已保存歌单 '{SelectedPlaylist.Name}' 的拖拽排序 ({updatedEntries.Count} 首)。";
    }

    [RelayCommand]
    public void ShowAllLibraryTracks() => SelectPlaylist(null);

    public void CreatePlaylist(string name, bool seedWithCurrentFilteredTracks)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Playlist name is required.", nameof(name));

        var entries = seedWithCurrentFilteredTracks
            ? FilteredTracks.Select(ToPlaylistEntry).ToList()
            : [];

        string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, name.Trim(), entries);
        RefreshPlaylists();
        var created = Playlists.FirstOrDefault(p =>
            string.Equals(Path.GetFullPath(p.FilePath), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase));
        if (created is not null)
        {
            SelectPlaylist(created);
        }
        StatusMessage = $"已创建歌单「{name.Trim()}」，共 {entries.Count} 首。";
    }

    public void SaveEditedPlaylist(PlaylistSummary target, string newName, IReadOnlyList<PlaylistEntry> updatedEntries)
    {
        string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, newName, updatedEntries, target.FilePath);
        RefreshPlaylists();
        var updated = Playlists.FirstOrDefault(p =>
            string.Equals(Path.GetFullPath(p.FilePath), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase));
        if (updated is not null)
        {
            SelectPlaylist(updated);
        }
        StatusMessage = $"已保存歌单「{newName}」（{updatedEntries.Count} 首）。";
    }

    public void DeleteSelectedPlaylist() => DeletePlaylist(SelectedPlaylist);

    public void DeletePlaylist(PlaylistSummary? target = null)
    {
        var actual = target ?? SelectedPlaylist;
        if (actual is null) return;

        int deletedIndex = -1;
        for (int i = 0; i < Playlists.Count; i++)
        {
            if (string.Equals(Playlists[i].FilePath, actual.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                deletedIndex = i;
                break;
            }
        }

        bool deletedWasSelected = SelectedPlaylist is not null
            && string.Equals(SelectedPlaylist.FilePath, actual.FilePath, StringComparison.OrdinalIgnoreCase);

        string deletedName = actual.Name;
        PlaylistStore.DeletePlaylist(actual.FilePath);
        var syncStore = EnsureSyncStore();
        if (syncStore is not null && syncStore.RemovePlaylistOutboxItemsByName(deletedName) > 0)
        {
            RefreshLanSyncUiState();
        }
        BumpLibraryDataVersion();
        RefreshPlaylists();

        if (deletedWasSelected || SelectedPlaylist is null)
        {
            if (Playlists.Count > 0)
            {
                int nextIdx = Math.Clamp(deletedIndex >= 0 ? deletedIndex : 0, 0, Playlists.Count - 1);
                var next = Playlists[nextIdx];
                SelectedPlaylist = next;
                LoadPlaylistTracksIntoView(next);
            }
            else
            {
                SelectedPlaylist = null;
                IsViewingPlaylist = false;
                FilteredTracks.ReplaceAll([]);
                CurrentViewHeader = "歌单工作区 (暂无 .m3u8 歌单，可新建或在线导入)";
                ActiveFilterPillsSummary = "Playlists · 支持 Spotify / Apple Music / Billboard / Kworb / TXT 导入";
                RefreshBreadcrumbs(null);
            }
        }

        StatusMessage = $"已删除歌单「{deletedName}」。";
    }

    private PlaylistTrackMatcher.LibraryIndex? _cachedPlaylistLibraryIndex;
    private long _cachedPlaylistLibraryIndexVersion = -1;

    public PlaylistTrackMatcher.LibraryIndex BuildPlaylistLibraryIndex()
    {
        if (_cachedPlaylistLibraryIndex is not null && _cachedPlaylistLibraryIndexVersion == _libraryDataVersion)
        {
            return _cachedPlaylistLibraryIndex;
        }
        var built = PlaylistTrackMatcher.BuildIndex(GetLibraryRefs());
        _cachedPlaylistLibraryIndex = built;
        _cachedPlaylistLibraryIndexVersion = _libraryDataVersion;
        return built;
    }

    public async Task<PlaylistTrackMatcher.LibraryIndex> GetOrBuildPlaylistLibraryIndexAsync(CancellationToken ct = default)
    {
        if (_cachedPlaylistLibraryIndex is not null && _cachedPlaylistLibraryIndexVersion == _libraryDataVersion)
        {
            return _cachedPlaylistLibraryIndex;
        }
        long ver = _libraryDataVersion;
        var refs = GetLibraryRefs();
        var built = await Task.Run(() => PlaylistTrackMatcher.BuildIndex(refs), ct);
        if (_libraryDataVersion == ver)
        {
            _cachedPlaylistLibraryIndex = built;
            _cachedPlaylistLibraryIndexVersion = ver;
        }
        return built;
    }

    public async Task RefreshPlaylistsAsync(CancellationToken ct = default)
    {
        string? prevPath = SelectedPlaylist?.FilePath;
        string? musicRoot = _store.MusicRoot;
        long ver = _libraryDataVersion;
        var index = await GetOrBuildPlaylistLibraryIndexAsync(ct);
        var list = await Task.Run(() => PlaylistStore.ListPlaylists(musicRoot, index), ct);
        if (ver == _libraryDataVersion)
        {
            foreach (var p in list)
            {
                try
                {
                    var fi = new FileInfo(p.FilePath);
                    if (fi.Exists)
                    {
                        _playlistSummaryCache[p.FilePath] = (fi.LastWriteTimeUtc, fi.Length, ver, p);
                    }
                }
                catch { }
            }
        }

        Playlists.Clear();
        foreach (var p in list)
        {
            Playlists.Add(p);
        }
        PlaylistsCountBadge = $"共 {Playlists.Count} 个歌单";
        if (!string.IsNullOrWhiteSpace(prevPath))
        {
            SelectedPlaylist = Playlists.FirstOrDefault(p =>
                string.Equals(p.FilePath, prevPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public int CountTracksAlreadyInPlaylist(
        PlaylistSummary target,
        IReadOnlyList<TrackItem> tracks,
        PlaylistTrackMatcher.LibraryIndex? cachedIndex = null)
    {
        if (target is null || tracks is null || tracks.Count == 0 || !File.Exists(target.FilePath))
            return 0;

        var index = cachedIndex ?? BuildPlaylistLibraryIndex();
        var doc = LoadPlaylistDocumentCached(target.FilePath, index, _store.MusicRoot, _libraryDataVersion);
        var candidates = tracks.Select(ToPlaylistEntry).ToList();
        return PlaylistStore.CountExistingMatches(doc.Entries, candidates);
    }

    public async Task<Dictionary<string, int>> CountTracksOverlapAcrossPlaylistsAsync(
        IReadOnlyList<PlaylistSummary> playlists,
        IReadOnlyList<TrackItem> tracks,
        CancellationToken ct = default)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (playlists.Count == 0 || tracks.Count == 0)
            return result;

        var candidates = tracks.Select(ToPlaylistEntry).ToList();
        string? musicRoot = _store.MusicRoot;
        var targets = playlists.Select(p => p.FilePath).ToList();

        return await Task.Run(() =>
        {
            var map = new Dictionary<string, int>(targets.Count, StringComparer.OrdinalIgnoreCase);
            foreach (string path in targets)
            {
                ct.ThrowIfCancellationRequested();
                map[path] = PlaylistStore.CountExistingMatchesFast(path, candidates, musicRoot);
            }
            return map;
        }, ct);
    }

    private void UpsertSinglePlaylistSummary(PlaylistSummary updated, string? previousFilePath = null)
    {
        int existingIdx = -1;
        for (int i = 0; i < Playlists.Count; i++)
        {
            if (string.Equals(Playlists[i].FilePath, updated.FilePath, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(previousFilePath)
                    && string.Equals(Playlists[i].FilePath, previousFilePath, StringComparison.OrdinalIgnoreCase)))
            {
                existingIdx = i;
                break;
            }
        }

        if (existingIdx >= 0)
        {
            Playlists[existingIdx] = updated;
        }
        else
        {
            int insertIdx = 0;
            while (insertIdx < Playlists.Count
                && StringComparer.CurrentCultureIgnoreCase.Compare(Playlists[insertIdx].Name, updated.Name) < 0)
            {
                insertIdx++;
            }
            Playlists.Insert(insertIdx, updated);
        }
        PlaylistsCountBadge = $"共 {Playlists.Count} 个歌单";

        if (SelectedPlaylist is not null
            && (string.Equals(SelectedPlaylist.FilePath, updated.FilePath, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(previousFilePath)
                    && string.Equals(SelectedPlaylist.FilePath, previousFilePath, StringComparison.OrdinalIgnoreCase))))
        {
            SelectedPlaylist = updated;
        }
    }

    public async Task<PlaylistAppendResult> AddTracksToPlaylistAsync(
        IReadOnlyList<TrackItem> tracks,
        PlaylistSummary target,
        bool skipDuplicates = true,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        var entries = (tracks ?? []).Select(ToPlaylistEntry).ToList();
        string? musicRoot = _store.MusicRoot;
        var index = await GetOrBuildPlaylistLibraryIndexAsync(ct);

        var result = await Task.Run(() =>
            PlaylistStore.AppendEntriesToPlaylist(musicRoot, target, entries, index, skipDuplicates), ct);

        int addedMatched = Math.Min(result.AddedCount, entries.Count(e => e.IsLocalMatched));
        var updatedSummary = new PlaylistSummary(
            Id: result.FilePath,
            Name: result.PlaylistName,
            FilePath: result.FilePath,
            TotalCount: result.TotalCount,
            LocalMatchedCount: Math.Min(result.TotalCount, target.LocalMatchedCount + addedMatched));

        UpsertSinglePlaylistSummary(updatedSummary, target.FilePath);
        if (IsViewingPlaylist
            && SelectedPlaylist is not null
            && string.Equals(Path.GetFullPath(SelectedPlaylist.FilePath), Path.GetFullPath(result.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            LoadPlaylistTracksIntoView(SelectedPlaylist);
        }

        if (result.AddedCount > 0)
        {
            string skipNote = result.SkippedDuplicateCount > 0 ? $"（跳过 {result.SkippedDuplicateCount} 首重复）" : "";
            StatusMessage = $"已将 {result.AddedCount} 首曲目添加到歌单「{result.PlaylistName}」{skipNote}。";
        }
        else
        {
            StatusMessage = $"所选曲目均已在歌单「{result.PlaylistName}」中，未重复添加。";
        }

        return result;
    }

    public async Task<PlaylistSummary> CreatePlaylistWithTracksAsync(
        string name,
        IReadOnlyList<TrackItem> tracks,
        bool skipDuplicates = true,
        bool navigateToPlaylist = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Playlist name is required.", nameof(name));

        string cleanName = name.Trim();
        var rawEntries = (tracks ?? []).Select(ToPlaylistEntry).ToList();
        string? musicRoot = _store.MusicRoot;

        var (savedPath, entries) = await Task.Run(() =>
        {
            var deduped = skipDuplicates ? PlaylistStore.DeduplicateEntries(rawEntries) : rawEntries;
            string path = PlaylistStore.SavePlaylist(musicRoot, cleanName, deduped);
            return (path, deduped);
        }, ct);

        var created = new PlaylistSummary(
            Id: savedPath,
            Name: cleanName,
            FilePath: savedPath,
            TotalCount: entries.Count,
            LocalMatchedCount: entries.Count(e => e.IsLocalMatched));

        UpsertSinglePlaylistSummary(created);
        if (navigateToPlaylist)
        {
            SelectPlaylist(created);
        }

        StatusMessage = $"已创建歌单「{cleanName}」，共 {entries.Count} 首。";
        return created;
    }

    public async Task RestorePlaylistEntriesInPlaceAsync(
        PlaylistSummary target,
        IReadOnlyList<PlaylistEntry> entries,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        string? musicRoot = _store.MusicRoot;
        string savedPath = await Task.Run(
            () => PlaylistStore.SavePlaylist(musicRoot, target.Name, entries, target.FilePath), ct);

        var updatedSummary = new PlaylistSummary(
            Id: savedPath,
            Name: target.Name,
            FilePath: savedPath,
            TotalCount: entries.Count,
            LocalMatchedCount: entries.Count(e => e.IsLocalMatched));

        UpsertSinglePlaylistSummary(updatedSummary, target.FilePath);
        if (IsViewingPlaylist
            && SelectedPlaylist is not null
            && string.Equals(Path.GetFullPath(SelectedPlaylist.FilePath), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase))
        {
            LoadPlaylistTracksIntoView(SelectedPlaylist);
        }
    }

    public PlaylistAppendResult AddTracksToPlaylist(
        IReadOnlyList<TrackItem> tracks,
        PlaylistSummary target,
        bool skipDuplicates = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        var entries = (tracks ?? []).Select(ToPlaylistEntry).ToList();
        var result = PlaylistStore.AppendEntriesToPlaylist(
            _store.MusicRoot,
            target,
            entries,
            BuildPlaylistLibraryIndex(),
            skipDuplicates);

        int addedMatched = Math.Min(result.AddedCount, entries.Count(e => e.IsLocalMatched));
        UpsertSinglePlaylistSummary(new PlaylistSummary(
            Id: result.FilePath,
            Name: result.PlaylistName,
            FilePath: result.FilePath,
            TotalCount: result.TotalCount,
            LocalMatchedCount: Math.Min(result.TotalCount, target.LocalMatchedCount + addedMatched)),
            target.FilePath);
        if (IsViewingPlaylist
            && SelectedPlaylist is not null
            && string.Equals(Path.GetFullPath(SelectedPlaylist.FilePath), Path.GetFullPath(result.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            LoadPlaylistTracksIntoView(SelectedPlaylist);
        }

        if (result.AddedCount > 0)
        {
            string skipNote = result.SkippedDuplicateCount > 0 ? $"（跳过 {result.SkippedDuplicateCount} 首重复）" : "";
            StatusMessage = $"已将 {result.AddedCount} 首曲目添加到歌单「{result.PlaylistName}」{skipNote}。";
        }
        else
        {
            StatusMessage = $"所选曲目均已在歌单「{result.PlaylistName}」中，未重复添加。";
        }

        return result;
    }

    public PlaylistSummary CreatePlaylistWithTracks(
        string name,
        IReadOnlyList<TrackItem> tracks,
        bool skipDuplicates = true,
        bool navigateToPlaylist = false)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Playlist name is required.", nameof(name));

        string cleanName = name.Trim();
        var rawEntries = (tracks ?? []).Select(ToPlaylistEntry).ToList();
        var entries = skipDuplicates ? PlaylistStore.DeduplicateEntries(rawEntries) : rawEntries;

        string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, cleanName, entries);
        var created = new PlaylistSummary(savedPath, cleanName, savedPath, entries.Count, entries.Count(e => e.IsLocalMatched));
        UpsertSinglePlaylistSummary(created);

        if (navigateToPlaylist)
        {
            SelectPlaylist(created);
        }

        StatusMessage = $"已创建歌单「{cleanName}」，共 {entries.Count} 首。";
        return created;
    }

    public void RestorePlaylistEntriesInPlace(PlaylistSummary target, IReadOnlyList<PlaylistEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(target);
        string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, target.Name, entries, target.FilePath);
        UpsertSinglePlaylistSummary(new PlaylistSummary(
            Id: savedPath,
            Name: target.Name,
            FilePath: savedPath,
            TotalCount: entries.Count,
            LocalMatchedCount: entries.Count(e => e.IsLocalMatched)),
            target.FilePath);
        if (IsViewingPlaylist
            && SelectedPlaylist is not null
            && string.Equals(Path.GetFullPath(SelectedPlaylist.FilePath), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase))
        {
            LoadPlaylistTracksIntoView(SelectedPlaylist);
        }
    }

    public void AddTrackToCurrentOrNamedPlaylist(TrackItem track, string? playlistName = null)
    {
        var target = SelectedPlaylist ?? Playlists.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(playlistName) && string.Equals(p.Name, playlistName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            string name = string.IsNullOrWhiteSpace(playlistName) ? "Favorites" : playlistName.Trim();
            string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, name, [ToPlaylistEntry(track)]);
            RefreshPlaylists();
            StatusMessage = $"已创建歌单「{name}」并加入「{track.Title}」。";
            var created = Playlists.FirstOrDefault(p => string.Equals(p.FilePath, savedPath, StringComparison.OrdinalIgnoreCase));
            if (created is not null) SelectPlaylist(created);
            return;
        }

        var doc = LoadPlaylistDocument(target);
        var updatedEntries = doc.Entries.ToList();
        updatedEntries.Add(ToPlaylistEntry(track));
        SaveEditedPlaylist(target, doc.Name, updatedEntries);
    }

    public async Task ImportPlaylistFromUrlAsync(
        string url,
        string? customName = null,
        int maxTracks = 200,
        CancellationToken ct = default)
    {
        StatusMessage = $"正在导入歌单：{url}";
        var parsed = await PlaylistImporter.FetchAndParseUrlAsync(url, maxTracks, ct: ct);
        string finalName = string.IsNullOrWhiteSpace(customName) ? parsed.Title : customName.Trim();
        var entries = PlaylistTrackMatcher.ResolveSeeds(parsed.Tracks, GetLibraryRefs(), _store.MusicRoot);
        string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, finalName, entries);
        RefreshPlaylists();
        var imported = Playlists.FirstOrDefault(p =>
            string.Equals(Path.GetFullPath(p.FilePath), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase));
        if (imported is not null)
        {
            SelectPlaylist(imported);
        }
        StatusMessage = $"已导入歌单「{finalName}」（{parsed.SourceKind}）：共 {entries.Count} 首，本地匹配 {entries.Count(e => e.IsLocalMatched)} 首。";
    }

    public void ImportPlaylistFromText(string textContent, string playlistName, int maxTracks = 5000)
    {
        var parsed = PlaylistImporter.ParseTextPlaylist(textContent, playlistName, maxTracks);
        string finalName = string.IsNullOrWhiteSpace(playlistName) ? parsed.Title : playlistName.Trim();
        var entries = PlaylistTrackMatcher.ResolveSeeds(parsed.Tracks, GetLibraryRefs(), _store.MusicRoot);
        string savedPath = PlaylistStore.SavePlaylist(_store.MusicRoot, finalName, entries);
        RefreshPlaylists();
        var imported = Playlists.FirstOrDefault(p =>
            string.Equals(Path.GetFullPath(p.FilePath), Path.GetFullPath(savedPath), StringComparison.OrdinalIgnoreCase));
        if (imported is not null)
        {
            SelectPlaylist(imported);
        }
        StatusMessage = $"已导入歌单「{finalName}」（{parsed.SourceKind}）：共 {entries.Count} 首，本地匹配 {entries.Count(e => e.IsLocalMatched)} 首。";
    }

    public PlaylistBatchRematchSummary RematchPlaylistsAndPersist(IReadOnlyList<PlaylistSummary>? targets = null)
    {
        if (_allTracks.Count == 0)
        {
            StatusMessage = "当前曲库为空，请先打开曲库后再重匹歌单。";
            return new PlaylistBatchRematchSummary(0, 0, 0, 0, 0, 0);
        }

        var index = PlaylistTrackMatcher.BuildIndex(GetLibraryRefs());
        PlaylistBatchRematchSummary summary;

        if (targets is { Count: > 0 })
        {
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0;
            int updated = 0;
            int totalTracks = 0;
            int totalMatched = 0;
            int newlyMatched = 0;
            int pathRepaired = 0;

            foreach (var target in targets)
            {
                if (string.IsNullOrWhiteSpace(target.FilePath) || !File.Exists(target.FilePath)) continue;
                string fullPath = Path.GetFullPath(target.FilePath);
                if (!seenPaths.Add(fullPath)) continue;

                try
                {
                    var res = PlaylistStore.RematchPlaylist(target.FilePath, index, _store.MusicRoot, persistIfChanged: true);
                    scanned++;
                    if (res.WasSaved) updated++;
                    totalTracks += res.TotalCount;
                    totalMatched += res.MatchedCount;
                    newlyMatched += res.NewlyMatchedCount;
                    pathRepaired += res.PathRepairedCount;
                }
                catch
                {
                    // Skip unreadable/corrupt playlist file
                }
            }

            summary = new PlaylistBatchRematchSummary(
                PlaylistsScanned: scanned,
                PlaylistsUpdated: updated,
                TotalTracks: totalTracks,
                TotalMatched: totalMatched,
                NewlyMatchedCount: newlyMatched,
                PathRepairedCount: pathRepaired);
        }
        else
        {
            summary = PlaylistStore.RematchAllPlaylists(_store.MusicRoot, index, persistIfChanged: true);
        }

        BumpLibraryDataVersion();
        RefreshPlaylists();
        if (IsViewingPlaylist && SelectedPlaylist is not null && PrimaryNavId == "collection" && SecondarySubTab == "playlists")
        {
            LoadPlaylistTracksIntoView(SelectedPlaylist);
        }

        if (summary.PlaylistsScanned == 0)
        {
            StatusMessage = "当前曲库下暂无可重匹的 .m3u8 歌单。";
        }
        else if (summary.PlaylistsUpdated > 0)
        {
            StatusMessage =
                $"重匹完成：检查 {summary.PlaylistsScanned} 个歌单，写回更新 {summary.PlaylistsUpdated} 个（新匹配 +{summary.NewlyMatchedCount} 首，修复路径 {summary.PathRepairedCount} 首，当前共匹配 {summary.TotalMatched} / {summary.TotalTracks} 首）。";
            Notify(StatusMessage, "success");
        }
        else
        {
            StatusMessage =
                $"重匹完成：检查 {summary.PlaylistsScanned} 个歌单，均已是最新匹配状态（共匹配 {summary.TotalMatched} / {summary.TotalTracks} 首）。";
            Notify(StatusMessage, "info");
        }

        return summary;
    }

}
