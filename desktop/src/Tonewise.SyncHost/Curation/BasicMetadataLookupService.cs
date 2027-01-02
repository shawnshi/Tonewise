using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tonewise.Interop;
using Tonewise.SyncHost.Playlists;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Curation;

public sealed record BasicMetadataQuery(
    string TrackUid,
    string FullPath,
    string RelPath,
    string Title,
    string Artists,
    string Album,
    string Composers,
    string Conductors,
    string WorkName,
    string MovementName,
    string Genre,
    int? Year,
    string Publisher,
    int DurationMs,
    string AlbumDirectory,
    string? CoverArtPath,
    string AlbumArtist = "",
    int DiscNumber = 0,
    int TrackNumber = 0,
    string? Isrc = null,
    string? MusicBrainzRecordingId = null,
    string? MusicBrainzReleaseId = null,
    int? MovementNumber = null
);

/// <summary>
/// Resolves missing basic track metadata (`Album`, `AlbumArtist`, `Artists`, `Composers`, `Conductors`,
/// `Work`, `Movement`, `Genre`, `Year`, `Publisher`, `DiscNumber`, `TrackNumber`, `CoverArt`) using a
/// 4-tier consensus pipeline:
/// L0: Multi-encoding .cue sheets, intra-directory Album Sibling Consensus, path/classical heuristics;
/// L1: Optional AcoustID + MusicBrainz deep recording/work/artist relations;
/// L2: Keyless Deezer API (ISRC/BPM/Label/HD Cover), strict-scored iTunes Search, NetEase Cloud Music,
///     Douban Music (豆瓣音乐), and optional Last.fm track.getInfo;
/// L3: Cross-source consensus voting with calibrated per-field confidence.
/// Strictly adheres to Fill-Missing Only law (never proposes values for non-empty fields).
/// </summary>
public sealed partial class BasicMetadataLookupService
{
    private static readonly HttpClient SharedHttp = CreateHttpClient();
    private static readonly ConcurrentDictionary<string, RateLimitSlot> ProviderRateState = new(StringComparer.Ordinal);
    private sealed class RateLimitSlot { public readonly object Sync = new(); public long NextAllowedTickMs; }
    private readonly HttpClient _http;
    private readonly bool _enableRateLimiting;
    private readonly CoverArtWaterfallService _coverService;

