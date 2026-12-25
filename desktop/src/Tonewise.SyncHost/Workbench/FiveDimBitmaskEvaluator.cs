using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Tonewise.SyncHost.Workbench;

internal sealed class FiveDimIndexMeta
{
    public required object OwnerArray { get; init; }
    public required int GroupCount { get; init; }
    public required int[] GroupOffsets { get; init; }
    public required int[] GroupSortedIndices { get; init; }
    public required ushort[] GroupAvgEnergyMilli { get; init; }
    public required int[] GroupFirstIndex { get; init; }
}

public sealed class FiveDimTrackEntry<TTrack>
{
    public required TTrack Track { get; init; }
    public required string TrackUid { get; init; }
    public required string? NormalizedWorkKey { get; init; }
    public required byte SceneMask { get; init; }
    public string[]? ExtraScenesLower { get; init; }
    public required byte VocalsBit { get; init; }
    public required byte EnergyBit { get; init; }
    public required byte EnergyRank { get; init; }
    public required byte TempoBit { get; init; } // 0 means null/none
    public required ulong MoodMask { get; init; }
    public required string[] GenreTokensLower { get; init; }
    public required int DiscNumber { get; init; }
    public required int? MovementOrder { get; init; }
    public required int TrackNumber { get; init; }
    public required long LastPlayedTsMs { get; init; }
    internal int WorkGroupId = -1;
    internal FiveDimIndexMeta? SharedMeta;
}

/// <summary>
/// Zero-JSON, zero-FFI in-memory bitmask evaluator strictly mirroring
/// <c>core/crates/tonewise-rules/src/lib.rs</c> semantics for desktop 5D matrix filtering.
/// </summary>
public static class FiveDimBitmaskEvaluator
{
    private static readonly char[] GenreSeparators = [';', ',', '/'];
    private static readonly Lazy<IReadOnlyDictionary<string, ulong>> LazyMoodSynonymToBit = new(LoadMoodSynonymMap);

