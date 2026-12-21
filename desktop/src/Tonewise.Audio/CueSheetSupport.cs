using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Wave;
using Tonewise.Interop;

namespace Tonewise.Audio;

public sealed class CueTrackInfo
{
    [JsonPropertyName("track_number")] public int TrackNumber { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("performer")] public string? Performer { get; set; }
    [JsonPropertyName("composer")] public string? Composer { get; set; }
    [JsonPropertyName("file_name")] public string FileName { get; set; } = "";
    [JsonPropertyName("start_frames_75")] public ulong StartFrames75 { get; set; }
    [JsonPropertyName("end_frames_75")] public ulong? EndFrames75 { get; set; }
    [JsonPropertyName("start_ms")] public ulong StartMs { get; set; }
    [JsonPropertyName("end_ms")] public ulong? EndMs { get; set; }
    [JsonPropertyName("isrc")] public string? Isrc { get; set; }
    [JsonPropertyName("replaygain_track_db")] public float? ReplayGainTrackDb { get; set; }
}

public sealed class CueSheetInfo
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("performer")] public string? Performer { get; set; }
    [JsonPropertyName("composer")] public string? Composer { get; set; }
    [JsonPropertyName("genre")] public string? Genre { get; set; }
    [JsonPropertyName("year")] public ushort? Year { get; set; }
    [JsonPropertyName("disc_id")] public string? DiscId { get; set; }
    [JsonPropertyName("replaygain_album_db")] public float? ReplayGainAlbumDb { get; set; }
    [JsonPropertyName("tracks")] public List<CueTrackInfo> Tracks { get; set; } = [];
}

public readonly record struct VirtualTrackRange(
    string AudioFilePath,
    int TrackNumber,
    long StartMs,
    long? EndMs
);

public static class CueSheetParser
{
    public const string VirtualSchemePrefix = "cue://";

    public static CueSheetInfo Parse(string cueText)
    {
        if (string.IsNullOrWhiteSpace(cueText))
        {
            return new CueSheetInfo();
        }
        string json = SymphoniaNativeDecoder.ParseCueJson(cueText);
        return JsonSerializer.Deserialize<CueSheetInfo>(json) ?? new CueSheetInfo();
    }

    public static string FormatVirtualPath(string audioPath, int trackNumber, long startMs, long? endMs) =>
        $"{VirtualSchemePrefix}{audioPath}#track={trackNumber}&start={Math.Max(0, startMs)}"
        + (endMs.HasValue ? $"&end={Math.Max(0, endMs.Value)}" : "");

    public static bool TryParseVirtualPath(string? path, out VirtualTrackRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith(VirtualSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        string body = path[VirtualSchemePrefix.Length..];
        int hashIdx = body.LastIndexOf('#');
        if (hashIdx <= 0) return false;
        string audioPath = body[..hashIdx];
        string query = body[(hashIdx + 1)..];
        int trackNum = 1;
        long startMs = 0;
        long? endMs = null;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq];
            string v = part[(eq + 1)..];
            if (k.Equals("track", StringComparison.OrdinalIgnoreCase) && int.TryParse(v, out int tn))
                trackNum = tn;
            else if (k.Equals("start", StringComparison.OrdinalIgnoreCase) && long.TryParse(v, out long s))
                startMs = Math.Max(0, s);
            else if (k.Equals("end", StringComparison.OrdinalIgnoreCase) && long.TryParse(v, out long e))
                endMs = Math.Max(0, e);
        }
        range = new VirtualTrackRange(audioPath, trackNum, startMs, endMs);
        return true;
    }
}

/// <summary>
/// Frame-accurate range slicer wrapping any <see cref="ISampleProvider"/> for non-Symphonia CUE fallbacks.
/// </summary>
public sealed class BoundedRangeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _inner;
    private readonly long _maxSamples;
    private long _emittedSamples;

    public BoundedRangeSampleProvider(ISampleProvider inner, long startMs, long? endMs)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        int sr = Math.Max(inner.WaveFormat.SampleRate, 1);
        int ch = Math.Max(inner.WaveFormat.Channels, 1);
        if (endMs.HasValue)
        {
            long durMs = Math.Max(0L, endMs.Value - Math.Max(0L, startMs));
            long frames = (long)Math.Round(durMs * (sr / 1000.0));
            _maxSamples = frames * ch;
        }
        else
        {
            _maxSamples = long.MaxValue;
        }
    }

    public WaveFormat WaveFormat => _inner.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        long rem = _maxSamples - _emittedSamples;
        if (rem <= 0) return 0;
        int toRead = (int)Math.Min(count, rem);
        int ch = Math.Max(WaveFormat.Channels, 1);
        toRead -= toRead % ch;
        if (toRead <= 0) return 0;
        int read = _inner.Read(buffer, offset, toRead);
        if (read > 0) _emittedSamples += read;
        return read;
    }
}
