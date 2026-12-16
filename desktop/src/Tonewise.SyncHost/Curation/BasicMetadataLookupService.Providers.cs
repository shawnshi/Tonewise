using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Tonewise.SyncHost.Playlists;

namespace Tonewise.SyncHost.Curation;

public sealed record MetadataFieldSuggestion(
    string Value,
    double Confidence,
    string SourceTag
);

public sealed record BasicMetadataLookupOutcome(
    string TrackUid,
    IReadOnlyDictionary<string, MetadataFieldSuggestion> Suggestions,
    bool SavedCover,
    double? OnlineBpm = null,
    IReadOnlyList<string>? OnlineTags = null
);

public sealed partial class BasicMetadataLookupService
{
    private sealed record AlbumTrackEntry(
        string Title,
        string? Artist,
        int? TrackNumber,
        int? DiscNumber,
        int? DurationMs,
        double? Bpm
    );

    private sealed record AlbumReleaseBundle(
        string Source,
        string? Album,
        string? AlbumArtist,
        int? Year,
        string? Genre,
        string? Publisher,
        string? CoverUrl,
        IReadOnlyList<AlbumTrackEntry> Tracks,
        bool IsCompilationOrRemaster = false
    );

    private sealed record ProviderTrackHit(
        string Source,
        double MatchScore,
        double BaseConfidence,
        string? Artist = null,
        string? AlbumArtist = null,
        string? Album = null,
        int? Year = null,
        string? Genre = null,
        string? Publisher = null,
        string? Composers = null,
        string? Conductors = null,
        string? WorkName = null,
        string? MovementName = null,
        int? DiscNumber = null,
        int? TrackNumber = null,
        string? CoverUrl = null,
        double? Bpm = null,
        IReadOnlyList<string>? Tags = null,
        bool IsCompilationOrRemaster = false,
        string? AlbumId = null,
        string? Storefront = null,
        AlbumReleaseBundle? AlbumBundle = null
    );

    private sealed record DeezerAlbumInfo(
        string? Title,
        string? Artist,
        string? Label,
        int? Year,
        string? Genre,
        string? CoverUrl,
        IReadOnlyList<AlbumTrackEntry> Tracks
    );

    private sealed record NetEaseAlbumInfo(
        string? Title,
        string? Artist,
        string? Company,
        int? Year,
        string? CoverUrl,
        IReadOnlyList<AlbumTrackEntry> Tracks
    );

    private sealed record ItunesAlbumInfo(
        string? Title,
        string? Artist,
        int? Year,
        string? Genre,
        string? Copyright,
        string? CoverUrl,
        IReadOnlyList<AlbumTrackEntry> Tracks
    );

