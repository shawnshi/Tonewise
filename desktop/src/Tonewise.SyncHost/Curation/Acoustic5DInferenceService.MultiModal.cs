using System.Text.RegularExpressions;
using Tonewise.Interop;
using Tonewise.SyncHost.Workbench;

namespace Tonewise.SyncHost.Curation;

public sealed record Track5DContext(
    string TrackUid,
    string? AudioFilePath = null,
    string? Title = null,
    string? Artists = null,
    string? Album = null,
    string? Genre = null,
    string? WorkName = null,
    string? MovementName = null,
    bool IsClassicalHint = false,
    double? ExistingBpm = null,
    double? ReplayGainTrackDb = null,
    string? EmbeddedLyricsHint = null,
    string? SidecarLrcHint = null,
    double? OnlineBpm = null,
    IReadOnlyList<string>? OnlineTags = null
);

public static partial class Acoustic5DInferenceService
{
    private readonly record struct TempoGlossaryEntry(string Bucket, double TypicalBpm, double EnergyBias);
    private readonly record struct ExpressionGlossaryEntry(string MoodTag, double ValenceBias, double ArousalBias);

    // Canonical classical Italian / German / French tempo markings
    private static readonly (string Pattern, TempoGlossaryEntry Entry)[] ClassicalTempoGlossary =
    [
        ("prestissimo", new("Very Fast", 190.0, 0.25)),
        ("vivacissimo", new("Very Fast", 172.0, 0.22)),
        ("allegrissimo", new("Very Fast", 168.0, 0.20)),
        ("molto allegro", new("Very Fast", 158.0, 0.18)),
        ("allegro assai", new("Very Fast", 156.0, 0.18)),
        ("allegro molto", new("Very Fast", 156.0, 0.18)),
        ("sehr schnell", new("Very Fast", 164.0, 0.20)),
        ("très vif", new("Very Fast", 164.0, 0.20)),
        ("presto", new("Very Fast", 168.0, 0.22)),

        ("allegro con fuoco", new("Fast", 142.0, 0.22)),
        ("allegro con brio", new("Fast", 138.0, 0.18)),
        ("allegro vivace", new("Fast", 144.0, 0.18)),
        ("allegro ma non troppo", new("Fast", 124.0, 0.08)),
        ("allegro moderato", new("Moderate", 112.0, 0.04)),
        ("allegro", new("Fast", 132.0, 0.14)),
        ("vivace", new("Fast", 140.0, 0.16)),
        ("animato", new("Fast", 128.0, 0.12)),
        ("con moto", new("Fast", 124.0, 0.10)),
        ("con brio", new("Fast", 134.0, 0.16)),
        ("scherzo", new("Fast", 136.0, 0.12)),
        ("schnell", new("Fast", 134.0, 0.14)),
        ("rasch", new("Fast", 132.0, 0.14)),
        ("vif", new("Fast", 136.0, 0.14)),

        ("allegretto", new("Moderate", 108.0, 0.04)),
        ("moderato", new("Moderate", 104.0, 0.0)),
        ("tempo di menuetto", new("Moderate", 100.0, -0.02)),
        ("menuetto", new("Moderate", 102.0, -0.02)),
        ("minuet", new("Moderate", 100.0, -0.02)),
        ("maestoso", new("Moderate", 94.0, 0.06)),
        ("comodo", new("Moderate", 98.0, -0.04)),
        ("mäßig", new("Moderate", 100.0, 0.0)),
        ("modéré", new("Moderate", 100.0, 0.0)),

        ("andantino", new("Slow", 84.0, -0.08)),
        ("andante", new("Slow", 78.0, -0.10)),
        ("adagietto", new("Slow", 72.0, -0.14)),
        ("larghetto", new("Slow", 68.0, -0.15)),
        ("adagio", new("Slow", 66.0, -0.18)),
        ("ruhig", new("Slow", 74.0, -0.14)),
        ("gemächlich", new("Slow", 78.0, -0.10)),

        ("larghissimo", new("Very Slow", 44.0, -0.24)),
        ("adagissimo", new("Very Slow", 48.0, -0.24)),
        ("sehr langsam", new("Very Slow", 52.0, -0.22)),
        ("très lent", new("Very Slow", 52.0, -0.22)),
        ("langsam", new("Very Slow", 56.0, -0.20)),
        ("largo", new("Very Slow", 52.0, -0.20)),
        ("lento", new("Very Slow", 54.0, -0.20)),
        ("grave", new("Very Slow", 48.0, -0.22)),
    ];

