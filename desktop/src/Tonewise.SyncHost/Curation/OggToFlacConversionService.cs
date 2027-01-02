using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tonewise.Interop;

namespace Tonewise.SyncHost.Curation;

public interface IOggToFlacTranscoder
{
    (bool Success, string? ErrorMessage) TranscodeOggToFlac(
        string sourceOggPath,
        string targetTempFlacPath,
        CancellationToken cancellationToken = default);
}

public interface IConvertedTrackProbeProvider
{
    NativeTrackProbeDto ProbeTrack(string filePath);
    void WriteMissingTags(string filePath, IReadOnlyDictionary<string, string?> updates);
}

public sealed class TonewiseCoreTrackProbeProvider : IConvertedTrackProbeProvider
{
    public NativeTrackProbeDto ProbeTrack(string filePath) =>
        TonewiseCoreClient.ProbeTrack(LongPathHelper.ToExtendedIfLong(filePath));

    public void WriteMissingTags(string filePath, IReadOnlyDictionary<string, string?> updates) =>
        TonewiseCoreClient.WriteAudioTags(LongPathHelper.ToExtendedIfLong(filePath), updates);
}

public sealed class FfmpegOggToFlacTranscoder : IOggToFlacTranscoder
{
    private readonly string _ffmpegPath;

    public FfmpegOggToFlacTranscoder(string? ffmpegExecutablePath = null)
    {
        _ffmpegPath = FindFfmpegExecutable(ffmpegExecutablePath)
            ?? throw new FileNotFoundException("未找到 ffmpeg.exe，无法执行 OGG 到 FLAC 转码。");
    }

    public static string? FindFfmpegExecutable(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        string appLocal = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(appLocal))
            return appLocal;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe");
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entry
                }
            }
        }

        string winSys = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ffmpeg.exe");
        if (File.Exists(winSys))
            return winSys;

        return null;
    }

    public (bool Success, string? ErrorMessage) TranscodeOggToFlac(
        string sourceOggPath,
        string targetTempFlacPath,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return (false, "操作已取消。");

        string cleanSource = LongPathHelper.StripExtendedPrefix(sourceOggPath);
        string cleanTarget = LongPathHelper.StripExtendedPrefix(targetTempFlacPath);

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = false,
            StandardErrorEncoding = Encoding.UTF8,
        };

        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(cleanSource);
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v?");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("flac");
        psi.ArgumentList.Add("-sample_fmt");
        psi.ArgumentList.Add("s16");
        psi.ArgumentList.Add("-compression_level");
        psi.ArgumentList.Add("5");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-map_metadata");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add("-map_metadata:s:a");
        psi.ArgumentList.Add("0:s:a");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("flac");
        psi.ArgumentList.Add(cleanTarget);

        using var process = new Process { StartInfo = psi };
        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null && stderr.Length < 2048)
            {
                stderr.AppendLine(e.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                return (false, "无法启动 ffmpeg 进程。");
            }
            process.BeginErrorReadLine();

            using var reg = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best-effort cancellation kill
                }
            });

            const int timeoutMs = 180_000;
            bool exited = process.WaitForExit(timeoutMs);
            if (!exited)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch { }
                return (false, cancellationToken.IsCancellationRequested ? "操作已取消。" : "ffmpeg 转码超时（180 秒）。");
            }
            if (cancellationToken.IsCancellationRequested)
            {
                return (false, "操作已取消。");
            }

            if (process.ExitCode != 0)
            {
                string errText = stderr.ToString().Trim();
                return (false, string.IsNullOrWhiteSpace(errText)
                    ? $"ffmpeg 退出码 {process.ExitCode}"
                    : errText);
            }

            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}

public enum OggCandidateStatus
{
    Ready,
    TargetFlacAlreadyExists,
    SourceFileMissing,
    PathOutOfBounds,
}

public sealed record OggConversionCandidate(
    string TrackUid,
    string RelPath,
    string FullPath,
    string TargetRelPath,
    string TargetFullPath,
    string Title,
    string ArtistsDisplay,
    string Album,
    long SourceBytes,
    long EstimatedFlacBytes,
    long DurationMs,
    int SampleRateHz,
    int? BitrateKbps,
    OggCandidateStatus Status,
    string StatusNote);

public sealed record OggConversionPlanPreview(
    int TotalOggCount,
    int ReadyCount,
    int CollisionCount,
    int MissingCount,
    long TotalSourceBytes,
    long EstimatedTotalFlacBytes,
    bool FfmpegAvailable,
    string? FfmpegPath,
    IReadOnlyList<OggConversionCandidate> Candidates);

public sealed record OggConversionProgress(
    int CompletedCount,
    int TotalCount,
    string CurrentRelPath,
    string Stage);

