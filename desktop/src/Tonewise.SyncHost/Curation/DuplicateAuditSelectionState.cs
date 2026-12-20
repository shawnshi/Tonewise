namespace Tonewise.SyncHost.Curation;

public enum DuplicateAuditFilterMode
{
    All,
    ExactFingerprintOnly,
    MetadataMatchOnly,
    SelectedOnly,
}

/// <summary>
/// Pure selection, filtering, preset, and orphan-guard state model for the duplicate audit dialog.
/// </summary>
public sealed class DuplicateAuditSelectionState
{
    private readonly DuplicateAuditReport _report;
    private readonly Dictionary<string, DuplicateTrackEntry> _entriesByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _selectedByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _keysByGroupId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DuplicateGroup> _groupsById = new(StringComparer.Ordinal);

    public DuplicateAuditSelectionState(DuplicateAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        _report = report;

        foreach (var group in report.Groups)
        {
            _groupsById[group.GroupId] = group;
            var groupKeys = new List<string>(group.Entries.Count);
            foreach (var entry in group.Entries)
            {
                string key = GetEntryKey(group.GroupId, entry);
                _entriesByKey[key] = entry;
                _selectedByKey[key] = entry.DefaultSelectedForRemoval;
                groupKeys.Add(key);
            }
            _keysByGroupId[group.GroupId] = groupKeys;
        }
    }

    public DuplicateAuditReport Report => _report;

    public int SelectedCount
    {
        get
        {
            int count = 0;
            foreach (bool isSelected in _selectedByKey.Values)
            {
                if (isSelected) count++;
            }
            return count;
        }
    }

    public long SelectedReclaimableBytes
    {
        get
        {
            long total = 0;
            foreach (var (key, isSelected) in _selectedByKey)
            {
                if (isSelected && _entriesByKey.TryGetValue(key, out var entry))
                {
                    total += Math.Max(0L, entry.FileSize);
                }
            }
            return total;
        }
    }

    public bool HasEmptiedGroup => GetEmptiedGroupIds().Count > 0;

    public bool CanConfirmDelete => SelectedCount > 0 && !HasEmptiedGroup;

