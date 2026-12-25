using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tonewise.Desktop.Models;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Curation;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private IReadOnlyList<ClassicalComposerNode<TrackItem>> _allClassicalComposerNodes = [];
    private IReadOnlyList<ClassicalComposerViewItem> _allClassicalComposerItems = [];
    private Dictionary<string, IReadOnlyList<ClassicalComposerViewItem>> _classicalComposerItemsByEra = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ClassicalComposerNode<TrackItem>> _allClassicalEnsembleNodes = [];
    private IReadOnlyList<ClassicalComposerViewItem> _allClassicalEnsembleItems = [];
    private long _classicalHierarchyBuiltVersion = -1;
    private bool _classicalJumpMatrixDirty = true;
    private string? _pendingClassicalComposerToOpen;
    private readonly HashSet<string> _selectedClassicalTrackUids = new(StringComparer.Ordinal);
    private string? _classicalSelectionAnchorTrackUid;

    public bool IsWorkbenchCommandBarVisible =>
        IsTrackTableVisible || IsAlbumsWallExpanded || (IsNavClassicalWorks && IsClassicalComposerDetailOpen);

    public string ClassicalJumpButtonText => ShowClassicalEnsembles ? "a–z" : "era · a–z";
    public string ClassicalJumpMatrixHeader => ShowClassicalEnsembles ? "ensembles · a–z" : "composers · era & a–z";

    public BulkObservableCollection<ClassicalComposerViewItem> ClassicalComposers { get; } = [];
    public BulkObservableCollection<ClassicalWorkViewItem> ClassicalVisibleWorks { get; } = [];
    public ObservableCollection<ClassicalJumpTileItem> ClassicalJumpEraTiles { get; } = [];
    public ObservableCollection<ClassicalJumpTileItem> ClassicalJumpInitialTiles { get; } = [];

    [ObservableProperty]
    private bool _hasClassicalComposers;

    [ObservableProperty]
    private bool _isClassicalComposerDetailOpen;

    [ObservableProperty]
    private bool _isClassicalComposerIndexVisible = true;

    [ObservableProperty]
    private bool _isClassicalJumpMatrixOpen;

    [ObservableProperty]
    private string _classicalSelectedEra = "";

    [ObservableProperty]
    private string _classicalSelectedForm = "all";

    [ObservableProperty]
    private string _classicalDetailComposerLower = "";

    [ObservableProperty]
    private string _classicalDetailStatsLine = "";

    private ClassicalComposerNode<TrackItem>? _selectedClassicalComposerNode;

    public bool IsClassicalEraAll => string.IsNullOrWhiteSpace(ClassicalSelectedEra);
    public bool IsClassicalEraBaroque => ClassicalSelectedEra == "baroque";
    public bool IsClassicalEraClassical => ClassicalSelectedEra == "classical";
    public bool IsClassicalEraRomantic => ClassicalSelectedEra == "romantic";
    public bool IsClassicalEraModern => ClassicalSelectedEra == "modern";

    public bool IsClassicalFormAll => ClassicalSelectedForm == "all";
    public bool IsClassicalFormSymphonies => ClassicalSelectedForm == "symphonies";
    public bool IsClassicalFormConcertos => ClassicalSelectedForm == "concertos";
    public bool IsClassicalFormChamber => ClassicalSelectedForm == "chamber";
    public bool IsClassicalFormSolo => ClassicalSelectedForm == "solo";

    partial void OnClassicalSelectedEraChanged(string value)
    {
        OnPropertyChanged(nameof(IsClassicalEraAll));
        OnPropertyChanged(nameof(IsClassicalEraBaroque));
        OnPropertyChanged(nameof(IsClassicalEraClassical));
        OnPropertyChanged(nameof(IsClassicalEraRomantic));
        OnPropertyChanged(nameof(IsClassicalEraModern));
    }

    partial void OnClassicalSelectedFormChanged(string value)
    {
        OnPropertyChanged(nameof(IsClassicalFormAll));
        OnPropertyChanged(nameof(IsClassicalFormSymphonies));
        OnPropertyChanged(nameof(IsClassicalFormConcertos));
        OnPropertyChanged(nameof(IsClassicalFormChamber));
        OnPropertyChanged(nameof(IsClassicalFormSolo));
    }

    partial void OnIsClassicalComposerDetailOpenChanged(bool value)
    {
        IsClassicalComposerIndexVisible = !value;
        if (!value)
        {
            ClearClassicalSelection();
        }
        OnPropertyChanged(nameof(IsWorkbenchCommandBarVisible));
        UpdateCanNavigateBack();
    }

    partial void OnIsTrackTableVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWorkbenchCommandBarVisible));
    }

    partial void OnIsAlbumsWallExpandedChanged(bool value)
    {
        if (!value)
        {
            SelectedAlbumCount = 0;
        }
        OnPropertyChanged(nameof(IsWorkbenchCommandBarVisible));
    }

    partial void OnIsNavClassicalWorksChanged(bool value)
    {
        if (!value)
        {
            ClearClassicalSelection();
        }
        OnPropertyChanged(nameof(IsWorkbenchCommandBarVisible));
    }

    partial void OnIsMultiSelectModeChanged(bool value)
    {
        SyncClassicalMultiSelectMode();
    }

    private void RebuildClassicalHierarchyIndex(bool force = false)
    {
        var activeList = ShowClassicalEnsembles ? _allClassicalEnsembleNodes : _allClassicalComposerNodes;
        if (!force && _classicalHierarchyBuiltVersion == _libraryDataVersion && activeList.Count > 0)
        {
            ApplyClassicalComposerFilter();
            return;
        }

        var portraitDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            portraitDirs.Add(Path.Combine(_store.MusicRoot, ".tonewise", "composers"));
        }

        var seedList = _allTracks.Select(t => new ClassicalTrackSeed<TrackItem>(
            Track: t,
            TrackUid: t.TrackUid,
            Title: t.Title,
            Album: t.Album,
            ArtistsDisplay: t.ArtistsDisplay,
            ComposersDisplay: t.ComposersDisplay,
            ConductorsDisplay: t.ConductorsDisplay,
            WorkName: string.IsNullOrWhiteSpace(t.WorkName) ? null : t.WorkName,
            MovementName: string.IsNullOrWhiteSpace(t.MovementName) ? null : t.MovementName,
            MovementNumber: t.MovementNumber,
            DiscNumber: t.DiscNumber,
            TrackNumber: t.TrackNumber,
            Year: t.Year,
            Genre: t.Genre,
            DurationMs: t.DurationMs,
            AlbumArtist: t.AlbumArtist)).ToList();

        // Build only the active classical hierarchy mode on demand using PortraitDirectorySnapshot.
        if (ShowClassicalEnsembles)
        {
            _allClassicalEnsembleNodes = ClassicalHierarchyBuilder.BuildByEnsemble(
                seedList,
                SplitComposers,
                SplitPerformers,
                (album, cond) => WorkAwareShuffleEngine.BuildAlbumScope(album, cond),
                portraitDirs,
                (album, cond, albumArtist) => WorkAwareShuffleEngine.BuildAlbumScope(album, cond, albumArtist));
            _allClassicalEnsembleItems = _allClassicalEnsembleNodes.Select(n => new ClassicalComposerViewItem(n)).ToList();
        }
        else
        {
            _allClassicalComposerNodes = ClassicalHierarchyBuilder.Build(
                seedList,
                SplitComposers,
                SplitPerformers,
                (album, cond) => WorkAwareShuffleEngine.BuildAlbumScope(album, cond),
                portraitDirs,
                (album, cond, albumArtist) => WorkAwareShuffleEngine.BuildAlbumScope(album, cond, albumArtist));
            var allItems = new List<ClassicalComposerViewItem>(_allClassicalComposerNodes.Count);
            var eraBuckets = new Dictionary<string, List<ClassicalComposerViewItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (string eraKey in ClassicalHierarchyBuilder.EraKeys)
            {
                eraBuckets[eraKey] = [];
            }
            foreach (var node in _allClassicalComposerNodes)
            {
                var viewItem = new ClassicalComposerViewItem(node);
                allItems.Add(viewItem);
                if (!string.IsNullOrWhiteSpace(node.Era) && eraBuckets.TryGetValue(node.Era, out var bucket))
                {
                    bucket.Add(viewItem);
                }
            }
            _allClassicalComposerItems = allItems;
            _classicalComposerItemsByEra = eraBuckets.ToDictionary(
                kv => kv.Key,
                kv => (IReadOnlyList<ClassicalComposerViewItem>)kv.Value,
                StringComparer.OrdinalIgnoreCase);
        }
        _classicalHierarchyBuiltVersion = _libraryDataVersion;

        ApplyClassicalComposerFilter();

        if (!string.IsNullOrWhiteSpace(_pendingClassicalComposerToOpen))
        {
            string pending = _pendingClassicalComposerToOpen;
            _pendingClassicalComposerToOpen = null;
            OpenClassicalComposerByName(pending);
        }
        else if (_selectedClassicalComposerNode is not null)
        {
            var activeNodes = ShowClassicalEnsembles ? _allClassicalEnsembleNodes : _allClassicalComposerNodes;
            var refreshed = activeNodes.FirstOrDefault(c =>
                string.Equals(c.ComposerName, _selectedClassicalComposerNode.ComposerName, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null)
            {
                OpenClassicalComposerNode(refreshed, resetForm: false);
            }
            else
            {
                CloseClassicalComposerDetail();
            }
        }
    }

    private void ApplyClassicalComposerFilter()
    {
        string q = SearchQuery.Trim();
        IReadOnlyList<ClassicalComposerViewItem> sourceItems;
        IReadOnlyList<ClassicalComposerViewItem> filteredItems;

        if (ShowClassicalEnsembles)
        {
            sourceItems = _allClassicalEnsembleItems;
            filteredItems = string.IsNullOrEmpty(q)
                ? sourceItems
                : sourceItems.Where(e =>
                        e.ComposerName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || e.Node.Works.Any(w =>
                            w.WorkTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                            || w.ComposerName.Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
        }
        else
        {
            sourceItems = _allClassicalComposerItems;
            IReadOnlyList<ClassicalComposerViewItem> eraItems = string.IsNullOrWhiteSpace(ClassicalSelectedEra)
                ? _allClassicalComposerItems
                : (_classicalComposerItemsByEra.TryGetValue(ClassicalSelectedEra.Trim(), out var bucket) ? bucket : []);

            filteredItems = string.IsNullOrEmpty(q)
                ? eraItems
                : eraItems.Where(c =>
                        c.ComposerName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrEmpty(c.Era) && c.Era.Contains(q, StringComparison.OrdinalIgnoreCase))
                        || c.Node.Works.Any(w => w.WorkTitle.Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
        }

        ClassicalComposers.ReplaceAll(filteredItems);
        HasClassicalComposers = sourceItems.Count > 0;
        _classicalJumpMatrixDirty = true;

        if (IsClassicalJumpMatrixOpen)
        {
            SyncClassicalJumpMatrixTiles();
        }
    }

    private void SyncClassicalJumpMatrixTiles()
    {
        if (!_classicalJumpMatrixDirty && ClassicalJumpEraTiles.Count > 0 && ClassicalJumpInitialTiles.Count > 0)
        {
            return;
        }

        if (ClassicalJumpEraTiles.Count == 0)
        {
            foreach (string era in ClassicalHierarchyBuilder.EraKeys)
            {
                ClassicalJumpEraTiles.Add(new ClassicalJumpTileItem(
                    era,
                    isAvailable: true,
                    isSelected: string.Equals(ClassicalSelectedEra, era, StringComparison.OrdinalIgnoreCase)));
            }
        }
        else
        {
            foreach (var tile in ClassicalJumpEraTiles)
            {
                tile.IsSelected = string.Equals(ClassicalSelectedEra, tile.Key, StringComparison.OrdinalIgnoreCase);
            }
        }

        var availableInitials = ClassicalComposers.Select(c => c.Initial).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ClassicalJumpInitialTiles.Count == 0)
        {
            foreach (string key in ClassicalHierarchyBuilder.JumpMatrixKeys)
            {
                ClassicalJumpInitialTiles.Add(new ClassicalJumpTileItem(
                    key,
                    isAvailable: availableInitials.Contains(key)));
            }
        }
        else
        {
            foreach (var tile in ClassicalJumpInitialTiles)
            {
                tile.IsAvailable = availableInitials.Contains(tile.Key);
            }
        }

        _classicalJumpMatrixDirty = false;
    }

    public void SetClassicalEraFilter(string? era)
    {
        if (_allTracks.Count > 0 && (_allClassicalComposerNodes.Count == 0 || _classicalHierarchyBuiltVersion != _libraryDataVersion))
        {
            RebuildClassicalHierarchyIndex();
        }
        string clean = (era ?? "").Trim().ToLowerInvariant();
        if (clean is "all" or "all eras") clean = "";
        string nextEra = string.Equals(ClassicalSelectedEra, clean, StringComparison.Ordinal) ? "" : clean;
        if (string.Equals(ClassicalSelectedEra, nextEra, StringComparison.Ordinal)
            && !IsClassicalComposerDetailOpen
            && (ClassicalComposers.Count > 0 || _allClassicalComposerItems.Count == 0))
        {
            return;
        }
        ClassicalSelectedEra = nextEra;
        IsClassicalComposerDetailOpen = false;
        _selectedClassicalComposerNode = null;
        ApplyClassicalComposerFilter();
        if (IsNavClassicalWorks)
        {
            CurrentViewHeader = $"古典馆藏 ({ClassicalComposers.Count} 位作曲家)";
        }
    }

    public void OpenClassicalJumpMatrix()
    {
        SyncClassicalJumpMatrixTiles();
        IsClassicalJumpMatrixOpen = true;
    }

    public void CloseClassicalJumpMatrix() => IsClassicalJumpMatrixOpen = false;

    public ClassicalComposerViewItem? ResolveJumpTargetForInitial(string? initial)
    {
        if (string.IsNullOrWhiteSpace(initial)) return null;
        string clean = initial.Trim().ToLowerInvariant();
        IsClassicalJumpMatrixOpen = false;
        IsClassicalComposerDetailOpen = false;
        _selectedClassicalComposerNode = null;
        return ClassicalComposers.FirstOrDefault(c => string.Equals(c.Initial, clean, StringComparison.OrdinalIgnoreCase));
    }

    public void OpenClassicalComposer(ClassicalComposerViewItem? item)
    {
        if (item is null) return;
        OpenClassicalComposerNode(item.Node, resetForm: true);
    }

    public void OpenClassicalComposerByName(string? composerName)
    {
        if (string.IsNullOrWhiteSpace(composerName)) return;
        ShowClassicalEnsembles = false;
        if (_allClassicalComposerNodes.Count == 0 && _allTracks.Count > 0)
        {
            RebuildClassicalHierarchyIndex();
        }
        var match = _allClassicalComposerNodes.FirstOrDefault(c =>
                string.Equals(c.ComposerName, composerName.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? _allClassicalComposerNodes.FirstOrDefault(c =>
                c.ComposerName.Contains(composerName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            OpenClassicalComposerNode(match, resetForm: true);
        }
        else
        {
            _pendingClassicalComposerToOpen = composerName.Trim();
        }
    }

    private void OpenClassicalComposerNode(ClassicalComposerNode<TrackItem> node, bool resetForm)
    {
        _selectedClassicalComposerNode = node;
        ClassicalDetailComposerLower = node.DisplayLowercase;
        ClassicalDetailStatsLine = node.StatsLine;
        if (resetForm) ClassicalSelectedForm = "all";
        IsClassicalJumpMatrixOpen = false;
        IsClassicalComposerDetailOpen = true;
        RefreshBreadcrumbs(node.DisplayLowercase);
        RebuildClassicalVisibleWorks();
    }

    public void CloseClassicalComposerDetail()
    {
        _selectedClassicalComposerNode = null;
        ClassicalDetailComposerLower = "";
        ClassicalDetailStatsLine = "";
        ClassicalVisibleWorks.Clear();
        IsClassicalComposerDetailOpen = false;
        RefreshBreadcrumbs();
    }

    public void SetClassicalFormFilter(string? form)
    {
        ClassicalSelectedForm = string.IsNullOrWhiteSpace(form) ? "all" : form.Trim().ToLowerInvariant();
        RebuildClassicalVisibleWorks();
    }

    private void RebuildClassicalVisibleWorks()
    {
        if (_selectedClassicalComposerNode is null)
        {
            ClassicalVisibleWorks.Clear();
            return;
        }
        var previouslyExpanded = ClassicalVisibleWorks
            .Where(w => w.IsExpanded)
            .Select(w => w.Key)
            .ToHashSet(StringComparer.Ordinal);
        var previousRecordingIndex = ClassicalVisibleWorks
            .ToDictionary(w => w.Key, w => w.SelectedRecordingIndex, StringComparer.Ordinal);
        var works = ClassicalHierarchyBuilder.FilterByForm(_selectedClassicalComposerNode.Works, ClassicalSelectedForm);
        bool autoExpandAll = works.Count <= 3;
        string? curUid = CurrentTrack?.TrackUid;
        var built = new List<ClassicalWorkViewItem>(works.Count);
        foreach (var w in works)
        {
            bool expanded = autoExpandAll || previouslyExpanded.Contains(w.Key);
            var item = new ClassicalWorkViewItem(
                w,
                expanded,
                curUid,
                _selectedClassicalTrackUids,
                IsMultiSelectMode);
            if (previousRecordingIndex.TryGetValue(w.Key, out int prevRecIdx)
                && prevRecIdx > 0
                && prevRecIdx < item.Recordings.Count)
            {
                item.SelectRecording(prevRecIdx, curUid, _selectedClassicalTrackUids);
            }
            built.Add(item);
        }
        ClassicalVisibleWorks.ReplaceAll(built);
    }

    public void ToggleClassicalWorkExpanded(ClassicalWorkViewItem? workItem)
    {
        if (workItem is null) return;
        workItem.IsExpanded = !workItem.IsExpanded;
    }

    public void SelectClassicalRecording(ClassicalRecordingViewItem? recItem)
    {
        if (recItem is null) return;
        var workItem = ClassicalVisibleWorks.FirstOrDefault(w => string.Equals(w.Key, recItem.WorkKey, StringComparison.Ordinal));
        workItem?.SelectRecording(recItem.Index, CurrentTrack?.TrackUid, _selectedClassicalTrackUids);
    }

    public IReadOnlyList<TrackItem> GetAllVisibleClassicalTracks()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<TrackItem>();
        foreach (var work in ClassicalVisibleWorks)
        {
            foreach (var track in work.SelectedRecordingTracks)
            {
                if (seen.Add(track.TrackUid))
                {
                    ordered.Add(track);
                }
            }
        }
        return ordered;
    }

    public IReadOnlyList<TrackItem> GetSelectedClassicalTracks()
    {
        if (_selectedClassicalTrackUids.Count == 0) return [];
        return GetAllVisibleClassicalTracks()
            .Where(t => _selectedClassicalTrackUids.Contains(t.TrackUid))
            .ToList();
    }

    public IReadOnlyList<TrackItem> SelectClassicalWorkTracks(
        ClassicalWorkViewItem? workItem,
        bool additiveToggle,
        bool rangeSelect)
    {
        if (workItem is null) return [];
        var workTracks = workItem.SelectedRecordingTracks;
        if (workTracks.Count == 0) return [];

        if (rangeSelect && !string.IsNullOrEmpty(_classicalSelectionAnchorTrackUid))
        {
            var all = GetAllVisibleClassicalTracks();
            int anchorIdx = FindTrackIndexByUid(all, _classicalSelectionAnchorTrackUid);
            int targetIdx = additiveToggle
                ? FindTrackIndexByUid(all, workTracks[^1].TrackUid)
                : FindTrackIndexByUid(all, workTracks[0].TrackUid);
            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                if (!additiveToggle)
                {
                    _selectedClassicalTrackUids.Clear();
                }
                int start = Math.Min(anchorIdx, targetIdx);
                int end = Math.Max(anchorIdx, targetIdx);
                for (int i = start; i <= end; i++)
                {
                    _selectedClassicalTrackUids.Add(all[i].TrackUid);
                }
                foreach (var track in workTracks)
                {
                    _selectedClassicalTrackUids.Add(track.TrackUid);
                }
                return FinalizeClassicalSelection(updateAnchor: null);
            }
        }

        if (additiveToggle)
        {
            bool allSelected = workTracks.All(t => _selectedClassicalTrackUids.Contains(t.TrackUid));
            if (allSelected)
            {
                foreach (var track in workTracks)
                {
                    _selectedClassicalTrackUids.Remove(track.TrackUid);
                }
            }
            else
            {
                foreach (var track in workTracks)
                {
                    _selectedClassicalTrackUids.Add(track.TrackUid);
                }
                _classicalSelectionAnchorTrackUid = workTracks[0].TrackUid;
            }
            return FinalizeClassicalSelection(updateAnchor: null);
        }

        _selectedClassicalTrackUids.Clear();
        foreach (var track in workTracks)
        {
            _selectedClassicalTrackUids.Add(track.TrackUid);
        }
        return FinalizeClassicalSelection(updateAnchor: workTracks[0].TrackUid);
    }

    public IReadOnlyList<TrackItem> SelectClassicalMovementTrack(
        ClassicalMovementViewItem? movItem,
        bool additiveToggle,
        bool rangeSelect)
    {
        if (movItem is null) return [];
        string uid = movItem.TrackUid;

        if (rangeSelect && !string.IsNullOrEmpty(_classicalSelectionAnchorTrackUid))
        {
            var all = GetAllVisibleClassicalTracks();
            int anchorIdx = FindTrackIndexByUid(all, _classicalSelectionAnchorTrackUid);
            int targetIdx = FindTrackIndexByUid(all, uid);
            if (anchorIdx >= 0 && targetIdx >= 0)
            {
                if (!additiveToggle)
                {
                    _selectedClassicalTrackUids.Clear();
                }
                int start = Math.Min(anchorIdx, targetIdx);
                int end = Math.Max(anchorIdx, targetIdx);
                for (int i = start; i <= end; i++)
                {
                    _selectedClassicalTrackUids.Add(all[i].TrackUid);
                }
                return FinalizeClassicalSelection(updateAnchor: null);
            }
        }

        if (additiveToggle)
        {
            if (!_selectedClassicalTrackUids.Remove(uid))
            {
                _selectedClassicalTrackUids.Add(uid);
                _classicalSelectionAnchorTrackUid = uid;
            }
            return FinalizeClassicalSelection(updateAnchor: null);
        }

        _selectedClassicalTrackUids.Clear();
        _selectedClassicalTrackUids.Add(uid);
        return FinalizeClassicalSelection(updateAnchor: uid);
    }

    public IReadOnlyList<TrackItem> SelectAllVisibleClassicalTracks()
    {
        _selectedClassicalTrackUids.Clear();
        var all = GetAllVisibleClassicalTracks();
        foreach (var track in all)
        {
            _selectedClassicalTrackUids.Add(track.TrackUid);
        }
        return FinalizeClassicalSelection(updateAnchor: all.FirstOrDefault()?.TrackUid);
    }

    public IReadOnlyList<TrackItem> RestoreClassicalSelection(IReadOnlyCollection<string> trackUids)
    {
        _selectedClassicalTrackUids.Clear();
        var all = GetAllVisibleClassicalTracks();
        foreach (var track in all)
        {
            if (trackUids.Contains(track.TrackUid))
            {
                _selectedClassicalTrackUids.Add(track.TrackUid);
            }
        }
        return FinalizeClassicalSelection(updateAnchor: GetSelectedClassicalTracks().FirstOrDefault()?.TrackUid);
    }

    public void ClearClassicalSelection()
    {
        _selectedClassicalTrackUids.Clear();
        _classicalSelectionAnchorTrackUid = null;
        SyncClassicalSelectionVisuals();
    }

    internal void PruneClassicalSelection(IReadOnlyCollection<string> removedUids)
    {
        if (removedUids.Count == 0 || _selectedClassicalTrackUids.Count == 0) return;
        foreach (string uid in removedUids)
        {
            _selectedClassicalTrackUids.Remove(uid);
        }
        if (_classicalSelectionAnchorTrackUid is not null && removedUids.Contains(_classicalSelectionAnchorTrackUid))
        {
            _classicalSelectionAnchorTrackUid = null;
        }
        SyncClassicalSelectionVisuals();
    }

    public void SyncClassicalMultiSelectMode()
    {
        foreach (var work in ClassicalVisibleWorks)
        {
            work.SetMultiSelectVisible(IsMultiSelectMode);
        }
    }

    private IReadOnlyList<TrackItem> FinalizeClassicalSelection(string? updateAnchor)
    {
        if (updateAnchor is not null)
        {
            _classicalSelectionAnchorTrackUid = updateAnchor;
        }
        SyncClassicalSelectionVisuals();
        var selected = GetSelectedClassicalTracks();
        if (selected.Count > 0)
        {
            InspectTrack(selected[0]);
        }
        else if (IsNavClassicalWorks && IsClassicalComposerDetailOpen)
        {
            InspectTrack(null);
        }
        return selected;
    }

    private void SyncClassicalSelectionVisuals()
    {
        foreach (var work in ClassicalVisibleWorks)
        {
            work.UpdateSelectionState(_selectedClassicalTrackUids);
        }
    }

    private static int FindTrackIndexByUid(IReadOnlyList<TrackItem> tracks, string uid)
    {
        for (int i = 0; i < tracks.Count; i++)
        {
            if (string.Equals(tracks[i].TrackUid, uid, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    public void PlayClassicalWork(ClassicalWorkViewItem? workItem)
    {
        if (workItem is null) return;
        var tracks = workItem.SelectedRecordingTracks;
        if (tracks.Count > 0)
        {
            PlayClassicalRecording(tracks, 0, $"{workItem.ComposerName} · {workItem.WorkTitle}");
        }
    }

    public void PlayClassicalMovement(ClassicalMovementViewItem? movItem)
    {
        if (movItem is null) return;
        var workItem = ClassicalVisibleWorks.FirstOrDefault(w => string.Equals(w.Key, movItem.WorkKey, StringComparison.Ordinal));
        var tracks = workItem?.SelectedRecordingTracks;
        if (tracks is not null && tracks.Count > 0)
        {
            PlayClassicalRecording(tracks, movItem.Index, $"{workItem!.ComposerName} · {workItem.WorkTitle}");
        }
    }

    private void UpdateClassicalPlayingHighlight(string? trackUid)
    {
        foreach (var work in ClassicalVisibleWorks)
        {
            work.UpdatePlayingTrackUid(trackUid);
        }
    }

    private static ClassicalLookupQuery ToClassicalLookupQuery(TrackItem t) =>
        new(
            TrackUid: t.TrackUid,
            FullPath: t.FullPath,
            RelPath: t.RelPath,
            Title: t.Title,
            Artists: SplitPerformers(t.ArtistsDisplay),
            Album: t.Album,
            AlbumArtist: t.AlbumArtist,
            Composers: SplitComposers(t.ComposersDisplay),
            Conductors: SplitPerformers(t.ConductorsDisplay),
            WorkName: t.WorkName,
            MovementName: t.MovementName,
            MovementNumber: t.MovementNumber,
            Genre: t.Genre,
            Year: t.Year,
            Publisher: t.Publisher,
            DiscNumber: t.DiscNumber,
            TrackNumber: t.TrackNumber,
            DurationMs: t.DurationMs,
            AlbumDirectory: t.AlbumDirectory);

    private IReadOnlyList<TrackItem> GetAllClassicalLibraryTracks() =>
        _allTracks
            .Where(t => ClassicalMetadataEngine.IsClassicalTrack(
                t.Genre,
                t.WorkName,
                t.ComposersDisplay,
                t.ConductorsDisplay,
                t.Title))
            .ToList();

    private IReadOnlyList<TrackItem> GetCurrentClassicalScopeTracks()
    {
        if (IsClassicalComposerDetailOpen && _selectedClassicalComposerNode is not null)
        {
            return _selectedClassicalComposerNode.Works
                .SelectMany(w => w.Recordings)
                .SelectMany(r => r.Movements)
                .Select(m => m.Track)
                .DistinctBy(t => t.TrackUid, StringComparer.Ordinal)
                .ToList();
        }
        return GetAllClassicalLibraryTracks();
    }

    [RelayCommand]
    private async Task RunClassicalHealthAuditAsync()
    {
        if (IsBusy)
        {
            Notify("当前有正在进行的任务，请等待完成后再执行古典健康审计。", "warning");
            return;
        }
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            Notify("请先加载含 .tonewise/manifest.db 的音乐目录。", "warning");
            return;
        }

        var scopeTracks = GetCurrentClassicalScopeTracks();
        if (scopeTracks.Count == 0)
        {
            Notify("当前范围没有古典曲目可供审计。", "warning");
            return;
        }

        BeginBusy($"正在执行古典曲库 6 类健康审计 ({scopeTracks.Count} 首)...", indeterminate: true, cancellable: false);
        try
        {
            var queries = scopeTracks.Select(ToClassicalLookupQuery).ToList();
            var (report, fillEnqueued, cleanupEnqueued) = await Task.Run(() =>
            {
                var r = ClassicalAuditAndMaintenanceService.AuditClassicalLibrary(queries);
                var (fill, cleanup) = ClassicalAuditAndMaintenanceService.EnqueueAuditProposals(
                    diffStore, r, includeOptInCleanups: true);
                return (r, fill, cleanup);
            });

            RefreshStagingProposals();
            if (fillEnqueued + cleanupEnqueued > 0)
            {
                Notify($"{report.FormatSummary()}。已入队 {fillEnqueued} 条补缺 + {cleanupEnqueued} 条待审清洗提案，请前往「待审队列」审阅应用。", "success");
            }
            else
            {
                Notify($"古典健康审计完成（{report.TotalClassicalTracks} 首）：未发现需要补缺或清洗的古典元数据异常。", "success");
            }
        }
        catch (Exception ex)
        {
            Notify($"古典健康审计失败：{ex.Message}", "warning");
        }
        finally
        {
            EndBusy();
        }
    }

    [RelayCommand]
    private async Task EnrichClassicalMetadataAsync()
    {
        var selected = GetSelectedClassicalTracks();
        IReadOnlyList<TrackItem> targets;
        if (selected.Count > 0)
        {
            targets = selected;
        }
        else
        {
            targets = GetCurrentClassicalScopeTracks()
                .Where(t =>
                    string.IsNullOrWhiteSpace(t.WorkName)
                    || string.IsNullOrWhiteSpace(t.MovementName)
                    || t.MovementNumber is null or <= 0
                    || string.IsNullOrWhiteSpace(t.ComposersDisplay)
                    || string.IsNullOrWhiteSpace(t.ConductorsDisplay)
                    || string.IsNullOrWhiteSpace(t.Publisher))
                .ToList();
        }

        if (targets.Count == 0)
        {
            Notify("当前范围古典曲目的核心字段已完整，无需补全。", "success");
            return;
        }

        await EnrichClassicalTracksAsync(targets);
    }

    public async Task EnrichClassicalTracksAsync(IReadOnlyList<TrackItem> targets)
    {
        if (IsBusy)
        {
            Notify("当前有正在进行的任务，请等待完成后再补全古典信息。", "warning");
            return;
        }
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            Notify("请先加载含 .tonewise/manifest.db 的音乐目录。", "warning");
            return;
        }
        if (targets.Count == 0) return;

        var token = BeginBusy(
            $"正在多源补全 {targets.Count} 首古典曲目元数据 (L0/OpenOpus/MusicBrainz)...",
            indeterminate: targets.Count <= 1,
            cancellable: targets.Count > 1);

        try
        {
            var service = new ClassicalMetadataLookupService();
            var targetQueries = targets.Select(ToClassicalLookupQuery).ToList();
            var fullClassicalContext = GetAllClassicalLibraryTracks().Select(ToClassicalLookupQuery).ToList();
            var queryByUid = targetQueries.ToDictionary(q => q.TrackUid, StringComparer.Ordinal);

            var progress = targets.Count > 1
                ? new Progress<(int Done, int Total)>(p =>
                    ReportBusyProgress(100.0 * p.Done / Math.Max(1, p.Total), $"正在补全古典元数据 ({p.Done}/{p.Total})..."))
                : null;

            var outcomes = await service.EnrichBatchAsync(
                targetQueries,
                fullLibraryContext: fullClassicalContext.Count > targetQueries.Count ? fullClassicalContext : targetQueries,
                enableOnlineLookup: true,
                progress: progress,
                ct: token);

            var proposals = new List<TagDiffProposal>();
            int matchedTracks = 0;
            foreach (var outcome in outcomes)
            {
                if (!queryByUid.TryGetValue(outcome.TrackUid, out var q)) continue;
                var trackProps = ClassicalMetadataLookupService.ToFillMissingProposals(q, outcome);
                if (trackProps.Count > 0)
                {
                    matchedTracks++;
                    proposals.AddRange(trackProps);
                }
            }

            int enqueued = proposals.Count > 0
                ? await Task.Run(() => diffStore.EnqueueProposals(proposals, forceOverwriteUnlocked: false), token)
                : 0;

            RefreshStagingProposals();
            if (enqueued > 0)
            {
                Notify($"已为 {matchedTracks} 首古典曲目生成 {enqueued} 条补缺提案，请前往「待审队列」审阅应用。", "success");
            }
            else
            {
                Notify($"已检索 {targets.Count} 首古典曲目，未找到可补充的新字段。", "warning");
            }
        }
        catch (OperationCanceledException)
        {
            Notify("已取消古典元数据补全。", "warning");
        }
        catch (Exception ex)
        {
            Notify($"古典元数据补全失败：{ex.Message}", "warning");
        }
        finally
        {
            EndBusy();
        }
    }

    public async Task RenumberClassicalWorkMovementsAsync(IReadOnlyList<TrackItem> workTracks)
    {
        if (IsBusy)
        {
            Notify("当前有正在进行的任务，请等待完成后再重排乐章。", "warning");
            return;
        }
        var diffStore = _store.GetStagingDiffStore();
        if (diffStore is null || string.IsNullOrWhiteSpace(_store.MusicRoot))
        {
            Notify("请先加载含 .tonewise/manifest.db 的音乐目录。", "warning");
            return;
        }
        if (workTracks.Count == 0) return;

        var edits = ClassicalAuditAndMaintenanceService.BuildSequentialMovementRenumberEdits(
            workTracks.Select(ToClassicalLookupQuery).ToList());
        if (edits.Count == 0)
        {
            Notify("该作品的乐章序号已按 1..N 顺序排列，无需修改。", "success");
            return;
        }

        string root = _store.MusicRoot;
        var uids = edits.Select(e => e.TrackUid).ToList();
        var batchIds = new List<string>(edits.Count);
        var fwd = new Dictionary<string, Dictionary<string, string?>>(edits.Count, StringComparer.Ordinal);
        var physicalFailures = new List<string>();
        int updatedTotal = 0;
        Exception? loopError = null;
        IReadOnlyDictionary<string, TrackItem> refreshedMap = new Dictionary<string, TrackItem>();

        await _curationWriteGate.WaitAsync();
        Interlocked.Increment(ref _curationWriteInProgress);
        try
        {
            var suspendPaths = GetPlayingPathsToSuspend(uids);
            var uidSet = uids.ToHashSet(StringComparer.Ordinal);
            var watchPaths = _allTracks
                .Where(t => uidSet.Contains(t.TrackUid) && !string.IsNullOrWhiteSpace(t.FullPath))
                .Select(t => t.FullPath)
                .ToList();
            _libraryWatcher?.SuppressPathsTemporarily(watchPaths, 8000);
            using (SuppressWatcherForUids(uids))
            {
                try
                {
                    refreshedMap = await Task.Run(() =>
                    {
                        using (_engine.SuspendIfPlayingFile(suspendPaths))
                        {
                            foreach (var (uid, updates) in edits)
                            {
                                try
                                {
                                    var res = diffStore.ApplyDirectCuratedEdits([uid], updates);
                                    if (res.CommittedCount > 0)
                                    {
                                        batchIds.Add(res.BatchId);
                                        fwd[uid] = new Dictionary<string, string?>(updates, StringComparer.OrdinalIgnoreCase);
                                        updatedTotal += res.CommittedCount;
                                    }
                                    if (res.PhysicalWriteFailures is { Count: > 0 })
                                    {
                                        physicalFailures.AddRange(res.PhysicalWriteFailures);
                                    }
                                }
                                catch (Exception ex)
                                {
                                    loopError = ex;
                                    break;
                                }
                            }
                            return updatedTotal > 0
                                ? _store.LoadTracksByUids(root, fwd.Keys.ToList())
                                : new Dictionary<string, TrackItem>();
                        }
                    });
                }
                finally
                {
                    _libraryWatcher?.SuppressPathsTemporarily(watchPaths, 8000);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _curationWriteInProgress);
            _curationWriteGate.Release();
        }

        if (updatedTotal > 0)
        {
            LastCommittedBatchId = batchIds[^1];
            PushUndoRecord(new CurationUndoRecord(batchIds, fwd.Keys.ToList(), fwd, $"重排古典乐章序号 1..{workTracks.Count}"));
            if (refreshedMap.Count > 0)
            {
                ApplyRefreshedTracksInPlace(refreshedMap, ["movement_number"]);
            }
            RebuildClassicalHierarchyIndex(force: true);
        }

        if (loopError is not null || physicalFailures.Count > 0)
        {
            string reason = loopError?.Message ?? physicalFailures[0];
            Notify($"部分乐章重排失败（已更新 {updatedTotal} 个，支持 Ctrl+Z 撤回）：{reason}", "warning");
        }
        else if (updatedTotal > 0)
        {
            Notify($"已重排 {updatedTotal} 个乐章的序号 (1..{workTracks.Count})，支持 Ctrl+Z 撤回。", "success");
        }
    }
}
