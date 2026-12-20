using System.Text.Json;

namespace Tonewise.SyncHost.Workbench;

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
        Func<TTrack, long> getLastPlayedTsMs)
    {
        var entries = new FiveDimTrackEntry<TTrack>[tracks.Count];
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            string album = getAlbum(t);
            string? workKeyRaw = WorkAwareShuffleEngine.BuildWorkBlockKey(
                getWorkName(t),
                album,
                WorkAwareShuffleEngine.BuildAlbumScope(album, getConductorsDisplay(t)));
            string? normWorkKey = string.IsNullOrWhiteSpace(workKeyRaw)
                ? null
                : workKeyRaw.Trim().ToLowerInvariant();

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
            int? mov = getMovementNumber(t);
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
                GenreTokensLower = SplitGenreTokensLower(getGenre(t)),
                DiscNumber = getDiscNumber(t),
                MovementOrder = mov is > 0 ? mov : null,
                TrackNumber = getTrackNumber(t),
                LastPlayedTsMs = getLastPlayedTsMs(t),
            };
        }
        return entries;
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
        HashSet<string>? genreSet = null;
        var normGenres = FiveDimQueryBuilder.NormalizeGenres(query.Genres);
        if (normGenres.Count > 0)
        {
            hasGenre = true;
            genreSet = new HashSet<string>(normGenres.Count, StringComparer.Ordinal);
            foreach (string g in normGenres) genreSet.Add(g.ToLowerInvariant());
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

        bool[] directHits = new bool[n];
        HashSet<string>? matchedWorkKeys = expandWholeWorks ? null : null;

        for (int i = 0; i < n; i++)
        {
            var e = index[i];
            if (hasGenre)
            {
                bool hit = false;
                var tokens = e.GenreTokensLower;
                for (int g = 0; g < tokens.Length; g++)
                {
                    if (genreSet!.Contains(tokens[g])) { hit = true; break; }
                }
                if (!hit) continue;
            }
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
                    if (!query.TempoNullPassthrough) continue;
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

        // Sort movements inside each block identically to Rust positive_order_key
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

        string arc = (query.SortArc ?? "flat").Trim().ToLowerInvariant();
        if (arc == "energy_asc" && blocks.Count > 1)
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
        if (arc == "energy_desc_sleep" && blocks.Count > 1)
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
        if (arc == "rediscovery_90d" && blocks.Count > 1)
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