public sealed record OggConvertedTrackMapping(
    string OldTrackUid,
    string NewTrackUid,
    string OldRelPath,
    string NewRelPath,
    string NewFullPath,
    long OldBytes,
    long NewBytes);

public sealed record OggConversionFailure(
    string TrackUid,
    string RelPath,
    string Reason);

public sealed record OggConversionResult(
    IReadOnlyList<OggConvertedTrackMapping> Converted,
    IReadOnlyList<OggConversionFailure> SkippedOrFailed,
    long TotalSourceBytesReplaced,
    long TotalFlacBytesWritten,
    bool WasCancelled);

/// <summary>
/// Batch-converts <c>.ogg</c> tracks in the library to lossless <c>.flac</c> containers, verifies decoded
/// probing &amp; metadata retention via <see cref="TonewiseCoreClient"/>, atomically swaps and recycles originals
/// by default, and remaps <c>manifest.db</c>, <c>desktop_state.db</c>, and sync outbox references without
/// losing play counts, ratings, or 5D/classical curation metadata.
/// </summary>
public static class OggToFlacConversionService
{
    private sealed record DbTrackTagRow(
        string TrackUid,
        string RelPath,
        long FileSize,
        long DurationMs,
        int SampleRateHz,
        int? BitrateKbps,
        string Title,
        string Album,
        string AlbumArtist,
        string ArtistsJson,
        string ComposersJson,
        string ConductorsJson,
        string WorkName,
        string MovementName,
        int? MovementNumber,
        int DiscNumber,
        int TrackNumber,
        string Publisher,
        string Genre,
        int? Year,
        double? TempoBpm,
        string MoodJson,
        string DjSceneJson,
        string? DjVocals,
        string? DjEnergy);

    public static OggConversionPlanPreview AnalyzeOggTracks(
        string musicRoot,
        string manifestDbPath,
        string? ffmpegPathOverride = null)
    {
        string? ffmpegPath = FfmpegOggToFlacTranscoder.FindFfmpegExecutable(ffmpegPathOverride);
        if (string.IsNullOrWhiteSpace(musicRoot)
            || string.IsNullOrWhiteSpace(manifestDbPath)
            || !File.Exists(manifestDbPath))
        {
            return new OggConversionPlanPreview(0, 0, 0, 0, 0, 0, ffmpegPath is not null, ffmpegPath, []);
        }

        string normRoot = NormalizeDirectoryPath(musicRoot);
        string rootPrefix = normRoot + Path.DirectorySeparatorChar;
        var rows = LoadOggRows(manifestDbPath);

        var candidates = new List<OggConversionCandidate>(rows.Count);
        foreach (var row in rows)
        {
            string normRel = row.RelPath.Replace('\\', '/').TrimStart('/');
            if (!TryResolveInsideMusicRoot(normRoot, rootPrefix, normRel, out string sourceFull))
            {
                candidates.Add(new OggConversionCandidate(
                    row.TrackUid,
                    normRel,
                    "",
                    BuildTargetFlacRelPath(normRel),
                    "",
                    row.Title,
                    FormatArrayDisplay(row.ArtistsJson),
                    row.Album,
                    row.FileSize,
                    EstimateFlacBytes(row.FileSize, row.DurationMs),
                    row.DurationMs,
                    row.SampleRateHz,
                    row.BitrateKbps,
                    OggCandidateStatus.PathOutOfBounds,
                    "路径越界，已拒绝处理"));
                continue;
            }

            string targetRel = BuildTargetFlacRelPath(normRel);
            string targetFull = Path.GetFullPath(Path.Combine(normRoot, targetRel.Replace('/', Path.DirectorySeparatorChar)));

            long sourceBytes = row.FileSize;
            bool exists = LongPathHelper.FileExists(sourceFull);
            if (exists && sourceBytes <= 0)
            {
                try { sourceBytes = new FileInfo(LongPathHelper.ToExtendedIfLong(sourceFull)).Length; } catch { }
            }

            OggCandidateStatus status;
            string note;
            if (!exists)
            {
                status = OggCandidateStatus.SourceFileMissing;
                note = "源文件缺失";
            }
            else if (LongPathHelper.FileExists(targetFull))
            {
                status = OggCandidateStatus.TargetFlacAlreadyExists;
                note = "同名 .flac 已存在，为避免覆盖将跳过";
            }
            else
            {
                status = OggCandidateStatus.Ready;
                note = "可转换";
            }

            candidates.Add(new OggConversionCandidate(
                row.TrackUid,
                normRel,
                sourceFull,
                targetRel,
                targetFull,
                string.IsNullOrWhiteSpace(row.Title) ? Path.GetFileNameWithoutExtension(normRel) : row.Title,
                FormatArrayDisplay(row.ArtistsJson),
                row.Album,
                sourceBytes,
                EstimateFlacBytes(sourceBytes, row.DurationMs),
                row.DurationMs,
                row.SampleRateHz,
                row.BitrateKbps,
                status,
                note));
        }

        int readyCount = candidates.Count(c => c.Status == OggCandidateStatus.Ready);
        int collisionCount = candidates.Count(c => c.Status == OggCandidateStatus.TargetFlacAlreadyExists);
        int missingCount = candidates.Count(c => c.Status is OggCandidateStatus.SourceFileMissing or OggCandidateStatus.PathOutOfBounds);
        long totalSrc = candidates.Where(c => c.Status == OggCandidateStatus.Ready).Sum(c => Math.Max(0L, c.SourceBytes));
        long totalEst = candidates.Where(c => c.Status == OggCandidateStatus.Ready).Sum(c => Math.Max(0L, c.EstimatedFlacBytes));

        return new OggConversionPlanPreview(
            TotalOggCount: candidates.Count,
            ReadyCount: readyCount,
            CollisionCount: collisionCount,
            MissingCount: missingCount,
            TotalSourceBytes: totalSrc,
            EstimatedTotalFlacBytes: totalEst,
            FfmpegAvailable: ffmpegPath is not null,
            FfmpegPath: ffmpegPath,
            Candidates: candidates);
    }