    // Canonical classical & general expression markings mapped to mood_clusters.json canonical labels
    private static readonly (string Pattern, ExpressionGlossaryEntry Entry)[] ClassicalExpressionGlossary =
    [
        // high_tension cluster
        ("con fuoco", new("Passionate", -0.05, 0.24)),
        ("furioso", new("Intense", -0.22, 0.28)),
        ("agitato", new("Urgent", -0.20, 0.22)),
        ("tempestoso", new("Dramatic", -0.24, 0.26)),
        ("feroce", new("Fierce", -0.26, 0.26)),
        ("drammatico", new("Dramatic", -0.14, 0.20)),
        ("impetuoso", new("Energetic", -0.06, 0.22)),
        ("eroico", new("Epic", 0.06, 0.20)),
        ("risoluto", new("Driving", 0.04, 0.16)),
        ("marcato", new("Dynamic", 0.0, 0.14)),

        // deep_introspective cluster
        ("funebre", new("Solemn", -0.32, -0.16)),
        ("lamentoso", new("Melancholic", -0.30, -0.14)),
        ("lacrimoso", new("Melancholic", -0.30, -0.14)),
        ("dolente", new("Melancholic", -0.26, -0.12)),
        ("lugubre", new("Somber", -0.30, -0.14)),
        ("mesto", new("Melancholic", -0.24, -0.12)),
        ("triste", new("Melancholic", -0.26, -0.12)),
        ("elegie", new("Melancholic", -0.24, -0.14)),
        ("elegy", new("Melancholic", -0.24, -0.14)),
        ("requiem", new("Solemn", -0.24, -0.08)),
        ("grave", new("Solemn", -0.22, -0.18)),

        // calm_relaxed cluster
        ("tranquillo", new("Tranquil", 0.12, -0.22)),
        ("calmo", new("Calm", 0.12, -0.22)),
        ("sereno", new("Serene", 0.18, -0.20)),
        ("pastorale", new("Peaceful", 0.20, -0.16)),
        ("berceuse", new("Peaceful", 0.16, -0.24)),
        ("lullaby", new("Peaceful", 0.16, -0.24)),
        ("nocturne", new("Serene", 0.02, -0.18)),
        ("barcarolle", new("Calm", 0.10, -0.14)),
        ("meditation", new("Meditative", 0.08, -0.20)),

        // warm_romantic cluster
        ("cantabile", new("Lyrical", 0.14, -0.06)),
        ("espressivo", new("Romantic", 0.06, -0.04)),
        ("amoroso", new("Romantic", 0.20, -0.08)),
        ("affettuoso", new("Tender", 0.18, -0.10)),
        ("teneramente", new("Tender", 0.18, -0.12)),
        ("dolce", new("Warm", 0.16, -0.12)),
        ("appassionato", new("Passionate", 0.04, 0.16)),
        ("romanze", new("Romantic", 0.16, -0.08)),
        ("romance", new("Romantic", 0.16, -0.08)),
        ("rêverie", new("Dreamy", 0.12, -0.18)),
        ("reverie", new("Dreamy", 0.12, -0.18)),

        // bright_joyful cluster
        ("scherzando", new("Playful", 0.24, 0.10)),
        ("giocoso", new("Playful", 0.28, 0.12)),
        ("gioioso", new("Joyful", 0.30, 0.14)),
        ("brillante", new("Bright", 0.24, 0.14)),
        ("grazioso", new("Cheerful", 0.22, 0.02)),
        ("leggiero", new("Playful", 0.20, 0.06)),
        ("capriccioso", new("Playful", 0.20, 0.10)),
        ("con spirito", new("Uplifting", 0.22, 0.14)),
    ];