    private readonly ConcurrentDictionary<string, DeezerAlbumInfo?> _deezerAlbumCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NetEaseAlbumInfo?> _neteaseAlbumCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ItunesAlbumInfo?> _itunesAlbumCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DoubanSubjectDetail?> _doubanCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Strict candidate track scorer reusing <see cref="PlaylistTrackMatcher"/> Unicode/CJK normalization,
    /// version qualifiers (anti-karaoke/cover/tribute), artist hard veto, and duration gate.
    /// Returns a negative score (&lt;= -50) when a candidate must be hard-rejected.
    /// </summary>
    internal static double ScoreCandidateTrack(
        string expectedTitle,
        string expectedArtist,
        string expectedAlbum,
        int expectedDurationMs,
        string candidateTitle,
        string candidateArtist,
        string candidateAlbum,
        int candidateDurationMs)
    {
        if (string.IsNullOrWhiteSpace(expectedTitle) || string.IsNullOrWhiteSpace(candidateTitle))
            return -100.0;

        string preExpTitle = PlaylistTrackMatcher.PreNormalizeUnicode(expectedTitle);
        string preCandTitle = PlaylistTrackMatcher.PreNormalizeUnicode(candidateTitle);
        string preExpAlbum = PlaylistTrackMatcher.PreNormalizeUnicode(expectedAlbum);
        string preCandAlbum = PlaylistTrackMatcher.PreNormalizeUnicode(candidateAlbum);

        // 1. Version qualifier guard (reject Karaoke / Cover / Instrumental / Acapella / Demo / SpeedMod when unexpected)
        var expQual = PlaylistTrackMatcher.ExtractVersionQualifiersFromPreNorm(preExpTitle);
        var candQual = PlaylistTrackMatcher.ExtractVersionQualifiersFromPreNorm(preCandTitle);
        var unexpectedHard = (candQual & PlaylistTrackMatcher.HardBlockQualifierMask) & ~expQual;
        if (unexpectedHard != 0)
        {
            return -100.0;
        }

        // Reject explicit karaoke/tribute/8-bit artists unless requested
        if (IsNoiseTributeArtist(candidateArtist) && !IsNoiseTributeArtist(expectedArtist))
        {
            return -100.0;
        }

        // 2. Title compatibility
        string normExpTitle = StripParentheticalVersion(NormalizeScoringText(preExpTitle));
        string normCandTitle = StripParentheticalVersion(NormalizeScoringText(preCandTitle));
        string compactExp = normExpTitle.Replace(" ", "");
        string compactCand = normCandTitle.Replace(" ", "");

        double titleScore;
        if (normExpTitle.Length > 0 && string.Equals(normExpTitle, normCandTitle, StringComparison.Ordinal))
        {
            titleScore = 4.0;
        }
        else if (compactExp.Length >= 2 && string.Equals(compactExp, compactCand, StringComparison.Ordinal))
        {
            titleScore = 3.5;
        }
        else if (compactExp.Length >= 3 && compactCand.Length >= 3
                 && (compactCand.Contains(compactExp, StringComparison.Ordinal)
                     || compactExp.Contains(compactCand, StringComparison.Ordinal)))
        {
            double lenRatio = Math.Min(compactExp.Length, compactCand.Length) / (double)Math.Max(compactExp.Length, compactCand.Length);
            titleScore = lenRatio >= 0.45 ? 2.2 : 1.3;
        }
        else
        {
            double jaccard = TokenJaccard(normExpTitle, normCandTitle);
            if (jaccard < 0.50) return -100.0;
            titleScore = 1.0 + jaccard * 2.0;
        }

        // 3. Artist hard veto when expected artist is known
        double artistScore = 0.0;
        if (!string.IsNullOrWhiteSpace(expectedArtist))
        {
            if (string.IsNullOrWhiteSpace(candidateArtist))
            {
                artistScore = -1.5;
            }
            else
            {
                var expTokens = PlaylistTrackMatcher.ExtractArtistTokens(expectedArtist);
                var candTokens = PlaylistTrackMatcher.ExtractArtistTokens(candidateArtist);
                bool tokenHit = expTokens.Count > 0 && candTokens.Count > 0 && expTokens.Overlaps(candTokens);

                string flatExp = NormalizeScoringText(PlaylistTrackMatcher.PreNormalizeUnicode(expectedArtist)).Replace(" ", "");
                string flatCand = NormalizeScoringText(PlaylistTrackMatcher.PreNormalizeUnicode(candidateArtist)).Replace(" ", "");
                bool flatHit = flatExp.Length >= 2 && flatCand.Length >= 2
                    && (flatCand.Contains(flatExp, StringComparison.Ordinal) || flatExp.Contains(flatCand, StringComparison.Ordinal));

                if (!tokenHit && !flatHit)
                {
                    return -100.0; // Hard artist veto: prevents homonym/cover pollution
                }

                artistScore = (flatExp == flatCand || (expTokens.Count > 0 && expTokens.SetEquals(candTokens))) ? 3.5 : 2.6;
            }
        }

        // 4. Duration gate
        double durationScore = 0.0;
        if (expectedDurationMs > 0 && candidateDurationMs > 0)
        {
            int diffMs = Math.Abs(candidateDurationMs - expectedDurationMs);
            if (diffMs <= 3_000) durationScore = 2.2;
            else if (diffMs <= 8_000) durationScore = 1.2;
            else if (diffMs <= 15_000) durationScore = 0.2;
            else if (diffMs <= 22_000) durationScore = -0.8;
            else if (diffMs <= 35_000 && titleScore >= 3.5) durationScore = -1.2;
            else return -100.0; // Hard duration veto
        }

        // 5. Album alignment & compilation/remaster/live penalties
        double albumScore = 0.0;
        if (!string.IsNullOrWhiteSpace(expectedAlbum) && !string.IsNullOrWhiteSpace(candidateAlbum))
        {
            string normExpAlb = NormalizeScoringText(preExpAlbum).Replace(" ", "");
            string normCandAlb = NormalizeScoringText(preCandAlbum).Replace(" ", "");
            if (normExpAlb.Length >= 2 && normCandAlb.Length >= 2)
            {
                if (normExpAlb == normCandAlb) albumScore += 1.8;
                else if (normCandAlb.Contains(normExpAlb, StringComparison.Ordinal) || normExpAlb.Contains(normCandAlb, StringComparison.Ordinal))
                    albumScore += 1.0;
            }
        }

        bool expLive = (expQual & PlaylistTrackMatcher.VersionQualifiers.Live) != 0;
        bool candLive = (candQual & PlaylistTrackMatcher.VersionQualifiers.Live) != 0;
        if (candLive && !expLive) albumScore -= 2.2;

        if (ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(candidateAlbum, candidateArtist))
        {
            albumScore -= 2.2;
        }
        if (ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(candidateAlbum)
            || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(candidateTitle))
        {
            albumScore -= 0.6;
        }

        return titleScore + artistScore + durationScore + albumScore;
    }