    public static OggConversionResult ConvertOggTracks(
        string musicRoot,
        string manifestDbPath,
        IReadOnlyCollection<string>? selectedTrackUids = null,
        bool permanentDeleteOriginal = false,
        IOggToFlacTranscoder? transcoder = null,
        IConvertedTrackProbeProvider? probeProvider = null,
        IFileTrashProvider? trashProvider = null,
        SyncOutboxAndPairingStore? syncStore = null,
        IProgress<OggConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(musicRoot)
            || string.IsNullOrWhiteSpace(manifestDbPath)
            || !File.Exists(manifestDbPath))
        {
            return new OggConversionResult([], [], 0, 0, false);
        }

        var activeTranscoder = transcoder ?? new FfmpegOggToFlacTranscoder();
        var activeProbe = probeProvider ?? new TonewiseCoreTrackProbeProvider();
        var activeTrash = trashProvider ?? new WindowsShellFileTrashProvider();

        string normRoot = NormalizeDirectoryPath(musicRoot);
        string rootPrefix = normRoot + Path.DirectorySeparatorChar;
        var rows = LoadOggRows(manifestDbPath);

        if (selectedTrackUids is { Count: > 0 })
        {
            var allow = selectedTrackUids as HashSet<string> ?? new HashSet<string>(selectedTrackUids, StringComparer.Ordinal);
            rows = rows.Where(r => allow.Contains(r.TrackUid)).ToList();
        }
        else if (selectedTrackUids is not null)
        {
            return new OggConversionResult([], [], 0, 0, false);
        }

        var converted = new List<OggConvertedTrackMapping>();
        var failures = new List<OggConversionFailure>();
        long totalOldBytes = 0;
        long totalNewBytes = 0;
        bool wasCancelled = false;

        int total = rows.Count;
        for (int i = 0; i < rows.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                break;
            }

            var row = rows[i];
            string normRel = row.RelPath.Replace('\\', '/').TrimStart('/');
            progress?.Report(new OggConversionProgress(i, total, normRel, "正在转码校验..."));

            if (!TryResolveInsideMusicRoot(normRoot, rootPrefix, normRel, out string sourceFull))
            {
                failures.Add(new OggConversionFailure(row.TrackUid, normRel, "路径越界，已拒绝处理。"));
                continue;
            }

            if (!LongPathHelper.FileExists(sourceFull))
            {
                failures.Add(new OggConversionFailure(row.TrackUid, normRel, "源 .ogg 文件已不存在。"));
                continue;
            }

            string targetRel = BuildTargetFlacRelPath(normRel);
            if (!TryResolveInsideMusicRoot(normRoot, rootPrefix, targetRel, out string targetFull))
            {
                failures.Add(new OggConversionFailure(row.TrackUid, normRel, "目标 .flac 路径越界，已拒绝处理。"));
                continue;
            }

            if (LongPathHelper.FileExists(targetFull))
            {
                failures.Add(new OggConversionFailure(row.TrackUid, normRel, "目标同名 .flac 文件已存在，跳过以避免覆盖。"));
                continue;
            }

            long oldBytes = row.FileSize;
            try
            {
                oldBytes = new FileInfo(LongPathHelper.ToExtendedIfLong(sourceFull)).Length;
            }
            catch
            {
                // Non-fatal size lookup fallback
            }