    private static readonly Dictionary<string, (string MoodTag, double ValenceBias, double ArousalBias)> OnlineTagMoodMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["calm"] = ("Calm", 0.14, -0.22),
            ["chill"] = ("Chill", 0.12, -0.20),
            ["chillout"] = ("Chill", 0.12, -0.20),
            ["relaxing"] = ("Relaxed", 0.16, -0.24),
            ["ambient"] = ("Ambient", 0.06, -0.26),
            ["peaceful"] = ("Peaceful", 0.18, -0.22),
            ["meditative"] = ("Meditative", 0.08, -0.24),
            ["sleep"] = ("Peaceful", 0.10, -0.28),
            ["happy"] = ("Cheerful", 0.30, 0.12),
            ["cheerful"] = ("Cheerful", 0.30, 0.10),
            ["upbeat"] = ("Upbeat", 0.26, 0.18),
            ["uplifting"] = ("Uplifting", 0.26, 0.14),
            ["joyful"] = ("Joyful", 0.30, 0.14),
            ["bright"] = ("Bright", 0.24, 0.10),
            ["fun"] = ("Playful", 0.26, 0.14),
            ["dance"] = ("Upbeat", 0.20, 0.22),
            ["sad"] = ("Melancholic", -0.30, -0.14),
            ["melancholy"] = ("Melancholic", -0.28, -0.14),
            ["melancholic"] = ("Melancholic", -0.28, -0.14),
            ["dark"] = ("Somber", -0.26, 0.04),
            ["somber"] = ("Somber", -0.26, -0.10),
            ["introspective"] = ("Introspective", -0.12, -0.14),
            ["atmospheric"] = ("Contemplative", -0.04, -0.14),
            ["nostalgic"] = ("Nostalgic", -0.06, -0.10),
            ["romantic"] = ("Romantic", 0.20, -0.08),
            ["dreamy"] = ("Dreamy", 0.12, -0.16),
            ["intimate"] = ("Intimate", 0.12, -0.14),
            ["tender"] = ("Tender", 0.18, -0.12),
            ["warm"] = ("Warm", 0.18, -0.08),
            ["ballad"] = ("Romantic", 0.04, -0.12),
            ["energetic"] = ("Energetic", 0.08, 0.26),
            ["intense"] = ("Intense", -0.10, 0.28),
            ["aggressive"] = ("Aggressive", -0.24, 0.30),
            ["epic"] = ("Epic", 0.04, 0.22),
            ["dramatic"] = ("Dramatic", -0.10, 0.22),
            ["driving"] = ("Driving", 0.04, 0.22),
            ["metal"] = ("Intense", -0.18, 0.26),
            ["punk"] = ("Energetic", -0.08, 0.26),
        };

    public const int Fast5DAnalysisVersion = 3;

    private static readonly (string Keyword, string MoodTag, double ValenceBias, double ArousalBias)[] CjkMoodKeywords =
    [
        ("摇篮曲", "Peaceful", 0.18, -0.24),
        ("催眠", "Peaceful", 0.16, -0.24),
        ("助眠", "Peaceful", 0.16, -0.24),
        ("冥想", "Meditative", 0.10, -0.22),
        ("禅", "Serene", 0.12, -0.22),
        ("夜曲", "Serene", 0.04, -0.18),
        ("离别", "Melancholic", -0.24, -0.12),
        ("伤感", "Melancholic", -0.26, -0.12),
        ("挽歌", "Solemn", -0.26, -0.14),
        ("狂想", "Energetic", 0.04, 0.22),
        ("进行曲", "Driving", 0.08, 0.18),
        ("欢快", "Cheerful", 0.28, 0.14),
        ("夏日", "Cheerful", 0.24, 0.10),
    ];

    /// <summary>
    /// High-speed multi-modal 5D analysis &amp; inference fusing Rust 5D windowed streaming DSP
    /// (zero true-peak oversampling + hi-res decimation + multi-window seek) with header-only
    /// lyrics detection, sidecar .lrc, classical glossaries, and optional online BPM/tags.
    /// </summary>
    public static Acoustic5DResult AnalyzeAndInfer5D(Track5DContext ctx)
    {
        NativeAudioAnalysisDto? analysis = null;
        string? embeddedLyricsHint = ctx.EmbeddedLyricsHint;
        string? sidecarLrcHint = ctx.SidecarLrcHint;

        if (!string.IsNullOrWhiteSpace(ctx.AudioFilePath) && File.Exists(ctx.AudioFilePath))
        {
            string ioPath = LongPathHelper.ToExtendedIfLong(ctx.AudioFilePath);
            sidecarLrcHint ??= CueSheetAndSiblingResolver.DetectSidecarLrcHint(ctx.AudioFilePath);

            try
            {
                var fast = TonewiseCoreClient.AnalyzeAudio5DFast(ioPath);
                analysis = fast.Analysis;
                if (string.IsNullOrWhiteSpace(embeddedLyricsHint) && !string.IsNullOrWhiteSpace(fast.LyricsHint))
                {
                    embeddedLyricsHint = fast.LyricsHint;
                }
            }
            catch
            {
                analysis = TonewiseCoreClient.AnalyzeAudioFile(ioPath);
                if (string.IsNullOrWhiteSpace(embeddedLyricsHint) && string.IsNullOrWhiteSpace(sidecarLrcHint))
                {
                    try
                    {
                        embeddedLyricsHint = TonewiseCoreClient.ProbeTrack(ioPath).LyricsHint;
                    }
                    catch
                    {
                        // Non-fatal: continue with acoustic + metadata signals
                    }
                }
            }
        }

        return Infer5DFromSignals(
            ctx with { EmbeddedLyricsHint = embeddedLyricsHint, SidecarLrcHint = sidecarLrcHint },
            analysis);
    }

    public static bool CanDerive5DWithoutAudioDecode(
        bool missingBpm,
        bool missingBucket,
        bool missingVocals,
        bool missingEnergy,
        bool missingMoods,
        bool missingScene,
        double? existingBpm,
        string? existingVocals,
        string? existingEnergy,
        int existingMoodCount)
    {
        if (missingBpm || missingVocals || missingEnergy || missingMoods)
            return false;
        if (missingBucket && !(existingBpm is > 20.0 and < 300.0))
            return false;
        if (missingScene
            && string.IsNullOrWhiteSpace(existingVocals)
            && string.IsNullOrWhiteSpace(existingEnergy)
            && !(existingBpm is > 20.0 and < 300.0)
            && existingMoodCount == 0)
            return false;
        return true;
    }

    public static Dictionary<string, Acoustic5DResult> InferBatch5DWithAlbumCoherence(
        IReadOnlyList<(Track5DContext Context, NativeAudioAnalysisDto? Analysis, string? AlbumDirectory)> items)
    {
        var results = new Dictionary<string, Acoustic5DResult>(items.Count, StringComparer.Ordinal);
        if (items.Count == 0) return results;

        var byAlbum = new Dictionary<string, List<(Track5DContext Context, NativeAudioAnalysisDto? Analysis)>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (ctx, analysis, albumDir) in items)
        {
            results[ctx.TrackUid] = Infer5DFromSignals(ctx, analysis);
            if (!string.IsNullOrWhiteSpace(albumDir))
            {
                string key = albumDir.TrimEnd('\\', '/');
                if (!byAlbum.TryGetValue(key, out var list))
                {
                    list = [];
                    byAlbum[key] = list;
                }
                list.Add((ctx, analysis));
            }
        }

        foreach (var (_, members) in byAlbum)
        {
            if (members.Count < 3) continue;

            int confidentInst = 0;
            int confidentVocal = 0;
            foreach (var (mCtx, _) in members)
            {
                var r = results[mCtx.TrackUid];
                if (string.Equals(r.DjVocals, "instrumental", StringComparison.OrdinalIgnoreCase) && r.VocalsConfidence >= 0.80)
                    confidentInst++;
                else if (string.Equals(r.DjVocals, "vocal", StringComparison.OrdinalIgnoreCase) && r.VocalsConfidence >= 0.80)
                    confidentVocal++;
            }

            int confidentTotal = confidentInst + confidentVocal;
            if (confidentTotal < 3) continue;

            string? dominantVocals = null;
            if (confidentInst / (double)confidentTotal >= 0.80)
                dominantVocals = "instrumental";
            else if (confidentVocal / (double)confidentTotal >= 0.85)
                dominantVocals = "vocal";

            if (dominantVocals is null) continue;

            foreach (var (mCtx, _) in members)
            {
                if (!string.IsNullOrWhiteSpace(mCtx.EmbeddedLyricsHint) || !string.IsNullOrWhiteSpace(mCtx.SidecarLrcHint))
                    continue;

                var cur = results[mCtx.TrackUid];
                bool isBorderline = string.IsNullOrWhiteSpace(cur.DjVocals)
                    || string.Equals(cur.DjVocals, "unknown", StringComparison.OrdinalIgnoreCase)
                    || cur.VocalsConfidence < 0.78;
                if (!isBorderline) continue;

                var updatedScenes = DeriveDjScenesDeterministic(dominantVocals, cur.DjEnergy, cur.TempoBucket, cur.Moods);
                double nextSceneConf = updatedScenes.Count > 0
                    ? Math.Round(Math.Clamp(0.82 * 0.45 + cur.EnergyConfidence * 0.35 + cur.MoodConfidence * 0.20, 0.65, 0.92), 3)
                    : 0.0;

                results[mCtx.TrackUid] = cur with
                {
                    DjVocals = dominantVocals,
                    VocalsConfidence = 0.82,
                    DjScenes = updatedScenes,
                    SceneConfidence = nextSceneConf,
                };
            }
        }

        return results;
    }

    /// <summary>
    /// Pure deterministic multi-modal 5D inference from a <see cref="Track5DContext"/> and optional
    /// Rust <see cref="NativeAudioAnalysisDto"/> (testable without disk I/O).
    /// </summary>
    public static Acoustic5DResult Infer5DFromSignals(Track5DContext ctx, NativeAudioAnalysisDto? analysis)
    {
        string movementTitleText = $"{ctx.MovementName} {ctx.Title} {ctx.WorkName}".Trim();
        string combinedText = $"{movementTitleText} {ctx.Album} {ctx.Genre}".Trim();
        string lowerText = combinedText.ToLowerInvariant();
        string lowerMovementTitle = movementTitleText.ToLowerInvariant();
        bool isClassical = ctx.IsClassicalHint
            || (!string.IsNullOrWhiteSpace(ctx.Genre) && ClassicalGenreRegex().IsMatch(ctx.Genre))
            || ClassicalFormInstrumentalRegex().IsMatch(combinedText)
            || ClassicalFormVocalRegex().IsMatch(combinedText);

        // ---------------------------------------------------------------------
        // 1. Parse classical tempo & expression markings + major/minor key hints
        // ---------------------------------------------------------------------
        TempoGlossaryEntry? tempoMark = MatchClassicalTempoMarking(lowerMovementTitle)
            ?? MatchClassicalTempoMarking(lowerText);
        var exprMarks = MatchClassicalExpressionMarkings(lowerMovementTitle);
        if (exprMarks.Count == 0 && !string.Equals(lowerMovementTitle, lowerText, StringComparison.Ordinal))
        {
            exprMarks = MatchClassicalExpressionMarkings(lowerText);
        }

        double keyValenceBias = 0.0;
        if (MinorKeyRegex().IsMatch(combinedText)) keyValenceBias = -0.18;
        else if (MajorKeyRegex().IsMatch(combinedText)) keyValenceBias = +0.16;

        // ---------------------------------------------------------------------
        // 2. Multi-source DJ_VOCALS fusion (Lyrics/LRC > Title > Classical Form + Acoustic + Tags + Genre)
        // ---------------------------------------------------------------------
        var (djVocals, vocalsConf) = InferVocalsMultiModal(ctx, analysis, combinedText, isClassical);

        // ---------------------------------------------------------------------
        // 3. Multi-source Tempo BPM + Bucket calibration (Rust + OnlineBpm + Tempo Marking)
        // ---------------------------------------------------------------------
        var (tempoBpm, tempoBucket, tempoConf) = InferTempoMultiModal(ctx, analysis, tempoMark);

        // ---------------------------------------------------------------------
        // 4. Calibrated Loudness, Dynamics, Arousal & Valence
        // ---------------------------------------------------------------------
        double rawGatedLufs = analysis?.GatedLufs
            ?? (analysis?.ReplayGainTrackDb is { } rg && double.IsFinite(rg) ? Math.Clamp(-18.0 - rg, -36.0, -3.0)
                : (ctx.ReplayGainTrackDb is { } ctxRg && double.IsFinite(ctxRg) ? Math.Clamp(-18.0 - ctxRg, -36.0, -3.0) : -15.5));
        double gatedLufs = double.IsFinite(rawGatedLufs) ? rawGatedLufs : -15.5;
        double rawP95 = analysis?.ShortTermP95Lufs ?? (gatedLufs + 3.0);
        double p95Lufs = double.IsFinite(rawP95) ? rawP95 : (gatedLufs + 3.0);
        double rawDr = analysis?.DynamicRangeDb ?? 7.0;
        double drDb = double.IsFinite(rawDr) ? rawDr : 7.0;
        double rawBright = analysis?.SpectralBrightness ?? 0.35;
        double brightness = double.IsFinite(rawBright) ? Math.Clamp(rawBright, 0.0, 1.0) : 0.35;
        double rawOnset = analysis?.OnsetRateHz ?? 2.2;
        double onsetRate = double.IsFinite(rawOnset) ? Math.Max(0.0, rawOnset) : 2.2;
        double rawTonal = analysis?.TonalStability ?? 0.55;
        double tonalStability = double.IsFinite(rawTonal) ? Math.Clamp(rawTonal, 0.0, 1.0) : 0.55;

        // Effective energy loudness gives partial credit to P95 short-term peaks for wide-DR orchestral/acoustic works
        double effectiveLufs = drDb >= 10.0
            ? gatedLufs * 0.55 + p95Lufs * 0.45
            : gatedLufs * 0.78 + p95Lufs * 0.22;

        double loudnessNorm = Math.Clamp((effectiveLufs + 28.0) / 21.0, 0.0, 1.0); // -28 LUFS -> 0, -7 LUFS -> 1
        double onsetNorm = Math.Clamp((onsetRate - 0.5) / 5.5, 0.0, 1.0);
        double bpmNorm = tempoBpm.HasValue
            ? Math.Clamp((tempoBpm.Value - 55.0) / 115.0, 0.0, 1.0)
            : (tempoMark.HasValue ? Math.Clamp((tempoMark.Value.TypicalBpm - 55.0) / 115.0, 0.0, 1.0) : 0.45);

        double exprArousalBias = exprMarks.Count > 0 ? exprMarks.Average(e => e.ArousalBias) : 0.0;
        double exprValenceBias = exprMarks.Count > 0 ? exprMarks.Average(e => e.ValenceBias) : 0.0;
        double tempoEnergyBias = tempoMark?.EnergyBias ?? 0.0;

        double tagArousalBias = 0.0;
        double tagValenceBias = 0.0;
        var matchedTagMoods = new List<(string Mood, double Score)>();
        if (ctx.OnlineTags is { Count: > 0 })
        {
            int tagHits = 0;
            foreach (string rawTag in ctx.OnlineTags
                         .Where(t => !string.IsNullOrWhiteSpace(t))
                         .Select(t => t.Trim())
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (OnlineTagMoodMap.TryGetValue(rawTag, out var info))
                {
                    tagArousalBias += info.ArousalBias;
                    tagValenceBias += info.ValenceBias;
                    matchedTagMoods.Add((info.MoodTag, 0.84));
                    tagHits++;
                }
            }
            if (tagHits > 0)
            {
                tagArousalBias /= tagHits;
                tagValenceBias /= tagHits;
            }
        }

        foreach (var (kw, moodTag, vBias, aBias) in CjkMoodKeywords)
        {
            if (combinedText.Contains(kw, StringComparison.Ordinal))
            {
                matchedTagMoods.Add((moodTag, 0.80));
                tagValenceBias += vBias * 0.5;
                tagArousalBias += aBias * 0.5;
            }
        }

        double arousal = analysis is not null
            ? Math.Clamp(
                0.14
                + 0.42 * loudnessNorm
                + 0.24 * onsetNorm
                + 0.14 * brightness
                + 0.12 * bpmNorm
                + tempoEnergyBias * 0.65
                + exprArousalBias * 0.60
                + tagArousalBias * 0.50,
                0.05, 0.98)
            : Math.Clamp(0.45 + tempoEnergyBias + exprArousalBias + tagArousalBias, 0.10, 0.92);

        double valence = analysis is not null
            ? Math.Clamp(
                0.46
                + (brightness - 0.36) * 0.55
                + (bpmNorm - 0.45) * 0.22
                + (tonalStability - 0.50) * 0.18
                + keyValenceBias
                + exprValenceBias * 0.85
                + tagValenceBias * 0.70,
                0.05, 0.98)
            : Math.Clamp(0.50 + keyValenceBias + exprValenceBias + tagValenceBias, 0.08, 0.95);

        // ---------------------------------------------------------------------
        // 5. DJ_ENERGY (Calibrated with Gated LUFS + P95 + Arousal)
        // ---------------------------------------------------------------------
        string djEnergy;
        double energyConf;
        if (arousal >= 0.66 || (arousal >= 0.56 && effectiveLufs >= -10.5))
        {
            djEnergy = "high";
            energyConf = analysis is not null ? Math.Clamp(0.84 + (arousal - 0.56) * 0.35, 0.84, 0.95) : 0.74;
        }
        else if (arousal <= 0.36 || (arousal <= 0.44 && effectiveLufs <= -18.5))
        {
            djEnergy = "low";
            energyConf = analysis is not null ? Math.Clamp(0.84 + (0.44 - arousal) * 0.35, 0.84, 0.95) : 0.74;
        }
        else
        {
            djEnergy = "medium";
            energyConf = analysis is not null ? 0.84 : 0.70;
        }

        // ---------------------------------------------------------------------
        // 6. 5-Cluster Mood Inference (activates all 5 clusters in mood_clusters.json)
        // ---------------------------------------------------------------------
        var (moods, moodConf) = InferMoodClusters(
            arousal, valence, tonalStability, brightness, drDb, isClassical, exprMarks, matchedTagMoods, analysis is not null);

        // ---------------------------------------------------------------------
        // 7. Deterministic DJ_SCENE Matrix
        // ---------------------------------------------------------------------
        var scenes = DeriveDjScenesDeterministic(djVocals, djEnergy, tempoBucket, moods);
        double sceneConf = scenes.Count > 0
            ? Math.Round(Math.Clamp(Math.Min(0.94, (vocalsConf * 0.45 + energyConf * 0.35 + moodConf * 0.20)), 0.60, 0.94), 3)
            : 0.0;

        string? topGenre = !string.IsNullOrWhiteSpace(ctx.Genre)
            ? GenreCanonicalizer.NormalizeGenre(ctx.Genre)
            : (isClassical ? "Classical" : null);

        return new Acoustic5DResult(
            DjVocals: djVocals,
            VocalsConfidence: Math.Round(vocalsConf, 3),
            TempoBpm: tempoBpm,
            TempoBucket: tempoBucket,
            TempoConfidence: Math.Round(tempoConf, 3),
            DjEnergy: djEnergy,
            EnergyConfidence: Math.Round(energyConf, 3),
            Moods: moods,
            MoodConfidence: Math.Round(moodConf, 3),
            Genre: topGenre,
            DjScenes: scenes,
            SceneConfidence: sceneConf);
    }

    private static (string? Vocals, double Confidence) InferVocalsMultiModal(
        Track5DContext ctx,
        NativeAudioAnalysisDto? analysis,
        string combinedText,
        bool isClassical)
    {
        // Priority 1: Embedded lyrics or sidecar .lrc (Ground Truth)
        if (string.Equals(ctx.EmbeddedLyricsHint, "vocal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ctx.SidecarLrcHint, "vocal", StringComparison.OrdinalIgnoreCase))
        {
            return ("vocal", 0.97);
        }
        if (string.Equals(ctx.EmbeddedLyricsHint, "instrumental", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ctx.SidecarLrcHint, "instrumental", StringComparison.OrdinalIgnoreCase))
        {
            return ("instrumental", 0.96);
        }

        // Priority 2: Explicit title version markers
        string title = ctx.Title ?? "";
        if (!string.IsNullOrWhiteSpace(title))
        {
            if (ExplicitInstrumentalTitleRegex().IsMatch(title))
                return ("instrumental", 0.95);
            if (ExplicitVocalTitleRegex().IsMatch(title))
                return ("vocal", 0.92);
        }

        // Priority 3: Weighted fusion of Classical Form + Rust Acoustic VocalLikelihood + Online Tags + Genre Prior
        double weightedInst = 0.0;
        double totalWeight = 0.0;

        void AddEvidence(double pInstrumental, double weight)
        {
            weightedInst += pInstrumental * weight;
            totalWeight += weight;
        }

        // 3a. Classical vocal vs instrumental form (fixes Opera/Choral/Requiem/Cantata misclassification!)
        bool classicalVocalHit = ClassicalFormVocalRegex().IsMatch(combinedText);
        bool classicalInstHit = ClassicalFormInstrumentalRegex().IsMatch(combinedText);
        if (classicalVocalHit)
        {
            AddEvidence(0.08, 2.2);
        }
        else if (classicalInstHit)
        {
            AddEvidence(0.94, 2.0);
        }
        else if (isClassical)
        {
            // Generic classical with no explicit vocal/instrumental form: moderate instrumental prior
            AddEvidence(0.84, 1.0);
        }

        // 3b. Rust streaming acoustic VocalLikelihood (formant bulge + M/S center + 3-7Hz syllabic modulation)
        if (analysis?.VocalLikelihood is { } vl && double.IsFinite(vl))
        {
            double pInstAc = Math.Clamp(1.0 - vl, 0.02, 0.98);
            double certainty = Math.Abs(vl - 0.50) * 2.0; // 0 at 0.5, 1 at 0/1
            double acWeight = 0.8 + certainty * 1.6;
            AddEvidence(pInstAc, acWeight);
        }

        // 3c. Online community tags
        if (ctx.OnlineTags is { Count: > 0 })
        {
            foreach (string rawTag in ctx.OnlineTags)
            {
                string t = rawTag.Trim().ToLowerInvariant();
                if (t is "instrumental" or "no vocals" or "piano solo" or "guitar solo" or "post-rock" or "ambient" or "new age")
                    AddEvidence(0.92, 1.3);
                else if (t is "vocal" or "female vocalists" or "male vocalists" or "singer-songwriter" or "opera" or "choral" or "rap" or "hip-hop")
                    AddEvidence(0.10, 1.3);
            }
        }

        // 3d. Non-classical genre priors (soft, overridable by acoustic evidence)
        if (!isClassical && !string.IsNullOrWhiteSpace(ctx.Genre))
        {
            string g = ctx.Genre.Trim();
            if (InstrumentalGenrePriorRegex().IsMatch(g))
                AddEvidence(0.86, 0.9);
            else if (VocalGenrePriorRegex().IsMatch(g))
                AddEvidence(0.22, 0.75);
        }

        if (totalWeight <= 0.0) return (null, 0.0);

        double fusedInst = weightedInst / totalWeight;
        if (fusedInst >= 0.72)
        {
            double conf = Math.Clamp(0.76 + (fusedInst - 0.72) * 0.75 + Math.Min(0.06, totalWeight * 0.02), 0.78, 0.95);
            return ("instrumental", conf);
        }
        if (fusedInst <= 0.30)
        {
            double conf = Math.Clamp(0.76 + (0.30 - fusedInst) * 0.75 + Math.Min(0.06, totalWeight * 0.02), 0.78, 0.95);
            return ("vocal", conf);
        }

        return ("unknown", 0.55);
    }

    private static (double? Bpm, string? Bucket, double Confidence) InferTempoMultiModal(
        Track5DContext ctx,
        NativeAudioAnalysisDto? analysis,
        TempoGlossaryEntry? tempoMark)
    {
        double? rustBpm = analysis?.EstimatedBpm is > 25.0f and < 260.0f ? analysis.EstimatedBpm : null;
        double rustConf = analysis?.BpmConfidence is { } bc ? (double)bc : (rustBpm.HasValue ? 0.65 : 0.0);
        double? onlineBpm = ctx.OnlineBpm is >= 40.0 and <= 240.0 ? ctx.OnlineBpm : null;
        double? existingBpm = ctx.ExistingBpm is > 25.0 and < 260.0 ? ctx.ExistingBpm : null;

        // 1. Cross-calibration when both Rust DSP and Online BPM exist
        if (rustBpm.HasValue && onlineBpm.HasValue)
        {
            double r = rustBpm.Value;
            double o = onlineBpm.Value;
            double relDiff = Math.Abs(r - o) / Math.Max(r, o);
            if (relDiff <= 0.07)
            {
                double avg = Math.Round((r + o) * 0.5, 1);
                return (avg, MapBpmToTempoBucket(avg), Math.Clamp(Math.Max(rustConf, 0.88) + 0.06, 0.90, 0.97));
            }

            // Octave-related (2x / 0.5x): disambiguate using classical tempo marking or online reference
            if (Math.Abs(r * 2.0 - o) / o <= 0.08 || Math.Abs(r * 0.5 - o) / o <= 0.08)
            {
                double chosen = tempoMark.HasValue
                    ? (Math.Abs(r - tempoMark.Value.TypicalBpm) < Math.Abs(o - tempoMark.Value.TypicalBpm) ? r : o)
                    : o;
                chosen = Math.Round(chosen, 1);
                return (chosen, MapBpmToTempoBucket(chosen), 0.89);
            }
        }

        // 2. High/medium confidence Rust DSP BPM
        if (rustBpm.HasValue && rustConf >= 0.45)
        {
            double bpm = Math.Round(rustBpm.Value, 1);
            // If classical tempo marking strongly disagrees by an octave, calibrate octave
            if (tempoMark.HasValue)
            {
                double target = tempoMark.Value.TypicalBpm;
                if (Math.Abs(bpm * 0.5 - target) < Math.Abs(bpm - target) * 0.45 && bpm * 0.5 >= 40.0)
                    bpm = Math.Round(bpm * 0.5, 1);
                else if (Math.Abs(bpm * 2.0 - target) < Math.Abs(bpm - target) * 0.45 && bpm * 2.0 <= 210.0)
                    bpm = Math.Round(bpm * 2.0, 1);
            }
            double conf = Math.Clamp(rustConf, 0.65, 0.95);
            return (bpm, MapBpmToTempoBucket(bpm), conf);
        }

        // 3. Online BPM when Rust is beatless / unavailable
        if (onlineBpm.HasValue)
        {
            double bpm = Math.Round(onlineBpm.Value, 1);
            return (bpm, MapBpmToTempoBucket(bpm), 0.86);
        }

        // 4. Existing BPM from tag -> derive bucket
        if (existingBpm.HasValue)
        {
            double bpm = Math.Round(existingBpm.Value, 1);
            return (bpm, MapBpmToTempoBucket(bpm), 0.85);
        }

        // 5. Classical tempo marking -> authoritative TempoBucket without fabricating fake BPM
        if (tempoMark.HasValue)
        {
            return (null, tempoMark.Value.Bucket, 0.84);
        }

        return (null, null, 0.0);
    }

    private static (IReadOnlyList<string> Moods, double Confidence) InferMoodClusters(
        double arousal,
        double valence,
        double tonalStability,
        double brightness,
        double drDb,
        bool isClassical,
        List<ExpressionGlossaryEntry> exprMarks,
        List<(string Mood, double Score)> tagMoods,
        bool hasAudioAnalysis)
    {
        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        void AddMood(string mood, double score)
        {
            if (scores.TryGetValue(mood, out double cur))
                scores[mood] = Math.Min(1.0, Math.Max(cur, score) + 0.05);
            else
                scores[mood] = Math.Min(1.0, score);
        }

        // Explicit classical expression markings & online community mood tags (highest semantic precision)
        foreach (var em in exprMarks)
        {
            AddMood(em.MoodTag, 0.88);
        }
        foreach (var (tm, sc) in tagMoods)
        {
            AddMood(tm, sc);
        }

        // Continuous 5-cluster posteriors in (Arousal, Valence, TonalStability, Brightness) space:
        // 1) calm_relaxed: low arousal + neutral/positive valence
        double sCalm = (1.0 - Math.Clamp((arousal - 0.15) / 0.50, 0.0, 1.0)) * 0.65
            + Math.Clamp((valence - 0.35) / 0.45, 0.0, 1.0) * 0.35;
        if (sCalm >= 0.55) AddMood(tonalStability >= 0.62 ? "Serene" : "Calm", 0.58 + sCalm * 0.28);

        // 2) bright_joyful: medium/high arousal + high valence
        double sBright = Math.Clamp((valence - 0.56) / 0.34, 0.0, 1.0) * 0.65
            + Math.Clamp((arousal - 0.35) / 0.45, 0.0, 1.0) * 0.35;
        if (sBright >= 0.52) AddMood(arousal >= 0.65 ? "Upbeat" : "Cheerful", 0.58 + sBright * 0.30);

        // 3) deep_introspective: low/medium arousal + low valence
        double sDeep = (1.0 - Math.Clamp((valence - 0.15) / 0.38, 0.0, 1.0)) * 0.65
            + (1.0 - Math.Clamp((arousal - 0.25) / 0.50, 0.0, 1.0)) * 0.35;
        if (sDeep >= 0.52) AddMood(valence <= 0.32 ? "Melancholic" : "Contemplative", 0.58 + sDeep * 0.28);

        // 4) warm_romantic: mid-low arousal + moderately warm valence + smooth/lyrical timbre
        double sWarm = (1.0 - Math.Abs(arousal - 0.42) * 2.2) * 0.45
            + (1.0 - Math.Abs(valence - 0.56) * 2.4) * 0.35
            + Math.Clamp((0.55 - brightness) / 0.35, 0.0, 1.0) * 0.20;
        if (sWarm >= 0.52) AddMood(isClassical ? "Lyrical" : "Warm", 0.56 + sWarm * 0.26);

        // 5) high_tension: high arousal (especially with dynamic contrast or dramatic low/mid valence)
        double sTension = Math.Clamp((arousal - 0.58) / 0.34, 0.0, 1.0) * 0.75
            + (valence <= 0.45 ? 0.25 : 0.10);
        if (sTension >= 0.52) AddMood(valence <= 0.42 ? "Dramatic" : "Energetic", 0.60 + sTension * 0.28);

        if (scores.Count == 0)
        {
            if (arousal <= 0.42 && valence >= 0.46) AddMood("Calm", 0.72);
            else if (arousal <= 0.42) AddMood("Contemplative", 0.72);
            else if (arousal >= 0.66) AddMood("Energetic", 0.74);
            else if (valence >= 0.62) AddMood("Cheerful", 0.72);
            else AddMood("Warm", 0.70);
        }

        var top = scores
            .OrderByDescending(kv => kv.Value)
            .Take(2)
            .ToList();

        var moods = new List<string>(top.Count);
        double topScore = top[0].Value;
        moods.Add(top[0].Key);
        if (top.Count > 1 && top[1].Value >= topScore - 0.10 && top[1].Value >= 0.70)
        {
            moods.Add(top[1].Key);
        }

        double conf = hasAudioAnalysis || exprMarks.Count > 0 || tagMoods.Count > 0
            ? Math.Clamp(topScore, 0.72, 0.93)
            : Math.Clamp(topScore * 0.80, 0.55, 0.74);

        return (moods, conf);
    }

    private static TempoGlossaryEntry? MatchClassicalTempoMarking(string lowerText)
    {
        if (string.IsNullOrWhiteSpace(lowerText)) return null;
        foreach (var (pattern, entry) in ClassicalTempoGlossary)
        {
            int searchFrom = 0;
            while (searchFrom <= lowerText.Length - pattern.Length)
            {
                int idx = lowerText.IndexOf(pattern, searchFrom, StringComparison.Ordinal);
                if (idx < 0) break;
                if (IsWordBoundary(lowerText, idx, pattern.Length))
                {
                    return entry;
                }
                searchFrom = idx + 1;
            }
        }
        return null;
    }

    private static List<ExpressionGlossaryEntry> MatchClassicalExpressionMarkings(string lowerText)
    {
        var hits = new List<ExpressionGlossaryEntry>();
        if (string.IsNullOrWhiteSpace(lowerText)) return hits;
        foreach (var (pattern, entry) in ClassicalExpressionGlossary)
        {
            int searchFrom = 0;
            while (searchFrom <= lowerText.Length - pattern.Length)
            {
                int idx = lowerText.IndexOf(pattern, searchFrom, StringComparison.Ordinal);
                if (idx < 0) break;
                if (IsWordBoundary(lowerText, idx, pattern.Length))
                {
                    hits.Add(entry);
                    break;
                }
                searchFrom = idx + 1;
            }
        }
        return hits;
    }

    private static bool IsWordBoundary(string text, int start, int length)
    {
        bool leftOk = start == 0 || !char.IsLetter(text[start - 1]);
        int end = start + length;
        bool rightOk = end >= text.Length || !char.IsLetter(text[end]);
        return leftOk && rightOk;
    }

    [GeneratedRegex(@"\b(?:instrumental|off[\s_-]*vocal|karaoke|no[\s_-]*vocal|piano\s+(?:ver(?:sion)?|solo)|orchestral\s+ver(?:sion)?|lo-?fi)\b|纯音乐|轻音乐|钢琴曲|钢琴版|无人声|古筝|二胡|笛子|吉他独奏", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitInstrumentalTitleRegex();

    [GeneratedRegex(@"\b(?:a\s*cap+el+a|vocal\s+ver(?:sion)?|feat\.|ft\.)\b|人声版|合唱版|演唱版|清唱|独唱|对唱", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitVocalTitleRegex();

    [GeneratedRegex(@"\b(?:opera|aria|choral|choir|chorus|cantata|oratorio|requiem|missa|mass\s+in|stabat\s+mater|magnificat|lied(?:er)?|song\s+cycle|soprano|mezzo[\s-]*soprano|tenor|baritone|countertenor|motet|madrigal|vespers)\b|歌剧|咏叹调|合唱|康塔塔|清唱剧|安魂曲|弥撒|艺术歌曲|女高音|男高音", RegexOptions.IgnoreCase)]
    private static partial Regex ClassicalFormVocalRegex();

    [GeneratedRegex(@"\b(?:symphon(?:y|ie)|concerto|konzert|sonat(?:a|e)|quartet|quintet|sextet|octet|trio|nocturne|etude|étude|prelude|prélude|fugue|toccata|partita|suite|overture|ouvertüre|serenade|divertimento|scherzo|mazurka|polonaise|chamber|solo\s+(?:piano|violin|cello|guitar))\b|交响|协奏|奏鸣|四重奏|五重奏|三重奏|夜曲|练习曲|前奏曲|赋格|室内乐|大提琴|小提琴", RegexOptions.IgnoreCase)]
    private static partial Regex ClassicalFormInstrumentalRegex();

    [GeneratedRegex(@"\b(?:classical|baroque|chamber|orchestral|symphonic)\b|古典|巴洛克", RegexOptions.IgnoreCase)]
    private static partial Regex ClassicalGenreRegex();

    [GeneratedRegex(@"\b(?:ambient|new\s*age|post[\s-]*rock|instrumental|soundtrack|score|minimalism|lo[\s-]*fi|chillhop|easy\s+listening)\b|纯音乐|轻音乐|器乐|新世纪|原声配乐", RegexOptions.IgnoreCase)]
    private static partial Regex InstrumentalGenrePriorRegex();

    [GeneratedRegex(@"\b(?:pop|mandopop|cantopop|c-pop|k-pop|j-pop|rock|metal|punk|hip[\s-]*hop|rap|r&b|soul|funk|folk|country|singer[\s-]*songwriter|ballad|blues|reggae|indie)\b|流行|摇滚|民谣|说唱|嘻哈|爵士人声|情歌", RegexOptions.IgnoreCase)]
    private static partial Regex VocalGenrePriorRegex();

    [GeneratedRegex(@"\b(?:[a-g](?:#|b|[\s-]*sharp|[\s-]*flat)?\s+minor|moll)\b|小调", RegexOptions.IgnoreCase)]
    private static partial Regex MinorKeyRegex();

    [GeneratedRegex(@"\b(?:[a-g](?:#|b|[\s-]*sharp|[\s-]*flat)?\s+major|dur)\b|大调", RegexOptions.IgnoreCase)]
    private static partial Regex MajorKeyRegex();
}