    private static readonly HashSet<string> GenericAlbumDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "music", "downloads", "download", "audio", "songs", "tracks", "unknown", "unknown album", "various", "temp", "tmp",
    };

    public BasicMetadataLookupService(HttpClient? httpClient = null)
    {
        _http = httpClient ?? SharedHttp;
        _enableRateLimiting = httpClient is null;
        _coverService = new CoverArtWaterfallService(_http);
    }

    private async Task WaitRateLimitAsync(string provider, int minIntervalMs, CancellationToken ct)
    {
        if (!_enableRateLimiting || minIntervalMs <= 0) return;
        var slot = ProviderRateState.GetOrAdd(provider, _ => new RateLimitSlot());
        long waitMs;
        lock (slot.Sync)
        {
            long nowMs = Environment.TickCount64;
            long targetMs = Math.Max(nowMs, slot.NextAllowedTickMs);
            slot.NextAllowedTickMs = targetMs + minIntervalMs;
            waitMs = targetMs - nowMs;
        }
        if (waitMs > 0)
        {
            await Task.Delay((int)Math.Min(waitMs, 5000), ct).ConfigureAwait(false);
        }
    }

    public async Task<(Dictionary<string, string?> FieldUpdates, bool SavedCover)> ResolveMissingMetadataAsync(
        BasicMetadataQuery q,
        string? lastFmApiKey = null,
        CancellationToken ct = default)
    {
        var detailed = await ResolveMissingMetadataDetailedAsync(
            q,
            lastFmApiKey: lastFmApiKey,
            acoustIdApiKey: null,
            siblingConsensus: null,
            ct: ct).ConfigureAwait(false);

        var updates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var kv in detailed.Suggestions)
        {
            updates[kv.Key] = kv.Value.Value;
        }
        return (updates, detailed.SavedCover);
    }

    public Task<IReadOnlyList<BasicMetadataLookupOutcome>> ResolveBatchWithConsensusAsync(
        IReadOnlyList<BasicMetadataQuery> targets,
        IReadOnlyList<BasicMetadataQuery>? fullLibraryContext = null,
        string? musicRoot = null,
        string? lastFmApiKey = null,
        string? acoustIdApiKey = null,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default) =>
        ResolveBatchWithConsensusAsync(
            targets,
            fullLibraryContext,
            musicRoot,
            lastFmApiKey,
            acoustIdApiKey,
            stateDbPath: null,
            progress,
            ct);

    public async Task<IReadOnlyList<BasicMetadataLookupOutcome>> ResolveBatchWithConsensusAsync(
        IReadOnlyList<BasicMetadataQuery> targets,
        IReadOnlyList<BasicMetadataQuery>? fullLibraryContext,
        string? musicRoot,
        string? lastFmApiKey,
        string? acoustIdApiKey,
        string? stateDbPath,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        if (targets.Count == 0) return [];

        var consensusMap = CueSheetAndSiblingResolver.BuildAlbumSiblingConsensus(
            fullLibraryContext ?? targets,
            musicRoot);

        var results = new BasicMetadataLookupOutcome?[targets.Count];
        int completed = 0;

        // Stage 1: Persistent SQLite metadata lookup cache check (when stateDbPath provided)
        const long PositiveCacheTtlMs = 14L * 24 * 3600 * 1000;
        const long NegativeCacheTtlMs = 24L * 3600 * 1000;
        Dictionary<string, (bool IsNegative, string? PayloadJson)> cachedOutcomes = [];
        var missingCacheIndices = new List<int>(targets.Count);

        if (!string.IsNullOrWhiteSpace(stateDbPath) && File.Exists(stateDbPath))
        {
            var keys = targets.Select(t => $"basic_track:v1:{t.TrackUid}").ToList();
            cachedOutcomes = DesktopStateStore.LoadMetadataLookupCacheBatch(stateDbPath, keys, PositiveCacheTtlMs, NegativeCacheTtlMs);
        }

        for (int i = 0; i < targets.Count; i++)
        {
            var q = targets[i];
            if (cachedOutcomes.TryGetValue($"basic_track:v1:{q.TrackUid}", out var cached))
            {
                if (cached.IsNegative)
                {
                    results[i] = new BasicMetadataLookupOutcome(q.TrackUid, new Dictionary<string, MetadataFieldSuggestion>(), false);
                    int d = Interlocked.Increment(ref completed);
                    progress?.Report((d, targets.Count));
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(cached.PayloadJson))
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<BasicMetadataLookupOutcome>(cached.PayloadJson);
                        if (parsed is not null)
                        {
                            // Keep only suggestions for fields STILL missing on target track
                            var filteredSug = FilterSuggestionsToCurrentlyMissing(q, parsed.Suggestions);
                            results[i] = parsed with { TrackUid = q.TrackUid, Suggestions = filteredSug, SavedCover = false };
                            int d = Interlocked.Increment(ref completed);
                            progress?.Report((d, targets.Count));
                            continue;
                        }
                    }
                    catch
                    {
                        // Cache entry malformed; resolve normally
                    }
                }
            }
            missingCacheIndices.Add(i);
        }

        if (missingCacheIndices.Count == 0)
        {
            return results.Select((r, idx) => r ?? new BasicMetadataLookupOutcome(targets[idx].TrackUid, new Dictionary<string, MetadataFieldSuggestion>(), false)).ToList();
        }

        // Stage 2: Batch-probe existing audio files missing ISRC / Recording MBID once via Rust Rayon
        var hydratedQueries = targets.ToArray();
        var pathsToBatchProbe = new List<(int TargetIdx, string IoPath)>();
        foreach (int idx in missingCacheIndices)
        {
            var q = hydratedQueries[idx];
            if ((string.IsNullOrWhiteSpace(q.Isrc) || string.IsNullOrWhiteSpace(q.MusicBrainzRecordingId))
                && !string.IsNullOrWhiteSpace(q.FullPath)
                && LongPathHelper.FileExists(q.FullPath))
            {
                pathsToBatchProbe.Add((idx, LongPathHelper.ToExtendedIfLong(q.FullPath)));
            }
        }
        if (pathsToBatchProbe.Count > 1)
        {
            const int probeChunkSize = 64;
            for (int off = 0; off < pathsToBatchProbe.Count; off += probeChunkSize)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = pathsToBatchProbe.GetRange(off, Math.Min(probeChunkSize, pathsToBatchProbe.Count - off));
                try
                {
                    var batchRes = TonewiseCoreClient.ProbeTracksBatch(chunk.Select(c => c.IoPath).ToList());
                    var byPath = new Dictionary<string, NativeTrackProbeDto>(StringComparer.Ordinal);
                    foreach (var item in batchRes)
                    {
                        if (item.Probe is not null) byPath[item.Path] = item.Probe;
                    }
                    foreach (var (tIdx, ioPath) in chunk)
                    {
                        if (byPath.TryGetValue(ioPath, out var p))
                        {
                            var q = hydratedQueries[tIdx];
                            hydratedQueries[tIdx] = q with
                            {
                                Isrc = string.IsNullOrWhiteSpace(q.Isrc) ? p.Isrc : q.Isrc,
                                MusicBrainzRecordingId = string.IsNullOrWhiteSpace(q.MusicBrainzRecordingId) ? p.MusicBrainzRecordingId : q.MusicBrainzRecordingId,
                            };
                        }
                    }
                }
                catch
                {
                    // Non-fatal: per-track lookup remains resilient
                }
            }
        }

        // Stage 3: Partition remaining tracks into Album Buckets (>= 2 tracks in non-generic directory) vs Singletons
        var albumBuckets = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var singletons = new List<int>();
        foreach (int idx in missingCacheIndices)
        {
            var q = hydratedQueries[idx];
            string dirKey = (q.AlbumDirectory ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrWhiteSpace(dirKey) && !IsGenericDirectoryPath(dirKey))
            {
                if (!albumBuckets.TryGetValue(dirKey, out var list))
                {
                    list = [];
                    albumBuckets[dirKey] = list;
                }
                list.Add(idx);
            }
            else
            {
                singletons.Add(idx);
            }
        }

        var multiTrackAlbums = new List<(string DirKey, List<int> Indices)>();
        foreach (var (dirKey, list) in albumBuckets)
        {
            if (list.Count >= 2)
                multiTrackAlbums.Add((dirKey, list));
            else
                singletons.Add(list[0]);
        }

        var newCacheEntries = new ConcurrentBag<(string CacheKey, string Provider, string? PayloadJson, bool IsNegative)>();

        void RecordCacheOutcome(BasicMetadataLookupOutcome outcome)
        {
            if (string.IsNullOrWhiteSpace(stateDbPath)) return;
            bool hasUseful = outcome.Suggestions.Count > 0 || outcome.OnlineBpm.HasValue || outcome.OnlineTags is { Count: > 0 };
            if (hasUseful)
            {
                string json = JsonSerializer.Serialize(outcome);
                newCacheEntries.Add(($"basic_track:v1:{outcome.TrackUid}", "consensus", json, false));
                if (outcome.OnlineBpm.HasValue || outcome.OnlineTags is { Count: > 0 })
                {
                    string hintsJson = JsonSerializer.Serialize(new { bpm = outcome.OnlineBpm, tags = outcome.OnlineTags ?? [] });
                    newCacheEntries.Add(($"track_5d_hints:{outcome.TrackUid}", "online_5d", hintsJson, false));
                }
            }
            else
            {
                newCacheEntries.Add(($"basic_track:v1:{outcome.TrackUid}", "consensus", null, true));
            }
        }

        // Pre-group library audio paths by directory once (O(N)) instead of scanning fullLibraryContext per album (O(A * N)).
        var pathsByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ctxItem in fullLibraryContext ?? targets)
        {
            if (string.IsNullOrWhiteSpace(ctxItem.FullPath)) continue;
            string ctxDir = (ctxItem.AlbumDirectory ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (ctxDir.Length == 0) continue;
            if (!pathsByDir.TryGetValue(ctxDir, out var list))
            {
                list = [];
                pathsByDir[ctxDir] = list;
            }
            list.Add(ctxItem.FullPath);
        }

        // Process Album Buckets (album-first anchor -> tracklist propagation -> 1 cover write per folder) + Singletons concurrently
        int workerCount = Math.Clamp(Environment.ProcessorCount * 2, 6, 12);
        using var gate = new SemaphoreSlim(workerCount, workerCount);
        var workTasks = new List<Task>(multiTrackAlbums.Count + singletons.Count);

        foreach (var (dirKey, indices) in multiTrackAlbums)
        {
            workTasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    consensusMap.TryGetValue(dirKey, out var sib);
                    var dirAudioPaths = pathsByDir.TryGetValue(dirKey, out var rawPaths)
                        ? rawPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                        : [];

                    // Tier 0 album cover extraction once per folder before any network call
                    bool coverSavedInDir = false;
                    bool anyMissingCover = indices.Any(i => string.IsNullOrWhiteSpace(hydratedQueries[i].CoverArtPath));
                    if (anyMissingCover && Directory.Exists(dirKey))
                    {
                        if (!CoverArtWaterfallService.HasExistingFolderCover(dirKey) && dirAudioPaths.Count > 0)
                        {
                            var embRes = _coverService.TryExtractAndSaveEmbeddedCover(dirKey, dirAudioPaths);
                            if (embRes.Saved) coverSavedInDir = true;
                        }
                    }

                    // Pick cleanest anchor track in the album bucket
                    int anchorIdx = indices
                        .OrderByDescending(i => !string.IsNullOrWhiteSpace(hydratedQueries[i].Title) ? 2 : 0)
                        .ThenByDescending(i => hydratedQueries[i].TrackNumber > 0 ? 1 : 0)
                        .ThenBy(i => (hydratedQueries[i].Title ?? "").Length)
                        .First();

                    var anchorQuery = hydratedQueries[anchorIdx];
                    var anchorResult = await ResolveMissingMetadataDetailedInternalAsync(
                        anchorQuery,
                        lastFmApiKey: lastFmApiKey,
                        acoustIdApiKey: acoustIdApiKey,
                        siblingConsensus: sib,
                        allowSingleProbeFallback: false,
                        skipCoverSave: true,
                        ct: ct).ConfigureAwait(false);

                    // Check if anchor resolved an AlbumReleaseBundle (from Deezer, NetEase, or iTunes lookup)
                    AlbumReleaseBundle? albumBundle = anchorResult.AlbumBundle;
                    if (albumBundle is null && !string.IsNullOrWhiteSpace(anchorResult.ItunesCollectionId))
                    {
                        var itInfo = await GetItunesAlbumCachedAsync(
                            anchorResult.ItunesCollectionId,
                            anchorResult.ItunesStorefront ?? "us",
                            ct).ConfigureAwait(false);
                        if (itInfo is { Tracks.Count: > 0 })
                        {
                            albumBundle = new AlbumReleaseBundle(
                                Source: "itunes:album_lookup",
                                Album: itInfo.Title,
                                AlbumArtist: itInfo.Artist,
                                Year: itInfo.Year,
                                Genre: itInfo.Genre,
                                Publisher: itInfo.Copyright,
                                CoverUrl: itInfo.CoverUrl,
                                Tracks: itInfo.Tracks,
                                IsCompilationOrRemaster: ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(itInfo.Title, itInfo.Artist)
                                    || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(itInfo.Title));
                        }
                    }

                    string? bundleCoverUrl = anchorResult.BestCoverUrl ?? albumBundle?.CoverUrl;
                    if (anyMissingCover && !coverSavedInDir && Directory.Exists(dirKey) && !CoverArtWaterfallService.HasExistingFolderCover(dirKey))
                    {
                        if (!string.IsNullOrWhiteSpace(bundleCoverUrl))
                        {
                            try
                            {
                                byte[] bytes = await _http.GetByteArrayAsync(bundleCoverUrl, ct).ConfigureAwait(false);
                                var outcome = _coverService.SaveFolderCoverIfMissing(dirKey, bytes);
                                if (outcome.Saved) coverSavedInDir = true;
                            }
                            catch { /* Fall back to waterfall */ }
                        }
                        if (!coverSavedInDir)
                        {
                            string covArtist = !string.IsNullOrWhiteSpace(anchorQuery.Artists)
                                ? PrimaryToken(anchorQuery.Artists)
                                : (albumBundle?.AlbumArtist ?? sib?.AlbumArtist ?? "");
                            string covAlbum = !string.IsNullOrWhiteSpace(anchorQuery.Album)
                                ? anchorQuery.Album
                                : (albumBundle?.Album ?? (anchorResult.Outcome.Suggestions.TryGetValue("album", out var aSug) ? aSug.Value : ""));
                            if (!string.IsNullOrWhiteSpace(covArtist) || !string.IsNullOrWhiteSpace(covAlbum))
                            {
                                try
                                {
                                    var res = await _coverService.FetchBestCoverAsync(covArtist, covAlbum, null, lastFmApiKey, ct).ConfigureAwait(false);
                                    if (res.Success && res.ImageBytes is not null)
                                    {
                                        var outcome = _coverService.SaveFolderCoverIfMissing(dirKey, res.ImageBytes);
                                        if (outcome.Saved) coverSavedInDir = true;
                                    }
                                }
                                catch { /* Non-fatal */ }
                            }
                        }
                    }

                    results[anchorIdx] = anchorResult.Outcome with
                    {
                        SavedCover = coverSavedInDir && string.IsNullOrWhiteSpace(anchorQuery.CoverArtPath),
                    };
                    RecordCacheOutcome(results[anchorIdx]!);
                    int dAnchor = Interlocked.Increment(ref completed);
                    progress?.Report((dAnchor, targets.Count));

                    // Propagate album bundle + sibling consensus across every other track in this album folder
                    var fallbackIndices = new List<int>();
                    foreach (int idx in indices)
                    {
                        if (idx == anchorIdx) continue;
                        var sq = hydratedQueries[idx];
                        if (albumBundle is not null && !IsClassicalCandidateQuery(sq))
                        {
                            var propagated = TryBuildOutcomeFromAlbumBundle(
                                sq,
                                albumBundle,
                                sib,
                                coverSaved: coverSavedInDir && string.IsNullOrWhiteSpace(sq.CoverArtPath));
                            if (propagated is not null)
                            {
                                results[idx] = propagated;
                                RecordCacheOutcome(propagated);
                                int dSib = Interlocked.Increment(ref completed);
                                progress?.Report((dSib, targets.Count));
                                continue;
                            }
                        }
                        fallbackIndices.Add(idx);
                    }

                    foreach (int idx in fallbackIndices)
                    {
                        var sq = hydratedQueries[idx];
                        var sibOutcome = await ResolveMissingMetadataDetailedInternalAsync(
                            sq,
                            lastFmApiKey: lastFmApiKey,
                            acoustIdApiKey: acoustIdApiKey,
                            siblingConsensus: sib,
                            allowSingleProbeFallback: false,
                            skipCoverSave: true,
                            ct: ct).ConfigureAwait(false);
                        results[idx] = sibOutcome.Outcome with
                        {
                            SavedCover = coverSavedInDir && string.IsNullOrWhiteSpace(sq.CoverArtPath),
                        };
                        RecordCacheOutcome(results[idx]!);
                        int dFb = Interlocked.Increment(ref completed);
                        progress?.Report((dFb, targets.Count));
                    }
                }
                finally
                {
                    gate.Release();
                }
            }, ct));
        }

        foreach (int idx in singletons)
        {
            workTasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var q = hydratedQueries[idx];
                    SiblingConsensusRecord? sib = null;
                    if (!string.IsNullOrWhiteSpace(q.AlbumDirectory))
                    {
                        string dirKey = q.AlbumDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        consensusMap.TryGetValue(dirKey, out sib);
                    }
                    var detailed = await ResolveMissingMetadataDetailedInternalAsync(
                        q,
                        lastFmApiKey: lastFmApiKey,
                        acoustIdApiKey: acoustIdApiKey,
                        siblingConsensus: sib,
                        allowSingleProbeFallback: pathsToBatchProbe.Count <= 1,
                        skipCoverSave: false,
                        ct: ct).ConfigureAwait(false);
                    results[idx] = detailed.Outcome;
                    RecordCacheOutcome(detailed.Outcome);
                }
                finally
                {
                    gate.Release();
                    int done = Interlocked.Increment(ref completed);
                    progress?.Report((done, targets.Count));
                }
            }, ct));
        }

        await Task.WhenAll(workTasks).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stateDbPath) && !newCacheEntries.IsEmpty)
        {
            try
            {
                DesktopStateStore.UpsertMetadataLookupCacheBatch(stateDbPath, newCacheEntries.ToList());
            }
            catch
            {
                // Non-fatal cache write error
            }
        }

        return results.Select((r, idx) => r ?? new BasicMetadataLookupOutcome(targets[idx].TrackUid, new Dictionary<string, MetadataFieldSuggestion>(), false)).ToList();
    }

    public async Task<BasicMetadataLookupOutcome> ResolveMissingMetadataDetailedAsync(
        BasicMetadataQuery q,
        string? lastFmApiKey = null,
        string? acoustIdApiKey = null,
        SiblingConsensusRecord? siblingConsensus = null,
        CancellationToken ct = default)
    {
        var internalRes = await ResolveMissingMetadataDetailedInternalAsync(
            q,
            lastFmApiKey: lastFmApiKey,
            acoustIdApiKey: acoustIdApiKey,
            siblingConsensus: siblingConsensus,
            allowSingleProbeFallback: true,
            skipCoverSave: false,
            ct: ct).ConfigureAwait(false);
        return internalRes.Outcome;
    }

    private sealed record DetailedInternalResolution(
        BasicMetadataLookupOutcome Outcome,
        AlbumReleaseBundle? AlbumBundle,
        string? ItunesCollectionId,
        string? ItunesStorefront,
        string? BestCoverUrl
    );

    private async Task<DetailedInternalResolution> ResolveMissingMetadataDetailedInternalAsync(
        BasicMetadataQuery q,
        string? lastFmApiKey,
        string? acoustIdApiKey,
        SiblingConsensusRecord? siblingConsensus,
        bool allowSingleProbeFallback,
        bool skipCoverSave,
        CancellationToken ct)
    {
        var artistVotes = new List<FieldVote>();
        var albumArtistVotes = new List<FieldVote>();
        var albumVotes = new List<FieldVote>();
        var yearVotes = new List<FieldVote>();
        var genreVotes = new List<FieldVote>();
        var publisherVotes = new List<FieldVote>();
        var composerVotes = new List<FieldVote>();
        var conductorVotes = new List<FieldVote>();
        var workVotes = new List<FieldVote>();
        var movementVotes = new List<FieldVote>();
        var movementNumberVotes = new List<FieldVote>();
        var discVotes = new List<FieldVote>();
        var trackVotes = new List<FieldVote>();
        var onlineTags = new List<string>();
        double? onlineBpm = null;
        string? bestCoverUrl = null;
        AlbumReleaseBundle? bestAlbumBundle = null;
        string? bestItunesCollectionId = null;
        string? bestItunesStorefront = null;
        string? effectiveIsrc = q.Isrc;
        string? effectiveRecordingMbid = q.MusicBrainzRecordingId;

        // ---------------------------------------------------------------------
        // TIER L0: Zero-network local precision sources (.cue, sibling consensus, path/classical)
        // ---------------------------------------------------------------------
        var cueMatch = CueSheetAndSiblingResolver.ResolveFromDirectoryCue(q.AlbumDirectory, q.FullPath, q.TrackNumber, q.Title);
        if (cueMatch is { } cm)
        {
            var (sheet, trk) = cm;
            if (!string.IsNullOrWhiteSpace(trk?.Performer))
                artistVotes.Add(new FieldVote(trk.Performer, "cue:sheet", 0.95));
            else if (!string.IsNullOrWhiteSpace(sheet.AlbumPerformer))
                artistVotes.Add(new FieldVote(sheet.AlbumPerformer, "cue:sheet", 0.91));

            if (!string.IsNullOrWhiteSpace(sheet.AlbumPerformer))
                albumArtistVotes.Add(new FieldVote(sheet.AlbumPerformer, "cue:sheet", 0.95));
            if (!string.IsNullOrWhiteSpace(sheet.AlbumTitle))
                albumVotes.Add(new FieldVote(sheet.AlbumTitle, "cue:sheet", 0.95));
            if (sheet.Year is >= 1900 and <= 2100)
                yearVotes.Add(new FieldVote(sheet.Year.Value.ToString(), "cue:sheet", 0.95));
            if (!string.IsNullOrWhiteSpace(sheet.Genre))
                genreVotes.Add(new FieldVote(sheet.Genre, "cue:sheet", 0.92));

            string? cueComp = !string.IsNullOrWhiteSpace(trk?.Songwriter) ? trk.Songwriter : sheet.AlbumSongwriter;
            if (!string.IsNullOrWhiteSpace(cueComp))
                composerVotes.Add(new FieldVote(cueComp, "cue:sheet", 0.93));
            if (sheet.DiscNumber is > 0)
                discVotes.Add(new FieldVote(sheet.DiscNumber.Value.ToString(), "cue:sheet", 0.95));
            if (trk is { TrackNumber: > 0 })
                trackVotes.Add(new FieldVote(trk.TrackNumber.ToString(), "cue:sheet", 0.95));
            if (string.IsNullOrWhiteSpace(effectiveIsrc) && !string.IsNullOrWhiteSpace(trk?.Isrc))
                effectiveIsrc = trk.Isrc;
        }

        if (siblingConsensus is not null)
        {
            if (!string.IsNullOrWhiteSpace(siblingConsensus.Album))
                albumVotes.Add(new FieldVote(siblingConsensus.Album, "local:sibling_consensus", 0.90));
            if (!string.IsNullOrWhiteSpace(siblingConsensus.AlbumArtist))
            {
                albumArtistVotes.Add(new FieldVote(siblingConsensus.AlbumArtist, "local:sibling_consensus", 0.90));
                artistVotes.Add(new FieldVote(siblingConsensus.AlbumArtist, "local:sibling_consensus", 0.86));
            }
            if (siblingConsensus.Year is >= 1900 and <= 2100)
                yearVotes.Add(new FieldVote(siblingConsensus.Year.Value.ToString(), "local:sibling_consensus", 0.90));
            if (!string.IsNullOrWhiteSpace(siblingConsensus.Genre))
                genreVotes.Add(new FieldVote(siblingConsensus.Genre, "local:sibling_consensus", 0.89));
            if (!string.IsNullOrWhiteSpace(siblingConsensus.Publisher))
                publisherVotes.Add(new FieldVote(siblingConsensus.Publisher, "local:sibling_consensus", 0.90));
            if (!string.IsNullOrWhiteSpace(siblingConsensus.Composers))
                composerVotes.Add(new FieldVote(siblingConsensus.Composers, "local:sibling_consensus", 0.88));
            if (!string.IsNullOrWhiteSpace(siblingConsensus.Conductors))
                conductorVotes.Add(new FieldVote(siblingConsensus.Conductors, "local:sibling_consensus", 0.88));
        }

        var (pathArtist, pathAlbum, pathYear, pathTitle) = InferFromPath(q.RelPath, q.AlbumDirectory);
        if (!string.IsNullOrWhiteSpace(pathArtist))
            artistVotes.Add(new FieldVote(pathArtist, "local:path", 0.68));
        if (!string.IsNullOrWhiteSpace(pathAlbum))
            albumVotes.Add(new FieldVote(pathAlbum, "local:path", 0.68));
        if (pathYear is >= 1900 and <= 2100)
            yearVotes.Add(new FieldVote(pathYear.Value.ToString(), "local:path", 0.68));

        string effectiveArtist = !string.IsNullOrWhiteSpace(q.Artists)
            ? q.Artists.Trim()
            : (cueMatch?.Track?.Performer ?? cueMatch?.Sheet.AlbumPerformer ?? siblingConsensus?.AlbumArtist ?? pathArtist ?? "");
        string effectiveTitle = CleanTrackTitle(!string.IsNullOrWhiteSpace(q.Title)
            ? q.Title
            : (cueMatch?.Track?.Title ?? pathTitle ?? Path.GetFileNameWithoutExtension(q.RelPath)));
        string effectiveAlbum = !string.IsNullOrWhiteSpace(q.Album)
            ? q.Album.Trim()
            : (cueMatch?.Sheet.AlbumTitle ?? siblingConsensus?.Album ?? pathAlbum ?? "");
        int? effectiveYear = q.Year is > 1000 and <= 2100
            ? q.Year
            : (cueMatch?.Sheet.Year ?? siblingConsensus?.Year ?? pathYear);

        // Classical work/movement/composer/genre local extraction via ClassicalMetadataEngine
        string? inferredGenre = InferClassicalGenreFromKeywords(effectiveTitle, effectiveAlbum, q.RelPath);
        if (!string.IsNullOrWhiteSpace(inferredGenre))
            genreVotes.Add(new FieldVote(inferredGenre, "local:classical", 0.78));

        string? inferredComposer = InferClassicalComposerFromPath(effectiveArtist, effectiveTitle, q.RelPath);
        if (!string.IsNullOrWhiteSpace(inferredComposer))
            composerVotes.Add(new FieldVote(inferredComposer, "local:classical", 0.82));

        bool isClassicalCandidate = ClassicalKeywordRegex().IsMatch($"{effectiveTitle} {effectiveAlbum} {q.Genre} {q.RelPath}")
            || GenreCanonicalizer.NormalizeGenre(q.Genre) is "Classical" or "Opera" or "Chamber"
            || !string.IsNullOrWhiteSpace(q.Composers)
            || !string.IsNullOrWhiteSpace(inferredComposer);

        if (isClassicalCandidate || ClassicalKeywordRegex().IsMatch($"{effectiveTitle} {effectiveAlbum} {q.RelPath}"))
        {
            var splitWm = ClassicalMetadataEngine.SplitWorkAndMovement(effectiveTitle, q.WorkName, q.MovementName, q.MovementNumber);
            if (!string.IsNullOrWhiteSpace(splitWm.Work) && !string.Equals(splitWm.Work, effectiveTitle, StringComparison.OrdinalIgnoreCase))
            {
                workVotes.Add(new FieldVote(splitWm.Work, "local:classical", 0.84));
            }
            else
            {
                string? fallbackWork = InferClassicalWorkFromTitle(effectiveTitle, effectiveAlbum);
                if (!string.IsNullOrWhiteSpace(fallbackWork))
                    workVotes.Add(new FieldVote(fallbackWork, "local:classical", 0.78));
            }

            if (!string.IsNullOrWhiteSpace(splitWm.Movement))
            {
                movementVotes.Add(new FieldVote(splitWm.Movement, "local:classical", 0.84));
            }
            if (splitWm.MovementNumber is int mn and > 0)
            {
                movementNumberVotes.Add(new FieldVote(
                    mn.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "local:classical",
                    0.90));
            }
        }

        // Helper to record provider hits into vote buckets
        void RecordHit(ProviderTrackHit hit)
        {
            if (!string.IsNullOrWhiteSpace(hit.Artist))
                artistVotes.Add(new FieldVote(hit.Artist, hit.Source, hit.BaseConfidence, !hit.IsCompilationOrRemaster));
            if (!string.IsNullOrWhiteSpace(hit.AlbumArtist))
                albumArtistVotes.Add(new FieldVote(hit.AlbumArtist, hit.Source, hit.BaseConfidence, !hit.IsCompilationOrRemaster));
            if (!string.IsNullOrWhiteSpace(hit.Album))
                albumVotes.Add(new FieldVote(hit.Album, hit.Source, hit.IsCompilationOrRemaster ? hit.BaseConfidence - 0.12 : hit.BaseConfidence, !hit.IsCompilationOrRemaster));
            if (hit.Year is >= 1900 and <= 2100)
                yearVotes.Add(new FieldVote(hit.Year.Value.ToString(), hit.Source, hit.IsCompilationOrRemaster ? hit.BaseConfidence - 0.12 : hit.BaseConfidence, !hit.IsCompilationOrRemaster));
            if (!string.IsNullOrWhiteSpace(hit.Genre))
                genreVotes.Add(new FieldVote(hit.Genre, hit.Source, hit.BaseConfidence));
            if (!string.IsNullOrWhiteSpace(hit.Publisher))
                publisherVotes.Add(new FieldVote(hit.Publisher, hit.Source, hit.BaseConfidence));
            if (!string.IsNullOrWhiteSpace(hit.Composers))
                composerVotes.Add(new FieldVote(hit.Composers, hit.Source, hit.BaseConfidence));
            if (!string.IsNullOrWhiteSpace(hit.Conductors))
                conductorVotes.Add(new FieldVote(hit.Conductors, hit.Source, hit.BaseConfidence));
            if (!string.IsNullOrWhiteSpace(hit.WorkName))
                workVotes.Add(new FieldVote(hit.WorkName, hit.Source, hit.BaseConfidence));
            if (!string.IsNullOrWhiteSpace(hit.MovementName))
                movementVotes.Add(new FieldVote(hit.MovementName, hit.Source, hit.BaseConfidence));
            if (hit.DiscNumber is > 0)
                discVotes.Add(new FieldVote(hit.DiscNumber.Value.ToString(), hit.Source, hit.BaseConfidence));
            if (hit.TrackNumber is > 0)
                trackVotes.Add(new FieldVote(hit.TrackNumber.Value.ToString(), hit.Source, hit.BaseConfidence));
            if (!string.IsNullOrWhiteSpace(hit.CoverUrl) && string.IsNullOrWhiteSpace(bestCoverUrl))
                bestCoverUrl = hit.CoverUrl;
            if (hit.Bpm is >= 40.0 and <= 240.0 && !onlineBpm.HasValue)
                onlineBpm = hit.Bpm;
            if (hit.Tags is { Count: > 0 })
                onlineTags.AddRange(hit.Tags);
            if (hit.AlbumBundle is not null && bestAlbumBundle is null)
                bestAlbumBundle = hit.AlbumBundle;
            if (!string.IsNullOrWhiteSpace(hit.AlbumId) && string.IsNullOrWhiteSpace(bestItunesCollectionId)
                && string.Equals(hit.Source, "itunes", StringComparison.OrdinalIgnoreCase))
            {
                bestItunesCollectionId = hit.AlbumId;
                bestItunesStorefront = hit.Storefront;
            }
        }

        // Check whether online lookup is still needed after L0
        bool needBasicOnline = NeedOnlineLookup(
            effectiveArtist: !string.IsNullOrWhiteSpace(q.Artists) ? q.Artists : (artistVotes.FirstOrDefault(v => v.Weight >= 0.86)?.Value ?? ""),
            effectiveAlbum: !string.IsNullOrWhiteSpace(q.Album) ? q.Album : (albumVotes.FirstOrDefault(v => v.Weight >= 0.88)?.Value ?? ""),
            effectiveYear: q.Year is > 1000 ? q.Year : (yearVotes.Any(v => v.Weight >= 0.88) ? effectiveYear : null),
            genre: !string.IsNullOrWhiteSpace(q.Genre) ? q.Genre : (genreVotes.FirstOrDefault(v => v.Weight >= 0.88)?.Value ?? ""),
            publisher: !string.IsNullOrWhiteSpace(q.Publisher) ? q.Publisher : (publisherVotes.FirstOrDefault(v => v.Weight >= 0.88)?.Value ?? ""),
            coverArtPath: q.CoverArtPath);

        bool missingClassicalCore = isClassicalCandidate
            && ((string.IsNullOrWhiteSpace(q.Composers) && composerVotes.Count == 0)
                || (string.IsNullOrWhiteSpace(q.WorkName) && workVotes.Count == 0));
        bool needClassicalOnlyOnline = !needBasicOnline && missingClassicalCore;

        // Only enforce strict artist hard-veto when artist comes from an authoritative tag/CUE/sibling source,
        // not from a weak folder-name guess (e.g. composer folder "Bach/Unknown/01 - Violin Concerto.flac").
        string strictExpectedArtist = !string.IsNullOrWhiteSpace(q.Artists)
            ? PrimaryToken(q.Artists)
            : (cueMatch is { Track.Performer: { Length: > 0 } cuePerf }
                ? PrimaryToken(cuePerf)
                : (!string.IsNullOrWhiteSpace(siblingConsensus?.AlbumArtist)
                    ? PrimaryToken(siblingConsensus.AlbumArtist)
                    : ""));

        if (needBasicOnline || needClassicalOnlyOnline)
        {
            if (allowSingleProbeFallback
                && (string.IsNullOrWhiteSpace(effectiveIsrc) || string.IsNullOrWhiteSpace(effectiveRecordingMbid))
                && !string.IsNullOrWhiteSpace(q.FullPath)
                && LongPathHelper.FileExists(q.FullPath))
            {
                try
                {
                    var probed = TonewiseCoreClient.ProbeTrack(LongPathHelper.ToExtendedIfLong(q.FullPath));
                    if (string.IsNullOrWhiteSpace(effectiveIsrc) && !string.IsNullOrWhiteSpace(probed.Isrc))
                        effectiveIsrc = probed.Isrc;
                    if (string.IsNullOrWhiteSpace(effectiveRecordingMbid) && !string.IsNullOrWhiteSpace(probed.MusicBrainzRecordingId))
                        effectiveRecordingMbid = probed.MusicBrainzRecordingId;
                }
                catch
                {
                    // Ignore probe failures on non-audio/synthetic files.
                }
            }

            string primaryArtist = PrimaryToken(effectiveArtist);

            if (needClassicalOnlyOnline)
            {
                if (!string.IsNullOrWhiteSpace(effectiveTitle) || !string.IsNullOrWhiteSpace(effectiveRecordingMbid) || !string.IsNullOrWhiteSpace(effectiveIsrc))
                {
                    var mbOnlyHit = await QueryMusicBrainzRecordingAsync(
                        primaryArtist,
                        strictExpectedArtist,
                        effectiveTitle,
                        effectiveAlbum,
                        q.DurationMs,
                        effectiveIsrc,
                        effectiveRecordingMbid,
                        fetchDeepRelations: true,
                        ct: ct).ConfigureAwait(false);
                    if (mbOnlyHit is not null)
                    {
                        RecordHit(mbOnlyHit);
                    }
                }
            }
            else
            {
                // -----------------------------------------------------------------
                // TIER L1a: Optional AcoustID (only when API key provided & local file exists)
                // -----------------------------------------------------------------
                if (!string.IsNullOrWhiteSpace(acoustIdApiKey)
                    && !string.IsNullOrWhiteSpace(q.FullPath)
                    && File.Exists(q.FullPath))
                {
                    var acoustCands = await ReleaseDisambiguatorService.LookupAcoustIdCandidatesAsync(
                        q.FullPath, acoustIdApiKey, _http, fpcalcExePath: null, ct: ct).ConfigureAwait(false);
                    var disamb = ReleaseDisambiguatorService.SelectCanonicalStudioRelease(acoustCands, q.DurationMs);
                    if (disamb is not null && !disamb.RequiresManualReview)
                    {
                        var sel = disamb.SelectedRelease;
                        RecordHit(new ProviderTrackHit(
                            Source: "acoustid",
                            MatchScore: 9.0,
                            BaseConfidence: disamb.Confidence,
                            Artist: sel.ArtistCredit,
                            Album: sel.AlbumTitle,
                            Year: sel.OriginalYear,
                            Publisher: sel.Publisher,
                            IsCompilationOrRemaster: false));
                    }
                }

                // -----------------------------------------------------------------
                // TIER L2 Phase A: Concurrent iTunes + Deezer + NetEase
                // (If primaryArtist is empty, resolve iTunes first so Deezer/NetEase benefit.)
                // -----------------------------------------------------------------
                string itunesTerm = string.IsNullOrWhiteSpace(primaryArtist)
                    ? effectiveTitle
                    : $"{primaryArtist} {effectiveTitle}".Trim();

                ProviderTrackHit? itunesHit = null;
                if (string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(itunesTerm))
                {
                    itunesHit = await QueryItunesTrackAsync(itunesTerm, strictExpectedArtist, effectiveTitle, effectiveAlbum, q.DurationMs, ct).ConfigureAwait(false);
                    if (itunesHit is not null)
                    {
                        RecordHit(itunesHit);
                        if (!string.IsNullOrWhiteSpace(itunesHit.Artist))
                            primaryArtist = PrimaryToken(itunesHit.Artist);
                    }
                }

                bool isCjkQuery = ContainsCjk(effectiveTitle) || ContainsCjk(primaryArtist) || ContainsCjk(effectiveAlbum);
                bool needCjkOrMissing = (string.IsNullOrWhiteSpace(q.Publisher) && publisherVotes.Count == 0)
                    || (string.IsNullOrWhiteSpace(q.Album) && albumVotes.Count == 0)
                    || (q.Year is null or <= 0 && yearVotes.Count == 0);

                var itunesTask = itunesHit is null && !string.IsNullOrWhiteSpace(itunesTerm)
                    ? QueryItunesTrackAsync(itunesTerm, strictExpectedArtist, effectiveTitle, effectiveAlbum, q.DurationMs, ct)
                    : Task.FromResult<ProviderTrackHit?>(null);
                var dzTask = QueryDeezerTrackAsync(primaryArtist, strictExpectedArtist, effectiveTitle, effectiveAlbum, q.DurationMs, effectiveIsrc, ct);
                var neTask = (isCjkQuery || needCjkOrMissing)
                    ? QueryNetEaseTrackAsync(primaryArtist, strictExpectedArtist, effectiveTitle, effectiveAlbum, q.DurationMs, ct)
                    : Task.FromResult<ProviderTrackHit?>(null);

                await Task.WhenAll(itunesTask, dzTask, neTask).ConfigureAwait(false);

                if (itunesHit is null)
                {
                    var itRes = itunesTask.Result;
                    if (itRes is not null)
                    {
                        RecordHit(itRes);
                        if (string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(itRes.Artist))
                            primaryArtist = PrimaryToken(itRes.Artist);
                    }
                }
                var dzHit = dzTask.Result;
                if (dzHit is not null)
                {
                    RecordHit(dzHit);
                    if (string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(dzHit.Artist))
                        primaryArtist = PrimaryToken(dzHit.Artist);
                }
                var neHit = neTask.Result;
                if (neHit is not null)
                {
                    RecordHit(neHit);
                    if (string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(neHit.Artist))
                        primaryArtist = PrimaryToken(neHit.Artist);
                }

                // -----------------------------------------------------------------
                // TIER L1b + L2 Phase B: Concurrent MusicBrainz + Douban + Last.fm
                // Skip Phase B early if Phase A + L0 already satisfied every missing field.
                // -----------------------------------------------------------------
                bool phaseASatisfied = AreAllMissingBasicFieldsSatisfied(
                    q,
                    isClassicalCandidate,
                    artistVotes,
                    albumVotes,
                    yearVotes,
                    genreVotes,
                    publisherVotes,
                    composerVotes,
                    conductorVotes,
                    workVotes);

                bool needMb = !phaseASatisfied && (
                    (string.IsNullOrWhiteSpace(q.Publisher) && publisherVotes.Count == 0)
                    || (string.IsNullOrWhiteSpace(q.Genre) && genreVotes.Count == 0)
                    || (q.Year is null or <= 0 && yearVotes.Count < 2)
                    || (string.IsNullOrWhiteSpace(q.Album) && albumVotes.Count < 2)
                    || (isClassicalCandidate && (string.IsNullOrWhiteSpace(q.Composers) || string.IsNullOrWhiteSpace(q.Conductors) || string.IsNullOrWhiteSpace(q.WorkName)))
                    || !string.IsNullOrWhiteSpace(effectiveRecordingMbid)
                    || !string.IsNullOrWhiteSpace(effectiveIsrc));

                bool needDouban = !phaseASatisfied && (
                    (string.IsNullOrWhiteSpace(q.Publisher) && publisherVotes.Count == 0)
                    || (string.IsNullOrWhiteSpace(q.Genre) && genreVotes.Count == 0)
                    || (q.Year is null or <= 0 && yearVotes.Count == 0)
                    || (string.IsNullOrWhiteSpace(q.Album) && albumVotes.Count == 0)
                    || (string.IsNullOrWhiteSpace(q.Artists) && artistVotes.Count == 0));

                var mbTask = (needMb && (!string.IsNullOrWhiteSpace(effectiveTitle) || !string.IsNullOrWhiteSpace(effectiveRecordingMbid) || !string.IsNullOrWhiteSpace(effectiveIsrc)))
                    ? QueryMusicBrainzRecordingAsync(
                        primaryArtist,
                        strictExpectedArtist,
                        effectiveTitle,
                        effectiveAlbum,
                        q.DurationMs,
                        effectiveIsrc,
                        effectiveRecordingMbid,
                        fetchDeepRelations: isClassicalCandidate || (string.IsNullOrWhiteSpace(q.Genre) && genreVotes.Count == 0),
                        ct: ct)
                    : Task.FromResult<ProviderTrackHit?>(null);

                string dbAlbumQuery = !string.IsNullOrWhiteSpace(effectiveAlbum)
                    ? effectiveAlbum
                    : (albumVotes.FirstOrDefault()?.Value ?? "");
                var dbTask = needDouban
                    ? QueryDoubanMusicAsync(primaryArtist, dbAlbumQuery, effectiveTitle, ct)
                    : Task.FromResult<ProviderTrackHit?>(null);

                bool runLastFm = !string.IsNullOrWhiteSpace(lastFmApiKey)
                    && !string.IsNullOrWhiteSpace(effectiveTitle)
                    && !string.IsNullOrWhiteSpace(primaryArtist);
                var lfmTask = runLastFm
                    ? QueryLastFmTrackInfoAsync(lastFmApiKey!, primaryArtist, effectiveTitle, ct)
                    : Task.FromResult<(string? Album, string? Genre, IReadOnlyList<string> Tags)>((null, null, []));

                await Task.WhenAll(mbTask, dbTask, lfmTask).ConfigureAwait(false);

                var mbHit = mbTask.Result;
                if (mbHit is not null)
                {
                    RecordHit(mbHit);
                    if (string.IsNullOrWhiteSpace(primaryArtist) && !string.IsNullOrWhiteSpace(mbHit.Artist))
                        primaryArtist = PrimaryToken(mbHit.Artist);
                }

                var dbHit = dbTask.Result;
                if (dbHit is not null)
                {
                    RecordHit(dbHit);
                }

                if (runLastFm)
                {
                    var (lfmAlbum, lfmGenre, lfmTags) = lfmTask.Result;
                    if (!string.IsNullOrWhiteSpace(lfmAlbum) || !string.IsNullOrWhiteSpace(lfmGenre) || lfmTags.Count > 0)
                    {
                        RecordHit(new ProviderTrackHit(
                            Source: "lastfm",
                            MatchScore: 5.0,
                            BaseConfidence: 0.78,
                            Album: lfmAlbum,
                            Genre: lfmGenre,
                            Tags: lfmTags));
                    }
                }
            }
        }

        // ---------------------------------------------------------------------
        // TIER L3: Cross-Source Consensus Voting (Strict Fill-Missing Only)
        // ---------------------------------------------------------------------
        var suggestions = new Dictionary<string, MetadataFieldSuggestion>(StringComparer.Ordinal);
        IReadOnlyList<string> resolvedArtists = [];

        if (string.IsNullOrWhiteSpace(q.Artists))
        {
            var artistRes = ResolveStringConsensus(artistVotes);
            if (artistRes is not null)
            {
                resolvedArtists = ArtistEntitySplitter.SplitPerformers(artistRes.Value);
                if (resolvedArtists.Count > 0)
                {
                    suggestions["artists_json"] = artistRes with { Value = JsonSerializer.Serialize(resolvedArtists) };
                }
            }
        }

        if (string.IsNullOrWhiteSpace(q.AlbumArtist))
        {
            var aaRes = ResolveStringConsensus(albumArtistVotes);
            if (aaRes is not null)
            {
                suggestions["album_artist"] = aaRes;
            }
        }

        if (string.IsNullOrWhiteSpace(q.Album))
        {
            var albRes = ResolveStringConsensus(albumVotes);
            if (albRes is not null)
            {
                suggestions["album"] = albRes;
            }
        }

        if (q.Year is null or <= 0)
        {
            var yearRes = ResolveYearConsensus(yearVotes);
            if (yearRes is not null)
            {
                suggestions["year"] = yearRes;
            }
        }

        if (string.IsNullOrWhiteSpace(q.Genre))
        {
            var normalizedGenreVotes = genreVotes
                .Select(v => v with { Value = GenreCanonicalizer.NormalizeGenre(v.Value) })
                .Where(v => !string.IsNullOrWhiteSpace(v.Value))
                .ToList();
            var genreRes = ResolveStringConsensus(normalizedGenreVotes, s => s.ToLowerInvariant());
            if (genreRes is not null)
            {
                suggestions["genre"] = genreRes;
            }
        }

        if (string.IsNullOrWhiteSpace(q.Publisher))
        {
            var pubRes = ResolveStringConsensus(publisherVotes);
            if (pubRes is not null)
            {
                suggestions["publisher"] = pubRes;
            }
        }

        if (string.IsNullOrWhiteSpace(q.Composers))
        {
            var compRes = ResolveStringConsensus(composerVotes);
            if (compRes is not null)
            {
                var splitComposers = ArtistEntitySplitter.SplitComposers(compRes.Value);
                if (splitComposers.Count > 0)
                {
                    suggestions["composers_json"] = compRes with { Value = JsonSerializer.Serialize(splitComposers) };
                }
            }
        }

        if (string.IsNullOrWhiteSpace(q.Conductors))
        {
            var condRes = ResolveStringConsensus(conductorVotes);
            if (condRes is not null)
            {
                var splitConductors = ArtistEntitySplitter.SplitPerformers(condRes.Value);
                if (splitConductors.Count > 0)
                {
                    suggestions["conductors_json"] = condRes with { Value = JsonSerializer.Serialize(splitConductors) };
                }
            }
        }

        if (string.IsNullOrWhiteSpace(q.WorkName))
        {
            var workRes = ResolveStringConsensus(workVotes);
            if (workRes is not null)
            {
                suggestions["work_name"] = workRes;
            }
        }

        if (string.IsNullOrWhiteSpace(q.MovementName))
        {
            var movRes = ResolveStringConsensus(movementVotes);
            if (movRes is not null)
            {
                suggestions["movement_name"] = movRes;
            }
        }

        if (q.MovementNumber is null or <= 0)
        {
            var mvtNumRes = ResolveStringConsensus(movementNumberVotes, s => s);
            if (mvtNumRes is not null && int.TryParse(mvtNumRes.Value, out int mnVal) && mnVal > 0)
            {
                suggestions["movement_number"] = mvtNumRes;
            }
        }

        if (q.DiscNumber <= 0)
        {
            var discRes = ResolveStringConsensus(discVotes, s => s);
            if (discRes is not null && int.TryParse(discRes.Value, out int dVal) && dVal > 0)
            {
                suggestions["disc_number"] = discRes;
            }
        }

        if (q.TrackNumber <= 0)
        {
            var trkRes = ResolveStringConsensus(trackVotes, s => s);
            if (trkRes is not null && int.TryParse(trkRes.Value, out int tVal) && tVal > 0)
            {
                suggestions["track_number"] = trkRes;
            }
        }

        // ---------------------------------------------------------------------
        // Cover Art Save (if missing, writable directory, and not handled at album batch level)
        // ---------------------------------------------------------------------
        bool savedCover = false;
        if (!skipCoverSave && string.IsNullOrWhiteSpace(q.CoverArtPath) && !string.IsNullOrWhiteSpace(q.AlbumDirectory) && Directory.Exists(q.AlbumDirectory))
        {
            if (!CoverArtWaterfallService.HasExistingFolderCover(q.AlbumDirectory))
            {
                if (!string.IsNullOrWhiteSpace(q.FullPath) && File.Exists(q.FullPath))
                {
                    var emb = _coverService.TryExtractAndSaveEmbeddedCover(q.AlbumDirectory, [q.FullPath]);
                    if (emb.Saved) savedCover = true;
                }

                string coverArtist = !string.IsNullOrWhiteSpace(q.Artists)
                    ? PrimaryToken(q.Artists)
                    : (resolvedArtists.Count > 0 ? resolvedArtists[0] : "");
                string coverAlbum = !string.IsNullOrWhiteSpace(q.Album)
                    ? q.Album
                    : (suggestions.TryGetValue("album", out var albSug) ? albSug.Value : "");

                if (!savedCover && !string.IsNullOrWhiteSpace(bestCoverUrl))
                {
                    try
                    {
                        byte[] bytes = await _http.GetByteArrayAsync(bestCoverUrl, ct).ConfigureAwait(false);
                        var outcome = _coverService.SaveFolderCoverIfMissing(q.AlbumDirectory, bytes);
                        if (outcome.Saved) savedCover = true;
                    }
                    catch { /* Fall back to CoverArtWaterfallService */ }
                }
                if (!savedCover && (!string.IsNullOrWhiteSpace(coverArtist) || !string.IsNullOrWhiteSpace(coverAlbum)))
                {
                    try
                    {
                        var res = await _coverService.FetchBestCoverAsync(coverArtist, coverAlbum, null, lastFmApiKey, ct).ConfigureAwait(false);
                        if (res.Success && res.ImageBytes is not null)
                        {
                            var outcome = _coverService.SaveFolderCoverIfMissing(q.AlbumDirectory, res.ImageBytes);
                            if (outcome.Saved) savedCover = true;
                        }
                    }
                    catch { /* Non-fatal */ }
                }
            }
        }

        var dedupTags = onlineTags
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var finalOutcome = new BasicMetadataLookupOutcome(
            TrackUid: q.TrackUid,
            Suggestions: suggestions,
            SavedCover: savedCover,
            OnlineBpm: onlineBpm,
            OnlineTags: dedupTags.Count > 0 ? dedupTags : null);

        return new DetailedInternalResolution(
            Outcome: finalOutcome,
            AlbumBundle: bestAlbumBundle,
            ItunesCollectionId: bestItunesCollectionId,
            ItunesStorefront: bestItunesStorefront,
            BestCoverUrl: bestCoverUrl);
    }

    private static bool IsGenericDirectoryPath(string dirPath)
    {
        string name = new DirectoryInfo(dirPath).Name.Trim();
        return string.IsNullOrWhiteSpace(name) || GenericAlbumDirs.Contains(name);
    }

    private static bool IsClassicalCandidateQuery(BasicMetadataQuery q) =>
        ClassicalKeywordRegex().IsMatch($"{q.Title} {q.Album} {q.Genre} {q.RelPath}")
        || GenreCanonicalizer.NormalizeGenre(q.Genre) is "Classical" or "Opera" or "Chamber"
        || !string.IsNullOrWhiteSpace(q.Composers)
        || !string.IsNullOrWhiteSpace(q.Conductors)
        || !string.IsNullOrWhiteSpace(q.WorkName);

    private static bool AreAllMissingBasicFieldsSatisfied(
        BasicMetadataQuery q,
        bool isClassicalCandidate,
        List<FieldVote> artistVotes,
        List<FieldVote> albumVotes,
        List<FieldVote> yearVotes,
        List<FieldVote> genreVotes,
        List<FieldVote> publisherVotes,
        List<FieldVote> composerVotes,
        List<FieldVote> conductorVotes,
        List<FieldVote> workVotes)
    {
        static bool HasStrong(List<FieldVote> votes) => votes.Any(v => v.Weight >= 0.80);

        if (string.IsNullOrWhiteSpace(q.Artists) && !HasStrong(artistVotes)) return false;
        if (string.IsNullOrWhiteSpace(q.Album) && !HasStrong(albumVotes)) return false;
        if (q.Year is null or <= 0 && !HasStrong(yearVotes)) return false;
        if (string.IsNullOrWhiteSpace(q.Genre) && !HasStrong(genreVotes)) return false;
        if (string.IsNullOrWhiteSpace(q.Publisher) && !HasStrong(publisherVotes)) return false;
        if (isClassicalCandidate)
        {
            if (string.IsNullOrWhiteSpace(q.Composers) && !HasStrong(composerVotes)) return false;
            if (string.IsNullOrWhiteSpace(q.Conductors) && !HasStrong(conductorVotes)) return false;
            if (string.IsNullOrWhiteSpace(q.WorkName) && !HasStrong(workVotes)) return false;
        }
        return true;
    }

    private static IReadOnlyDictionary<string, MetadataFieldSuggestion> FilterSuggestionsToCurrentlyMissing(
        BasicMetadataQuery q,
        IReadOnlyDictionary<string, MetadataFieldSuggestion> cachedSuggestions)
    {
        var filtered = new Dictionary<string, MetadataFieldSuggestion>(StringComparer.Ordinal);
        foreach (var (field, sug) in cachedSuggestions)
        {
            bool isMissing = field switch
            {
                "artists_json" => string.IsNullOrWhiteSpace(q.Artists),
                "album_artist" => string.IsNullOrWhiteSpace(q.AlbumArtist),
                "album" => string.IsNullOrWhiteSpace(q.Album),
                "year" => q.Year is null or <= 0,
                "genre" => string.IsNullOrWhiteSpace(q.Genre),
                "publisher" => string.IsNullOrWhiteSpace(q.Publisher),
                "composers_json" => string.IsNullOrWhiteSpace(q.Composers),
                "conductors_json" => string.IsNullOrWhiteSpace(q.Conductors),
                "work_name" => string.IsNullOrWhiteSpace(q.WorkName),
                "movement_name" => string.IsNullOrWhiteSpace(q.MovementName),
                "movement_number" => q.MovementNumber is null or <= 0,
                "disc_number" => q.DiscNumber <= 0,
                "track_number" => q.TrackNumber <= 0,
                _ => false,
            };
            if (isMissing)
            {
                filtered[field] = sug;
            }
        }
        return filtered;
    }

    private BasicMetadataLookupOutcome? TryBuildOutcomeFromAlbumBundle(
        BasicMetadataQuery q,
        AlbumReleaseBundle bundle,
        SiblingConsensusRecord? sib,
        bool coverSaved)
    {
        // Match track inside bundle by TrackNumber+Title or fuzzy Title+Duration
        string effTitle = CleanTrackTitle(!string.IsNullOrWhiteSpace(q.Title) ? q.Title : Path.GetFileNameWithoutExtension(q.RelPath));
        AlbumTrackEntry? matchedTrack = null;
        double bestTrackScore = -100.0;

        foreach (var tr in bundle.Tracks)
        {
            double sc = ScoreCandidateTrack(
                expectedTitle: effTitle,
                expectedArtist: q.Artists ?? "",
                expectedAlbum: bundle.Album ?? q.Album ?? "",
                expectedDurationMs: q.DurationMs,
                candidateTitle: tr.Title,
                candidateArtist: tr.Artist ?? bundle.AlbumArtist ?? "",
                candidateAlbum: bundle.Album ?? "",
                candidateDurationMs: tr.DurationMs ?? 0);
            if (q.TrackNumber > 0 && tr.TrackNumber == q.TrackNumber)
            {
                sc += 1.5;
            }
            if (sc > bestTrackScore)
            {
                bestTrackScore = sc;
                matchedTrack = tr;
            }
        }

        // If bundle tracklist did not match this file cleanly (and no track_number alignment), let fallback query resolve it
        if (matchedTrack is null || bestTrackScore < 2.0)
        {
            return null;
        }

        var suggestions = new Dictionary<string, MetadataFieldSuggestion>(StringComparer.Ordinal);
        string srcTag = bundle.Source;
        double albumConf = bundle.IsCompilationOrRemaster ? 0.78 : 0.88;

        if (string.IsNullOrWhiteSpace(q.Artists) && !string.IsNullOrWhiteSpace(matchedTrack.Artist ?? bundle.AlbumArtist))
        {
            var split = ArtistEntitySplitter.SplitPerformers((matchedTrack.Artist ?? bundle.AlbumArtist)!);
            if (split.Count > 0)
                suggestions["artists_json"] = new MetadataFieldSuggestion(JsonSerializer.Serialize(split), 0.88, srcTag);
        }
        if (string.IsNullOrWhiteSpace(q.AlbumArtist) && !string.IsNullOrWhiteSpace(bundle.AlbumArtist))
            suggestions["album_artist"] = new MetadataFieldSuggestion(bundle.AlbumArtist!, 0.88, srcTag);
        if (string.IsNullOrWhiteSpace(q.Album) && !string.IsNullOrWhiteSpace(bundle.Album ?? sib?.Album))
            suggestions["album"] = new MetadataFieldSuggestion((bundle.Album ?? sib?.Album)!, albumConf, srcTag);
        if (q.Year is null or <= 0 && (bundle.Year ?? sib?.Year) is >= 1900 and <= 2100)
            suggestions["year"] = new MetadataFieldSuggestion(((bundle.Year ?? sib?.Year)!.Value).ToString(), albumConf, srcTag);
        if (string.IsNullOrWhiteSpace(q.Genre))
        {
            string? g = GenreCanonicalizer.NormalizeGenre(bundle.Genre ?? sib?.Genre ?? "");
            if (!string.IsNullOrWhiteSpace(g))
                suggestions["genre"] = new MetadataFieldSuggestion(g, 0.86, srcTag);
        }
        if (string.IsNullOrWhiteSpace(q.Publisher) && !string.IsNullOrWhiteSpace(bundle.Publisher ?? sib?.Publisher))
            suggestions["publisher"] = new MetadataFieldSuggestion((bundle.Publisher ?? sib?.Publisher)!, 0.87, srcTag);
        if (q.DiscNumber <= 0 && matchedTrack.DiscNumber is > 0)
            suggestions["disc_number"] = new MetadataFieldSuggestion(matchedTrack.DiscNumber.Value.ToString(), 0.88, srcTag);
        if (q.TrackNumber <= 0 && matchedTrack.TrackNumber is > 0)
            suggestions["track_number"] = new MetadataFieldSuggestion(matchedTrack.TrackNumber.Value.ToString(), 0.88, srcTag);

        // If any core album-level field is still completely missing after bundle propagation, let fallback resolve
        if ((string.IsNullOrWhiteSpace(q.Publisher) && !suggestions.ContainsKey("publisher"))
            || (string.IsNullOrWhiteSpace(q.Genre) && !suggestions.ContainsKey("genre")))
        {
            return null;
        }

        return new BasicMetadataLookupOutcome(
            TrackUid: q.TrackUid,
            Suggestions: suggestions,
            SavedCover: coverSaved,
            OnlineBpm: matchedTrack.Bpm,
            OnlineTags: !string.IsNullOrWhiteSpace(bundle.Genre) ? [bundle.Genre] : null);
    }

    private static bool NeedOnlineLookup(
        string effectiveArtist,
        string effectiveAlbum,
        int? effectiveYear,
        string? genre,
        string? publisher,
        string? coverArtPath) =>
        string.IsNullOrWhiteSpace(effectiveArtist)
        || string.IsNullOrWhiteSpace(effectiveAlbum)
        || !effectiveYear.HasValue
        || string.IsNullOrWhiteSpace(genre)
        || string.IsNullOrWhiteSpace(publisher)
        || string.IsNullOrWhiteSpace(coverArtPath);

    private static (string? Artist, string? Album, int? Year, string? Title) InferFromPath(string relPath, string albumDirectory)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return (null, null, null, null);
        string[] segs = relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string fileStem = segs.Length > 0 ? Path.GetFileNameWithoutExtension(segs[^1]) : "";
        string? folder1 = segs.Length >= 2 ? segs[^2] : null;
        string? folder2 = segs.Length >= 3 ? segs[^3] : null;

        if (string.IsNullOrWhiteSpace(folder1) && !string.IsNullOrWhiteSpace(albumDirectory))
        {
            folder1 = new DirectoryInfo(albumDirectory).Name;
        }

        int? year = null;
        if (!string.IsNullOrWhiteSpace(folder1))
        {
            var ym = YearRegex().Match(folder1);
            if (ym.Success && int.TryParse(ym.Groups[1].Value, out int parsedYear))
            {
                year = parsedYear;
                folder1 = YearTrimRegex().Replace(folder1, "").Trim(' ', '-', '_');
            }
        }

        string? album = !string.IsNullOrWhiteSpace(folder1)
                        && !folder1.Contains("Unknown", StringComparison.OrdinalIgnoreCase)
                        && !folder1.Equals("Music", StringComparison.OrdinalIgnoreCase)
            ? folder1
            : null;

        string? artist = !string.IsNullOrWhiteSpace(folder2)
                         && !folder2.Contains("Various", StringComparison.OrdinalIgnoreCase)
                         && !folder2.Contains("Unknown", StringComparison.OrdinalIgnoreCase)
            ? folder2
            : null;

        string? titleFromFile = null;
        string cleanStem = TrackNumberPrefixRegex().Replace(fileStem, "").Trim();
        int dashIdx = cleanStem.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 1 && dashIdx < cleanStem.Length - 3)
        {
            artist ??= cleanStem[..dashIdx].Trim();
            titleFromFile = cleanStem[(dashIdx + 3)..].Trim();
        }
        else if (!string.IsNullOrWhiteSpace(cleanStem))
        {
            titleFromFile = cleanStem;
        }

        return (artist, album, year, titleFromFile);
    }

    private static string? InferClassicalGenreFromKeywords(string title, string album, string relPath)
    {
        string combined = $"{title} {album} {relPath}";
        if (ClassicalKeywordRegex().IsMatch(combined))
        {
            return "Classical";
        }
        return null;
    }

    private static string? InferClassicalWorkFromTitle(string title, string album)
    {
        int colon = title.IndexOf(':');
        if (colon > 2 && colon < title.Length - 2 && ClassicalKeywordRegex().IsMatch(title))
        {
            return title[..colon].Trim();
        }
        if (ClassicalKeywordRegex().IsMatch(album))
        {
            return album;
        }
        return null;
    }

    private static string? InferClassicalComposerFromPath(string artist, string title, string relPath)
    {
        if (!ClassicalKeywordRegex().IsMatch($"{title} {relPath}")) return null;
        string[] segs = relPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length >= 3 && !segs[^3].Contains("Various", StringComparison.OrdinalIgnoreCase))
        {
            string candidate = segs[^3].Trim();
            string norm = ArtistEntitySplitter.NormalizeComposerName(candidate);
            if (ClassicalMetadataEngine.ClassifyComposerEra(norm, "") is not null)
            {
                return candidate;
            }
        }
        if (!string.IsNullOrWhiteSpace(artist))
        {
            string primary = PrimaryToken(artist);
            string norm = ArtistEntitySplitter.NormalizeComposerName(primary);
            if (ClassicalMetadataEngine.ClassifyComposerEra(norm, "") is not null)
            {
                return primary;
            }
        }
        return null;
    }

    private async Task<ProviderTrackHit?> QueryItunesTrackAsync(
        string term,
        string expectedArtist,
        string expectedTitle,
        string expectedAlbum,
        int expectedDurationMs,
        CancellationToken ct)
    {
        string[] storefronts = ContainsCjk(term) ? ["cn", "jp", "us"] : ["us", "cn", "jp"];
        var primaryHit = await QueryItunesStorefrontAsync(storefronts[0], term, expectedArtist, expectedTitle, expectedAlbum, expectedDurationMs, ct).ConfigureAwait(false);
        if (primaryHit is not null)
            return primaryHit;

        var t1 = QueryItunesStorefrontAsync(storefronts[1], term, expectedArtist, expectedTitle, expectedAlbum, expectedDurationMs, ct);
        var t2 = QueryItunesStorefrontAsync(storefronts[2], term, expectedArtist, expectedTitle, expectedAlbum, expectedDurationMs, ct);
        await Task.WhenAll(t1, t2).ConfigureAwait(false);
        return t1.Result ?? t2.Result;
    }

    private async Task<ProviderTrackHit?> QueryItunesStorefrontAsync(
        string country,
        string term,
        string expectedArtist,
        string expectedTitle,
        string expectedAlbum,
        int expectedDurationMs,
        CancellationToken ct)
    {
        try
        {
            await WaitRateLimitAsync("itunes", 120, ct).ConfigureAwait(false);
            string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&entity=song&limit=10&country={country}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;

            JsonElement? best = null;
            double bestScore = -1.0;
            int? earliestStudioYear = null;

            foreach (var item in arr.EnumerateArray())
            {
                string trackName = item.TryGetProperty("trackName", out var tn) ? (tn.GetString() ?? "") : "";
                string artistName = item.TryGetProperty("artistName", out var ar) ? (ar.GetString() ?? "") : "";
                string collectionName = item.TryGetProperty("collectionName", out var col) ? (col.GetString() ?? "") : "";
                int durMs = item.TryGetProperty("trackTimeMillis", out var tm) && tm.TryGetInt32(out int d) ? d : 0;

                double score = ScoreCandidateTrack(
                    expectedTitle,
                    expectedArtist,
                    expectedAlbum,
                    expectedDurationMs,
                    trackName,
                    artistName,
                    collectionName,
                    durMs);
                if (score < 2.2) continue;

                // Track earliest non-compilation studio release year among valid matches
                int? itemYear = ParseYearPrefix(item.TryGetProperty("releaseDate", out var rdEl) ? rdEl.GetString() : null);
                bool itemIsComp = ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(collectionName, artistName)
                    || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(collectionName);
                if (itemYear.HasValue && !itemIsComp && (!earliestStudioYear.HasValue || itemYear.Value < earliestStudioYear.Value))
                {
                    earliestStudioYear = itemYear.Value;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = item.Clone();
                }
            }

            if (best is { } hit && bestScore >= 2.2)
            {
                string? artist = hit.TryGetProperty("artistName", out var ar) ? ar.GetString() : null;
                string? album = hit.TryGetProperty("collectionName", out var col) ? col.GetString() : null;
                string? albumArtist = hit.TryGetProperty("collectionArtistName", out var car) ? car.GetString() : null;
                string? genre = hit.TryGetProperty("primaryGenreName", out var gen) ? gen.GetString() : null;
                int? hitYear = ParseYearPrefix(hit.TryGetProperty("releaseDate", out var rd) ? rd.GetString() : null);
                int? year = earliestStudioYear ?? hitYear;
                int? discNo = hit.TryGetProperty("discNumber", out var dn) && dn.TryGetInt32(out int dVal) && dVal > 0 ? dVal : null;
                int? trackNo = hit.TryGetProperty("trackNumber", out var trn) && trn.TryGetInt32(out int tVal) && tVal > 0 ? tVal : null;
                string? collectionId = hit.TryGetProperty("collectionId", out var cid) ? cid.ToString() : null;

                string? art = hit.TryGetProperty("artworkUrl100", out var aw) ? aw.GetString() : null;
                string? hiResArt = string.IsNullOrWhiteSpace(art)
                    ? null
                    : art.Replace("100x100bb", "1200x1200bb", StringComparison.OrdinalIgnoreCase)
                         .Replace("60x60bb", "1200x1200bb", StringComparison.OrdinalIgnoreCase);

                bool isComp = ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(album, artist)
                    || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(album);

                return new ProviderTrackHit(
                    Source: "itunes",
                    MatchScore: bestScore,
                    BaseConfidence: bestScore >= 5.5 ? 0.85 : 0.80,
                    Artist: artist,
                    AlbumArtist: albumArtist,
                    Album: album,
                    Year: year,
                    Genre: genre,
                    DiscNumber: discNo,
                    TrackNumber: trackNo,
                    CoverUrl: hiResArt,
                    IsCompilationOrRemaster: isComp,
                    AlbumId: collectionId,
                    Storefront: country);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Try next storefront */ }
        return null;
    }

    private static string EscapeLucenePhrase(string raw) =>
        raw.Replace("\\", "\\\\").Replace("\"", "\\\"");

    private async Task<ProviderTrackHit?> QueryMusicBrainzRecordingAsync(
        string queryArtist,
        string strictExpectedArtist,
        string title,
        string expectedAlbum,
        int expectedDurationMs,
        string? isrc,
        string? recordingMbid,
        bool fetchDeepRelations,
        CancellationToken ct)
    {
        try
        {
            // Direct MBID path when recording MBID is already embedded in tags
            if (!string.IsNullOrWhiteSpace(recordingMbid))
            {
                var rels = await QueryMusicBrainzRecordingRelationsAsync(recordingMbid.Trim(), ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(rels.Composer)
                    || !string.IsNullOrWhiteSpace(rels.Conductor)
                    || !string.IsNullOrWhiteSpace(rels.Work)
                    || !string.IsNullOrWhiteSpace(rels.Genre)
                    || rels.Tags.Count > 0)
                {
                    return new ProviderTrackHit(
                        Source: "musicbrainz:mbid",
                        MatchScore: 10.0,
                        BaseConfidence: 0.92,
                        Genre: rels.Genre,
                        Composers: rels.Composer,
                        Conductors: rels.Conductor,
                        WorkName: rels.Work,
                        Tags: rels.Tags);
                }
            }

            await WaitRateLimitAsync("musicbrainz", 1100, ct);
            string query;
            if (!string.IsNullOrWhiteSpace(isrc))
            {
                query = $"isrc:\"{EscapeLucenePhrase(isrc.Trim())}\"";
            }
            else
            {
                string escapedTitle = EscapeLucenePhrase(title);
                query = string.IsNullOrWhiteSpace(queryArtist)
                    ? $"recording:\"{escapedTitle}\""
                    : $"recording:\"{escapedTitle}\" AND artist:\"{EscapeLucenePhrase(queryArtist)}\"";
            }

            string url = $"https://musicbrainz.org/ws/2/recording/?query={Uri.EscapeDataString(query)}&fmt=json&limit=6";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("recordings", out var recs) || recs.ValueKind != JsonValueKind.Array)
                return null;

            JsonElement? bestRec = null;
            double bestScore = -1.0;

            foreach (var rec in recs.EnumerateArray())
            {
                if (rec.TryGetProperty("score", out var scEl) && scEl.TryGetInt32(out int mbScore) && mbScore < 60) continue;
                string recTitle = rec.TryGetProperty("title", out var rtEl) ? (rtEl.GetString() ?? "") : "";
                int durMs = rec.TryGetProperty("length", out var len) && len.TryGetInt32(out int l) ? l : 0;

                string recArtist = "";
                if (rec.TryGetProperty("artist-credit", out var ac) && ac.ValueKind == JsonValueKind.Array)
                {
                    var names = ac.EnumerateArray()
                        .Select(a => a.TryGetProperty("name", out var n) ? n.GetString() : null)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Cast<string>()
                        .ToList();
                    if (names.Count > 0) recArtist = string.Join(" / ", names);
                }

                double sc = !string.IsNullOrWhiteSpace(isrc)
                    ? 9.5
                    : (string.IsNullOrWhiteSpace(recTitle)
                        ? 3.0 // MB search already matched by Lucene query when recording omits title field
                        : ScoreCandidateTrack(title, strictExpectedArtist, expectedAlbum, expectedDurationMs, recTitle, recArtist, "", durMs));
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestRec = rec.Clone();
                }
            }

            if (bestRec is not { } chosen || bestScore < 2.2) return null;

            string? recId = chosen.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            string? mbArtist = null;
            if (chosen.TryGetProperty("artist-credit", out var ac2) && ac2.ValueKind == JsonValueKind.Array)
            {
                var names = ac2.EnumerateArray()
                    .Select(a => a.TryGetProperty("name", out var n) ? n.GetString() : null)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Cast<string>()
                    .ToList();
                if (names.Count > 0) mbArtist = string.Join(" / ", names);
            }

            // Pick earliest official non-compilation studio release
            string? mbAlbum = null;
            int? mbYear = null;
            string? mbPublisher = null;
            bool bestRelIsStudio = false;

            if (chosen.TryGetProperty("releases", out var relsArr) && relsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var rel in relsArr.EnumerateArray())
                {
                    string? relTitle = rel.TryGetProperty("title", out var rt) ? rt.GetString() : null;
                    int? relYear = ParseYearPrefix(rel.TryGetProperty("date", out var dt) ? dt.GetString() : null);
                    string relStatus = rel.TryGetProperty("status", out var stEl) ? (stEl.GetString() ?? "") : "";
                    string primaryType = rel.TryGetProperty("release-group", out var rgEl) && rgEl.TryGetProperty("primary-type", out var ptEl)
                        ? (ptEl.GetString() ?? "")
                        : "";
                    bool hasExcludedSecondary = false;
                    if (rel.TryGetProperty("release-group", out var rgEl2)
                        && rgEl2.TryGetProperty("secondary-types", out var secArr)
                        && secArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in secArr.EnumerateArray())
                        {
                            string? sv = s.GetString();
                            if (sv is not null && (sv.Equals("Compilation", StringComparison.OrdinalIgnoreCase)
                                                   || sv.Equals("Live", StringComparison.OrdinalIgnoreCase)
                                                   || sv.Equals("Remix", StringComparison.OrdinalIgnoreCase)))
                            {
                                hasExcludedSecondary = true;
                                break;
                            }
                        }
                    }

                    string? relLabel = null;
                    if (rel.TryGetProperty("label-info", out var li) && li.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var linfo in li.EnumerateArray())
                        {
                            if (linfo.TryGetProperty("label", out var lbl) && lbl.TryGetProperty("name", out var ln))
                            {
                                relLabel = ln.GetString();
                                if (!string.IsNullOrWhiteSpace(relLabel)) break;
                            }
                        }
                    }

                    bool isStudio = !hasExcludedSecondary
                        && !ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(relTitle, mbArtist)
                        && !ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(relTitle)
                        && (string.IsNullOrWhiteSpace(relStatus) || relStatus.Equals("Official", StringComparison.OrdinalIgnoreCase))
                        && (string.IsNullOrWhiteSpace(primaryType) || primaryType.Equals("Album", StringComparison.OrdinalIgnoreCase) || primaryType.Equals("Single", StringComparison.OrdinalIgnoreCase));

                    bool replace = mbAlbum is null
                        || (isStudio && !bestRelIsStudio)
                        || (isStudio == bestRelIsStudio && relYear.HasValue && (!mbYear.HasValue || relYear.Value < mbYear.Value));

                    if (!string.IsNullOrWhiteSpace(relTitle) && replace)
                    {
                        mbAlbum = relTitle;
                        mbYear = relYear ?? mbYear;
                        mbPublisher = !string.IsNullOrWhiteSpace(relLabel) ? relLabel : mbPublisher;
                        bestRelIsStudio = isStudio;
                    }
                    else if (string.IsNullOrWhiteSpace(mbPublisher) && !string.IsNullOrWhiteSpace(relLabel))
                    {
                        mbPublisher = relLabel;
                    }
                }
            }

            var tagList = new List<string>();
            string? mbGenre = null;
            if (chosen.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tags.EnumerateArray())
                {
                    string? tn = t.TryGetProperty("name", out var nEl) ? nEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(tn))
                    {
                        mbGenre ??= tn;
                        tagList.Add(tn);
                    }
                }
            }

            string? mbComposer = null;
            string? mbConductor = null;
            string? mbWork = null;
            if (fetchDeepRelations && !string.IsNullOrWhiteSpace(recId))
            {
                var deep = await QueryMusicBrainzRecordingRelationsAsync(recId, ct).ConfigureAwait(false);
                mbComposer = deep.Composer;
                mbConductor = deep.Conductor;
                mbWork = deep.Work;
                mbGenre ??= deep.Genre;
                if (deep.Tags.Count > 0) tagList.AddRange(deep.Tags);
            }

            return new ProviderTrackHit(
                Source: !string.IsNullOrWhiteSpace(isrc) ? "musicbrainz:isrc" : "musicbrainz",
                MatchScore: bestScore,
                BaseConfidence: !string.IsNullOrWhiteSpace(isrc) ? 0.92 : (bestScore >= 6.0 ? 0.87 : (bestScore >= 4.0 ? 0.82 : 0.78)),
                Artist: mbArtist,
                Album: mbAlbum,
                Year: mbYear,
                Genre: mbGenre,
                Publisher: mbPublisher,
                Composers: mbComposer,
                Conductors: mbConductor,
                WorkName: mbWork,
                Tags: tagList.Count > 0 ? tagList.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : null,
                IsCompilationOrRemaster: !bestRelIsStudio && mbAlbum is not null);
        }
        catch (OperationCanceledException) { throw; }
        catch { /* Graceful offline/rate-limit fallback */ }
        return null;
    }

    private async Task<ProviderTrackHit?> QueryDoubanMusicAsync(
        string artist,
        string album,
        string title,
        CancellationToken ct)
    {
        string targetTerm = !string.IsNullOrWhiteSpace(album) ? album : title;
        string query = string.Join(" ", new[] { artist.Trim(), targetTerm.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (string.IsNullOrWhiteSpace(query)) return null;

        string cacheKey = $"{artist.Trim()}|{targetTerm.Trim()}";
        if (!_doubanCache.TryGetValue(cacheKey, out var subject))
        {
            await WaitRateLimitAsync("douban", 500, ct);
            subject = await DoubanMusicClient.LookupSubjectAsync(_http, query, artist, album, title, ct);
            if (_doubanCache.Count > 512) _doubanCache.Clear();
            _doubanCache[cacheKey] = subject;
        }
        if (subject is null) return null;

        bool isComp = ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(subject.Album, subject.Artist)
            || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(subject.Album);

        return new ProviderTrackHit(
            Source: "douban",
            MatchScore: 6.0,
            BaseConfidence: 0.84,
            Artist: subject.Artist,
            Album: subject.Album,
            Year: subject.Year,
            Genre: subject.Genre,
            Publisher: subject.Publisher,
            CoverUrl: subject.CoverUrl,
            IsCompilationOrRemaster: isComp);
    }

    private async Task<(string? Album, string? Genre, IReadOnlyList<string> Tags)> QueryLastFmTrackInfoAsync(
        string apiKey,
        string artist,
        string title,
        CancellationToken ct)
    {
        try
        {
            string url = $"https://ws.audioscrobbler.com/2.0/?method=track.getInfo&api_key={Uri.EscapeDataString(apiKey)}&artist={Uri.EscapeDataString(artist)}&track={Uri.EscapeDataString(title)}&format=json";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return (null, null, []);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("track", out var tr)) return (null, null, []);

            string? album = tr.TryGetProperty("album", out var al) && al.TryGetProperty("title", out var at)
                ? at.GetString()
                : null;
            var tags = new List<string>();
            if (tr.TryGetProperty("toptags", out var tt) && tt.TryGetProperty("tag", out var tarr) && tarr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tarr.EnumerateArray())
                {
                    string? name = t.TryGetProperty("name", out var n) ? n.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(name)) tags.Add(name);
                }
            }
            string? genre = tags.FirstOrDefault();
            return (album, genre, tags);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, null, []); }
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char ch in text)
        {
            if (ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3040' and <= '\u30FF') or (>= '\uAC00' and <= '\uD7AF'))
            {
                return true;
            }
        }
        return false;
    }

    private static string PrimaryToken(string artists)
    {
        if (string.IsNullOrWhiteSpace(artists)) return "";
        return ArtistEntitySplitter.SplitPerformers(artists).FirstOrDefault() ?? artists.Split(',', ';')[0].Trim();
    }

    private static string CleanTrackTitle(string raw)
    {
        string s = TrackNumberPrefixRegex().Replace(raw.Trim(), "");
        return s.Trim();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 16,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("TonewiseDesktop/1.0 (https://github.com/shawnshi/Tonewise)");
        return c;
    }

    [GeneratedRegex(@"^\s*(?:\d{1,2}-\d{2,3}\s+|\d{1,2}\.\s+|\d{1,2}\s+-\s+)")]
    private static partial Regex TrackNumberPrefixRegex();

    [GeneratedRegex(@"[\[\(]?\b((?:19|20)\d{2})\b[\]\)]?")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"[\[\(]?\b(?:19|20)\d{2}\b[\]\)]?")]
    private static partial Regex YearTrimRegex();

    [GeneratedRegex(@"\b(?:Classical|Chamber|Opera|Orchestr\w*|Symphon\w*|Concerto|Sonata|Quartet|Quintet|Prelude|Fugue|Etude|Nocturne|Requiem|Cantata|Op\.|BWV|KV|K\.|Hob\.)\b|交响|协奏|奏鸣|古典|巴洛克|室内乐|歌剧", RegexOptions.IgnoreCase)]
    private static partial Regex ClassicalKeywordRegex();
}