    private static bool IsNoiseTributeArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return false;
        return artist.Contains("Karaoke", StringComparison.OrdinalIgnoreCase)
               || artist.Contains("Tribute", StringComparison.OrdinalIgnoreCase)
               || artist.Contains("Lullaby", StringComparison.OrdinalIgnoreCase)
               || artist.Contains("8-Bit", StringComparison.OrdinalIgnoreCase)
               || artist.Contains("Piano Cover", StringComparison.OrdinalIgnoreCase)
               || artist.Contains("伴奏", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeScoringText(string preNormalized)
    {
        if (string.IsNullOrWhiteSpace(preNormalized)) return "";
        var sb = new System.Text.StringBuilder(preNormalized.Length);
        bool prevSpace = true;
        foreach (char ch in preNormalized)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevSpace = false;
            }
            else if (!prevSpace)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private static string StripParentheticalVersion(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        int idx = s.IndexOf("remaster", StringComparison.Ordinal);
        if (idx > 2) return s[..idx].Trim();
        return s;
    }

    private static double TokenJaccard(string a, string b)
    {
        var setA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        var setB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        if (setA.Count == 0 || setB.Count == 0) return 0.0;
        int inter = setA.Count(setB.Contains);
        int union = setA.Count + setB.Count - inter;
        return union > 0 ? inter / (double)union : 0.0;
    }

    // -------------------------------------------------------------------------
    // L2 Provider: Deezer Public API (Keyless: ISRC, BPM, Label/Publisher, Year, Disc/Track, HD Cover)
    // -------------------------------------------------------------------------
    private async Task<ProviderTrackHit?> QueryDeezerTrackAsync(
        string queryArtist,
        string strictExpectedArtist,
        string title,
        string album,
        int expectedDurationMs,
        string? isrc,
        CancellationToken ct)
    {
        try
        {
            JsonElement? chosenTrack = null;
            double bestScore = -1.0;

            // 1) Direct ISRC lookup (deterministic, highest accuracy)
            if (!string.IsNullOrWhiteSpace(isrc))
            {
                await WaitRateLimitAsync("deezer", 90, ct).ConfigureAwait(false);
                string isrcUrl = $"https://api.deezer.com/track/isrc:{Uri.EscapeDataString(isrc.Trim())}";
                using var resp = await _http.GetAsync(isrcUrl, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object
                        && !doc.RootElement.TryGetProperty("error", out _)
                        && doc.RootElement.TryGetProperty("id", out _))
                    {
                        chosenTrack = doc.RootElement.Clone();
                        bestScore = 10.0;
                    }
                }
            }

            // 2) Structured search fallback
            if (chosenTrack is null && !string.IsNullOrWhiteSpace(title))
            {
                await WaitRateLimitAsync("deezer", 90, ct).ConfigureAwait(false);
                string query = string.IsNullOrWhiteSpace(queryArtist)
                    ? $"track:\"{title.Replace("\"", "")}\""
                    : $"artist:\"{queryArtist.Replace("\"", "")}\" track:\"{title.Replace("\"", "")}\"";
                string searchUrl = $"https://api.deezer.com/search?q={Uri.EscapeDataString(query)}&limit=8";
                using var resp = await _http.GetAsync(searchUrl, ct);
                if (resp.IsSuccessStatusCode)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                    if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            string candTitle = item.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
                            string candArtist = item.TryGetProperty("artist", out var aObj) && aObj.TryGetProperty("name", out var an)
                                ? (an.GetString() ?? "")
                                : "";
                            string candAlbum = item.TryGetProperty("album", out var alObj) && alObj.TryGetProperty("title", out var alt)
                                ? (alt.GetString() ?? "")
                                : "";
                            int candDurMs = item.TryGetProperty("duration", out var dEl) && dEl.TryGetInt32(out int dSec) ? dSec * 1000 : 0;

                            double sc = ScoreCandidateTrack(title, strictExpectedArtist, album, expectedDurationMs, candTitle, candArtist, candAlbum, candDurMs);
                            if (sc > bestScore)
                            {
                                bestScore = sc;
                                chosenTrack = item.Clone();
                            }
                        }
                    }
                }
            }

            if (chosenTrack is not { } hit || bestScore < 2.2) return null;

            string? dzArtist = hit.TryGetProperty("artist", out var arObj) && arObj.TryGetProperty("name", out var arName)
                ? arName.GetString()
                : null;
            string? dzAlbum = hit.TryGetProperty("album", out var albObj) && albObj.TryGetProperty("title", out var albTitle)
                ? albTitle.GetString()
                : null;
            string? dzCover = hit.TryGetProperty("album", out var albObj2)
                ? (albObj2.TryGetProperty("cover_xl", out var cxl) ? cxl.GetString()
                   : albObj2.TryGetProperty("cover_big", out var cbig) ? cbig.GetString() : null)
                : null;
            string? albumId = hit.TryGetProperty("album", out var albObj3) && albObj3.TryGetProperty("id", out var aidEl)
                ? aidEl.ToString()
                : null;

            int? dzYear = ParseYearPrefix(hit.TryGetProperty("release_date", out var rdEl) ? rdEl.GetString() : null);
            int? dzDisc = hit.TryGetProperty("disk_number", out var dnEl) && dnEl.TryGetInt32(out int dn) && dn > 0 ? dn : null;
            int? dzTrack = hit.TryGetProperty("track_position", out var tpEl) && tpEl.TryGetInt32(out int tp) && tp > 0 ? tp : null;
            double? dzBpm = hit.TryGetProperty("bpm", out var bpmEl) && bpmEl.TryGetDouble(out double bv) && bv is >= 40.0 and <= 240.0 ? bv : null;

            // Fetch album detail (cached per albumId) for Label/Publisher, Release Date, Genre, HD cover
            DeezerAlbumInfo? albumInfo = null;
            if (!string.IsNullOrWhiteSpace(albumId))
            {
                albumInfo = await GetDeezerAlbumCachedAsync(albumId, ct);
            }

            string? dzPublisher = albumInfo?.Label;
            string? dzGenre = albumInfo?.Genre;
            dzYear ??= albumInfo?.Year;
            dzCover ??= albumInfo?.CoverUrl;
            string? dzAlbumArtist = albumInfo?.Artist;

            bool isCompOrRemaster = ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(dzAlbum, dzArtist)
                || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(dzAlbum);

            var tags = new List<string>();
            if (!string.IsNullOrWhiteSpace(dzGenre)) tags.Add(dzGenre);

            double baseConf = bestScore >= 9.0 ? 0.93 : (bestScore >= 6.0 ? 0.86 : 0.81);
            AlbumReleaseBundle? bundle = albumInfo is { Tracks.Count: > 0 }
                ? new AlbumReleaseBundle(
                    Source: "deezer:album",
                    Album: albumInfo.Title ?? dzAlbum,
                    AlbumArtist: dzAlbumArtist ?? dzArtist,
                    Year: dzYear,
                    Genre: dzGenre,
                    Publisher: dzPublisher,
                    CoverUrl: dzCover,
                    Tracks: albumInfo.Tracks,
                    IsCompilationOrRemaster: isCompOrRemaster)
                : null;

            return new ProviderTrackHit(
                Source: bestScore >= 9.0 ? "deezer:isrc" : "deezer:search",
                MatchScore: bestScore,
                BaseConfidence: baseConf,
                Artist: dzArtist,
                AlbumArtist: dzAlbumArtist,
                Album: dzAlbum,
                Year: dzYear,
                Genre: dzGenre,
                Publisher: dzPublisher,
                DiscNumber: dzDisc,
                TrackNumber: dzTrack,
                CoverUrl: dzCover,
                Bpm: dzBpm,
                Tags: tags.Count > 0 ? tags : null,
                IsCompilationOrRemaster: isCompOrRemaster,
                AlbumId: albumId,
                AlbumBundle: bundle);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<DeezerAlbumInfo?> GetDeezerAlbumCachedAsync(string albumId, CancellationToken ct)
    {
        if (_deezerAlbumCache.TryGetValue(albumId, out var cached)) return cached;
        try
        {
            await WaitRateLimitAsync("deezer", 90, ct).ConfigureAwait(false);
            string url = $"https://api.deezer.com/album/{Uri.EscapeDataString(albumId)}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (_deezerAlbumCache.Count >= 512) _deezerAlbumCache.Clear();
                _deezerAlbumCache[albumId] = null;
                return null;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out _))
            {
                if (_deezerAlbumCache.Count >= 512) _deezerAlbumCache.Clear();
                _deezerAlbumCache[albumId] = null;
                return null;
            }

            string? title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
            string? artist = root.TryGetProperty("artist", out var aObj) && aObj.TryGetProperty("name", out var an) ? an.GetString() : null;
            string? label = root.TryGetProperty("label", out var lEl) ? lEl.GetString() : null;
            int? year = ParseYearPrefix(root.TryGetProperty("release_date", out var rdEl) ? rdEl.GetString() : null);
            string? cover = root.TryGetProperty("cover_xl", out var cxl) ? cxl.GetString()
                : (root.TryGetProperty("cover_big", out var cb) ? cb.GetString() : null);
            string? genre = null;
            if (root.TryGetProperty("genres", out var gObj)
                && gObj.TryGetProperty("data", out var gArr)
                && gArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in gArr.EnumerateArray())
                {
                    if (g.TryGetProperty("name", out var gn) && !string.IsNullOrWhiteSpace(gn.GetString()))
                    {
                        genre = gn.GetString();
                        break;
                    }
                }
            }

            var tracks = new List<AlbumTrackEntry>();
            if (root.TryGetProperty("tracks", out var tObj)
                && tObj.TryGetProperty("data", out var tArr)
                && tArr.ValueKind == JsonValueKind.Array)
            {
                int fallbackIdx = 1;
                foreach (var tr in tArr.EnumerateArray())
                {
                    string? trTitle = tr.TryGetProperty("title", out var tt) ? tt.GetString() : null;
                    if (string.IsNullOrWhiteSpace(trTitle)) continue;
                    string? trArtist = tr.TryGetProperty("artist", out var ta) && ta.TryGetProperty("name", out var tan)
                        ? tan.GetString()
                        : artist;
                    int? trNo = tr.TryGetProperty("track_position", out var tp) && tp.TryGetInt32(out int tpn) && tpn > 0
                        ? tpn
                        : fallbackIdx;
                    int? dNo = tr.TryGetProperty("disk_number", out var dn) && dn.TryGetInt32(out int dnn) && dnn > 0 ? dnn : null;
                    int? durMs = tr.TryGetProperty("duration", out var dEl) && dEl.TryGetInt32(out int ds) && ds > 0 ? ds * 1000 : null;
                    double? bpm = tr.TryGetProperty("bpm", out var bpmEl) && bpmEl.TryGetDouble(out double bv) && bv is >= 40.0 and <= 240.0 ? bv : null;
                    tracks.Add(new AlbumTrackEntry(trTitle.Trim(), trArtist, trNo, dNo, durMs, bpm));
                    fallbackIdx++;
                }
            }

            var info = new DeezerAlbumInfo(title, artist, label, year, genre, cover, tracks);
            if (_deezerAlbumCache.Count > 512) _deezerAlbumCache.Clear();
            _deezerAlbumCache[albumId] = info;
            return info;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // L2 Provider: NetEase Cloud Music Public API (CJK Publisher/Company, Year, Album, TrackNo)
    // -------------------------------------------------------------------------
    private async Task<ProviderTrackHit?> QueryNetEaseTrackAsync(
        string queryArtist,
        string strictExpectedArtist,
        string title,
        string album,
        int expectedDurationMs,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        try
        {
            await WaitRateLimitAsync("netease", 120, ct).ConfigureAwait(false);
            string term = string.IsNullOrWhiteSpace(queryArtist) ? title : $"{queryArtist} {title}";
            string url = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(term.Trim())}&type=1&limit=8";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://music.163.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("result", out var res)
                || !res.TryGetProperty("songs", out var songs)
                || songs.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            JsonElement? best = null;
            double bestScore = -1.0;
            foreach (var song in songs.EnumerateArray())
            {
                string candTitle = song.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                int candDurMs = song.TryGetProperty("duration", out var dEl) && dEl.TryGetInt32(out int dm) ? dm : 0;
                string candArtist = "";
                if (song.TryGetProperty("artists", out var arArr) && arArr.ValueKind == JsonValueKind.Array)
                {
                    var names = arArr.EnumerateArray()
                        .Select(a => a.TryGetProperty("name", out var an) ? an.GetString() : null)
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Cast<string>()
                        .ToList();
                    candArtist = string.Join(" / ", names);
                }
                string candAlbum = song.TryGetProperty("album", out var alObj) && alObj.TryGetProperty("name", out var aln)
                    ? (aln.GetString() ?? "")
                    : "";

                double sc = ScoreCandidateTrack(title, strictExpectedArtist, album, expectedDurationMs, candTitle, candArtist, candAlbum, candDurMs);
                if (sc > bestScore)
                {
                    bestScore = sc;
                    best = song.Clone();
                }
            }

            if (best is not { } hit || bestScore < 2.4) return null;

            string? neArtist = null;
            if (hit.TryGetProperty("artists", out var arArr2) && arArr2.ValueKind == JsonValueKind.Array)
            {
                var names = arArr2.EnumerateArray()
                    .Select(a => a.TryGetProperty("name", out var an) ? an.GetString() : null)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Cast<string>()
                    .ToList();
                if (names.Count > 0) neArtist = string.Join(" / ", names);
            }

            string? neAlbum = null;
            int? neYear = null;
            string? albumId = null;
            if (hit.TryGetProperty("album", out var albObj2) && albObj2.ValueKind == JsonValueKind.Object)
            {
                neAlbum = albObj2.TryGetProperty("name", out var an) ? an.GetString() : null;
                if (albObj2.TryGetProperty("id", out var aid)) albumId = aid.ToString();
                if (albObj2.TryGetProperty("publishTime", out var pt) && pt.TryGetInt64(out long ms) && ms > 0)
                {
                    neYear = EpochMsToYear(ms);
                }
            }

            int? neTrackNo = hit.TryGetProperty("no", out var noEl) && noEl.TryGetInt32(out int tno) && tno > 0 ? tno : null;

            NetEaseAlbumInfo? albumInfo = null;
            if (!string.IsNullOrWhiteSpace(albumId))
            {
                albumInfo = await GetNetEaseAlbumCachedAsync(albumId, ct);
            }

            string? nePublisher = albumInfo?.Company;
            neYear ??= albumInfo?.Year;
            string? neAlbumArtist = albumInfo?.Artist;
            string? neCover = albumInfo?.CoverUrl;

            bool isCompOrRemaster = ReleaseDisambiguatorService.IsCompilationOrTributeAlbum(neAlbum, neArtist)
                || ReleaseDisambiguatorService.IsRemasterAnnotatedTitle(neAlbum);

            AlbumReleaseBundle? bundle = albumInfo is { Tracks.Count: > 0 }
                ? new AlbumReleaseBundle(
                    Source: "netease:album",
                    Album: albumInfo.Title ?? neAlbum,
                    AlbumArtist: neAlbumArtist ?? neArtist,
                    Year: neYear,
                    Genre: null,
                    Publisher: nePublisher,
                    CoverUrl: neCover,
                    Tracks: albumInfo.Tracks,
                    IsCompilationOrRemaster: isCompOrRemaster)
                : null;

            return new ProviderTrackHit(
                Source: "netease",
                MatchScore: bestScore,
                BaseConfidence: bestScore >= 6.0 ? 0.85 : 0.80,
                Artist: neArtist,
                AlbumArtist: neAlbumArtist,
                Album: neAlbum,
                Year: neYear,
                Publisher: nePublisher,
                TrackNumber: neTrackNo,
                CoverUrl: neCover,
                IsCompilationOrRemaster: isCompOrRemaster,
                AlbumId: albumId,
                AlbumBundle: bundle);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<NetEaseAlbumInfo?> GetNetEaseAlbumCachedAsync(string albumId, CancellationToken ct)
    {
        if (_neteaseAlbumCache.TryGetValue(albumId, out var cached)) return cached;
        try
        {
            await WaitRateLimitAsync("netease", 120, ct).ConfigureAwait(false);
            string url = $"https://music.163.com/api/album/{Uri.EscapeDataString(albumId)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://music.163.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (_neteaseAlbumCache.Count >= 512) _neteaseAlbumCache.Clear();
                _neteaseAlbumCache[albumId] = null;
                return null;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("album", out var alb) || alb.ValueKind != JsonValueKind.Object)
            {
                if (_neteaseAlbumCache.Count >= 512) _neteaseAlbumCache.Clear();
                _neteaseAlbumCache[albumId] = null;
                return null;
            }

            string? title = alb.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            string? artist = alb.TryGetProperty("artist", out var aObj) && aObj.TryGetProperty("name", out var an) ? an.GetString() : null;
            string? company = alb.TryGetProperty("company", out var cEl) ? cEl.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(company)) company = null;
            int? year = alb.TryGetProperty("publishTime", out var pt) && pt.TryGetInt64(out long ms) && ms > 0
                ? EpochMsToYear(ms)
                : null;
            string? cover = alb.TryGetProperty("picUrl", out var pic) ? pic.GetString() : null;

            var tracks = new List<AlbumTrackEntry>();
            if (alb.TryGetProperty("songs", out var songsArr) && songsArr.ValueKind == JsonValueKind.Array)
            {
                int fallbackNo = 1;
                foreach (var s in songsArr.EnumerateArray())
                {
                    string? st = s.TryGetProperty("name", out var sn) ? sn.GetString() : null;
                    if (string.IsNullOrWhiteSpace(st)) continue;
                    string? sa = artist;
                    if (s.TryGetProperty("artists", out var sar) && sar.ValueKind == JsonValueKind.Array)
                    {
                        var names = sar.EnumerateArray()
                            .Select(a => a.TryGetProperty("name", out var an2) ? an2.GetString() : null)
                            .Where(x => !string.IsNullOrWhiteSpace(x))
                            .Cast<string>()
                            .ToList();
                        if (names.Count > 0) sa = string.Join(" / ", names);
                    }
                    int? trNo = s.TryGetProperty("no", out var noEl) && noEl.TryGetInt32(out int tno) && tno > 0 ? tno : fallbackNo;
                    int? durMs = s.TryGetProperty("duration", out var dEl) && dEl.TryGetInt32(out int dm) && dm > 0 ? dm : null;
                    tracks.Add(new AlbumTrackEntry(st.Trim(), sa, trNo, null, durMs, null));
                    fallbackNo++;
                }
            }

            var info = new NetEaseAlbumInfo(title, artist, company, year, cover, tracks);
            if (_neteaseAlbumCache.Count > 512) _neteaseAlbumCache.Clear();
            _neteaseAlbumCache[albumId] = info;
            return info;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private async Task<ItunesAlbumInfo?> GetItunesAlbumCachedAsync(string collectionId, string country, CancellationToken ct)
    {
        string key = $"{country}:{collectionId}";
        if (_itunesAlbumCache.TryGetValue(key, out var cached)) return cached;
        try
        {
            await WaitRateLimitAsync("itunes", 120, ct).ConfigureAwait(false);
            string url = $"https://itunes.apple.com/lookup?id={Uri.EscapeDataString(collectionId)}&entity=song&country={Uri.EscapeDataString(country)}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (_itunesAlbumCache.Count >= 512) _itunesAlbumCache.Clear();
                _itunesAlbumCache[key] = null;
                return null;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                if (_itunesAlbumCache.Count >= 512) _itunesAlbumCache.Clear();
                _itunesAlbumCache[key] = null;
                return null;
            }

            string? colTitle = null;
            string? colArtist = null;
            int? colYear = null;
            string? colGenre = null;
            string? colCopyright = null;
            string? colCover = null;
            var tracks = new List<AlbumTrackEntry>();

            foreach (var item in arr.EnumerateArray())
            {
                string? wrapper = item.TryGetProperty("wrapperType", out var wt) ? wt.GetString() : null;
                if (string.Equals(wrapper, "collection", StringComparison.OrdinalIgnoreCase))
                {
                    colTitle ??= item.TryGetProperty("collectionName", out var cn) ? cn.GetString() : null;
                    colArtist ??= item.TryGetProperty("artistName", out var an) ? an.GetString() : null;
                    colYear ??= ParseYearPrefix(item.TryGetProperty("releaseDate", out var rd) ? rd.GetString() : null);
                    colGenre ??= item.TryGetProperty("primaryGenreName", out var pg) ? pg.GetString() : null;
                    colCopyright ??= item.TryGetProperty("copyright", out var cp) ? cp.GetString() : null;
                    string? art = item.TryGetProperty("artworkUrl100", out var aw) ? aw.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(art))
                    {
                        colCover ??= art.Replace("100x100bb", "1200x1200bb", StringComparison.OrdinalIgnoreCase)
                                        .Replace("60x60bb", "1200x1200bb", StringComparison.OrdinalIgnoreCase);
                    }
                    continue;
                }

                string? trTitle = item.TryGetProperty("trackName", out var tn) ? tn.GetString() : null;
                if (string.IsNullOrWhiteSpace(trTitle)) continue;

                colTitle ??= item.TryGetProperty("collectionName", out var cn2) ? cn2.GetString() : null;
                colArtist ??= item.TryGetProperty("collectionArtistName", out var can) ? can.GetString()
                    : (item.TryGetProperty("artistName", out var an2) ? an2.GetString() : null);
                colYear ??= ParseYearPrefix(item.TryGetProperty("releaseDate", out var rd2) ? rd2.GetString() : null);
                colGenre ??= item.TryGetProperty("primaryGenreName", out var pg2) ? pg2.GetString() : null;

                string? trArtist = item.TryGetProperty("artistName", out var ar) ? ar.GetString() : colArtist;
                int? trNo = item.TryGetProperty("trackNumber", out var trn) && trn.TryGetInt32(out int tVal) && tVal > 0 ? tVal : null;
                int? dNo = item.TryGetProperty("discNumber", out var dn) && dn.TryGetInt32(out int dVal) && dVal > 0 ? dVal : null;
                int? durMs = item.TryGetProperty("trackTimeMillis", out var tm) && tm.TryGetInt32(out int dMs) && dMs > 0 ? dMs : null;

                tracks.Add(new AlbumTrackEntry(trTitle.Trim(), trArtist, trNo, dNo, durMs, null));
            }

            if (tracks.Count == 0 && string.IsNullOrWhiteSpace(colTitle))
            {
                if (_itunesAlbumCache.Count >= 512) _itunesAlbumCache.Clear();
                _itunesAlbumCache[key] = null;
                return null;
            }

            var info = new ItunesAlbumInfo(colTitle, colArtist, colYear, colGenre, colCopyright, colCover, tracks);
            if (_itunesAlbumCache.Count > 512) _itunesAlbumCache.Clear();
            _itunesAlbumCache[key] = info;
            return info;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    // -------------------------------------------------------------------------
    // L1 Provider: MusicBrainz Deep Relations (Composer, Conductor, Work, Tags, Genres)
    // -------------------------------------------------------------------------
    private async Task<(string? Composer, string? Conductor, string? Work, string? Genre, IReadOnlyList<string> Tags)>
        QueryMusicBrainzRecordingRelationsAsync(string recordingMbid, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(recordingMbid)) return (null, null, null, null, []);
        try
        {
            await WaitRateLimitAsync("musicbrainz", 1100, ct);
            string url = $"https://musicbrainz.org/ws/2/recording/{Uri.EscapeDataString(recordingMbid)}?inc=artist-rels+work-rels+work-level-rels+tags+genres&fmt=json";
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return (null, null, null, null, []);

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var composers = new List<string>();
            var conductors = new List<string>();
            string? workTitle = null;

            if (root.TryGetProperty("relations", out var rels) && rels.ValueKind == JsonValueKind.Array)
            {
                foreach (var rel in rels.EnumerateArray())
                {
                    string relType = rel.TryGetProperty("type", out var tEl) ? (tEl.GetString() ?? "") : "";
                    if (relType.Equals("conductor", StringComparison.OrdinalIgnoreCase)
                        && rel.TryGetProperty("artist", out var cArt)
                        && cArt.TryGetProperty("name", out var cn)
                        && !string.IsNullOrWhiteSpace(cn.GetString()))
                    {
                        conductors.Add(cn.GetString()!.Trim());
                    }
                    else if (relType.Equals("composer", StringComparison.OrdinalIgnoreCase)
                             && rel.TryGetProperty("artist", out var compArt)
                             && compArt.TryGetProperty("name", out var compn)
                             && !string.IsNullOrWhiteSpace(compn.GetString()))
                    {
                        composers.Add(compn.GetString()!.Trim());
                    }
                    else if (relType.Equals("performance", StringComparison.OrdinalIgnoreCase)
                             && rel.TryGetProperty("work", out var workObj)
                             && workObj.ValueKind == JsonValueKind.Object)
                    {
                        if (workTitle is null && workObj.TryGetProperty("title", out var wt) && !string.IsNullOrWhiteSpace(wt.GetString()))
                        {
                            workTitle = wt.GetString()!.Trim();
                        }
                        if (workObj.TryGetProperty("relations", out var wrels) && wrels.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var wrel in wrels.EnumerateArray())
                            {
                                string wType = wrel.TryGetProperty("type", out var wtEl) ? (wtEl.GetString() ?? "") : "";
                                if (wType.Equals("composer", StringComparison.OrdinalIgnoreCase)
                                    && wrel.TryGetProperty("artist", out var wArt)
                                    && wArt.TryGetProperty("name", out var wn)
                                    && !string.IsNullOrWhiteSpace(wn.GetString()))
                                {
                                    composers.Add(wn.GetString()!.Trim());
                                }
                            }
                        }
                    }
                }
            }

            var tags = new List<string>();
            string? genre = null;
            if (root.TryGetProperty("genres", out var genresEl) && genresEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresEl.EnumerateArray())
                {
                    string? gn = g.TryGetProperty("name", out var gName) ? gName.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(gn))
                    {
                        genre ??= gn;
                        tags.Add(gn);
                    }
                }
            }
            if (root.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    string? tn = t.TryGetProperty("name", out var tName) ? tName.GetString()?.Trim() : null;
                    if (!string.IsNullOrWhiteSpace(tn))
                    {
                        genre ??= tn;
                        tags.Add(tn);
                    }
                }
            }

            string? composerStr = composers.Count > 0 ? string.Join(" / ", composers.Distinct(StringComparer.OrdinalIgnoreCase)) : null;
            string? conductorStr = conductors.Count > 0 ? string.Join(" / ", conductors.Distinct(StringComparer.OrdinalIgnoreCase)) : null;
            return (composerStr, conductorStr, workTitle, genre, tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
        catch (OperationCanceledException) { throw; }
        catch { return (null, null, null, null, []); }
    }

    // -------------------------------------------------------------------------
    // L3 Consensus Voting Helpers
    // -------------------------------------------------------------------------
    private sealed record FieldVote(string Value, string Source, double Weight, bool IsOriginalRelease = true);

    private static MetadataFieldSuggestion? ResolveStringConsensus(
        List<FieldVote> votes,
        Func<string, string>? normalizer = null)
    {
        if (votes.Count == 0) return null;

        var grouped = new Dictionary<string, (string BestDisplay, double TotalWeight, double MaxWeight, List<string> Sources)>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in votes)
        {
            string val = v.Value.Trim();
            if (string.IsNullOrWhiteSpace(val)) continue;
            string key = normalizer is not null ? normalizer(val) : NormalizeScoringText(PlaylistTrackMatcher.PreNormalizeUnicode(val));
            if (string.IsNullOrWhiteSpace(key)) key = val.ToLowerInvariant();

            if (grouped.TryGetValue(key, out var cur))
            {
                var sources = cur.Sources;
                if (!sources.Contains(v.Source, StringComparer.OrdinalIgnoreCase))
                    sources.Add(v.Source);
                string bestDisplay = v.Weight > cur.MaxWeight ? val : cur.BestDisplay;
                grouped[key] = (bestDisplay, cur.TotalWeight + v.Weight, Math.Max(cur.MaxWeight, v.Weight), sources);
            }
            else
            {
                grouped[key] = (val, v.Weight, v.Weight, [v.Source]);
            }
        }

        if (grouped.Count == 0) return null;

        var winner = grouped.Values
            .OrderByDescending(g => g.Sources.Count >= 2 ? 1 : 0)
            .ThenByDescending(g => g.TotalWeight)
            .ThenByDescending(g => g.MaxWeight)
            .First();

        double conf = winner.Sources.Count >= 2
            ? Math.Clamp(winner.MaxWeight + 0.08 + Math.Min(0.04, (winner.Sources.Count - 2) * 0.02), 0.88, 0.97)
            : Math.Clamp(winner.MaxWeight, 0.58, 0.95);

        string sourceTag = winner.Sources.Count == 1
            ? winner.Sources[0]
            : $"consensus:{string.Join("+", winner.Sources.Take(3))}";

        return new MetadataFieldSuggestion(winner.BestDisplay, Math.Round(conf, 3), sourceTag);
    }

    private static MetadataFieldSuggestion? ResolveYearConsensus(List<FieldVote> votes)
    {
        var parsed = new List<(int Year, string Source, double Weight, bool IsOriginal)>();
        int maxYear = DateTime.UtcNow.Year + 1;
        foreach (var v in votes)
        {
            if (int.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) && y >= 1900 && y <= maxYear)
            {
                parsed.Add((y, v.Source, v.Weight, v.IsOriginalRelease));
            }
        }
        if (parsed.Count == 0) return null;

        // Prefer non-compilation/non-remaster studio years first
        var pool = parsed.Any(p => p.IsOriginal) ? parsed.Where(p => p.IsOriginal).ToList() : parsed;

        // Check earliest year cluster (within +/- 1 year)
        int earliest = pool.Min(p => p.Year);
        var earliestCluster = pool.Where(p => Math.Abs(p.Year - earliest) <= 1).ToList();
        var distinctSources = earliestCluster.Select(p => p.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        double maxWeight = earliestCluster.Max(p => p.Weight);

        double conf = distinctSources.Count >= 2
            ? Math.Clamp(maxWeight + 0.08, 0.90, 0.97)
            : Math.Clamp(maxWeight, 0.65, 0.95);

        string sourceTag = distinctSources.Count == 1
            ? distinctSources[0]
            : $"consensus:{string.Join("+", distinctSources.Take(3))}";

        return new MetadataFieldSuggestion(
            earliest.ToString(CultureInfo.InvariantCulture),
            Math.Round(conf, 3),
            sourceTag);
    }

    private static int? ParseYearPrefix(string? dateStr)
    {
        if (string.IsNullOrWhiteSpace(dateStr) || dateStr.Length < 4) return null;
        if (int.TryParse(dateStr.AsSpan(0, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)
            && y >= 1900 && y <= 2100)
        {
            return y;
        }
        return null;
    }

    private static int? EpochMsToYear(long epochMs)
    {
        try
        {
            int y = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime.Year;
            return y is >= 1900 and <= 2100 ? y : null;
        }
        catch
        {
            return null;
        }
    }
}
