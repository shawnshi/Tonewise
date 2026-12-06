using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Curation;

public sealed record ClassicalLookupQuery(
    string TrackUid,
    string FullPath,
    string RelPath,
    string Title,
    IReadOnlyList<string> Artists,
    string Album,
    string AlbumArtist,
    IReadOnlyList<string> Composers,
    IReadOnlyList<string> Conductors,
    string WorkName,
    string MovementName,
    int? MovementNumber,
    string Genre,
    int? Year,
    string Publisher,
    int DiscNumber,
    int TrackNumber,
    int DurationMs,
    string AlbumDirectory,
    string? MusicBrainzRecordingId = null,
    string? MusicBrainzReleaseId = null
);

public sealed record ClassicalFieldSuggestion(
    string FieldName,
    string Value,
    double Confidence,
    string SourceTag
);

public sealed record ClassicalLookupResult(
    string TrackUid,
    IReadOnlyDictionary<string, ClassicalFieldSuggestion> Suggestions,
    string SummarySource
);

/// <summary>
/// Multi-source classical metadata enrichment engine:
/// - L0: Zero-network parser (30+ catalog systems, movement ordinals, conductor dictionary, composer inference,
///       intra-album &amp; intra-work sibling consensus including sequential 1..N movement number inference).
/// - L1: Keyless OpenOpus public API (canonical composer &amp; work-catalog resolution with bounded cache).
/// - L1.5: MusicBrainz deep classical work-tree (parent work / child movement / ordering-key, composer,
///         conductor, orchestra, soloists, classical record label, recording year).
/// Strictly Fill-Missing Only; dirty-data rewrites belong in <see cref="ClassicalAuditAndMaintenanceService"/>.
/// </summary>
public sealed partial class ClassicalMetadataLookupService
{
    private const int MaxCacheEntries = 256;
    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, (SemaphoreSlim Gate, long LastTickMs)> ProviderRateState =
        new(StringComparer.Ordinal);

    private readonly HttpClient _http;
    private readonly bool _enableRateLimiting;
    private readonly ConcurrentDictionary<string, OpenOpusComposerEntry?> _openOpusComposerCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<OpenOpusWorkEntry>> _openOpusWorksCache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record OpenOpusComposerEntry(string Id, string CompleteName, string Epoch);
    private sealed record OpenOpusWorkEntry(string Title, string Subtitle, string Genre);

    public sealed record ClassicalSiblingConsensus(
        IReadOnlyList<string> Composers,
        IReadOnlyList<string> Conductors,
        string? Publisher,
        int? Year,
        IReadOnlyDictionary<string, int> SequentialMovementNumbers
    );