            string parentDir = Path.GetDirectoryName(sourceFull) ?? normRoot;
            string stem = Path.GetFileNameWithoutExtension(sourceFull);
            string shortGuid = Guid.NewGuid().ToString("N")[..8];
            string shortStem = stem.Length > 120 ? stem[..120] : stem;
            string tempFlacPath = Path.Combine(parentDir, $"{shortStem}.twtmp.{shortGuid}.flac");
            if (tempFlacPath.Length > 240)
            {
                tempFlacPath = Path.Combine(parentDir, $"ogg.twtmp.{shortGuid}.flac");
            }

            bool targetMovedToFinal = false;
            try
            {
                var (txOk, txErr) = activeTranscoder.TranscodeOggToFlac(sourceFull, tempFlacPath, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }
                if (!txOk)
                {
                    failures.Add(new OggConversionFailure(row.TrackUid, normRel, $"转码失败：{txErr ?? "未知错误"}"));
                    continue;
                }

                if (!LongPathHelper.FileExists(tempFlacPath))
                {
                    failures.Add(new OggConversionFailure(row.TrackUid, normRel, "转码后未生成输出文件。"));
                    continue;
                }

                long tempSize = new FileInfo(LongPathHelper.ToExtendedIfLong(tempFlacPath)).Length;
                if (tempSize <= 0)
                {
                    failures.Add(new OggConversionFailure(row.TrackUid, normRel, "生成的 FLAC 文件为空。"));
                    continue;
                }

                NativeTrackProbeDto probe = activeProbe.ProbeTrack(tempFlacPath);
                if (probe.SampleRateHz == 0 || probe.DurationMs == 0 || string.IsNullOrWhiteSpace(probe.AudioFrameBlake3Hex))
                {
                    failures.Add(new OggConversionFailure(row.TrackUid, normRel, "输出 FLAC 探测校验失败，已保留原 .ogg 文件。"));
                    continue;
                }

                var missingTags = BuildMissingTagUpdates(row, probe);
                if (missingTags.Count > 0)
                {
                    activeProbe.WriteMissingTags(tempFlacPath, missingTags);
                    probe = activeProbe.ProbeTrack(tempFlacPath);
                    if (probe.SampleRateHz == 0 || probe.DurationMs == 0 || string.IsNullOrWhiteSpace(probe.AudioFrameBlake3Hex))
                    {
                        failures.Add(new OggConversionFailure(row.TrackUid, normRel, "回补标签后 FLAC 校验失败，已保留原 .ogg 文件。"));
                        continue;
                    }
                }

                if (!TryParseHex32(probe.AudioFrameBlake3Hex, out byte[] afBytes))
                {
                    failures.Add(new OggConversionFailure(row.TrackUid, normRel, "输出 FLAC 指纹格式无效，已保留原 .ogg 文件。"));
                    continue;
                }

                byte[] hbBytes = TryParseHex32(probe.HeaderBlake3Hex, out byte[] parsedHb)
                    ? parsedHb
                    : new byte[32];

                string newTrackUid = probe.AudioFrameBlake3Hex.ToLowerInvariant();
                if (HasManifestUidOrHashCollision(manifestDbPath, row.TrackUid, newTrackUid, afBytes))
                {
                    failures.Add(new OggConversionFailure(row.TrackUid, normRel, "曲库中已存在相同音频指纹的曲目，跳过以避免索引冲突。"));
                    continue;
                }

                string sourceBak = $"{sourceFull}.twbak.{Guid.NewGuid():N}";
                bool sourceMovedToBak = false;
                bool manifestUpdated = false;
                try
                {
                    // Step A: Preserve original .ogg as same-directory rollback backup before moving FLAC into place.
                    File.Move(LongPathHelper.ToExtendedPath(sourceFull), LongPathHelper.ToExtendedPath(sourceBak));
                    sourceMovedToBak = true;

                    // Step B: Place verified FLAC at final path
                    File.Move(LongPathHelper.ToExtendedPath(tempFlacPath), LongPathHelper.ToExtendedPath(targetFull));
                    targetMovedToFinal = true;

                    long newBytes = new FileInfo(LongPathHelper.ToExtendedIfLong(targetFull)).Length;
                    long mtimeMs = new DateTimeOffset(File.GetLastWriteTimeUtc(LongPathHelper.ToExtendedIfLong(targetFull))).ToUnixTimeMilliseconds();
                    int bitDepth = probe.BitDepth is > 0 ? (int)probe.BitDepth.Value : 16;
                    int? bitrateKbps = probe.BitrateKbps is > 0 ? (int)probe.BitrateKbps.Value : null;

                    // Step C: Recycle or delete the parked original backup BEFORE committing DB/state mappings,
                    // so recycle failures roll back cleanly to the untouched .ogg and original DB rows.
                    var (delOk, delErr) = permanentDeleteOriginal
                        ? activeTrash.DeleteFilePermanently(sourceBak)
                        : activeTrash.RecycleFile(sourceBak);
                    if (!delOk)
                    {
                        if (targetMovedToFinal && LongPathHelper.FileExists(targetFull))
                            try { File.Delete(LongPathHelper.ToExtendedPath(targetFull)); } catch { }
                        if (sourceMovedToBak && LongPathHelper.FileExists(sourceBak) && !LongPathHelper.FileExists(sourceFull))
                            try { File.Move(LongPathHelper.ToExtendedPath(sourceBak), LongPathHelper.ToExtendedPath(sourceFull)); } catch { }
                        failures.Add(new OggConversionFailure(row.TrackUid, normRel, $"移除原 .ogg 失败（{delErr ?? "文件被占用"}），已回滚新 FLAC。"));
                        continue;
                    }

                    // Step D: Update manifest.db and remap state/sync references immediately per track
                    // so mid-batch crashes never leave dangling UIDs.
                    UpdateManifestRowToFlac(
                        manifestDbPath: manifestDbPath,
                        oldTrackUid: row.TrackUid,
                        newTrackUid: newTrackUid,
                        audioFrameBlake3: afBytes,
                        headerSize: (long)probe.HeaderSize,
                        headerBlake3: hbBytes,
                        paddingBytes: (long)probe.PaddingBytes,
                        newRelPath: targetRel,
                        fileSize: newBytes,
                        mtimeMs: mtimeMs,
                        sampleRateHz: (int)probe.SampleRateHz,
                        bitDepth: bitDepth,
                        bitrateKbps: bitrateKbps,
                        durationMs: (long)probe.DurationMs);
                    manifestUpdated = true;

                    var singleMap = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [row.TrackUid] = newTrackUid,
                    };
                    string stateDbPath = DesktopStateStore.ResolveStateDbPath(manifestDbPath);
                    DesktopStateStore.RemapTrackUids(stateDbPath, singleMap);
                    syncStore?.RemapTrackUids(singleMap);
                    UpdateKnownSkipsAfterConversion(manifestDbPath, [normRel], singleMap);

                    converted.Add(new OggConvertedTrackMapping(
                        OldTrackUid: row.TrackUid,
                        NewTrackUid: newTrackUid,
                        OldRelPath: normRel,
                        NewRelPath: targetRel,
                        NewFullPath: targetFull,
                        OldBytes: oldBytes,
                        NewBytes: newBytes));
                    totalOldBytes += oldBytes;
                    totalNewBytes += newBytes;
                }
                catch (OperationCanceledException)
                {
                    if (!manifestUpdated)
                    {
                        if (targetMovedToFinal && LongPathHelper.FileExists(targetFull))
                            try { File.Delete(LongPathHelper.ToExtendedPath(targetFull)); } catch { }
                        if (sourceMovedToBak && LongPathHelper.FileExists(sourceBak) && !LongPathHelper.FileExists(sourceFull))
                            try { File.Move(LongPathHelper.ToExtendedPath(sourceBak), LongPathHelper.ToExtendedPath(sourceFull)); } catch { }
                    }
                    throw;
                }
                catch
                {
                    if (!manifestUpdated)
                    {
                        if (targetMovedToFinal && LongPathHelper.FileExists(targetFull))
                            try { File.Delete(LongPathHelper.ToExtendedPath(targetFull)); } catch { }
                        if (sourceMovedToBak && LongPathHelper.FileExists(sourceBak) && !LongPathHelper.FileExists(sourceFull))
                            try { File.Move(LongPathHelper.ToExtendedPath(sourceBak), LongPathHelper.ToExtendedPath(sourceFull)); } catch { }
                    }
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                break;
            }
            catch (Exception ex)
            {
                if (targetMovedToFinal && LongPathHelper.FileExists(sourceFull) && LongPathHelper.FileExists(targetFull))
                {
                    try { File.Delete(LongPathHelper.ToExtendedPath(targetFull)); } catch { }
                }
                failures.Add(new OggConversionFailure(row.TrackUid, normRel, ex.Message));
            }
            finally
            {
                try
                {
                    if (LongPathHelper.FileExists(tempFlacPath))
                    {
                        File.Delete(LongPathHelper.ToExtendedPath(tempFlacPath));
                    }
                }
                catch
                {
                    // Best-effort temp cleanup
                }
            }
        }

        // Remove redundant post-loop remap (now executed immediately per track inside the transaction loop)
        progress?.Report(new OggConversionProgress(total, total, "", "完成收尾索引映射..."));

        return new OggConversionResult(
            Converted: converted,
            SkippedOrFailed: failures,
            TotalSourceBytesReplaced: totalOldBytes,
            TotalFlacBytesWritten: totalNewBytes,
            WasCancelled: wasCancelled);
    }

    private static Dictionary<string, string?> BuildMissingTagUpdates(DbTrackTagRow row, NativeTrackProbeDto probe)
    {
        var updates = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(probe.Title) && !string.IsNullOrWhiteSpace(row.Title))
            updates["title"] = row.Title;
        if (string.IsNullOrWhiteSpace(probe.Album) && !string.IsNullOrWhiteSpace(row.Album))
            updates["album"] = row.Album;
        if (string.IsNullOrWhiteSpace(probe.AlbumArtist) && !string.IsNullOrWhiteSpace(row.AlbumArtist))
            updates["album_artist"] = row.AlbumArtist;
        if ((probe.Artists is null || probe.Artists.Count == 0) && HasNonEmptyJsonArray(row.ArtistsJson))
            updates["artists_json"] = row.ArtistsJson;
        if ((probe.Composers is null || probe.Composers.Count == 0) && HasNonEmptyJsonArray(row.ComposersJson))
            updates["composers_json"] = row.ComposersJson;
        if ((probe.Conductors is null || probe.Conductors.Count == 0) && HasNonEmptyJsonArray(row.ConductorsJson))
            updates["conductors_json"] = row.ConductorsJson;
        if (string.IsNullOrWhiteSpace(probe.WorkName) && !string.IsNullOrWhiteSpace(row.WorkName))
            updates["work_name"] = row.WorkName;
        if (string.IsNullOrWhiteSpace(probe.MovementName) && !string.IsNullOrWhiteSpace(row.MovementName))
            updates["movement_name"] = row.MovementName;
        if (probe.MovementNumber is null or <= 0 && row.MovementNumber is > 0)
            updates["movement_number"] = row.MovementNumber.Value.ToString(CultureInfo.InvariantCulture);
        if (probe.DiscNumber == 0 && row.DiscNumber > 0)
            updates["disc_number"] = row.DiscNumber.ToString(CultureInfo.InvariantCulture);
        if (probe.TrackNumber == 0 && row.TrackNumber > 0)
            updates["track_number"] = row.TrackNumber.ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(probe.Publisher) && !string.IsNullOrWhiteSpace(row.Publisher))
            updates["publisher"] = row.Publisher;
        if (string.IsNullOrWhiteSpace(probe.Genre) && !string.IsNullOrWhiteSpace(row.Genre))
            updates["genre"] = row.Genre;
        if (probe.Year is null or <= 0 && row.Year is > 0)
            updates["year"] = row.Year.Value.ToString(CultureInfo.InvariantCulture);
        if (probe.TempoBpm is null or <= 0 && row.TempoBpm is > 0)
            updates["tempo_bpm"] = row.TempoBpm.Value.ToString("0.0", CultureInfo.InvariantCulture);
        if ((probe.Moods is null || probe.Moods.Count == 0) && HasNonEmptyJsonArray(row.MoodJson))
            updates["mood_json"] = row.MoodJson;
        if ((probe.DjScene is null || probe.DjScene.Count == 0) && HasNonEmptyJsonArray(row.DjSceneJson))
            updates["dj_scene_json"] = row.DjSceneJson;
        if (string.IsNullOrWhiteSpace(probe.DjVocals) && !string.IsNullOrWhiteSpace(row.DjVocals))
            updates["dj_vocals"] = row.DjVocals;
        if (string.IsNullOrWhiteSpace(probe.DjEnergy) && !string.IsNullOrWhiteSpace(row.DjEnergy))
            updates["dj_energy"] = row.DjEnergy;

        return updates;
    }

    private static List<DbTrackTagRow> LoadOggRows(string manifestDbPath)
    {
        var list = new List<DbTrackTagRow>();
        using var conn = TonewiseSqlite.OpenReadOnly(manifestDbPath);
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(tracks);";
            using var pr = pragma.ExecuteReader();
            while (pr.Read())
            {
                if (!pr.IsDBNull(1)) cols.Add(pr.GetString(1));
            }
        }
        if (!cols.Contains("track_uid") || !cols.Contains("rel_path"))
            return list;

        string Col(string name, string fallback) => cols.Contains(name) ? name : $"{fallback} AS {name}";

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT
                track_uid,
                rel_path,
                {Col("file_size", "0")},
                {Col("duration_ms", "0")},
                {Col("sample_rate_hz", "0")},
                {Col("bitrate_kbps", "NULL")},
                {Col("title", "''")},
                {Col("album", "''")},
                {Col("album_artist", "''")},
                {Col("artists_json", "'[]'")},
                {Col("composers_json", "'[]'")},
                {Col("conductors_json", "'[]'")},
                {Col("work_name", "''")},
                {Col("movement_name", "''")},
                {Col("movement_number", "NULL")},
                {Col("disc_number", "0")},
                {Col("track_number", "0")},
                {Col("publisher", "''")},
                {Col("genre", "''")},
                {Col("year", "NULL")},
                {Col("tempo_bpm", "NULL")},
                {Col("mood_json", "'[]'")},
                {Col("dj_scene_json", "'[]'")},
                {Col("dj_vocals", "NULL")},
                {Col("dj_energy", "NULL")}
            FROM tracks
            WHERE lower(rel_path) LIKE '%.ogg'
            ORDER BY rel_path;
            """;

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string rel = r.IsDBNull(1) ? "" : r.GetString(1).Replace('\\', '/').TrimStart('/');
            if (!rel.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
                continue;

            list.Add(new DbTrackTagRow(
                TrackUid: r.GetString(0),
                RelPath: rel,
                FileSize: r.IsDBNull(2) ? 0 : r.GetInt64(2),
                DurationMs: r.IsDBNull(3) ? 0 : r.GetInt64(3),
                SampleRateHz: r.IsDBNull(4) ? 0 : r.GetInt32(4),
                BitrateKbps: r.IsDBNull(5) ? null : r.GetInt32(5),
                Title: r.IsDBNull(6) ? "" : r.GetString(6),
                Album: r.IsDBNull(7) ? "" : r.GetString(7),
                AlbumArtist: r.IsDBNull(8) ? "" : r.GetString(8),
                ArtistsJson: r.IsDBNull(9) ? "[]" : r.GetString(9),
                ComposersJson: r.IsDBNull(10) ? "[]" : r.GetString(10),
                ConductorsJson: r.IsDBNull(11) ? "[]" : r.GetString(11),
                WorkName: r.IsDBNull(12) ? "" : r.GetString(12),
                MovementName: r.IsDBNull(13) ? "" : r.GetString(13),
                MovementNumber: r.IsDBNull(14) ? null : r.GetInt32(14),
                DiscNumber: r.IsDBNull(15) ? 0 : r.GetInt32(15),
                TrackNumber: r.IsDBNull(16) ? 0 : r.GetInt32(16),
                Publisher: r.IsDBNull(17) ? "" : r.GetString(17),
                Genre: r.IsDBNull(18) ? "" : r.GetString(18),
                Year: r.IsDBNull(19) ? null : r.GetInt32(19),
                TempoBpm: r.IsDBNull(20) ? null : r.GetDouble(20),
                MoodJson: r.IsDBNull(21) ? "[]" : r.GetString(21),
                DjSceneJson: r.IsDBNull(22) ? "[]" : r.GetString(22),
                DjVocals: r.IsDBNull(23) ? null : r.GetString(23),
                DjEnergy: r.IsDBNull(24) ? null : r.GetString(24)));
        }

        return list;
    }

    private static bool HasManifestUidOrHashCollision(
        string manifestDbPath,
        string oldTrackUid,
        string newTrackUid,
        byte[] newAudioFrameBlake3)
    {
        using var conn = TonewiseSqlite.OpenReadOnly(manifestDbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1
            FROM tracks
            WHERE track_uid <> $oldUid
              AND (track_uid = $newUid OR audio_frame_blake3 = $af)
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$oldUid", oldTrackUid);
        cmd.Parameters.AddWithValue("$newUid", newTrackUid);
        cmd.Parameters.AddWithValue("$af", newAudioFrameBlake3);
        return cmd.ExecuteScalar() is not null;
    }

    private static void UpdateManifestRowToFlac(
        string manifestDbPath,
        string oldTrackUid,
        string newTrackUid,
        byte[] audioFrameBlake3,
        long headerSize,
        byte[] headerBlake3,
        long paddingBytes,
        string newRelPath,
        long fileSize,
        long mtimeMs,
        int sampleRateHz,
        int bitDepth,
        int? bitrateKbps,
        long durationMs)
    {
        using var conn = TonewiseSqlite.OpenReadWrite(manifestDbPath);
        using var tx = TonewiseSqlite.BeginImmediateTransaction(conn);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE tracks
            SET track_uid = $newUid,
                audio_frame_blake3 = $af,
                header_size = $hsz,
                header_blake3 = $hb,
                padding_bytes = $pad,
                rel_path = $rel,
                file_size = $fsz,
                mtime_ms = $mt,
                codec = 'flac',
                sample_rate_hz = $sr,
                bit_depth = $bd,
                bitrate_kbps = $br,
                duration_ms = $dur,
                waveform_offset = NULL
            WHERE track_uid = $oldUid;
            """;
        cmd.Parameters.AddWithValue("$newUid", newTrackUid);
        cmd.Parameters.AddWithValue("$af", audioFrameBlake3);
        cmd.Parameters.AddWithValue("$hsz", headerSize);
        cmd.Parameters.AddWithValue("$hb", headerBlake3);
        cmd.Parameters.AddWithValue("$pad", paddingBytes);
        cmd.Parameters.AddWithValue("$rel", newRelPath);
        cmd.Parameters.AddWithValue("$fsz", fileSize);
        cmd.Parameters.AddWithValue("$mt", mtimeMs);
        cmd.Parameters.AddWithValue("$sr", sampleRateHz);
        cmd.Parameters.AddWithValue("$bd", bitDepth);
        cmd.Parameters.AddWithValue("$br", bitrateKbps.HasValue ? bitrateKbps.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$dur", durationMs);
        cmd.Parameters.AddWithValue("$oldUid", oldTrackUid);

        int affected = cmd.ExecuteNonQuery();
        if (affected == 0)
            throw new InvalidOperationException($"未能定位原索引记录 ({oldTrackUid})。");

        tx.Commit();
    }

    private static void UpdateKnownSkipsAfterConversion(
        string manifestDbPath,
        IReadOnlyCollection<string> removedOldRelPaths,
        IReadOnlyDictionary<string, string> uidMap)
    {
        string skipsPath = Path.Combine(Path.GetDirectoryName(manifestDbPath) ?? ".", "scan_known_skips.json");
        if (!File.Exists(skipsPath))
            return;

        try
        {
            var removedSet = removedOldRelPaths.Select(r => r.Replace('\\', '/').TrimStart('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            using var doc = JsonDocument.Parse(File.ReadAllText(skipsPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return;

            var kept = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            bool modified = false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string normRel = prop.Name.Replace('\\', '/').TrimStart('/');
                if (removedSet.Contains(normRel))
                {
                    modified = true;
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.Object
                    && prop.Value.TryGetProperty("CanonicalTrackUid", out var cuEl)
                    && cuEl.ValueKind == JsonValueKind.String)
                {
                    string oldCanon = cuEl.GetString() ?? "";
                    if (uidMap.TryGetValue(oldCanon, out string? newCanon))
                    {
                        long fs = prop.Value.TryGetProperty("FileSize", out var fEl) && fEl.TryGetInt64(out long fv) ? fv : 0;
                        long mt = prop.Value.TryGetProperty("MtimeMs", out var mEl) && mEl.TryGetInt64(out long mv) ? mv : 0;
                        string reason = prop.Value.TryGetProperty("Reason", out var rEl) && rEl.ValueKind == JsonValueKind.String
                            ? rEl.GetString() ?? "duplicate_audio"
                            : "duplicate_audio";
                        kept[prop.Name] = new { FileSize = fs, MtimeMs = mt, Reason = reason, CanonicalTrackUid = newCanon };
                        modified = true;
                        continue;
                    }
                }

                kept[prop.Name] = prop.Value.Clone();
            }

            if (!modified)
                return;

            if (kept.Count == 0)
            {
                File.Delete(skipsPath);
            }
            else
            {
                File.WriteAllText(skipsPath, JsonSerializer.Serialize(kept, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch
        {
            // Non-fatal: optimization cache can be rebuilt cleanly
        }
    }

    private static string BuildTargetFlacRelPath(string normOggRelPath)
    {
        if (normOggRelPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
        {
            return normOggRelPath[..^4] + ".flac";
        }
        return normOggRelPath + ".flac";
    }

    private static long EstimateFlacBytes(long sourceOggBytes, long durationMs)
    {
        long byDuration = durationMs > 0 ? durationMs * 110L : 0; // ~880 kbps rough CD-quality FLAC estimate
        return Math.Max(Math.Max(0L, sourceOggBytes) * 4L, byDuration);
    }

    private static bool TryParseHex32(string? hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 64)
            return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return bytes.Length == 32;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasNonEmptyJsonArray(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return false;
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return list is { Count: > 0 };
        }
        catch
        {
            return false;
        }
    }

    private static string FormatArrayDisplay(string json)
    {
        if (!HasNonEmptyJsonArray(json)) return "";
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(json);
            return list is { Count: > 0 } ? string.Join(" / ", list.Where(s => !string.IsNullOrWhiteSpace(s))) : "";
        }
        catch
        {
            return "";
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        string full = Path.GetFullPath(LongPathHelper.StripExtendedPrefix(path));
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return full;
        return full.TrimEnd('\\', '/');
    }

    private static bool TryResolveInsideMusicRoot(string normRoot, string rootPrefix, string normRel, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(normRel))
            return false;
        if (normRel.StartsWith("../", StringComparison.Ordinal)
            || string.Equals(normRel, "..", StringComparison.Ordinal)
            || normRel.StartsWith(".tonewise/", StringComparison.OrdinalIgnoreCase)
            || normRel.Equals(".tonewise", StringComparison.OrdinalIgnoreCase)
            || normRel.StartsWith("Playlists/", StringComparison.OrdinalIgnoreCase)
            || normRel.Equals("Playlists", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            string candidate = Path.GetFullPath(Path.Combine(normRoot, normRel.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return false;
            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
