using System.Globalization;

namespace Tonewise.SyncHost.Workbench;

/// <summary>
/// Wire serialization and cycling helpers for desktop Now Playing backdrop modes.
/// </summary>
public static class NowPlayingBackdropModeCodec
{
    public const string ModeAuto = "auto";
    public const string ModeAmbient = "ambient";
    public const string ModeMosaic = "mosaic";
    public const string ModePure = "pure";

    public static string Normalize(string? mode) =>
        mode?.Trim().ToLowerInvariant() switch
        {
            ModeAmbient => ModeAmbient,
            ModeMosaic => ModeMosaic,
            ModePure => ModePure,
            _ => ModeAuto,
        };

    public static string ResolveEffective(string? configuredMode, bool isVinylMode, bool vinylUseAmbientBackdrop)
    {
        string norm = Normalize(configuredMode);
        if (!string.Equals(norm, ModeAuto, StringComparison.Ordinal))
        {
            return norm;
        }
        return isVinylMode
            ? (vinylUseAmbientBackdrop ? ModeAmbient : ModeMosaic)
            : ModeAmbient;
    }

    public static string NextExplicit(string? currentEffectiveOrConfigured) =>
        currentEffectiveOrConfigured?.Trim().ToLowerInvariant() switch
        {
            ModeAmbient => ModeMosaic,
            ModeMosaic => ModePure,
            _ => ModeAmbient,
        };

    public static string DisplayLabel(string? effectiveMode, bool isDarkTheme) =>
        effectiveMode?.Trim().ToLowerInvariant() switch
        {
            ModeMosaic => "背景：拼贴",
            ModePure => isDarkTheme ? "背景：纯黑" : "背景：纯白",
            _ => "背景：光晕",
        };
}

public sealed record NowPlayingWorkMovementInfo<T>(
    T Track,
    int Index,
    string RomanLabel,
    string MovementTitle,
    string DurationDisplay,
    bool IsCurrent,
    bool IsCompleted);

public sealed record NowPlayingMicroTagSeed(
    string Label,
    string Kind,
    string Payload);

public sealed record NowPlayingTelemetrySnapshot(
    string PeakLabel,
    string RgLabel,
    string BufferLabel,
    bool HasAlert,
    string AlertLabel);

public static class NowPlayingWorkMovementResolver
{
    public static string ToRomanNumeral(int number)
    {
        if (number <= 0 || number > 39)
        {
            return number.ToString(CultureInfo.InvariantCulture);
        }

        ReadOnlySpan<(int Value, string Symbol)> map =
        [
            (10, "X"),
            (9, "IX"),
            (5, "V"),
            (4, "IV"),
            (1, "I"),
        ];

        int rem = number;
        Span<char> buf = stackalloc char[16];
        int pos = 0;
        foreach (var (val, sym) in map)
        {
            while (rem >= val)
            {
                for (int i = 0; i < sym.Length && pos < buf.Length; i++)
                {
                    buf[pos++] = sym[i];
                }
                rem -= val;
            }
        }
        return new string(buf[..pos]);
    }

