using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Curation;

public sealed record CueTrackMetadata(
    int TrackNumber,
    string? FileName,
    string? Title,
    string? Performer,
    string? Songwriter,
    string? Isrc
);

public sealed record CueSheetMetadata(
    string? AlbumTitle,
    string? AlbumPerformer,
    string? AlbumSongwriter,
    string? Genre,
    int? Year,
    int? DiscNumber,
    string? Catalog,
    IReadOnlyList<CueTrackMetadata> Tracks
);

public sealed record SiblingConsensusRecord(
    string? Album,
    string? AlbumArtist,
    int? Year,
    string? Genre,
    string? Publisher,
    string? Composers,
    string? Conductors
);

/// <summary>
/// L0 zero-network local metadata &amp; lyrics resolver:
/// 1) Parses EAC/XLD multi-encoding (.cue) sheets (UTF-8 / UTF-16 / GB18030) for authoritative album/track credits;
/// 2) Detects sidecar (.lrc) lyrics to establish ground-truth vocal vs instrumental status;
/// 3) Computes intra-directory Album Sibling Consensus to fill missing album-level fields with zero network latency.
/// </summary>
public static partial class CueSheetAndSiblingResolver
{
    static CueSheetAndSiblingResolver()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly HashSet<string> GenericFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "music", "downloads", "download", "audio", "songs", "tracks", "unknown", "unknown album", "various", "temp", "tmp"
    };

    private readonly record struct CachedCueEntry(string Signature, IReadOnlyList<CueSheetMetadata> Sheets);
    private static readonly ConcurrentDictionary<string, CachedCueEntry> DirCueCache = new(StringComparer.OrdinalIgnoreCase);

    public static void ClearCache() => DirCueCache.Clear();

    public static string? DetectSidecarLrcHint(string? audioFullPath)
    {
        if (string.IsNullOrWhiteSpace(audioFullPath)) return null;
        try
        {
            string lrcPath = Path.ChangeExtension(audioFullPath, ".lrc");
            if (!File.Exists(lrcPath)) return null;
            string raw = ReadTextAutoEncoding(lrcPath, maxBytes: 128 * 1024);
            return ClassifyLyricsContent(raw);
        }
        catch
        {
            return null;
        }
    }

    public static string? ClassifyLyricsContent(string? rawLyrics)
    {
        if (string.IsNullOrWhiteSpace(rawLyrics)) return null;

        var sb = new StringBuilder(rawLyrics.Length);
        foreach (string rawLine in rawLyrics.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            ReadOnlySpan<char> rest = rawLine.AsSpan().Trim();
            bool skipLine = false;
            while (rest.Length > 2 && rest[0] == '[')
            {
                int close = rest.IndexOf(']');
                if (close <= 0) break;
                ReadOnlySpan<char> tag = rest[1..close].Trim();
                if (tag.StartsWith("ti:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("ar:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("al:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("by:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("offset:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("re:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("ve:", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("length:", StringComparison.OrdinalIgnoreCase))
                {
                    skipLine = true;
                    break;
                }

                bool isTimestamp = true;
                for (int i = 0; i < tag.Length; i++)
                {
                    char c = tag[i];
                    if (!char.IsAsciiDigit(c) && c is not (':' or '.' or '-'))
                    {
                        isTimestamp = false;
                        break;
                    }
                }
                if (isTimestamp)
                {
                    rest = rest[(close + 1)..].TrimStart();
                }
                else
                {
                    break;
                }
            }

            if (!skipLine && rest.Length > 0)
            {
                sb.Append(rest).Append(' ');
            }
        }

        string body = sb.ToString().Trim();
        if (body.Length == 0) return null;

        int nonWs = 0;
        foreach (char c in body)
        {
            if (!char.IsWhiteSpace(c)) nonWs++;
        }

        if (nonWs <= 72 && InstrumentalLyricsRegex().IsMatch(body))
        {
            return "instrumental";
        }
        if (nonWs >= 24)
        {
            return "vocal";
        }
        return null;
    }

    public static (CueSheetMetadata Sheet, CueTrackMetadata? Track)? ResolveFromDirectoryCue(
        string? albumDirectory,
        string? audioFullPath,
        int trackNumberHint,
        string? titleHint)
    {
        if (string.IsNullOrWhiteSpace(albumDirectory) || !Directory.Exists(albumDirectory))
            return null;

        IReadOnlyList<CueSheetMetadata> sheets = LoadDirectoryCueSheets(albumDirectory);
        if (sheets.Count == 0) return null;

        string fileName = !string.IsNullOrWhiteSpace(audioFullPath) ? Path.GetFileName(audioFullPath) : "";
        string fileStem = !string.IsNullOrWhiteSpace(fileName) ? Path.GetFileNameWithoutExtension(fileName) : "";

        int effectiveTrackNo = trackNumberHint;
        if (effectiveTrackNo <= 0 && !string.IsNullOrWhiteSpace(fileStem))
        {
            var m = LeadingTrackNumberRegex().Match(fileStem);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int parsedNo) && parsedNo > 0)
            {
                effectiveTrackNo = parsedNo;
            }
        }

        // 1. Exact FILE match (split-track CUE where each TRACK references its own FLAC/WAV)
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            foreach (var sheet in sheets)
            {
                var fileMatches = sheet.Tracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.FileName)
                                && (string.Equals(Path.GetFileName(t.FileName), fileName, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(Path.GetFileNameWithoutExtension(t.FileName), fileStem, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (fileMatches.Count == 1)
                {
                    return (sheet, fileMatches[0]);
                }
                if (fileMatches.Count > 1 && effectiveTrackNo > 0)
                {
                    var exactTrk = fileMatches.FirstOrDefault(t => t.TrackNumber == effectiveTrackNo);
                    if (exactTrk is not null) return (sheet, exactTrk);
                }
            }
        }

        // 2. TrackNumber match on single-image CUE split into individual track files
        if (effectiveTrackNo > 0)
        {
            foreach (var sheet in sheets)
            {
                var trk = sheet.Tracks.FirstOrDefault(t => t.TrackNumber == effectiveTrackNo);
                if (trk is not null)
                {
                    if (string.IsNullOrWhiteSpace(titleHint)
                        || IsGenericUntitled(titleHint, fileStem)
                        || TitlesLooselyConsistent(titleHint, trk.Title))
                    {
                        return (sheet, trk);
                    }
                }
            }
        }

        // 3. Title match fallback within single CUE sheet
        if (!string.IsNullOrWhiteSpace(titleHint))
        {
            foreach (var sheet in sheets)
            {
                var trk = sheet.Tracks.FirstOrDefault(t =>
                    !string.IsNullOrWhiteSpace(t.Title)
                    && string.Equals(t.Title.Trim(), titleHint.Trim(), StringComparison.OrdinalIgnoreCase));
                if (trk is not null)
                {
                    return (sheet, trk);
                }
            }
        }

        return null;
    }

    public static CueSheetMetadata ParseCueText(string cueText)
    {
        string? albumTitle = null;
        string? albumPerformer = null;
        string? albumSongwriter = null;
        string? genre = null;
        int? year = null;
        int? discNo = null;
        string? catalog = null;
        string? currentFile = null;

        int currentTrackNo = 0;
        bool inNonAudioTrack = false;
        string? trkTitle = null;
        string? trkPerformer = null;
        string? trkSongwriter = null;
        string? trkIsrc = null;
        string? trkFile = null;
        var tracks = new List<CueTrackMetadata>();

        void FlushCurrentTrack()
        {
            if (currentTrackNo > 0)
            {
                tracks.Add(new CueTrackMetadata(
                    TrackNumber: currentTrackNo,
                    FileName: trkFile,
                    Title: NullIfEmpty(trkTitle),
                    Performer: NullIfEmpty(trkPerformer),
                    Songwriter: NullIfEmpty(trkSongwriter),
                    Isrc: NullIfEmpty(trkIsrc)));
            }
            currentTrackNo = 0;
            inNonAudioTrack = false;
            trkTitle = null;
            trkPerformer = null;
            trkSongwriter = null;
            trkIsrc = null;
            trkFile = null;
        }

        foreach (string rawLine in cueText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("FILE ", StringComparison.OrdinalIgnoreCase))
            {
                string? nextFile = ExtractQuotedOrRest(line[5..]);
                if (currentTrackNo > 0 && tracks.Count == 0 && trkFile is null)
                {
                    trkFile = nextFile;
                }
                else if (currentTrackNo > 0)
                {
                    // Trailing FILE declaration belongs to the NEXT track (EAC non-compliant gap/split format).
                    currentFile = nextFile;
                }
                else
                {
                    currentFile = nextFile;
                }
                continue;
            }

            var trackMatch = CueTrackHeaderRegex().Match(line);
            if (trackMatch.Success)
            {
                FlushCurrentTrack();
                string kind = trackMatch.Groups[2].Value;
                if (kind.Equals("AUDIO", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(trackMatch.Groups[1].Value, out int tn)
                    && tn > 0)
                {
                    currentTrackNo = tn;
                    trkFile = currentFile;
                }
                else
                {
                    inNonAudioTrack = true;
                }
                continue;
            }

            if (inNonAudioTrack) continue;

            if (line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase))
            {
                string rem = line[4..].Trim();
                if (rem.StartsWith("GENRE ", StringComparison.OrdinalIgnoreCase))
                {
                    genre ??= Unquote(rem[6..]);
                }
                else if (rem.StartsWith("DATE ", StringComparison.OrdinalIgnoreCase))
                {
                    var ym = FourDigitYearRegex().Match(rem[5..]);
                    if (ym.Success && int.TryParse(ym.Groups[1].Value, out int y) && y is >= 1800 and <= 2100)
                    {
                        year ??= y;
                    }
                }
                else if (rem.StartsWith("DISCNUMBER ", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(Unquote(rem[11..]), out int dn) && dn > 0)
                    {
                        discNo ??= dn;
                    }
                }
                else if (rem.StartsWith("COMPOSER ", StringComparison.OrdinalIgnoreCase))
                {
                    string comp = Unquote(rem[9..]);
                    if (currentTrackNo > 0) trkSongwriter ??= comp;
                    else albumSongwriter ??= comp;
                }
                continue;
            }

            if (line.StartsWith("CATALOG ", StringComparison.OrdinalIgnoreCase))
            {
                catalog ??= Unquote(line[8..]);
            }
            else if (line.StartsWith("TITLE ", StringComparison.OrdinalIgnoreCase))
            {
                string val = Unquote(line[6..]);
                if (currentTrackNo > 0) trkTitle = val;
                else albumTitle = val;
            }
            else if (line.StartsWith("PERFORMER ", StringComparison.OrdinalIgnoreCase))
            {
                string val = Unquote(line[10..]);
                if (currentTrackNo > 0) trkPerformer = val;
                else albumPerformer = val;
            }
            else if (line.StartsWith("SONGWRITER ", StringComparison.OrdinalIgnoreCase))
            {
                string val = Unquote(line[11..]);
                if (currentTrackNo > 0) trkSongwriter = val;
                else albumSongwriter = val;
            }
            else if (line.StartsWith("ISRC ", StringComparison.OrdinalIgnoreCase) && currentTrackNo > 0)
            {
                trkIsrc = Unquote(line[5..]);
            }
        }

        FlushCurrentTrack();
        return new CueSheetMetadata(
            AlbumTitle: NullIfEmpty(albumTitle),
            AlbumPerformer: NullIfEmpty(albumPerformer),
            AlbumSongwriter: NullIfEmpty(albumSongwriter),
            Genre: NullIfEmpty(genre),
            Year: year,
            DiscNumber: discNo,
            Catalog: NullIfEmpty(catalog),
            Tracks: tracks);
    }

    public static Dictionary<string, SiblingConsensusRecord> BuildAlbumSiblingConsensus(
        IEnumerable<BasicMetadataQuery> libraryTracks,
        string? musicRoot = null)
    {
        var result = new Dictionary<string, SiblingConsensusRecord>(StringComparer.OrdinalIgnoreCase);
        string? normRoot = string.IsNullOrWhiteSpace(musicRoot)
            ? null
            : Path.GetFullPath(musicRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        foreach (var grp in libraryTracks
                     .Where(t => !string.IsNullOrWhiteSpace(t.AlbumDirectory))
                     .GroupBy(t => t.AlbumDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparer.OrdinalIgnoreCase))
        {
            string dir = grp.Key;
            if (normRoot is not null && string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            string folderName = Path.GetFileName(dir);
            if (GenericFolderNames.Contains(folderName)) continue;

            var items = grp.ToList();
            if (items.Count < 2) continue;

            string? album = PickConsensusString(items.Select(x => x.Album), items.Count, minAgreementCount: 2, minAgreementRatio: 0.50);
            string? genre = PickConsensusString(items.Select(x => GenreCanonicalizer.NormalizeGenre(x.Genre)), items.Count, minAgreementCount: 2, minAgreementRatio: 0.50);
            string? publisher = PickConsensusString(items.Select(x => x.Publisher), items.Count, minAgreementCount: 2, minAgreementRatio: 0.45);
            int? year = PickConsensusInt(items.Select(x => x.Year), items.Count, minAgreementCount: 2, minAgreementRatio: 0.50);
            string? albumArtist = PickConsensusString(items.Select(x => PrimaryArtistOrWhole(x.Artists)), items.Count, minAgreementCount: 2, minAgreementRatio: 0.65);
            string? composers = PickConsensusString(items.Select(x => x.Composers), items.Count, minAgreementCount: 2, minAgreementRatio: 0.70);
            string? conductors = PickConsensusString(items.Select(x => x.Conductors), items.Count, minAgreementCount: 2, minAgreementRatio: 0.65);

            if (album is not null || albumArtist is not null || year.HasValue || genre is not null || publisher is not null || composers is not null || conductors is not null)
            {
                result[dir] = new SiblingConsensusRecord(album, albumArtist, year, genre, publisher, composers, conductors);
            }
        }

        return result;
    }

    private static IReadOnlyList<CueSheetMetadata> LoadDirectoryCueSheets(string albumDirectory)
    {
        try
        {
            string[] cueFiles = Directory.GetFiles(albumDirectory, "*.cue", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            string sig = cueFiles.Length == 0
                ? "empty"
                : string.Join("|", cueFiles.Select(p =>
                {
                    var fi = new FileInfo(p);
                    return $"{fi.Name}:{fi.LastWriteTimeUtc.Ticks}:{fi.Length}";
                }));
            if (DirCueCache.TryGetValue(albumDirectory, out var cached) && string.Equals(cached.Signature, sig, StringComparison.Ordinal))
            {
                return cached.Sheets;
            }

            if (cueFiles.Length == 0)
            {
                if (DirCueCache.Count >= 512) DirCueCache.Clear();
                DirCueCache[albumDirectory] = new CachedCueEntry(sig, []);
                return [];
            }

            var parsed = new List<CueSheetMetadata>(cueFiles.Length);
            foreach (string cuePath in cueFiles)
            {
                string content = ReadTextAutoEncoding(cuePath, maxBytes: 256 * 1024);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    parsed.Add(ParseCueText(content));
                }
            }
            if (DirCueCache.Count > 512) DirCueCache.Clear();
            DirCueCache[albumDirectory] = new CachedCueEntry(sig, parsed);
            return parsed;
        }
        catch
        {
            return [];
        }
    }

    internal static string ReadTextAutoEncoding(string path, int maxBytes = 256 * 1024)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            int len = (int)Math.Min(fs.Length, maxBytes);
            bytes = new byte[len];
            int read = 0;
            while (read < len)
            {
                int n = fs.Read(bytes, read, len - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < len) Array.Resize(ref bytes, read);
        }

        if (bytes.Length == 0) return "";
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            return strictUtf8.GetString(bytes);
        }
        catch
        {
            try
            {
                return Encoding.GetEncoding(54936).GetString(bytes); // GB18030 superset of GBK/GB2312
            }
            catch
            {
                return Encoding.UTF8.GetString(bytes);
            }
        }
    }

    private static string? PickConsensusString(IEnumerable<string?> values, int totalTracks, int minAgreementCount, double minAgreementRatio)
    {
        var counts = new Dictionary<string, (string Display, int Count)>(StringComparer.OrdinalIgnoreCase);
        int nonEmptyTotal = 0;
        foreach (string? raw in values)
        {
            string? clean = NullIfEmpty(raw);
            if (clean is null || clean.Equals("unknown", StringComparison.OrdinalIgnoreCase)) continue;
            nonEmptyTotal++;
            if (counts.TryGetValue(clean, out var cur))
                counts[clean] = (cur.Display, cur.Count + 1);
            else
                counts[clean] = (clean, 1);
        }
        if (counts.Count == 0) return null;
        var ordered = counts.Values.OrderByDescending(x => x.Count).Take(2).ToList();
        var best = ordered[0];
        if (ordered.Count >= 2 && ordered[0].Count == ordered[1].Count) return null;
        if (best.Count < minAgreementCount) return null;
        if (best.Count / (double)Math.Max(1, nonEmptyTotal) < 0.75
            || best.Count / (double)totalTracks < minAgreementRatio)
        {
            return null;
        }
        return best.Display;
    }

    private static int? PickConsensusInt(IEnumerable<int?> values, int totalTracks, int minAgreementCount, double minAgreementRatio)
    {
        var counts = new Dictionary<int, int>();
        int nonEmptyTotal = 0;
        foreach (int? v in values)
        {
            if (v is not (> 1700 and <= 2100)) continue;
            nonEmptyTotal++;
            counts[v.Value] = counts.TryGetValue(v.Value, out int c) ? c + 1 : 1;
        }
        if (counts.Count == 0) return null;
        var ordered = counts.OrderByDescending(kv => kv.Value).Take(2).ToList();
        var best = ordered[0];
        if (ordered.Count >= 2 && ordered[0].Value == ordered[1].Value) return null;
        if (best.Value < minAgreementCount) return null;
        if (best.Value / (double)Math.Max(1, nonEmptyTotal) < 0.75
            || best.Value / (double)totalTracks < minAgreementRatio)
        {
            return null;
        }
        return best.Key;
    }

    private static string? PrimaryArtistOrWhole(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool IsGenericUntitled(string title, string fileStem)
    {
        string t = title.Trim();
        if (string.Equals(t, fileStem, StringComparison.OrdinalIgnoreCase)) return true;
        return GenericTrackNameRegex().IsMatch(t);
    }

    private static bool TitlesLooselyConsistent(string a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return true;
        string na = Playlists.PlaylistTrackMatcher.PreNormalizeUnicode(a);
        string nb = Playlists.PlaylistTrackMatcher.PreNormalizeUnicode(b);
        if (na.Length == 0 || nb.Length == 0) return true;
        return na.Contains(nb, StringComparison.Ordinal) || nb.Contains(na, StringComparison.Ordinal);
    }

    private static string? ExtractQuotedOrRest(string s)
    {
        string trimmed = s.Trim();
        int firstQuote = trimmed.IndexOf('"');
        if (firstQuote >= 0)
        {
            int secondQuote = trimmed.IndexOf('"', firstQuote + 1);
            if (secondQuote > firstQuote)
            {
                return NullIfEmpty(trimmed[(firstQuote + 1)..secondQuote]);
            }
        }
        int space = trimmed.LastIndexOf(' ');
        return NullIfEmpty(space > 0 ? trimmed[..space] : trimmed);
    }

    private static string Unquote(string s)
    {
        string t = s.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"')
        {
            return t[1..^1].Trim();
        }
        return t;
    }

    private static string? NullIfEmpty(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string t = s.Trim();
        return t.Length == 0 ? null : t;
    }

    [GeneratedRegex(@"^TRACK\s+(\d{1,3})\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex CueTrackHeaderRegex();

    [GeneratedRegex(@"\b((?:18|19|20)\d{2})\b")]
    private static partial Regex FourDigitYearRegex();

    [GeneratedRegex(@"^\s*(?:\d{1,2}[-_])?0*(\d{1,3})(?:\s*[-._\s]|$)")]
    private static partial Regex LeadingTrackNumberRegex();

    [GeneratedRegex(@"^(?:track\s*\d+|audio\s*track\s*\d+|\d{1,3}|unknown)$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericTrackNameRegex();

    [GeneratedRegex(@"纯音乐|純音樂|\binstrumental\b|\boff\s*vocal\b|伴奏|无歌词|無歌詞|敬请欣赏|请欣赏", RegexOptions.IgnoreCase)]
    private static partial Regex InstrumentalLyricsRegex();
}