    public ClassicalMetadataLookupService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? SharedHttp;
        _enableRateLimiting = httpClient is null;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Tonewise", "1.0"));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(+https://tonewise.app)"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    private async Task WaitRateLimitAsync(string provider, int minIntervalMs, CancellationToken ct)
    {
        if (!_enableRateLimiting || minIntervalMs <= 0) return;
        var state = ProviderRateState.GetOrAdd(provider, _ => (new SemaphoreSlim(1, 1), 0L));
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long nowMs = Environment.TickCount64;
            var current = ProviderRateState[provider];
            long elapsedMs = current.LastTickMs == 0 ? long.MaxValue : Math.Max(0L, nowMs - current.LastTickMs);
            if (elapsedMs < minIntervalMs)
            {
                int delayMs = (int)Math.Min(minIntervalMs - elapsedMs, minIntervalMs);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                nowMs = Environment.TickCount64;
            }
            ProviderRateState[provider] = (state.Gate, nowMs);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public static IReadOnlyDictionary<string, ClassicalSiblingConsensus> BuildClassicalSiblingConsensus(
        IEnumerable<ClassicalLookupQuery> allTracks)
    {
        var result = new Dictionary<string, ClassicalSiblingConsensus>(StringComparer.OrdinalIgnoreCase);

        foreach (var albumGroup in allTracks.GroupBy(t => BuildAlbumGroupKey(t), StringComparer.OrdinalIgnoreCase))
        {
            var tracks = albumGroup.ToList();
            if (tracks.Count == 0) continue;

            var composers = ElectMajorityList(tracks.Select(t => t.Composers), minRatio: 0.55);
            var conductors = ElectMajorityList(tracks.Select(t => t.Conductors), minRatio: 0.50);
            string? publisher = ElectMajorityScalar(tracks.Select(t => t.Publisher), minRatio: 0.50);
            int? year = ElectMajorityInt(tracks.Select(t => t.Year), minRatio: 0.50);

            // Infer sequential movement numbers (1..N) for contiguous multi-track works within each disc
            var seqMap = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var discGroup in tracks.GroupBy(t => t.DiscNumber))
            {
                var ordered = discGroup
                    .OrderBy(t => t.TrackNumber > 0 ? t.TrackNumber : int.MaxValue)
                    .ThenBy(t => t.RelPath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                int i = 0;
                while (i < ordered.Count)
                {
                    string workKey = ResolveTrackWorkKey(ordered[i]);
                    if (string.IsNullOrEmpty(workKey))
                    {
                        i++;
                        continue;
                    }

                    int j = i + 1;
                    while (j < ordered.Count && string.Equals(ResolveTrackWorkKey(ordered[j]), workKey, StringComparison.Ordinal))
                    {
                        j++;
                    }

                    int runLen = j - i;
                    if (runLen >= 2)
                    {
                        // Verify existing movement numbers (if any) do not contradict 1..runLen
                        bool consistent = true;
                        for (int k = 0; k < runLen; k++)
                        {
                            int? existing = ordered[i + k].MovementNumber;
                            if (existing is int num && num != k + 1)
                            {
                                consistent = false;
                                break;
                            }
                        }

                        if (consistent)
                        {
                            for (int k = 0; k < runLen; k++)
                            {
                                var item = ordered[i + k];
                                if (item.MovementNumber is null or <= 0)
                                {
                                    seqMap[item.TrackUid] = k + 1;
                                }
                            }
                        }
                    }

                    i = j;
                }
            }

            result[albumGroup.Key] = new ClassicalSiblingConsensus(composers, conductors, publisher, year, seqMap);
        }

        return result;
    }

    public async Task<IReadOnlyList<ClassicalLookupResult>> EnrichBatchAsync(
        IReadOnlyList<ClassicalLookupQuery> targets,
        IReadOnlyList<ClassicalLookupQuery>? fullLibraryContext = null,
        bool enableOnlineLookup = true,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (targets.Count == 0) return [];
        var siblingMap = BuildClassicalSiblingConsensus(fullLibraryContext ?? targets);
        var outcomes = new List<ClassicalLookupResult>(targets.Count);

        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var q = targets[i];
            siblingMap.TryGetValue(BuildAlbumGroupKey(q), out var sibling);
            var outcome = await EnrichTrackAsync(q, sibling, enableOnlineLookup, ct).ConfigureAwait(false);
            outcomes.Add(outcome);
            progress?.Report((i + 1, targets.Count));
        }

        return outcomes;
    }

    public async Task<ClassicalLookupResult> EnrichTrackAsync(
        ClassicalLookupQuery q,
        ClassicalSiblingConsensus? sibling = null,
        bool enableOnlineLookup = true,
        CancellationToken ct = default)
    {
        var suggestions = new Dictionary<string, ClassicalFieldSuggestion>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();

        static void AddIfBetter(
            Dictionary<string, ClassicalFieldSuggestion> map,
            string field,
            string? value,
            double confidence,
            string source)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            string clean = value.Trim();
            if (!map.TryGetValue(field, out var existing) || confidence > existing.Confidence)
            {
                map[field] = new ClassicalFieldSuggestion(field, clean, confidence, source);
            }
        }

        // === L0: Zero-network classical parser + conductor dictionary + sibling consensus ===
        bool missingComposer = q.Composers.Count == 0;
        bool missingConductor = q.Conductors.Count == 0;
        bool missingWork = string.IsNullOrWhiteSpace(q.WorkName);
        bool missingMovement = string.IsNullOrWhiteSpace(q.MovementName);
        bool missingMovementNumber = q.MovementNumber is null or <= 0;
        bool missingPublisher = string.IsNullOrWhiteSpace(q.Publisher);
        bool missingYear = q.Year is null or <= 0;

        // L0.1: Work/Movement/MovementNumber from Title & explicit fields
        var parsed = ClassicalMetadataEngine.SplitWorkAndMovement(
            q.Title,
            missingWork ? null : q.WorkName,
            missingMovement ? null : q.MovementName,
            missingMovementNumber ? null : q.MovementNumber);

        string effectiveComposer = q.Composers.FirstOrDefault() ?? "";
        if (missingComposer)
        {
            string? inferredComposer = InferComposerFromLocalMetadata(q);
            if (!string.IsNullOrWhiteSpace(inferredComposer))
            {
                effectiveComposer = inferredComposer;
                AddIfBetter(suggestions, "composers_json", SerializeJsonArray([inferredComposer]), 0.88, "classical-l0:local-composer");
                sources.Add("L0-Composer");
            }
            else if (sibling is { Composers.Count: > 0 })
            {
                effectiveComposer = sibling.Composers[0];
                AddIfBetter(suggestions, "composers_json", SerializeJsonArray(sibling.Composers), 0.86, "classical-l0:sibling-composer");
                sources.Add("L0-Sibling");
            }
        }