    private static IReadOnlyDictionary<string, ulong> LoadMoodSynonymMap()
    {
        var asm = typeof(FiveDimBitmaskEvaluator).Assembly;
        const string resourceName = "Tonewise.SyncHost.protocol.mood_clusters.json";
        using Stream? stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded mood dictionary resource '{resourceName}' not found.");
        using var doc = JsonDocument.Parse(stream);
        var map = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("clusters", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var cluster in arr.EnumerateArray())
            {
                ulong bit = idx < 64 ? 1UL << idx : 0UL;
                idx++;
                if (bit == 0UL) continue;
                if (cluster.TryGetProperty("id", out var idEl))
                {
                    string? id = idEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(id)) map[id] = bit;
                }
                if (cluster.TryGetProperty("synonyms", out var syns) && syns.ValueKind == JsonValueKind.Array)
                {
                    foreach (var syn in syns.EnumerateArray())
                    {
                        string? s = syn.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(s)) map[s] = bit;
                    }
                }
            }
        }
        return map;
    }

    public static byte SceneBit(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        ReadOnlySpan<char> t = s.AsSpan().Trim();
        if (t.Equals("focus", StringComparison.OrdinalIgnoreCase)) return 1 << 0;
        if (t.Equals("coding", StringComparison.OrdinalIgnoreCase)) return 1 << 1;
        if (t.Equals("relax", StringComparison.OrdinalIgnoreCase)) return 1 << 2;
        if (t.Equals("energy", StringComparison.OrdinalIgnoreCase)) return 1 << 3;
        if (t.Equals("pop", StringComparison.OrdinalIgnoreCase)) return 1 << 4;
        return 0;
    }

    public static byte VocalsBit(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 1 << 2; // Unknown
        ReadOnlySpan<char> t = s.AsSpan().Trim();
        if (t.Equals("vocal", StringComparison.OrdinalIgnoreCase)) return 1 << 0;
        if (t.Equals("instrumental", StringComparison.OrdinalIgnoreCase)) return 1 << 1;
        return 1 << 2; // Unknown
    }

    public static byte EnergyBitAndRank(string? s, out byte rank)
    {
        if (string.IsNullOrWhiteSpace(s)) { rank = 0; return 1 << 3; }
        ReadOnlySpan<char> t = s.AsSpan().Trim();
        if (t.Equals("low", StringComparison.OrdinalIgnoreCase)) { rank = 1; return 1 << 0; }
        if (t.Equals("medium", StringComparison.OrdinalIgnoreCase)) { rank = 2; return 1 << 1; }
        if (t.Equals("high", StringComparison.OrdinalIgnoreCase)) { rank = 3; return 1 << 2; }
        rank = 0;
        return 1 << 3;
    }

    public static byte TempoBit(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        ReadOnlySpan<char> t = s.AsSpan().Trim();
        if (t.Equals("very slow", StringComparison.OrdinalIgnoreCase)) return 1 << 0;
        if (t.Equals("slow", StringComparison.OrdinalIgnoreCase)) return 1 << 1;
        if (t.Equals("moderate", StringComparison.OrdinalIgnoreCase)) return 1 << 2;
        if (t.Equals("fast", StringComparison.OrdinalIgnoreCase)) return 1 << 3;
        if (t.Equals("very fast", StringComparison.OrdinalIgnoreCase)) return 1 << 4;
        return 0;
    }

    public static ulong MoodMask(IReadOnlyList<string>? moods)
    {
        if (moods is null || moods.Count == 0) return 0UL;
        var map = LazyMoodSynonymToBit.Value;
        ulong mask = 0UL;
        for (int i = 0; i < moods.Count; i++)
        {
            string? m = moods[i];
            if (string.IsNullOrWhiteSpace(m)) continue;
            if (map.TryGetValue(m.Trim(), out ulong bit)) mask |= bit;
        }
        return mask;
    }

    public static ulong MoodClusterBit(string? clusterId)
    {
        if (string.IsNullOrWhiteSpace(clusterId)) return 0UL;
        string norm = FiveDimQueryBuilder.NormalizeMoodClusterId(clusterId);
        return LazyMoodSynonymToBit.Value.TryGetValue(norm, out ulong bit) ? bit : 0UL;
    }

    public static string[] SplitGenreTokensLower(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return [];
        string whole = genre.Trim().ToLowerInvariant();
        if (genre.IndexOfAny(GenreSeparators) < 0)
        {
            return [whole];
        }
        var set = new HashSet<string>(StringComparer.Ordinal) { whole };
        foreach (string part in genre.Split(GenreSeparators))
        {
            string pt = part.Trim();
            if (pt.Length > 0) set.Add(pt.ToLowerInvariant());
        }
        var arr = new string[set.Count];
        set.CopyTo(arr);
        return arr;
    }

    public static FiveDimTrackEntry<TTrack>[] BuildIndex<TTrack>(
        IReadOnlyList<TTrack> tracks,
        Func<TTrack, string> getTrackUid,
        Func<TTrack, string?> getWorkName,
        Func<TTrack, string> getAlbum,
        Func<TTrack, string?> getConductorsDisplay,
        Func<TTrack, IReadOnlyList<string>> getDjScene,
        Func<TTrack, string?> getDjVocals,
        Func<TTrack, string?> getDjEnergy,
        Func<TTrack, string?> getTempoBucket,
        Func<TTrack, IReadOnlyList<string>> getMoods,
        Func<TTrack, string?> getGenre,
        Func<TTrack, int> getDiscNumber,
        Func<TTrack, int?> getMovementNumber,
        Func<TTrack, int> getTrackNumber,
        Func<TTrack, long> getLastPlayedTsMs,
        Func<TTrack, string?>? getAlbumArtist = null,
        Func<TTrack, string?>? getTitle = null,
        Func<TTrack, string?>? getMovementName = null,
        Func<TTrack, string?>? getComposersDisplay = null)
    {
        var entries = new FiveDimTrackEntry<TTrack>[tracks.Count];
        List<List<int>>? workGroupsByGid = null;
        Dictionary<string, int>? workKeyToGid = null;
        int classicalMembers = 0;

        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            string album = getAlbum(t);
            string? conductor = getConductorsDisplay(t);
            string? genre = getGenre(t);
            string? explicitWork = getWorkName(t);
            int? explicitMov = getMovementNumber(t);
            string? effectiveWork = explicitWork;
            int? mov = explicitMov;
            if (getTitle is not null)
            {
                (effectiveWork, mov) = WorkAwareShuffleEngine.ResolveEffectiveWorkAndMovement(
                    getTitle(t),
                    explicitWork,
                    getMovementName?.Invoke(t),
                    explicitMov,
                    genre,
                    getComposersDisplay?.Invoke(t),
                    conductor);
            }
            string? workKeyRaw = WorkAwareShuffleEngine.BuildWorkBlockKey(
                effectiveWork,
                album,
                WorkAwareShuffleEngine.BuildAlbumScope(album, conductor, getAlbumArtist?.Invoke(t)));
            string? normWorkKey = string.IsNullOrWhiteSpace(workKeyRaw)
                ? null
                : workKeyRaw.Trim().ToLowerInvariant();

            int gid = -1;
            if (normWorkKey is not null)
            {
                workKeyToGid ??= new Dictionary<string, int>(StringComparer.Ordinal);
                workGroupsByGid ??= [];
                if (!workKeyToGid.TryGetValue(normWorkKey, out gid))
                {
                    gid = workGroupsByGid.Count;
                    workKeyToGid[normWorkKey] = gid;
                    workGroupsByGid.Add([]);
                }
                workGroupsByGid[gid].Add(i);
                classicalMembers++;
            }

            var scenes = getDjScene(t);
            byte sceneMask = 0;
            List<string>? extraScenes = null;
            for (int s = 0; s < scenes.Count; s++)
            {
                string? raw = scenes[s];
                if (string.IsNullOrWhiteSpace(raw)) continue;
                byte b = SceneBit(raw);
                if (b != 0) sceneMask |= b;
                else
                {
                    extraScenes ??= [];
                    extraScenes.Add(raw.Trim().ToLowerInvariant());
                }
            }

            byte energyBit = EnergyBitAndRank(getDjEnergy(t), out byte energyRank);
            entries[i] = new FiveDimTrackEntry<TTrack>
            {
                Track = t,
                TrackUid = getTrackUid(t),
                NormalizedWorkKey = normWorkKey,
                SceneMask = sceneMask,
                ExtraScenesLower = extraScenes?.ToArray(),
                VocalsBit = VocalsBit(getDjVocals(t)),
                EnergyBit = energyBit,
                EnergyRank = energyRank,
                TempoBit = TempoBit(getTempoBucket(t)),
                MoodMask = MoodMask(getMoods(t)),
                GenreTokensLower = SplitGenreTokensLower(genre),
                DiscNumber = getDiscNumber(t),
                MovementOrder = mov is > 0 ? mov : null,
                TrackNumber = getTrackNumber(t),
                LastPlayedTsMs = getLastPlayedTsMs(t),
                WorkGroupId = gid,
            };
        }

        if (entries.Length > 0)
        {
            int groupCount = workGroupsByGid?.Count ?? 0;
            int[] groupOffsets = new int[groupCount + 1];
            int[] groupSortedIndices = new int[classicalMembers];
            ushort[] groupAvgEnergyMilli = new ushort[groupCount];
            int[] groupFirstIndex = new int[groupCount];

            if (workGroupsByGid is not null)
            {
                var movementComparer = new MovementIndexComparer<TTrack>(entries);
                int cursor = 0;
                for (int gid = 0; gid < groupCount; gid++)
                {
                    var members = workGroupsByGid[gid];
                    groupOffsets[gid] = cursor;
                    groupFirstIndex[gid] = members[0];
                    if (members.Count > 1)
                    {
                        members.Sort(movementComparer);
                    }
                    ulong energySum = 0UL;
                    for (int m = 0; m < members.Count; m++)
                    {
                        int idx = members[m];
                        groupSortedIndices[cursor++] = idx;
                        energySum += entries[idx].EnergyRank;
                    }
                    groupAvgEnergyMilli[gid] = (ushort)((energySum * 1000UL) / (ulong)members.Count);
                }
                groupOffsets[groupCount] = cursor;
            }

            entries[0].SharedMeta = new FiveDimIndexMeta
            {
                OwnerArray = entries,
                GroupCount = groupCount,
                GroupOffsets = groupOffsets,
                GroupSortedIndices = groupSortedIndices,
                GroupAvgEnergyMilli = groupAvgEnergyMilli,
                GroupFirstIndex = groupFirstIndex,
            };
        }

        return entries;
    }

    private enum SortArcKind : byte
    {
        Flat,
        EnergyAsc,
        EnergyDescSleep,
        Rediscovery90d,
    }

    private static SortArcKind ParseSortArc(string? sortArc)
    {
        if (string.IsNullOrWhiteSpace(sortArc)) return SortArcKind.Flat;
        ReadOnlySpan<char> t = sortArc.AsSpan().Trim();
        if (t.Equals("energy_asc", StringComparison.OrdinalIgnoreCase)) return SortArcKind.EnergyAsc;
        if (t.Equals("energy_desc_sleep", StringComparison.OrdinalIgnoreCase)) return SortArcKind.EnergyDescSleep;
        if (t.Equals("rediscovery_90d", StringComparison.OrdinalIgnoreCase)) return SortArcKind.Rediscovery90d;
        return SortArcKind.Flat;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchesGenre(string[] tokens, string[]? smallGenres, HashSet<string>? genreSet)
    {
        if (smallGenres is not null)
        {
            for (int g = 0; g < tokens.Length; g++)
            {
                string tok = tokens[g];
                for (int k = 0; k < smallGenres.Length; k++)
                {
                    if (string.Equals(tok, smallGenres[k], StringComparison.Ordinal)) return true;
                }
            }
            return false;
        }
        for (int g = 0; g < tokens.Length; g++)
        {
            if (genreSet!.Contains(tokens[g])) return true;
        }
        return false;
    }

    private readonly struct MovementIndexComparer<TTrack>(FiveDimTrackEntry<TTrack>[] entries) : IComparer<int>
    {
        public int Compare(int aIdx, int cIdx)
        {
            var a = entries[aIdx];
            var c = entries[cIdx];
            int d = ComparePositiveOrder(a.DiscNumber, c.DiscNumber);
            if (d != 0) return d;
            int m = ComparePositiveOrder(a.MovementOrder, c.MovementOrder);
            if (m != 0) return m;
            int tr = ComparePositiveOrder(a.TrackNumber, c.TrackNumber);
            if (tr != 0) return tr;
            return aIdx.CompareTo(cIdx);
        }
    }

    private readonly struct RediscoveryComparer(uint[] maxUnplayed, int[] firstIdx) : IComparer<int>
    {
        public int Compare(int aSlot, int cSlot)
        {
            int cmp = maxUnplayed[cSlot].CompareTo(maxUnplayed[aSlot]);
            return cmp != 0 ? cmp : firstIdx[aSlot].CompareTo(firstIdx[cSlot]);
        }
    }

    private readonly struct Block<TItem>(int firstIndex, List<(int Index, FiveDimTrackEntry<TItem> Entry)> items)
    {
        public readonly int FirstIndex = firstIndex;
        public readonly List<(int Index, FiveDimTrackEntry<TItem> Entry)> Items = items;
    }

    public static List<TTrack> Evaluate<TTrack>(
        FiveDimTrackEntry<TTrack>[] index,
        FiveDimFilterQuery query,
        long nowUnixMs,
        bool expandWholeWorks = true)
    {
        int n = index.Length;
        if (n == 0) return [];

        bool hasGenre = false;
        string[]? smallGenres = null;
        HashSet<string>? genreSet = null;
        var normGenres = FiveDimQueryBuilder.NormalizeGenres(query.Genres);
        if (normGenres.Count > 0)
        {
            hasGenre = true;
            if (normGenres.Count <= 4)
            {
                smallGenres = new string[normGenres.Count];
                for (int i = 0; i < normGenres.Count; i++) smallGenres[i] = normGenres[i].ToLowerInvariant();
            }
            else
            {
                genreSet = new HashSet<string>(normGenres.Count, StringComparer.Ordinal);
                foreach (string g in normGenres) genreSet.Add(g.ToLowerInvariant());
            }
        }

        bool hasScene = !IsAll(query.Scene);
        byte reqSceneBit = hasScene ? SceneBit(query.Scene) : (byte)0;
        string? reqSceneExtra = (hasScene && reqSceneBit == 0) ? query.Scene!.Trim().ToLowerInvariant() : null;

        bool hasEnergy = !IsAll(query.Energy);
        byte reqEnergyBit = hasEnergy ? EnergyBitAndRank(query.Energy, out _) : (byte)0;

        bool excludeVocal = query.ExcludeVocal;
        bool hasVocals = !excludeVocal && !IsAll(query.Vocals);
        byte reqVocalsBit = hasVocals ? VocalsBit(query.Vocals) : (byte)0;

        bool hasTempo = !IsAll(query.TempoBucket);
        byte reqTempoBit = hasTempo ? TempoBit(query.TempoBucket) : (byte)0;

        bool hasMood = !IsAll(query.MoodCluster);
        ulong reqMoodBit = hasMood ? MoodClusterBit(query.MoodCluster) : 0UL;

        SortArcKind arc = ParseSortArc(query.SortArc);
        if (index[0].SharedMeta is { } meta && ReferenceEquals(meta.OwnerArray, index))
        {
            return EvaluateFast(
                index,
                meta,
                hasGenre,
                smallGenres,
                genreSet,
                hasScene,
                reqSceneBit,
                reqSceneExtra,
                hasEnergy,
                reqEnergyBit,
                excludeVocal,
                hasVocals,
                reqVocalsBit,
                hasTempo,
                reqTempoBit,
                query.TempoNullPassthrough,
                hasMood,
                reqMoodBit,
                arc,
                nowUnixMs,
                expandWholeWorks);
        }

        return EvaluateFallback(
            index,
            hasGenre,
            smallGenres,
            genreSet,
            hasScene,
            reqSceneBit,
            reqSceneExtra,
            hasEnergy,
            reqEnergyBit,
            excludeVocal,
            hasVocals,
            reqVocalsBit,
            hasTempo,
            reqTempoBit,
            query.TempoNullPassthrough,
            hasMood,
            reqMoodBit,
            arc,
            nowUnixMs,
            expandWholeWorks);
    }

    private static List<TTrack> EvaluateFast<TTrack>(
        FiveDimTrackEntry<TTrack>[] index,
        FiveDimIndexMeta meta,
        bool hasGenre,
        string[]? smallGenres,
        HashSet<string>? genreSet,
        bool hasScene,
        byte reqSceneBit,
        string? reqSceneExtra,
        bool hasEnergy,
        byte reqEnergyBit,
        bool excludeVocal,
        bool hasVocals,
        byte reqVocalsBit,
        bool hasTempo,
        byte reqTempoBit,
        bool tempoNullPassthrough,
        bool hasMood,
        ulong reqMoodBit,
        SortArcKind arc,
        long nowUnixMs,
        bool expandWholeWorks)
    {
        int n = index.Length;
        int groupCount = meta.GroupCount;

        if (expandWholeWorks)
        {
            bool[] matchedGroups = groupCount > 0 ? ArrayPool<bool>.Shared.Rent(groupCount) : [];
            int[] singleHits = ArrayPool<int>.Shared.Rent(n);
            int[] blockRefs = ArrayPool<int>.Shared.Rent(n);
            ushort[] blockAvg = ArrayPool<ushort>.Shared.Rent(n);
            int[] blockFirstIdx = ArrayPool<int>.Shared.Rent(n);
            try
            {
                if (groupCount > 0) Array.Clear(matchedGroups, 0, groupCount);
                int singleCount = 0;

                for (int i = 0; i < n; i++)
                {
                    var e = index[i];
                    if (hasGenre && !MatchesGenre(e.GenreTokensLower, smallGenres, genreSet)) continue;
                    if (hasScene)
                    {
                        bool hit = reqSceneBit != 0
                            ? (e.SceneMask & reqSceneBit) != 0
                            : (e.ExtraScenesLower is { } ex && Array.IndexOf(ex, reqSceneExtra!) >= 0);
                        if (!hit) continue;
                    }
                    if (hasEnergy && (e.EnergyBit & reqEnergyBit) == 0) continue;
                    if (excludeVocal && (e.VocalsBit & (1 << 0)) != 0) continue;
                    if (hasVocals && (e.VocalsBit & reqVocalsBit) == 0) continue;
                    if (hasTempo)
                    {
                        if (e.TempoBit == 0)
                        {
                            if (!tempoNullPassthrough) continue;
                        }
                        else if ((e.TempoBit & reqTempoBit) == 0) continue;
                    }
                    if (hasMood && (reqMoodBit == 0UL || (e.MoodMask & reqMoodBit) == 0UL)) continue;

                    int gid = e.WorkGroupId;
                    if (gid >= 0) matchedGroups[gid] = true;
                    else singleHits[singleCount++] = i;
                }

                // Merge strictly ascending singleHits and matched work groups (GroupFirstIndex is strictly ascending).
                int blockCount = 0;
                int totalOut = 0;
                int sPos = 0;
                int gPos = 0;
                int[] groupOffsets = meta.GroupOffsets;
                int[] groupSorted = meta.GroupSortedIndices;
                ushort[] groupAvg = meta.GroupAvgEnergyMilli;
                int[] groupFirst = meta.GroupFirstIndex;

                while (gPos < groupCount && !matchedGroups[gPos]) gPos++;
                while (sPos < singleCount || gPos < groupCount)
                {
                    bool takeSingle = gPos >= groupCount
                        || (sPos < singleCount && singleHits[sPos] < groupFirst[gPos]);
                    if (takeSingle)
                    {
                        int idx = singleHits[sPos++];
                        blockRefs[blockCount] = idx;
                        blockAvg[blockCount] = (ushort)(index[idx].EnergyRank * 1000);
                        blockFirstIdx[blockCount] = idx;
                        blockCount++;
                        totalOut++;
                    }
                    else
                    {
                        int gid = gPos++;
                        while (gPos < groupCount && !matchedGroups[gPos]) gPos++;
                        blockRefs[blockCount] = ~gid;
                        blockAvg[blockCount] = groupAvg[gid];
                        blockFirstIdx[blockCount] = groupFirst[gid];
                        blockCount++;
                        totalOut += groupOffsets[gid + 1] - groupOffsets[gid];
                    }
                }

                if (blockCount == 0) return [];

                if ((arc == SortArcKind.EnergyAsc || arc == SortArcKind.EnergyDescSleep) && blockCount > 1)
                {
                    int[] order = ArrayPool<int>.Shared.Rent(blockCount);
                    try
                    {
                        Span<int> counts = stackalloc int[3001];
                        counts.Clear();
                        for (int b = 0; b < blockCount; b++)
                        {
                            counts[Math.Min(3000, (int)blockAvg[b])]++;
                        }
                        int sum = 0;
                        if (arc == SortArcKind.EnergyAsc)
                        {
                            for (int k = 0; k <= 3000; k++)
                            {
                                int c = counts[k];
                                counts[k] = sum;
                                sum += c;
                            }
                        }
                        else
                        {
                            for (int k = 3000; k >= 0; k--)
                            {
                                int c = counts[k];
                                counts[k] = sum;
                                sum += c;
                            }
                        }
                        for (int b = 0; b < blockCount; b++)
                        {
                            int bucket = Math.Min(3000, (int)blockAvg[b]);
                            order[counts[bucket]++] = b;
                        }
                        var output = new List<TTrack>(totalOut);
                        for (int k = 0; k < blockCount; k++)
                        {
                            int r = blockRefs[order[k]];
                            if (r >= 0) output.Add(index[r].Track);
                            else
                            {
                                int gid = ~r;
                                int end = groupOffsets[gid + 1];
                                for (int m = groupOffsets[gid]; m < end; m++)
                                    output.Add(index[groupSorted[m]].Track);
                            }
                        }
                        return output;
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(order);
                    }
                }

                if (arc == SortArcKind.Rediscovery90d && blockCount > 1)
                {
                    uint[] maxUnplayed = ArrayPool<uint>.Shared.Rent(blockCount);
                    int[] order = ArrayPool<int>.Shared.Rent(blockCount);
                    try
                    {
                        for (int b = 0; b < blockCount; b++)
                        {
                            order[b] = b;
                            int r = blockRefs[b];
                            if (r >= 0)
                            {
                                long lp = index[r].LastPlayedTsMs;
                                maxUnplayed[b] = lp > 0 ? (uint)Math.Max(0L, (nowUnixMs - lp) / 86_400_000L) : 120u;
                            }
                            else
                            {
                                int gid = ~r;
                                uint best = 0;
                                int end = groupOffsets[gid + 1];
                                for (int m = groupOffsets[gid]; m < end; m++)
                                {
                                    long lp = index[groupSorted[m]].LastPlayedTsMs;
                                    uint ud = lp > 0 ? (uint)Math.Max(0L, (nowUnixMs - lp) / 86_400_000L) : 120u;
                                    if (ud > best) best = ud;
                                }
                                maxUnplayed[b] = best;
                            }
                        }
                        Array.Sort(order, 0, blockCount, new RediscoveryComparer(maxUnplayed, blockFirstIdx));
                        var output = new List<TTrack>(totalOut);
                        for (int k = 0; k < blockCount; k++)
                        {
                            int r = blockRefs[order[k]];
                            if (r >= 0) output.Add(index[r].Track);
                            else
                            {
                                int gid = ~r;
                                int end = groupOffsets[gid + 1];
                                for (int m = groupOffsets[gid]; m < end; m++)
                                    output.Add(index[groupSorted[m]].Track);
                            }
                        }
                        return output;
                    }
                    finally
                    {
                        ArrayPool<uint>.Shared.Return(maxUnplayed);
                        ArrayPool<int>.Shared.Return(order);
                    }
                }

                var flat = new List<TTrack>(totalOut);
                for (int b = 0; b < blockCount; b++)
                {
                    int r = blockRefs[b];
                    if (r >= 0) flat.Add(index[r].Track);
                    else
                    {
                        int gid = ~r;
                        int end = groupOffsets[gid + 1];
                        for (int m = groupOffsets[gid]; m < end; m++)
                            flat.Add(index[groupSorted[m]].Track);
                    }
                }
                return flat;
            }
            finally
            {
                if (groupCount > 0) ArrayPool<bool>.Shared.Return(matchedGroups);
                ArrayPool<int>.Shared.Return(singleHits);
                ArrayPool<int>.Shared.Return(blockRefs);
                ArrayPool<ushort>.Shared.Return(blockAvg);
                ArrayPool<int>.Shared.Return(blockFirstIdx);
            }
        }

        // expandWholeWorks == false: keep intrusive flat linked lists indexed by dense gid.
        int[] workSlot = groupCount > 0 ? ArrayPool<int>.Shared.Rent(groupCount) : [];
        int[] blockHead = ArrayPool<int>.Shared.Rent(n);
        int[] blockTail = ArrayPool<int>.Shared.Rent(n);
        int[] blockCountArr = ArrayPool<int>.Shared.Rent(n);
        int[] blockFirstArr = ArrayPool<int>.Shared.Rent(n);
        int[] nextInBlock = ArrayPool<int>.Shared.Rent(n);
        try
        {
            if (groupCount > 0) Array.Fill(workSlot, -1, 0, groupCount);
            int bCount = 0;
            int totalOut = 0;
            for (int i = 0; i < n; i++)
            {
                var e = index[i];
                if (hasGenre && !MatchesGenre(e.GenreTokensLower, smallGenres, genreSet)) continue;
                if (hasScene)
                {
                    bool hit = reqSceneBit != 0
                        ? (e.SceneMask & reqSceneBit) != 0
                        : (e.ExtraScenesLower is { } ex && Array.IndexOf(ex, reqSceneExtra!) >= 0);
                    if (!hit) continue;
                }
                if (hasEnergy && (e.EnergyBit & reqEnergyBit) == 0) continue;
                if (excludeVocal && (e.VocalsBit & (1 << 0)) != 0) continue;
                if (hasVocals && (e.VocalsBit & reqVocalsBit) == 0) continue;
                if (hasTempo)
                {
                    if (e.TempoBit == 0)
                    {
                        if (!tempoNullPassthrough) continue;
                    }
                    else if ((e.TempoBit & reqTempoBit) == 0) continue;
                }
                if (hasMood && (reqMoodBit == 0UL || (e.MoodMask & reqMoodBit) == 0UL)) continue;

                totalOut++;
                nextInBlock[i] = -1;
                int gid = e.WorkGroupId;
                if (gid >= 0 && workSlot[gid] >= 0)
                {
                    int slot = workSlot[gid];
                    nextInBlock[blockTail[slot]] = i;
                    blockTail[slot] = i;
                    blockCountArr[slot]++;
                }
                else
                {
                    int slot = bCount++;
                    if (gid >= 0) workSlot[gid] = slot;
                    blockHead[slot] = i;
                    blockTail[slot] = i;
                    blockCountArr[slot] = 1;
                    blockFirstArr[slot] = i;
                }
            }

            if (bCount == 0) return [];

            // Sort multi-track work runs inline inside a scratch array.
            var movementComparer = new MovementIndexComparer<TTrack>(index);
            int[] runScratch = [];
            try
            {
                for (int b = 0; b < bCount; b++)
                {
                    int len = blockCountArr[b];
                    if (len <= 1) continue;
                    if (runScratch.Length < len)
                    {
                        if (runScratch.Length > 0) ArrayPool<int>.Shared.Return(runScratch);
                        runScratch = ArrayPool<int>.Shared.Rent(len);
                    }
                    int cur = blockHead[b];
                    for (int m = 0; m < len; m++)
                    {
                        runScratch[m] = cur;
                        cur = nextInBlock[cur];
                    }
                    Array.Sort(runScratch, 0, len, movementComparer);
                    blockHead[b] = runScratch[0];
                    for (int m = 0; m < len - 1; m++) nextInBlock[runScratch[m]] = runScratch[m + 1];
                    nextInBlock[runScratch[len - 1]] = -1;
                }
            }
            finally
            {
                if (runScratch.Length > 0) ArrayPool<int>.Shared.Return(runScratch);
            }

            if ((arc == SortArcKind.EnergyAsc || arc == SortArcKind.EnergyDescSleep) && bCount > 1)
            {
                ushort[] avgs = ArrayPool<ushort>.Shared.Rent(bCount);
                int[] order = ArrayPool<int>.Shared.Rent(bCount);
                try
                {
                    Span<int> counts = stackalloc int[3001];
                    counts.Clear();
                    for (int b = 0; b < bCount; b++)
                    {
                        ulong sum = 0UL;
                        for (int cur = blockHead[b]; cur >= 0; cur = nextInBlock[cur]) sum += index[cur].EnergyRank;
                        ushort avg = (ushort)((sum * 1000UL) / (ulong)blockCountArr[b]);
                        avgs[b] = avg;
                        counts[Math.Min(3000, (int)avg)]++;
                    }
                    int prefix = 0;
                    if (arc == SortArcKind.EnergyAsc)
                    {
                        for (int k = 0; k <= 3000; k++) { int c = counts[k]; counts[k] = prefix; prefix += c; }
                    }
                    else
                    {
                        for (int k = 3000; k >= 0; k--) { int c = counts[k]; counts[k] = prefix; prefix += c; }
                    }
                    for (int b = 0; b < bCount; b++) order[counts[Math.Min(3000, (int)avgs[b])]++] = b;
                    var output = new List<TTrack>(totalOut);
                    for (int k = 0; k < bCount; k++)
                        for (int cur = blockHead[order[k]]; cur >= 0; cur = nextInBlock[cur])
                            output.Add(index[cur].Track);
                    return output;
                }
                finally
                {
                    ArrayPool<ushort>.Shared.Return(avgs);
                    ArrayPool<int>.Shared.Return(order);
                }
            }

            if (arc == SortArcKind.Rediscovery90d && bCount > 1)
            {
                uint[] maxUnplayed = ArrayPool<uint>.Shared.Rent(bCount);
                int[] order = ArrayPool<int>.Shared.Rent(bCount);
                try
                {
                    for (int b = 0; b < bCount; b++)
                    {
                        order[b] = b;
                        uint best = 0;
                        for (int cur = blockHead[b]; cur >= 0; cur = nextInBlock[cur])
                        {
                            long lp = index[cur].LastPlayedTsMs;
                            uint ud = lp > 0 ? (uint)Math.Max(0L, (nowUnixMs - lp) / 86_400_000L) : 120u;
                            if (ud > best) best = ud;
                        }
                        maxUnplayed[b] = best;
                    }
                    Array.Sort(order, 0, bCount, new RediscoveryComparer(maxUnplayed, blockFirstArr));
                    var output = new List<TTrack>(totalOut);
                    for (int k = 0; k < bCount; k++)
                        for (int cur = blockHead[order[k]]; cur >= 0; cur = nextInBlock[cur])
                            output.Add(index[cur].Track);
                    return output;
                }
                finally
                {
                    ArrayPool<uint>.Shared.Return(maxUnplayed);
                    ArrayPool<int>.Shared.Return(order);
                }
            }

            var flat = new List<TTrack>(totalOut);
            for (int b = 0; b < bCount; b++)
                for (int cur = blockHead[b]; cur >= 0; cur = nextInBlock[cur])
                    flat.Add(index[cur].Track);
            return flat;
        }
        finally
        {
            if (groupCount > 0) ArrayPool<int>.Shared.Return(workSlot);
            ArrayPool<int>.Shared.Return(blockHead);
            ArrayPool<int>.Shared.Return(blockTail);
            ArrayPool<int>.Shared.Return(blockCountArr);
            ArrayPool<int>.Shared.Return(blockFirstArr);
            ArrayPool<int>.Shared.Return(nextInBlock);
        }
    }

    private static List<TTrack> EvaluateFallback<TTrack>(
        FiveDimTrackEntry<TTrack>[] index,
        bool hasGenre,
        string[]? smallGenres,
        HashSet<string>? genreSet,
        bool hasScene,
        byte reqSceneBit,
        string? reqSceneExtra,
        bool hasEnergy,
        byte reqEnergyBit,
        bool excludeVocal,
        bool hasVocals,
        byte reqVocalsBit,
        bool hasTempo,
        byte reqTempoBit,
        bool tempoNullPassthrough,
        bool hasMood,
        ulong reqMoodBit,
        SortArcKind arc,
        long nowUnixMs,
        bool expandWholeWorks)
    {
        int n = index.Length;
        bool[] directHits = new bool[n];
        HashSet<string>? matchedWorkKeys = null;

        for (int i = 0; i < n; i++)
        {
            var e = index[i];
            if (hasGenre && !MatchesGenre(e.GenreTokensLower, smallGenres, genreSet)) continue;
            if (hasScene)
            {
                bool hit = reqSceneBit != 0
                    ? (e.SceneMask & reqSceneBit) != 0
                    : (e.ExtraScenesLower is { } ex && Array.IndexOf(ex, reqSceneExtra!) >= 0);
                if (!hit) continue;
            }
            if (hasEnergy && (e.EnergyBit & reqEnergyBit) == 0) continue;
            if (excludeVocal && (e.VocalsBit & (1 << 0)) != 0) continue;
            if (hasVocals && (e.VocalsBit & reqVocalsBit) == 0) continue;
            if (hasTempo)
            {
                if (e.TempoBit == 0)
                {
                    if (!tempoNullPassthrough) continue;
                }
                else if ((e.TempoBit & reqTempoBit) == 0) continue;
            }
            if (hasMood && (reqMoodBit == 0UL || (e.MoodMask & reqMoodBit) == 0UL)) continue;

            directHits[i] = true;
            if (expandWholeWorks && e.NormalizedWorkKey is { } wk)
            {
                matchedWorkKeys ??= new HashSet<string>(StringComparer.Ordinal);
                matchedWorkKeys.Add(wk);
            }
        }

        var blocks = new List<Block<TTrack>>();
        Dictionary<string, int>? workSlots = null;
        int totalOut = 0;

        for (int i = 0; i < n; i++)
        {
            var e = index[i];
            bool include = directHits[i]
                || (expandWholeWorks
                    && matchedWorkKeys is not null
                    && e.NormalizedWorkKey is { } wki
                    && matchedWorkKeys.Contains(wki));
            if (!include) continue;

            totalOut++;
            if (e.NormalizedWorkKey is { } wk)
            {
                workSlots ??= new Dictionary<string, int>(StringComparer.Ordinal);
                if (workSlots.TryGetValue(wk, out int slot))
                {
                    blocks[slot].Items.Add((i, e));
                }
                else
                {
                    workSlots[wk] = blocks.Count;
                    blocks.Add(new Block<TTrack>(i, [(i, e)]));
                }
            }
            else
            {
                blocks.Add(new Block<TTrack>(i, [(i, e)]));
            }
        }

        for (int b = 0; b < blocks.Count; b++)
        {
            var items = blocks[b].Items;
            if (items.Count > 1)
            {
                items.Sort(static (a, c) =>
                {
                    int d = ComparePositiveOrder(a.Entry.DiscNumber, c.Entry.DiscNumber);
                    if (d != 0) return d;
                    int m = ComparePositiveOrder(a.Entry.MovementOrder, c.Entry.MovementOrder);
                    if (m != 0) return m;
                    int tr = ComparePositiveOrder(a.Entry.TrackNumber, c.Entry.TrackNumber);
                    if (tr != 0) return tr;
                    return a.Index.CompareTo(c.Index);
                });
            }
        }

        if (arc == SortArcKind.EnergyAsc && blocks.Count > 1)
        {
            var keys = new (ulong Avg, int FirstIdx, int Slot)[blocks.Count];
            for (int b = 0; b < blocks.Count; b++)
                keys[b] = (BlockAvgEnergyMilli(blocks[b].Items), blocks[b].FirstIndex, b);
            Array.Sort(keys, static (a, c) =>
            {
                int cmp = a.Avg.CompareTo(c.Avg);
                return cmp != 0 ? cmp : a.FirstIdx.CompareTo(c.FirstIdx);
            });
            return FlattenByOrder(blocks, keys, totalOut);
        }
        if (arc == SortArcKind.EnergyDescSleep && blocks.Count > 1)
        {
            var keys = new (ulong Avg, int FirstIdx, int Slot)[blocks.Count];
            for (int b = 0; b < blocks.Count; b++)
                keys[b] = (BlockAvgEnergyMilli(blocks[b].Items), blocks[b].FirstIndex, b);
            Array.Sort(keys, static (a, c) =>
            {
                int cmp = c.Avg.CompareTo(a.Avg);
                return cmp != 0 ? cmp : a.FirstIdx.CompareTo(c.FirstIdx);
            });
            return FlattenByOrder(blocks, keys, totalOut);
        }
        if (arc == SortArcKind.Rediscovery90d && blocks.Count > 1)
        {
            var keys = new (uint MaxUnplayed, int FirstIdx, int Slot)[blocks.Count];
            for (int b = 0; b < blocks.Count; b++)
            {
                uint maxUnplayed = 0;
                var items = blocks[b].Items;
                for (int j = 0; j < items.Count; j++)
                {
                    long lp = items[j].Entry.LastPlayedTsMs;
                    uint ud = lp > 0 ? (uint)Math.Max(0L, (nowUnixMs - lp) / 86_400_000L) : 120u;
                    if (ud > maxUnplayed) maxUnplayed = ud;
                }
                keys[b] = (maxUnplayed, blocks[b].FirstIndex, b);
            }
            Array.Sort(keys, static (a, c) =>
            {
                int cmp = c.MaxUnplayed.CompareTo(a.MaxUnplayed);
                return cmp != 0 ? cmp : a.FirstIdx.CompareTo(c.FirstIdx);
            });
            var output = new List<TTrack>(totalOut);
            for (int k = 0; k < keys.Length; k++)
            {
                var items = blocks[keys[k].Slot].Items;
                for (int j = 0; j < items.Count; j++) output.Add(items[j].Entry.Track);
            }
            return output;
        }

        var flat = new List<TTrack>(totalOut);
        for (int b = 0; b < blocks.Count; b++)
        {
            var items = blocks[b].Items;
            for (int j = 0; j < items.Count; j++) flat.Add(items[j].Entry.Track);
        }
        return flat;
    }

    private static List<TTrack> FlattenByOrder<TTrack>(
        List<Block<TTrack>> blocks,
        (ulong Avg, int FirstIdx, int Slot)[] keys,
        int totalOut)
    {
        var output = new List<TTrack>(totalOut);
        for (int k = 0; k < keys.Length; k++)
        {
            var items = blocks[keys[k].Slot].Items;
            for (int j = 0; j < items.Count; j++) output.Add(items[j].Entry.Track);
        }
        return output;
    }

    private static ulong BlockAvgEnergyMilli<TTrack>(List<(int Index, FiveDimTrackEntry<TTrack> Entry)> items)
    {
        if (items.Count == 0) return 0UL;
        ulong sum = 0UL;
        for (int i = 0; i < items.Count; i++) sum += items[i].Entry.EnergyRank;
        return (sum * 1000UL) / (ulong)items.Count;
    }

    private static int ComparePositiveOrder(int? a, int? b)
    {
        bool pa = a is > 0;
        bool pb = b is > 0;
        if (pa != pb) return pa ? -1 : 1;
        return pa ? a!.Value.CompareTo(b!.Value) : 0;
    }

    private static bool IsAll(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "all", StringComparison.OrdinalIgnoreCase);
}