    public static IReadOnlyList<NowPlayingWorkMovementInfo<T>> ResolveMovements<T>(
        T? currentTrack,
        IReadOnlyList<T> workCandidates,
        bool isClassical,
        Func<T, string> uidSelector,
        Func<T, string?> workNameSelector,
        Func<T, string?> albumSelector,
        Func<T, string?> conductorSelector,
        Func<T, string?> albumArtistSelector,
        Func<T, int> discNumberSelector,
        Func<T, int?> movementNumberSelector,
        Func<T, int> trackNumberSelector,
        Func<T, string?> movementNameSelector,
        Func<T, string?> titleSelector,
        Func<T, int> durationMsSelector)
    {
        if (currentTrack is null || !isClassical || workCandidates.Count < 2)
        {
            return [];
        }

        string currentUid = uidSelector(currentTrack);
        string currentWork = (workNameSelector(currentTrack) ?? "").Trim();
        if (string.IsNullOrEmpty(currentWork))
        {
            return [];
        }

        string targetScope = WorkAwareShuffleEngine.BuildAlbumScope(
            albumSelector(currentTrack),
            conductorSelector(currentTrack),
            albumArtistSelector(currentTrack));

        var scoped = new List<T>();
        foreach (var item in workCandidates)
        {
            string itemWork = (workNameSelector(item) ?? "").Trim();
            if (!string.Equals(itemWork, currentWork, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string itemScope = WorkAwareShuffleEngine.BuildAlbumScope(
                albumSelector(item),
                conductorSelector(item),
                albumArtistSelector(item));
            if (string.Equals(itemScope, targetScope, StringComparison.OrdinalIgnoreCase))
            {
                scoped.Add(item);
            }
        }

        if (scoped.Count < 2)
        {
            return [];
        }

        var ordered = scoped
            .DistinctBy(uidSelector, StringComparer.Ordinal)
            .OrderBy(item => { int d = discNumberSelector(item); return d > 0 ? d : int.MaxValue; })
            .ThenBy(item => movementNumberSelector(item) ?? int.MaxValue)
            .ThenBy(item => trackNumberSelector(item) > 0 ? trackNumberSelector(item) : int.MaxValue)
            .ThenBy(item => titleSelector(item) ?? "", StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count < 2)
        {
            return [];
        }

        int currentIdx = ordered.FindIndex(item => string.Equals(uidSelector(item), currentUid, StringComparison.Ordinal));
        if (currentIdx < 0)
        {
            return [];
        }

        var result = new List<NowPlayingWorkMovementInfo<T>>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            int movNum = movementNumberSelector(item) is > 0 and var explicitNum
                ? explicitNum
                : i + 1;
            string roman = ToRomanNumeral(movNum);
            string movTitle = ResolveMovementDisplayTitle(
                movementNameSelector(item),
                titleSelector(item),
                currentWork);
            int durMs = Math.Max(0, durationMsSelector(item));
            string durLabel = FormatCompactDurationMs(durMs);

            result.Add(new NowPlayingWorkMovementInfo<T>(
                Track: item,
                Index: i,
                RomanLabel: roman,
                MovementTitle: movTitle,
                DurationDisplay: durLabel,
                IsCurrent: i == currentIdx,
                IsCompleted: i < currentIdx));
        }

        return result;
    }

    private static string ResolveMovementDisplayTitle(string? movementName, string? rawTitle, string workName)
    {
        string explicitMov = (movementName ?? "").Trim();
        if (!string.IsNullOrEmpty(explicitMov))
        {
            return explicitMov;
        }

        string title = (rawTitle ?? "").Trim();
        if (string.IsNullOrEmpty(title))
        {
            return "Movement";
        }

        var parsed = ClassicalMetadataEngine.SplitWorkAndMovement(title, workName);
        if (!string.IsNullOrWhiteSpace(parsed.Movement))
        {
            return parsed.Movement.Trim();
        }

        if (!string.IsNullOrEmpty(workName)
            && title.StartsWith(workName, StringComparison.OrdinalIgnoreCase)
            && title.Length > workName.Length)
        {
            string stripped = title[workName.Length..].TrimStart(' ', ':', '-', '–', '—', '·', ',');
            if (!string.IsNullOrEmpty(stripped))
            {
                return stripped;
            }
        }

        return title;
    }

    public static string FormatCompactDurationMs(int durationMs)
    {
        int totalSec = Math.Max(0, durationMs / 1000);
        int hours = totalSec / 3600;
        int minutes = (totalSec % 3600) / 60;
        int seconds = totalSec % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:D2}:{seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{seconds:D2}");
    }
}

public static class NowPlayingStageFormatter
{
    public static string BuildEyebrow(
        bool isClassical,
        string? composersDisplay,
        string? genre,
        string? publisher,
        int? year,
        int movementIndexOneBased,
        int movementTotalCount)
    {
        if (isClassical)
        {
            string composer = FirstToken(composersDisplay);
            string baseText = !string.IsNullOrEmpty(composer) ? composer.ToUpperInvariant() : "CLASSICAL WORK";
            if (movementTotalCount >= 2 && movementIndexOneBased > 0)
            {
                return string.Create(CultureInfo.InvariantCulture, $"{baseText} · 乐章 {movementIndexOneBased}/{movementTotalCount}");
            }
            return year is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{baseText} · {year.Value}")
                : baseText;
        }

        string primaryGenre = FirstToken(genre);
        string labelPart = !string.IsNullOrEmpty(primaryGenre)
            ? primaryGenre.ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(publisher) ? publisher.Trim().ToUpperInvariant() : "");
        if (!string.IsNullOrEmpty(labelPart) && year is > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{labelPart} · {year.Value}");
        }
        if (!string.IsNullOrEmpty(labelPart))
        {
            return labelPart;
        }
        return year is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"RECORDED {year.Value}")
            : "NOW PLAYING";
    }

    public static IReadOnlyList<NowPlayingMicroTagSeed> BuildAcousticMicroTags(
        IReadOnlyList<string>? djScenes,
        IReadOnlyList<string>? moods,
        string? djVocals,
        string? djEnergy,
        double? tempoBpm,
        string? publisher,
        int maxCount = 4)
    {
        int cap = Math.Clamp(maxCount, 1, 8);
        var tags = new List<NowPlayingMicroTagSeed>(cap);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw, string kind, string? payload = null)
        {
            if (tags.Count >= cap || string.IsNullOrWhiteSpace(raw)) return;
            string label = raw.Trim();
            if (!seen.Add(label)) return;
            tags.Add(new NowPlayingMicroTagSeed(label, kind, payload ?? label));
        }

        if (djScenes is { Count: > 0 })
        {
            TryAdd(djScenes[0], "scene", djScenes[0].Trim());
        }
        if (moods is { Count: > 0 })
        {
            TryAdd(moods[0], "mood", moods[0].Trim());
        }
        TryAdd(djVocals, "vocals");
        TryAdd(djEnergy, "energy");
        if (tempoBpm is > 20.0 and < 320.0)
        {
            string bpmText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(tempoBpm.Value):0} BPM");
            TryAdd(bpmText, "tempo", bpmText);
        }
        TryAdd(publisher, "publisher");

        return tags;
    }

    public static NowPlayingTelemetrySnapshot FormatSignalChainTelemetry(
        bool hasTrack,
        bool isPlaying,
        double? peakTruePeakDb,
        double? bufferFillRatio,
        long underrunCount,
        long truePeakClipCount,
        double? replayGainTrackDb,
        double? replayGainAlbumDb,
        string? replayGainMode)
    {
        if (!hasTrack)
        {
            return new NowPlayingTelemetrySnapshot(
                PeakLabel: "-- dBTP",
                RgLabel: "RG --",
                BufferLabel: "BUF --",
                HasAlert: false,
                AlertLabel: "");
        }

        string peakLabel = isPlaying && peakTruePeakDb is { } pk && double.IsFinite(pk) && pk > -119.0
            ? string.Create(CultureInfo.InvariantCulture, $"{pk:0.0} dBTP")
            : "-- dBTP";

        double? selectedRg = string.Equals(replayGainMode, "album", StringComparison.OrdinalIgnoreCase)
            ? (replayGainAlbumDb ?? replayGainTrackDb)
            : (replayGainTrackDb ?? replayGainAlbumDb);
        string rgLabel = string.Equals(replayGainMode, "off", StringComparison.OrdinalIgnoreCase)
            ? "RG OFF"
            : (selectedRg is { } rg && double.IsFinite(rg)
                ? string.Create(CultureInfo.InvariantCulture, $"RG {rg:+0.0;-0.0;0.0} dB")
                : "RG --");

        string bufLabel = isPlaying && bufferFillRatio is { } fill && double.IsFinite(fill)
            ? string.Create(CultureInfo.InvariantCulture, $"BUF {Math.Clamp((int)Math.Round(fill * 100.0), 0, 100)}%")
            : "BUF IDLE";

        bool hasAlert = truePeakClipCount > 0 || underrunCount > 0;
        string alertLabel = hasAlert
            ? (truePeakClipCount > 0 && underrunCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"ISP {truePeakClipCount} · XRUN {underrunCount}")
                : (truePeakClipCount > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"ISP {truePeakClipCount}")
                    : string.Create(CultureInfo.InvariantCulture, $"XRUN {underrunCount}")))
            : "";

        return new NowPlayingTelemetrySnapshot(peakLabel, rgLabel, bufLabel, hasAlert, alertLabel);
    }

    public static string FormatQueueRemainingDuration(IEnumerable<int> remainingDurationMs)
    {
        long totalMs = 0;
        foreach (int ms in remainingDurationMs)
        {
            if (ms > 0) totalMs += ms;
        }
        if (totalMs <= 0) return "";
        long totalSec = totalMs / 1000;
        long hours = totalSec / 3600;
        long minutes = (totalSec % 3600) / 60;
        long seconds = totalSec % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"剩余 {hours}:{minutes:D2}:{seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"剩余 {minutes}:{seconds:D2}");
    }

    private static string FirstToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        int comma = raw.IndexOf(',');
        int semi = raw.IndexOf(';');
        int cut = comma >= 0 && semi >= 0
            ? Math.Min(comma, semi)
            : Math.Max(comma, semi);
        return (cut >= 0 ? raw[..cut] : raw).Trim();
    }
}