        string cleanParsedWork = StripLeadingComposerPrefix(parsed.Work, effectiveComposer);
        if (missingWork && !string.IsNullOrWhiteSpace(cleanParsedWork))
        {
            AddIfBetter(suggestions, "work_name", ClassicalMetadataEngine.NormalizeClassicalPunctuation(cleanParsedWork), 0.84, "classical-l0:title-split");
            sources.Add("L0-Split");
        }
        if (missingMovement && !string.IsNullOrWhiteSpace(parsed.Movement))
        {
            AddIfBetter(suggestions, "movement_name", ClassicalMetadataEngine.NormalizeClassicalPunctuation(parsed.Movement), 0.86, "classical-l0:title-split");
            sources.Add("L0-Split");
        }
        if (missingMovementNumber)
        {
            if (parsed.MovementNumber is int parsedNum and > 0)
            {
                AddIfBetter(suggestions, "movement_number", parsedNum.ToString(CultureInfo.InvariantCulture), 0.90, "classical-l0:prefix-parse");
                sources.Add("L0-MvtNum");
            }
            else if (sibling is not null && sibling.SequentialMovementNumbers.TryGetValue(q.TrackUid, out int seqNum))
            {
                AddIfBetter(suggestions, "movement_number", seqNum.ToString(CultureInfo.InvariantCulture), 0.85, "classical-l0:sibling-seq");
                sources.Add("L0-Seq");
            }
        }

        // L0.2: Conductor extraction from Artists / AlbumArtist / Album / Path / Sibling
        if (missingConductor)
        {
            var conductorCandidates = CollectConductorCandidates(q);
            var detected = ClassicalMetadataEngine.ExtractKnownConductors(conductorCandidates);
            if (detected.Count > 0)
            {
                AddIfBetter(suggestions, "conductors_json", SerializeJsonArray(detected), 0.90, "classical-l0:conductor-dict");
                sources.Add("L0-Conductor");
            }
            else if (sibling is { Conductors.Count: > 0 })
            {
                AddIfBetter(suggestions, "conductors_json", SerializeJsonArray(sibling.Conductors), 0.86, "classical-l0:sibling-conductor");
                sources.Add("L0-Sibling");
            }
        }

        // L0.3: Publisher & Year from album sibling consensus
        if (missingPublisher && !string.IsNullOrWhiteSpace(sibling?.Publisher))
        {
            AddIfBetter(suggestions, "publisher", sibling.Publisher, 0.87, "classical-l0:sibling-publisher");
            sources.Add("L0-Sibling");
        }
        if (missingYear && sibling?.Year is int sy and > 1880 and <= 2100)
        {
            AddIfBetter(suggestions, "year", sy.ToString(CultureInfo.InvariantCulture), 0.86, "classical-l0:sibling-year");
            sources.Add("L0-Sibling");
        }

        bool needsOpenOpus = enableOnlineLookup && (
            (missingWork && !suggestions.ContainsKey("work_name"))
            || (missingComposer && !suggestions.ContainsKey("composers_json")));

        // === L1: OpenOpus Public API (canonical composer & work catalog) ===
        if (needsOpenOpus && !string.IsNullOrWhiteSpace(effectiveComposer))
        {
            var openOpus = await TryLookupOpenOpusAsync(effectiveComposer, q.WorkName, q.Title, ct).ConfigureAwait(false);
            if (openOpus is not null)
            {
                if (missingComposer && !string.IsNullOrWhiteSpace(openOpus.ComposerName))
                {
                    AddIfBetter(suggestions, "composers_json", SerializeJsonArray([openOpus.ComposerName]), 0.91, "classical-l1:openopus");
                }
                if (missingWork && !string.IsNullOrWhiteSpace(openOpus.WorkTitle))
                {
                    AddIfBetter(suggestions, "work_name", openOpus.WorkTitle, openOpus.Score, "classical-l1:openopus");
                }
                sources.Add("L1-OpenOpus");
            }
        }

        // === L1.5: MusicBrainz Deep Classical Work-Tree ===
        bool stillNeedsMb = enableOnlineLookup && (
            (missingConductor && !suggestions.ContainsKey("conductors_json"))
            || (missingPublisher && !suggestions.ContainsKey("publisher"))
            || (missingWork && !suggestions.ContainsKey("work_name"))
            || (missingMovement && !suggestions.ContainsKey("movement_name"))
            || (missingMovementNumber && !suggestions.ContainsKey("movement_number"))
            || (missingComposer && !suggestions.ContainsKey("composers_json"))
            || (missingYear && !suggestions.ContainsKey("year")));