internal sealed record DoubanSubjectDetail(
    string? Artist,
    string? Album,
    int? Year,
    string? Genre,
    string? Publisher,
    string? CoverUrl,
    string? Intro,
    string? Era,
    string? SourceUrl
);

internal static partial class DoubanMusicClient
{
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly Uri DoubanMusicReferer = new("https://m.douban.com/music/");

    public static async Task<DoubanSubjectDetail?> LookupSubjectAsync(
        HttpClient http,
        string query,
        string? expectedArtist,
        string? expectedAlbum,
        string? expectedTitle,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        try
        {
            string searchUrl = $"https://m.douban.com/rexxar/api/v2/search/subjects?type=music&q={Uri.EscapeDataString(query.Trim())}";
            string? searchJson = await GetDoubanJsonAsync(http, searchUrl, ct);
            if (string.IsNullOrWhiteSpace(searchJson)) return null;

            string? bestId = SelectBestSubjectId(searchJson, expectedArtist, expectedAlbum, expectedTitle);
            if (string.IsNullOrWhiteSpace(bestId)) return null;

            string detailUrl = $"https://m.douban.com/rexxar/api/v2/music/{Uri.EscapeDataString(bestId)}";
            string? detailJson = await GetDoubanJsonAsync(http, detailUrl, ct);
            if (string.IsNullOrWhiteSpace(detailJson)) return null;

            return ParseDetailJson(bestId, detailJson, expectedAlbum, expectedTitle);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    public static async Task<(string? SummaryZh, string? Era, string? SourceUrl)> TryFetchBioAsync(
        HttpClient http,
        string displayName,
        CancellationToken ct)
    {
        var detail = await LookupSubjectAsync(http, displayName, expectedArtist: displayName, expectedAlbum: displayName, expectedTitle: null, ct);
        if (detail is null || string.IsNullOrWhiteSpace(detail.Intro))
        {
            return (null, null, null);
        }
        return (detail.Intro, detail.Era, detail.SourceUrl);
    }

    private static async Task<string?> GetDoubanJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = DoubanMusicReferer;
        req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string? SelectBestSubjectId(string searchJson, string? expectedArtist, string? expectedAlbum, string? expectedTitle)
    {
        using var doc = JsonDocument.Parse(searchJson);
        if (!doc.RootElement.TryGetProperty("subjects", out var subjects)
            || !subjects.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestId = null;
        int bestScore = int.MinValue;
        string primaryTarget = !string.IsNullOrWhiteSpace(expectedAlbum) ? expectedAlbum.Trim() : (expectedTitle?.Trim() ?? "");

        foreach (var item in items.EnumerateArray())
        {
            string? type = item.TryGetProperty("target_type", out var tt) ? tt.GetString() : null;
            if (!string.IsNullOrWhiteSpace(type) && !type.Equals("music", StringComparison.OrdinalIgnoreCase)) continue;

            string? id = item.TryGetProperty("target_id", out var tid) ? tid.GetString() : null;
            if (!item.TryGetProperty("target", out var target)) target = default;
            if (string.IsNullOrWhiteSpace(id) && target.ValueKind == JsonValueKind.Object && target.TryGetProperty("id", out var tid2))
            {
                id = tid2.GetString();
            }
            if (string.IsNullOrWhiteSpace(id)) continue;

            string title = target.ValueKind == JsonValueKind.Object && target.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
            string subtitle = target.ValueKind == JsonValueKind.Object && target.TryGetProperty("card_subtitle", out var sEl) ? (sEl.GetString() ?? "") : "";

            int score = 0;
            if (!string.IsNullOrWhiteSpace(primaryTarget))
            {
                if (title.Equals(primaryTarget, StringComparison.OrdinalIgnoreCase)) score += 6;
                else if (title.Contains(primaryTarget, StringComparison.OrdinalIgnoreCase) || primaryTarget.Contains(title, StringComparison.OrdinalIgnoreCase)) score += 3;
            }
            if (!string.IsNullOrWhiteSpace(expectedArtist) && subtitle.Contains(expectedArtist.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                score += 4;
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestId = id;
            }
        }

        return bestScore > 0 ? bestId : null;
    }

    private static DoubanSubjectDetail ParseDetailJson(string subjectId, string detailJson, string? expectedAlbum, string? expectedTitle)
    {
        using var doc = JsonDocument.Parse(detailJson);
        var root = doc.RootElement;

        string? subjectTitle = ReadNonEmptyString(root, "title");

        string? artist = null;
        if (root.TryGetProperty("singer", out var singerArr) && singerArr.ValueKind == JsonValueKind.Array)
        {
            var singers = singerArr.EnumerateArray()
                .Select(s => ReadNonEmptyString(s, "name"))
                .Where(n => n is not null)
                .Cast<string>()
                .ToList();
            if (singers.Count > 0) artist = string.Join(" / ", singers);
        }

        int? year = ParseYearFromArray(root, "pubdate") ?? ParseYearFromString(ReadNonEmptyString(root, "card_subtitle"));
        string? genre = ReadFirstArrayString(root, "genres");
        string? publisher = ReadFirstArrayString(root, "publisher");

        bool hasTrackMatch = false;
        if (!string.IsNullOrWhiteSpace(expectedTitle)
            && root.TryGetProperty("songs", out var songsArr)
            && songsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in songsArr.EnumerateArray())
            {
                string? songTitle = ReadNonEmptyString(s, "title");
                if (!string.IsNullOrWhiteSpace(songTitle)
                    && (songTitle.Equals(expectedTitle, StringComparison.OrdinalIgnoreCase)
                        || songTitle.Contains(expectedTitle, StringComparison.OrdinalIgnoreCase)
                        || expectedTitle.Contains(songTitle, StringComparison.OrdinalIgnoreCase)))
                {
                    hasTrackMatch = true;
                    break;
                }
            }
        }

        string? versionTag = ReadFirstArrayString(root, "version");
        bool isAlbumSubject = !string.IsNullOrWhiteSpace(expectedAlbum)
            || hasTrackMatch
            || (!string.IsNullOrWhiteSpace(versionTag) && !versionTag.Equals("单曲", StringComparison.OrdinalIgnoreCase))
            || !string.IsNullOrWhiteSpace(subjectTitle);
        string? album = isAlbumSubject ? subjectTitle : null;

        string? coverUrl = null;
        if (root.TryGetProperty("pic", out var picObj) && picObj.ValueKind == JsonValueKind.Object)
        {
            coverUrl = ReadNonEmptyString(picObj, "large") ?? ReadNonEmptyString(picObj, "normal");
        }
        coverUrl ??= ReadNonEmptyString(root, "cover_url");
        if (!string.IsNullOrWhiteSpace(coverUrl))
        {
            coverUrl = coverUrl
                .Replace("/view/subject/s/public/", "/view/subject/l/public/", StringComparison.OrdinalIgnoreCase)
                .Replace("/view/subject/m/public/", "/view/subject/l/public/", StringComparison.OrdinalIgnoreCase);
        }

        string? intro = ReadNonEmptyString(root, "intro");
        string? era = !string.IsNullOrWhiteSpace(genre) && year.HasValue
            ? $"{genre} · {year.Value}"
            : ReadNonEmptyString(root, "card_subtitle") ?? genre ?? year?.ToString();
        string? sourceUrl = ReadNonEmptyString(root, "url") ?? $"https://music.douban.com/subject/{subjectId}/";

        return new DoubanSubjectDetail(artist, album, year, genre, publisher, coverUrl, intro, era, sourceUrl);
    }

    private static string? ReadNonEmptyString(JsonElement obj, string propName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        string? s = el.GetString()?.Trim();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string? ReadFirstArrayString(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                string? s = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        return null;
    }

    private static int? ParseYearFromArray(JsonElement obj, string propName) =>
        ParseYearFromString(ReadFirstArrayString(obj, propName));

    private static int? ParseYearFromString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = YearRegex().Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, out int y) && y is >= 1900 and <= 2100 ? y : null;
    }

    [GeneratedRegex(@"\b((?:19|20)\d{2})\b")]
    private static partial Regex YearRegex();
}
