using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tonewise.Interop;

namespace Tonewise.SyncHost.Workbench;

public sealed record ParsedWorkMovement(string Work, string Movement, int? MovementNumber);

public sealed record SeparatedPerformers(IReadOnlyList<string> Soloists, string? Ensemble);

public sealed record ClassicalNowPlayingLines(
    string Line1,
    string Line2,
    IReadOnlyList<string> Line3Tiers);

/// <summary>
/// Thin managed facade over the unified Rust kernel (<c>tonewise_classical_dispatch_json</c>)
/// with lock-free bounded caches (cap 32768). Single source of truth lives in
/// <c>core/crates/tonewise-metadata/src/classical.rs</c>.
/// </summary>
public static class ClassicalMetadataEngine
{
    private const int MaxCacheEntries = 32768;

    private sealed class BoundedCache<TKey, TValue>(int maxEntries)
        where TKey : notnull
    {
        private readonly ConcurrentDictionary<TKey, TValue> _map = new();

        public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory)
        {
            if (_map.TryGetValue(key, out var hit))
            {
                return hit;
            }
            if (_map.Count >= maxEntries)
            {
                _map.Clear();
            }
            var value = factory(key);
            _map[key] = value;
            return value;
        }
    }

    private sealed record SplitWireDto(
        [property: JsonPropertyName("work")] string? Work,
        [property: JsonPropertyName("movement")] string? Movement,
        [property: JsonPropertyName("movement_number")] int? MovementNumber);

    private sealed record MovementPrefixWireDto(
        [property: JsonPropertyName("number")] int? Number,
        [property: JsonPropertyName("remaining_title")] string? RemainingTitle);

    private sealed record SeparatedPerformersWireDto(
        [property: JsonPropertyName("soloists")] List<string>? Soloists,
        [property: JsonPropertyName("ensemble")] string? Ensemble);

    private sealed record NowPlayingWireDto(
        [property: JsonPropertyName("line1")] string? Line1,
        [property: JsonPropertyName("line2")] string? Line2,
        [property: JsonPropertyName("line3_tiers")] List<string>? Line3Tiers);

    private static readonly BoundedCache<string, bool> GenreCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, bool> NonClassicalGenreCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, bool> WorkSignalCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, bool> IsClassicalTrackCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> EraCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> FormCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> PunctuationCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> WorkKeyCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> ComposerNormCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> AbbrEnsembleCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, bool> IsEnsembleCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string?> RepairEnsembleCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string?> ConductorCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, string> SurnameCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, (int? Number, string RemainingTitle)> MovementPrefixCache = new(MaxCacheEntries);
    private static readonly BoundedCache<string, ParsedWorkMovement> SplitWorkCache = new(MaxCacheEntries);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static T Dispatch<T>(object payload)
    {
        string req = JsonSerializer.Serialize(payload, JsonOpts);
        string resp = TonewiseCoreClient.ClassicalDispatchJson(req);
        return JsonSerializer.Deserialize<T>(resp)!;
    }

    private static string[] NormalizeList(IEnumerable<string>? items) =>
        items is null
            ? []
            : items.Where(s => s is not null).Select(s => s!).ToArray();

    public static bool IsClassicalGenre(string? genre)
    {
        string g = genre ?? "";
        if (g.Length == 0) return false;
        return GenreCache.GetOrAdd(g, key => Dispatch<bool>(new { op = "is_classical_genre", genre = key }));
    }

    public static bool IsExplicitNonClassicalGenre(string? genre)
    {
        string g = genre ?? "";
        if (g.Length == 0) return false;
        return NonClassicalGenreCache.GetOrAdd(g, key => Dispatch<bool>(new { op = "is_explicit_non_classical_genre", genre = key }));
    }

    public static bool HasClassicalWorkSignal(string? text)
    {
        string t = text ?? "";
        if (t.Length == 0) return false;
        return WorkSignalCache.GetOrAdd(t, key => Dispatch<bool>(new { op = "has_classical_work_signal", text = key }));
    }

    public static bool IsClassicalTrack(
        string? genre,
        string? work,
        string? composer,
        string? conductor,
        string? title)
    {
        string g = genre ?? "";
        string w = work ?? "";
        string c = composer ?? "";
        string d = conductor ?? "";
        string t = title ?? "";
        string cacheKey = $"{g}\u001f{w}\u001f{c}\u001f{d}\u001f{t}";
        return IsClassicalTrackCache.GetOrAdd(cacheKey, _ => Dispatch<bool>(new
        {
            op = "is_classical_track",
            genre = g,
            work = w,
            composer = c,
            conductor = d,
            title = t,
        }));
    }

    public static int? ParseRomanNumeral(string? raw)
    {
        string s = raw ?? "";
        if (s.Length == 0) return null;
        return Dispatch<int?>(new { op = "parse_roman_numeral", raw = s });
    }

    public static string FormatRomanNumeral(int n)
    {
        if (n <= 0) return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Dispatch<string>(new { op = "format_roman_numeral", n });
    }

    public static string NormalizeClassicalPunctuation(string? text)
    {
        string t = text ?? "";
        if (t.Length == 0) return "";
        return PunctuationCache.GetOrAdd(t, key => Dispatch<string>(new { op = "normalize_classical_punctuation", text = key }));
    }

    public static string BuildCanonicalWorkMatchKey(string? work)
    {
        string w = work ?? "";
        if (w.Length == 0) return "";
        return WorkKeyCache.GetOrAdd(w, key => Dispatch<string>(new { op = "build_canonical_work_match_key", work = key }));
    }

    public static (int? Number, string RemainingTitle) ParseMovementPrefix(string? raw)
    {
        string r = raw ?? "";
        if (r.Length == 0) return (null, "");
        return MovementPrefixCache.GetOrAdd(r, key =>
        {
            var dto = Dispatch<MovementPrefixWireDto>(new { op = "parse_movement_prefix", raw = key });
            return (dto.Number, dto.RemainingTitle ?? "");
        });
    }

    public static ParsedWorkMovement SplitWorkAndMovement(
        string? rawTitle,
        string? explicitWork = null,
        string? explicitMovement = null,
        int? explicitMovementNumber = null)
    {
        string title = rawTitle ?? "";
        string? work = explicitWork;
        string? mvt = explicitMovement;
        uint? num = explicitMovementNumber is > 0 ? (uint)explicitMovementNumber.Value : null;
        string cacheKey = $"{title}\u001f{work ?? ""}\u001f{mvt ?? ""}\u001f{explicitMovementNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""}";
        return SplitWorkCache.GetOrAdd(cacheKey, _ =>
        {
            var dto = Dispatch<SplitWireDto>(new
            {
                op = "split_work_and_movement",
                raw_title = title,
                explicit_work = work,
                explicit_movement = mvt,
                explicit_mvt_num = num,
            });
            return new ParsedWorkMovement(dto.Work ?? "", dto.Movement ?? "", dto.MovementNumber);
        });
    }

    public static string? ClassifyComposerEra(string? composer, string? rawGenre = null)
    {
        string c = composer ?? "";
        string g = rawGenre ?? "";
        string cacheKey = $"{c}\u001f{g}";
        string result = EraCache.GetOrAdd(cacheKey, _ => Dispatch<string?>(new
        {
            op = "classify_composer_era",
            composer = c,
            genre = g,
        }) ?? "");
        return result.Length == 0 ? null : result;
    }

    public static string ClassifyWorkForm(string? workTitle, string? rawGenre = null)
    {
        string w = workTitle ?? "";
        string g = rawGenre ?? "";
        string cacheKey = $"{w}\u001f{g}";
        return FormCache.GetOrAdd(cacheKey, _ => Dispatch<string>(new
        {
            op = "classify_work_form",
            work = w,
            genre = g,
        }));
    }

    public static bool IsEnsembleName(string? name)
    {
        string n = name ?? "";
        if (n.Length == 0) return false;
        return IsEnsembleCache.GetOrAdd(n, key => Dispatch<bool>(new { op = "is_ensemble_name", name = key }));
    }

    public static string? RepairEnsembleName(string? name)
    {
        string n = name ?? "";
        if (n.Length == 0) return null;
        return RepairEnsembleCache.GetOrAdd(n, key => Dispatch<string?>(new { op = "repair_ensemble_name", name = key }));
    }

    public static string? ResolveKnownConductor(string? name)
    {
        string n = name ?? "";
        if (n.Length == 0) return null;
        return ConductorCache.GetOrAdd(n, key => Dispatch<string?>(new { op = "resolve_known_conductor", name = key }));
    }

    public static IReadOnlyList<string> ExtractKnownConductors(IEnumerable<string> candidates)
    {
        var arr = NormalizeList(candidates);
        if (arr.Length == 0) return [];
        return Dispatch<List<string>>(new { op = "extract_known_conductors", candidates = arr });
    }

    public static IReadOnlyList<string> StripComposerLeakFromPerformers(
        IEnumerable<string> performers,
        IEnumerable<string> composers)
    {
        var perfArr = NormalizeList(performers);
        var compArr = NormalizeList(composers);
        if (perfArr.Length == 0 || compArr.Length == 0) return perfArr;
        return Dispatch<List<string>>(new
        {
            op = "strip_composer_leak",
            performers = perfArr,
            composers = compArr,
        });
    }

    public static SeparatedPerformers SeparatePerformers(
        IEnumerable<string> artists,
        string? albumArtist,
        IEnumerable<string> conductors,
        string? explicitOrchestra = null,
        IEnumerable<string>? explicitSoloists = null)
    {
        var dto = Dispatch<SeparatedPerformersWireDto>(new
        {
            op = "separate_performers",
            artists = NormalizeList(artists),
            album_artist = albumArtist,
            conductors = NormalizeList(conductors),
            explicit_orchestra = explicitOrchestra,
            explicit_soloists = NormalizeList(explicitSoloists),
        });
        return new SeparatedPerformers(dto.Soloists ?? [], dto.Ensemble);
    }

    public static string AbbreviateEnsemble(string? name)
    {
        string n = name ?? "";
        if (n.Length == 0) return "";
        return AbbrEnsembleCache.GetOrAdd(n, key => Dispatch<string>(new { op = "abbreviate_ensemble", name = key }));
    }

    public static string ShortSurname(string? name)
    {
        string n = name ?? "";
        if (n.Length == 0) return "";
        return SurnameCache.GetOrAdd(n, key => Dispatch<string>(new { op = "short_surname", name = key }));
    }

    public static IReadOnlyList<string> BuildClassicalCreditTiers(
        string? composer,
        IEnumerable<string> conductors,
        IEnumerable<string> soloists,
        string? ensemble,
        int? year)
    {
        return Dispatch<List<string>>(new
        {
            op = "build_credit_tiers",
            composer = composer ?? "",
            conductors = NormalizeList(conductors),
            soloists = NormalizeList(soloists),
            ensemble,
            year,
        });
    }

    public static double EstimateTextWidthPx(string? text, double fontSizePx)
    {
        if (string.IsNullOrEmpty(text)) return 0.0;
        double sum = 0.0;
        foreach (char ch in text)
        {
            sum += ch > 0x2E7F ? fontSizePx : fontSizePx * 0.54;
        }
        return sum;
    }

    public static string SelectBestClassicalCreditTier(IReadOnlyList<string> tiers, double maxWidthPx = 460.0)
    {
        if (tiers.Count == 0) return "";
        foreach (string tier in tiers)
        {
            if (EstimateTextWidthPx(tier, 13.5) <= maxWidthPx)
            {
                return tier;
            }
        }
        return tiers[^1];
    }

    public static string FormatClassicalComposerWorkLine(string? composer, string? workTitle, string? fallbackTitle = null)
    {
        return Dispatch<string>(new
        {
            op = "format_composer_work_line",
            composer = composer ?? "",
            work_title = workTitle ?? "",
            fallback_title = fallbackTitle,
        });
    }

    public static string NormalizeComposerName(string? raw)
    {
        string r = raw ?? "";
        if (r.Length == 0) return "";
        return ComposerNormCache.GetOrAdd(r, key => Dispatch<string>(new { op = "normalize_composer_name", raw = key }));
    }

    public static IReadOnlyList<string> BuildClassicalPerformerCreditTiers(
        IEnumerable<string> artists,
        IEnumerable<string> conductors,
        int? year)
    {
        return Dispatch<List<string>>(new
        {
            op = "build_performer_credit_tiers",
            artists = NormalizeList(artists),
            conductors = NormalizeList(conductors),
            year,
        });
    }

    public static ClassicalNowPlayingLines FormatClassicalNowPlaying(
        string? rawTitle,
        string? explicitWork,
        string? explicitMovement,
        int? explicitMovementNumber,
        string? album,
        IEnumerable<string> composers,
        IEnumerable<string> artists,
        IEnumerable<string> conductors,
        int? year)
    {
        uint? num = explicitMovementNumber is > 0 ? (uint)explicitMovementNumber.Value : null;
        var dto = Dispatch<NowPlayingWireDto>(new
        {
            op = "format_now_playing",
            raw_title = rawTitle ?? "",
            explicit_work = explicitWork,
            explicit_movement = explicitMovement,
            explicit_mvt_num = num,
            album,
            composers = NormalizeList(composers),
            artists = NormalizeList(artists),
            conductors = NormalizeList(conductors),
            year,
        });
        return new ClassicalNowPlayingLines(dto.Line1 ?? "", dto.Line2 ?? "", dto.Line3Tiers ?? []);
    }
}