        if (stillNeedsMb)
        {
            var mb = await TryLookupMusicBrainzClassicalAsync(q, effectiveComposer, ct).ConfigureAwait(false);
            if (mb is not null)
            {
                if (missingComposer && mb.Composers.Count > 0)
                {
                    AddIfBetter(suggestions, "composers_json", SerializeJsonArray(mb.Composers), 0.93, "classical-l1.5:musicbrainz-worktree");
                }
                if (missingConductor && mb.Conductors.Count > 0)
                {
                    AddIfBetter(suggestions, "conductors_json", SerializeJsonArray(mb.Conductors), 0.93, "classical-l1.5:musicbrainz-worktree");
                }
                if (missingWork && !string.IsNullOrWhiteSpace(mb.WorkName))
                {
                    AddIfBetter(suggestions, "work_name", mb.WorkName, 0.92, "classical-l1.5:musicbrainz-worktree");
                }
                if (missingMovement && !string.IsNullOrWhiteSpace(mb.MovementName))
                {
                    AddIfBetter(suggestions, "movement_name", mb.MovementName, 0.91, "classical-l1.5:musicbrainz-worktree");
                }
                if (missingMovementNumber && mb.MovementNumber is int mbNum and > 0)
                {
                    AddIfBetter(suggestions, "movement_number", mbNum.ToString(CultureInfo.InvariantCulture), 0.94, "classical-l1.5:musicbrainz-worktree");
                }
                if (missingPublisher && !string.IsNullOrWhiteSpace(mb.Publisher))
                {
                    AddIfBetter(suggestions, "publisher", mb.Publisher, 0.90, "classical-l1.5:musicbrainz-release");
                }
                if (missingYear && mb.Year is int mbYear and > 1880 and <= 2100)
                {
                    AddIfBetter(suggestions, "year", mbYear.ToString(CultureInfo.InvariantCulture), 0.89, "classical-l1.5:musicbrainz-release");
                }
                sources.Add("L1.5-MusicBrainz");
            }
        }