    public bool IsSelected(DuplicateTrackEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var group in _report.Groups)
        {
            string key = GetEntryKey(group.GroupId, entry);
            if (_selectedByKey.TryGetValue(key, out bool val))
                return val;
        }
        return false;
    }

    public bool IsSelected(string groupId, DuplicateTrackEntry entry) =>
        _selectedByKey.TryGetValue(GetEntryKey(groupId, entry), out bool val) && val;

    public void SetSelected(DuplicateTrackEntry entry, bool selected)
    {
        ArgumentNullException.ThrowIfNull(entry);
        foreach (var group in _report.Groups)
        {
            string key = GetEntryKey(group.GroupId, entry);
            if (_selectedByKey.ContainsKey(key))
            {
                _selectedByKey[key] = selected;
                return;
            }
        }
    }

    public void SetSelected(string groupId, DuplicateTrackEntry entry, bool selected)
    {
        string key = GetEntryKey(groupId, entry);
        if (_selectedByKey.ContainsKey(key))
        {
            _selectedByKey[key] = selected;
        }
    }

    public bool ToggleSelected(DuplicateTrackEntry entry)
    {
        bool next = !IsSelected(entry);
        SetSelected(entry, next);
        return next;
    }

    public bool ToggleSelected(string groupId, DuplicateTrackEntry entry)
    {
        bool next = !IsSelected(groupId, entry);
        SetSelected(groupId, entry, next);
        return next;
    }

    public IReadOnlyList<DuplicateTrackEntry> GetSelectedEntries()
    {
        var result = new List<DuplicateTrackEntry>();
        foreach (var group in _report.Groups)
        {
            foreach (var entry in group.Entries)
            {
                if (IsSelected(group.GroupId, entry))
                {
                    result.Add(entry);
                }
            }
        }
        return result;
    }

    public IReadOnlySet<string> GetEmptiedGroupIds()
    {
        var emptied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (groupId, keys) in _keysByGroupId)
        {
            if (keys.Count > 0 && keys.All(k => _selectedByKey.TryGetValue(k, out bool sel) && sel))
            {
                emptied.Add(groupId);
            }
        }
        return emptied;
    }

    public int CountSelectedInGroup(string groupId)
    {
        if (!_keysByGroupId.TryGetValue(groupId, out var keys))
            return 0;
        int count = 0;
        foreach (string key in keys)
        {
            if (_selectedByKey.TryGetValue(key, out bool sel) && sel)
                count++;
        }
        return count;
    }

    public long GetSelectedReclaimableBytesInGroup(string groupId)
    {
        if (!_keysByGroupId.TryGetValue(groupId, out var keys))
            return 0;
        long bytes = 0;
        foreach (string key in keys)
        {
            if (_selectedByKey.TryGetValue(key, out bool sel) && sel && _entriesByKey.TryGetValue(key, out var entry))
            {
                bytes += Math.Max(0L, entry.FileSize);
            }
        }
        return bytes;
    }

    public int CountGroupsMatching(DuplicateAuditFilterMode mode)
    {
        int count = 0;
        foreach (var group in _report.Groups)
        {
            if (MatchesMode(group, mode))
                count++;
        }
        return count;
    }

    public IReadOnlyList<DuplicateGroup> GetVisibleGroups(DuplicateAuditFilterMode mode, string? searchQuery)
    {
        string q = searchQuery?.Trim() ?? "";
        var visible = new List<DuplicateGroup>(_report.Groups.Count);
        foreach (var group in _report.Groups)
        {
            if (!MatchesMode(group, mode))
                continue;
            if (q.Length > 0 && !MatchesSearch(group, q))
                continue;
            visible.Add(group);
        }
        return visible;
    }

    public void ApplyExactFingerprintOnly()
    {
        foreach (var group in _report.Groups)
        {
            bool isExact = group.MatchKind == DuplicateMatchKind.ExactAudioFingerprint;
            foreach (var entry in group.Entries)
            {
                _selectedByKey[GetEntryKey(group.GroupId, entry)] = isExact && !entry.IsRecommendedKeep;
            }
        }
    }

    public void ApplyRecommended()
    {
        foreach (var group in _report.Groups)
        {
            foreach (var entry in group.Entries)
            {
                _selectedByKey[GetEntryKey(group.GroupId, entry)] = entry.DefaultSelectedForRemoval;
            }
        }
    }

    public void ClearAll()
    {
        foreach (string key in _selectedByKey.Keys.ToList())
        {
            _selectedByKey[key] = false;
        }
    }

    public void ApplyGroupRecommended(string groupId)
    {
        if (!_groupsById.TryGetValue(groupId, out var group))
            return;
        foreach (var entry in group.Entries)
        {
            _selectedByKey[GetEntryKey(groupId, entry)] = !entry.IsRecommendedKeep;
        }
    }

    public void KeepAllInGroup(string groupId)
    {
        if (!_keysByGroupId.TryGetValue(groupId, out var keys))
            return;
        foreach (string key in keys)
        {
            _selectedByKey[key] = false;
        }
    }

    private bool MatchesMode(DuplicateGroup group, DuplicateAuditFilterMode mode) => mode switch
    {
        DuplicateAuditFilterMode.All => true,
        DuplicateAuditFilterMode.ExactFingerprintOnly => group.MatchKind == DuplicateMatchKind.ExactAudioFingerprint,
        DuplicateAuditFilterMode.MetadataMatchOnly => group.MatchKind == DuplicateMatchKind.MetadataDurationMatch,
        DuplicateAuditFilterMode.SelectedOnly => CountSelectedInGroup(group.GroupId) > 0,
        _ => true,
    };

    private static bool MatchesSearch(DuplicateGroup group, string query)
    {
        if (ContainsIgnoreCase(group.DisplayTitle, query)
            || ContainsIgnoreCase(group.DetailSummary, query)
            || ContainsIgnoreCase(group.MatchBadge, query))
        {
            return true;
        }

        foreach (var entry in group.Entries)
        {
            if (ContainsIgnoreCase(entry.Title, query)
                || ContainsIgnoreCase(entry.Album, query)
                || ContainsIgnoreCase(entry.ArtistsDisplay, query)
                || ContainsIgnoreCase(entry.ConductorsDisplay, query)
                || ContainsIgnoreCase(entry.WorkName, query)
                || ContainsIgnoreCase(entry.RelPath, query)
                || ContainsIgnoreCase(entry.Codec, query))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ContainsIgnoreCase(string? value, string query) =>
        !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string GetEntryKey(string groupId, DuplicateTrackEntry entry) =>
        $"{groupId}\0{entry.TrackUid}\0{entry.RelPath}";
}