        string summary = sources.Count == 0 ? "none" : string.Join("+", sources.Distinct(StringComparer.Ordinal));
        return new ClassicalLookupResult(q.TrackUid, suggestions, summary);
    }

    public static IReadOnlyList<TagDiffProposal> ToFillMissingProposals(
        ClassicalLookupQuery query,
        ClassicalLookupResult result)
    {
        var proposals = new List<TagDiffProposal>(result.Suggestions.Count);
        foreach (var kv in result.Suggestions)
        {
            string field = kv.Key;
            var s = kv.Value;
            string? original = field.ToLowerInvariant() switch
            {
                "composers_json" => query.Composers.Count > 0 ? SerializeJsonArray(query.Composers) : null,
                "conductors_json" => query.Conductors.Count > 0 ? SerializeJsonArray(query.Conductors) : null,
                "work_name" => string.IsNullOrWhiteSpace(query.WorkName) ? null : query.WorkName,
                "movement_name" => string.IsNullOrWhiteSpace(query.MovementName) ? null : query.MovementName,
                "movement_number" => query.MovementNumber is > 0 ? query.MovementNumber.Value.ToString(CultureInfo.InvariantCulture) : null,
                "publisher" => string.IsNullOrWhiteSpace(query.Publisher) ? null : query.Publisher,
                "year" => query.Year is > 0 ? query.Year.Value.ToString(CultureInfo.InvariantCulture) : null,
                _ => null,
            };

            // Strictly Fill-Missing Only
            if (!StagingDiffStore.IsFieldMissing(original)) continue;

            proposals.Add(new TagDiffProposal(
                ProposalId: $"{query.TrackUid}:{field}",
                TrackUid: query.TrackUid,
                FieldName: field,
                OriginalValue: original,
                SuggestedValue: s.Value,
                Confidence: s.Confidence,
                SourceTag: s.SourceTag
            ));
        }
        return proposals;
    }

    // === L1: OpenOpus Implementation ===

    private sealed record OpenOpusMatchResult(string ComposerName, string? WorkTitle, double Score);

    private async Task<OpenOpusMatchResult?> TryLookupOpenOpusAsync(
        string composerQuery,
        string workName,
        string title,
        CancellationToken ct)
    {
        try
        {
            string normalizedComposer = ArtistEntitySplitter.NormalizeComposerName(composerQuery);
            string surname = ClassicalMetadataEngine.ShortSurname(normalizedComposer);
            if (string.IsNullOrWhiteSpace(surname)) return null;

            OpenOpusComposerEntry? composer = await ResolveOpenOpusComposerAsync(surname, normalizedComposer, ct).ConfigureAwait(false);
            if (composer is null) return null;

            var works = await ResolveOpenOpusWorksAsync(composer.Id, ct).ConfigureAwait(false);
            if (works.Count == 0)
            {
                return new OpenOpusMatchResult(composer.CompleteName, null, 0.85);
            }

            string targetText = !string.IsNullOrWhiteSpace(workName) ? workName : title;
            string targetClean = StripLeadingComposerPrefix(targetText, composer.CompleteName);
            string targetKey = ClassicalMetadataEngine.BuildCanonicalWorkMatchKey(targetClean);
            string? targetCatalog = ExtractCatalogSignature(targetClean);

            OpenOpusWorkEntry? bestWork = null;
            double bestScore = 0.0;

            foreach (var w in works)
            {
                double score = ScoreClassicalWorkSimilarity(targetKey, targetCatalog, w.Title, w.Subtitle);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestWork = w;
                }
            }

            if (bestWork is not null && bestScore >= 0.78)
            {
                return new OpenOpusMatchResult(composer.CompleteName, bestWork.Title, Math.Min(0.95, bestScore));
            }

            return new OpenOpusMatchResult(composer.CompleteName, null, 0.85);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<OpenOpusComposerEntry?> ResolveOpenOpusComposerAsync(
        string surname,
        string fullName,
        CancellationToken ct)
    {
        string cacheKey = !string.IsNullOrWhiteSpace(fullName) ? fullName.Trim() : surname.Trim();
        if (_openOpusComposerCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        await WaitRateLimitAsync("openopus", 500, ct).ConfigureAwait(false);
        string url = $"https://api.openopus.org/composer/list/search/{Uri.EscapeDataString(surname)}.json";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        OpenOpusComposerEntry? exactMatch = null;
        OpenOpusComposerEntry? surnameMatch = null;
        OpenOpusComposerEntry? firstEntry = null;
        if (doc.RootElement.TryGetProperty("composers", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string id = item.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                string completeName = item.TryGetProperty("complete_name", out var cnEl) ? (cnEl.GetString() ?? "").Trim() : "";
                string epoch = item.TryGetProperty("epoch", out var epEl) ? (epEl.GetString() ?? "").Trim() : "";
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(completeName)) continue;

                var entry = new OpenOpusComposerEntry(id, completeName, epoch);
                firstEntry ??= entry;
                if (string.Equals(completeName, fullName, StringComparison.OrdinalIgnoreCase))
                {
                    exactMatch = entry;
                    break;
                }
                if (surnameMatch is null
                    && string.Equals(ClassicalMetadataEngine.ShortSurname(completeName), surname, StringComparison.OrdinalIgnoreCase))
                {
                    surnameMatch = entry;
                }
            }
        }

        OpenOpusComposerEntry? matched = exactMatch ?? surnameMatch ?? firstEntry;
        if (_openOpusComposerCache.Count >= MaxCacheEntries)
        {
            _openOpusComposerCache.Clear();
        }
        _openOpusComposerCache[cacheKey] = matched;
        return matched;
    }

    private async Task<IReadOnlyList<OpenOpusWorkEntry>> ResolveOpenOpusWorksAsync(string composerId, CancellationToken ct)
    {
        if (_openOpusWorksCache.TryGetValue(composerId, out var cached))
        {
            return cached;
        }

        await WaitRateLimitAsync("openopus", 500, ct).ConfigureAwait(false);
        string url = $"https://api.openopus.org/work/list/composer/{Uri.EscapeDataString(composerId)}/genre/all.json";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return [];

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);

        var list = new List<OpenOpusWorkEntry>();
        if (doc.RootElement.TryGetProperty("works", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string title = item.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "").Trim() : "";
                string subtitle = item.TryGetProperty("subtitle", out var sEl) ? (sEl.GetString() ?? "").Trim() : "";
                string genre = item.TryGetProperty("genre", out var gEl) ? (gEl.GetString() ?? "").Trim() : "";
                if (!string.IsNullOrEmpty(title))
                {
                    list.Add(new OpenOpusWorkEntry(title, subtitle, genre));
                }
            }
        }

        if (_openOpusWorksCache.Count >= MaxCacheEntries)
        {
            _openOpusWorksCache.Clear();
        }
        _openOpusWorksCache[composerId] = list;
        return list;
    }

    // === L1.5: MusicBrainz Deep Classical Work-Tree ===

    internal sealed record MusicBrainzClassicalRecord(
        IReadOnlyList<string> Composers,
        IReadOnlyList<string> Conductors,
        string? WorkName,
        string? MovementName,
        int? MovementNumber,
        string? Publisher,
        int? Year
    );

    private async Task<MusicBrainzClassicalRecord?> TryLookupMusicBrainzClassicalAsync(
        ClassicalLookupQuery q,
        string effectiveComposer,
        CancellationToken ct)
    {
        try
        {
            string? recordingId = q.MusicBrainzRecordingId;
            if (string.IsNullOrWhiteSpace(recordingId))
            {
                recordingId = await SearchMusicBrainzRecordingIdAsync(q, effectiveComposer, ct).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(recordingId)) return null;

            await WaitRateLimitAsync("musicbrainz", 1100, ct).ConfigureAwait(false);
            string url = $"https://musicbrainz.org/ws/2/recording/{Uri.EscapeDataString(recordingId)}?inc=artist-rels+work-rels+work-level-rels+releases+labels&fmt=json";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            return ParseMusicBrainzRecordingWorkTree(doc.RootElement);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> SearchMusicBrainzRecordingIdAsync(
        ClassicalLookupQuery q,
        string effectiveComposer,
        CancellationToken ct)
    {
        string queryTitle = !string.IsNullOrWhiteSpace(q.Title) ? q.Title : q.WorkName;
        if (string.IsNullOrWhiteSpace(queryTitle)) return null;

        var clauses = new List<string> { $"recording:\"{EscapeLucene(queryTitle)}\"" };
        if (!string.IsNullOrWhiteSpace(effectiveComposer))
        {
            string surname = ClassicalMetadataEngine.ShortSurname(effectiveComposer);
            if (!string.IsNullOrWhiteSpace(surname))
            {
                clauses.Add($"artist:\"{EscapeLucene(surname)}\"");
            }
        }

        await WaitRateLimitAsync("musicbrainz", 1100, ct).ConfigureAwait(false);
        string lucene = string.Join(" AND ", clauses);
        string url = $"https://musicbrainz.org/ws/2/recording?query={Uri.EscapeDataString(lucene)}&limit=5&fmt=json";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("recordings", out var recs) || recs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestId = null;
        int bestScore = 0;
        foreach (var rec in recs.EnumerateArray())
        {
            int score = rec.TryGetProperty("score", out var sEl) && sEl.TryGetInt32(out int s) ? s : 0;
            if (score < 75) continue;

            if (q.DurationMs > 0 && rec.TryGetProperty("length", out var lenEl) && lenEl.TryGetInt32(out int lenMs) && lenMs > 0)
            {
                if (Math.Abs(lenMs - q.DurationMs) > 15_000) continue;
            }

            if (score > bestScore && rec.TryGetProperty("id", out var idEl))
            {
                string? id = idEl.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                {
                    bestScore = score;
                    bestId = id;
                }
            }
        }
        return bestId;
    }

    internal static MusicBrainzClassicalRecord ParseMusicBrainzRecordingWorkTree(JsonElement root)
    {
        var composers = new List<string>();
        var conductors = new List<string>();
        string? workName = null;
        string? movementName = null;
        int? movementNumber = null;
        string? publisher = null;
        int? year = null;

        if (root.TryGetProperty("relations", out var rels) && rels.ValueKind == JsonValueKind.Array)
        {
            foreach (var rel in rels.EnumerateArray())
            {
                string relType = rel.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
                string targetType = rel.TryGetProperty("target-type", out var ttEl) ? (ttEl.GetString() ?? "").Trim().ToLowerInvariant() : "";

                if (targetType == "artist" && rel.TryGetProperty("artist", out var artistObj))
                {
                    string artistName = artistObj.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "").Trim() : "";
                    if (!string.IsNullOrEmpty(artistName))
                    {
                        if (relType == "conductor" && !conductors.Contains(artistName, StringComparer.OrdinalIgnoreCase))
                        {
                            conductors.Add(artistName);
                        }
                        else if (relType == "composer" && !composers.Contains(artistName, StringComparer.OrdinalIgnoreCase))
                        {
                            composers.Add(artistName);
                        }
                    }
                }
                else if (targetType == "work" && rel.TryGetProperty("work", out var workObj))
                {
                    string childWorkTitle = workObj.TryGetProperty("title", out var wtEl) ? (wtEl.GetString() ?? "").Trim() : "";
                    string? parentWorkTitle = null;
                    int? parentOrderKey = null;

                    if (workObj.TryGetProperty("relations", out var workRels) && workRels.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var wr in workRels.EnumerateArray())
                        {
                            string wRelType = wr.TryGetProperty("type", out var wrtEl) ? (wrtEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
                            string wTargetType = wr.TryGetProperty("target-type", out var wttEl) ? (wttEl.GetString() ?? "").Trim().ToLowerInvariant() : "";
                            string direction = wr.TryGetProperty("direction", out var dirEl) ? (dirEl.GetString() ?? "").Trim().ToLowerInvariant() : "";

                            if (wTargetType == "artist" && wRelType == "composer" && wr.TryGetProperty("artist", out var compObj))
                            {
                                string compName = compObj.TryGetProperty("name", out var cnEl) ? (cnEl.GetString() ?? "").Trim() : "";
                                if (!string.IsNullOrEmpty(compName) && !composers.Contains(compName, StringComparer.OrdinalIgnoreCase))
                                {
                                    composers.Add(compName);
                                }
                            }
                            else if (wTargetType == "work" && wRelType == "parts" && direction == "backward"
                                && wr.TryGetProperty("work", out var parentObj))
                            {
                                string pTitle = parentObj.TryGetProperty("title", out var ptEl) ? (ptEl.GetString() ?? "").Trim() : "";
                                if (!string.IsNullOrEmpty(pTitle))
                                {
                                    parentWorkTitle = pTitle;
                                    if (wr.TryGetProperty("ordering-key", out var okEl) && okEl.TryGetInt32(out int ok) && ok is > 0 and <= 99)
                                    {
                                        parentOrderKey = ok;
                                    }
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(parentWorkTitle))
                    {
                        workName ??= parentWorkTitle;
                        movementNumber ??= parentOrderKey;
                        if (!string.IsNullOrEmpty(childWorkTitle))
                        {
                            string stripped = StripParentWorkPrefix(childWorkTitle, parentWorkTitle);
                            var (parsedNum, cleanMvt) = ClassicalMetadataEngine.ParseMovementPrefix(stripped);
                            movementNumber ??= parsedNum;
                            movementName ??= !string.IsNullOrEmpty(cleanMvt) ? cleanMvt : stripped;
                        }
                    }
                    else if (!string.IsNullOrEmpty(childWorkTitle))
                    {
                        var split = ClassicalMetadataEngine.SplitWorkAndMovement(childWorkTitle);
                        workName ??= split.Work;
                        if (!string.IsNullOrEmpty(split.Movement)) movementName ??= split.Movement;
                        movementNumber ??= split.MovementNumber;
                    }
                }
            }
        }

        if (root.TryGetProperty("releases", out var releases) && releases.ValueKind == JsonValueKind.Array)
        {
            foreach (var rel in releases.EnumerateArray())
            {
                if (year is null && rel.TryGetProperty("date", out var dEl))
                {
                    string dateStr = (dEl.GetString() ?? "").Trim();
                    if (dateStr.Length >= 4 && int.TryParse(dateStr[..4], out int y) && y is > 1880 and <= 2100)
                    {
                        year = y;
                    }
                }
                if (publisher is null && rel.TryGetProperty("label-info", out var liArr) && liArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var li in liArr.EnumerateArray())
                    {
                        if (li.TryGetProperty("label", out var lbl) && lbl.ValueKind == JsonValueKind.Object
                            && lbl.TryGetProperty("name", out var lnEl))
                        {
                            string lblName = (lnEl.GetString() ?? "").Trim();
                            if (!string.IsNullOrEmpty(lblName) && !string.Equals(lblName, "[no label]", StringComparison.OrdinalIgnoreCase))
                            {
                                publisher = lblName;
                                break;
                            }
                        }
                    }
                }
                if (year is not null && publisher is not null) break;
            }
        }

        return new MusicBrainzClassicalRecord(composers, conductors, workName, movementName, movementNumber, publisher, year);
    }

    // === Helpers ===

    private static string BuildAlbumGroupKey(ClassicalLookupQuery q)
    {
        string dir = (q.AlbumDirectory ?? "").Trim().ToLowerInvariant();
        string alb = (q.Album ?? "").Trim().ToLowerInvariant();
        return $"{dir}|{alb}";
    }

    private static string ResolveTrackWorkKey(ClassicalLookupQuery q)
    {
        if (!string.IsNullOrWhiteSpace(q.WorkName))
        {
            return ClassicalMetadataEngine.BuildCanonicalWorkMatchKey(q.WorkName);
        }
        var split = ClassicalMetadataEngine.SplitWorkAndMovement(q.Title);
        return string.IsNullOrWhiteSpace(split.Movement)
            ? ""
            : ClassicalMetadataEngine.BuildCanonicalWorkMatchKey(split.Work);
    }

    private static IReadOnlyList<string> ElectMajorityList(IEnumerable<IReadOnlyList<string>> lists, double minRatio)
    {
        var nonEmpty = lists.Where(l => l.Count > 0).ToList();
        if (nonEmpty.Count == 0) return [];
        var grouped = nonEmpty
            .GroupBy(l => string.Join("|", l.Select(x => x.Trim())), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First();
        return grouped.Count() >= Math.Max(2, Math.Ceiling(nonEmpty.Count * minRatio))
            ? grouped.First()
            : [];
    }

    private static string? ElectMajorityScalar(IEnumerable<string> values, double minRatio)
    {
        var nonEmpty = values.Select(v => (v ?? "").Trim()).Where(v => v.Length > 0).ToList();
        if (nonEmpty.Count == 0) return null;
        var top = nonEmpty
            .GroupBy(v => v, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .First();
        return top.Count() >= Math.Max(2, Math.Ceiling(nonEmpty.Count * minRatio)) ? top.First() : null;
    }

    private static int? ElectMajorityInt(IEnumerable<int?> values, double minRatio)
    {
        var nonEmpty = values.Where(v => v is > 1880 and <= 2100).Select(v => v!.Value).ToList();
        if (nonEmpty.Count == 0) return null;
        var top = nonEmpty
            .GroupBy(v => v)
            .OrderByDescending(g => g.Count())
            .First();
        return top.Count() >= Math.Max(2, Math.Ceiling(nonEmpty.Count * minRatio)) ? top.Key : null;
    }

    private static string? InferComposerFromLocalMetadata(ClassicalLookupQuery q)
    {
        // 1. Check if a known classical composer leaked into Artists
        foreach (string artist in q.Artists)
        {
            string norm = ArtistEntitySplitter.NormalizeComposerName(artist);
            if (!string.IsNullOrEmpty(norm) && ClassicalMetadataEngine.ClassifyComposerEra(norm) is not null)
            {
                return norm;
            }
        }

        // 2. Check leading prefix before ':' / '-' in Title or Album
        foreach (string candidate in new[] { q.Title, q.Album })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            int idx = candidate.IndexOfAny([':', '：']);
            if (idx > 1 && idx < 40)
            {
                string prefix = candidate[..idx].Trim();
                string norm = ArtistEntitySplitter.NormalizeComposerName(prefix);
                if (!string.IsNullOrEmpty(norm) && ClassicalMetadataEngine.ClassifyComposerEra(norm) is not null)
                {
                    return norm;
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> CollectConductorCandidates(ClassicalLookupQuery q)
    {
        foreach (string a in q.Artists) yield return a;
        if (!string.IsNullOrWhiteSpace(q.AlbumArtist)) yield return q.AlbumArtist;

        foreach (string text in new[] { q.Album, q.RelPath })
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (string part in text.Split(['/', '\\', '-', '–', '—', ',', ';', '(', ')', '[', ']', '·'], StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length >= 4) yield return trimmed;
            }
        }
    }

    private static string StripLeadingComposerPrefix(string work, string composer)
    {
        if (string.IsNullOrWhiteSpace(work) || string.IsNullOrWhiteSpace(composer)) return work.Trim();
        string clean = work.Trim();
        string surname = ClassicalMetadataEngine.ShortSurname(composer);
        foreach (string prefix in new[] { composer, surname })
        {
            if (string.IsNullOrWhiteSpace(prefix)) continue;
            foreach (string sep in new[] { ": ", "：", " - ", " — ", " – " })
            {
                if (clean.StartsWith(prefix + sep, StringComparison.OrdinalIgnoreCase))
                {
                    return clean[(prefix.Length + sep.Length)..].Trim();
                }
            }
        }
        return clean;
    }

    private static string StripParentWorkPrefix(string childTitle, string parentTitle)
    {
        if (childTitle.StartsWith(parentTitle, StringComparison.OrdinalIgnoreCase))
        {
            string rest = childTitle[parentTitle.Length..].TrimStart(':', '：', '-', '–', '—', ' ').Trim();
            if (!string.IsNullOrEmpty(rest)) return rest;
        }
        return childTitle;
    }

    [GeneratedRegex(@"\b(op\.?|bwv|kv|k\.?|hob\.?|rv|woo|wab|hwv|twv|zwv|wq\.?|sz\.?|trv|wwv|fp|cnw|d\.?|s\.?|l\.?)\s*([ivxlc]*\s*:?\s*\d+[a-z]?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CatalogSignatureRegex();

    internal static string? ExtractCatalogSignature(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = CatalogSignatureRegex().Match(text);
        if (!m.Success) return null;
        string prefix = m.Groups[1].Value.TrimEnd('.').ToLowerInvariant();
        if (prefix == "kv") prefix = "k";
        string number = Regex.Replace(m.Groups[2].Value.ToLowerInvariant(), @"\s+", "");
        return $"{prefix}:{number}";
    }

    private static double ScoreClassicalWorkSimilarity(
        string targetKey,
        string? targetCatalog,
        string candidateTitle,
        string candidateSubtitle)
    {
        string candCombined = string.IsNullOrWhiteSpace(candidateSubtitle)
            ? candidateTitle
            : $"{candidateTitle} {candidateSubtitle}";
        string candKey = ClassicalMetadataEngine.BuildCanonicalWorkMatchKey(candCombined);
        if (string.IsNullOrEmpty(targetKey) || string.IsNullOrEmpty(candKey)) return 0.0;
        if (string.Equals(targetKey, candKey, StringComparison.Ordinal)) return 0.96;

        string? candCatalog = ExtractCatalogSignature(candCombined);
        double bonus = 0.0;
        if (targetCatalog is not null && candCatalog is not null)
        {
            if (string.Equals(targetCatalog, candCatalog, StringComparison.Ordinal))
            {
                bonus = 0.45;
            }
            else
            {
                // Explicit conflicting catalog numbers disqualify the candidate
                return 0.0;
            }
        }

        var tTokens = targetKey.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var cTokens = candKey.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        int intersection = tTokens.Intersect(cTokens).Count();
        int union = tTokens.Union(cTokens).Count();
        double jaccard = union > 0 ? (double)intersection / union : 0.0;
        return Math.Min(0.95, jaccard * 0.70 + bonus);
    }

    private static readonly JsonSerializerOptions Utf8JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string SerializeJsonArray(IReadOnlyList<string> items) =>
        JsonSerializer.Serialize(items, Utf8JsonOptions);

    private static string EscapeLucene(string s) =>
        s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
