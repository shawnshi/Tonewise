using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NAudio.Wave;
using Tonewise.Audio;
using Tonewise.SyncHost;
using Tonewise.SyncHost.Workbench;
using Xunit;

namespace Tonewise.Desktop.Tests;

public sealed class UserFixesRegressionTests
{
    private sealed class ConstantStereoSampleProvider(float amplitude) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public int FramesRead { get; private set; }

        public int Read(float[] buffer, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                buffer[offset + i] = amplitude;
            }
            FramesRead += count / WaveFormat.Channels;
            return count;
        }
    }

    [Fact]
    public void DspSampleProvider_TransportFadeOut_RampsSmoothlyAndFreezesSourceInSilenceHold()
    {
        var source = new ConstantStereoSampleProvider(0.8f);
        var dsp = new DspSampleProvider(source)
        {
            IsTpdfDitherEnabled = false,
            IsBypassed = true, // Bit-Perfect mode must STILL click-free fade on pause/resume
        };

        // SteadyFull stays strictly bit-exact in bypass
        var steady = new float[20];
        Assert.Equal(20, dsp.Read(steady, 0, steady.Length));
        Assert.Equal(0.8f, steady[0]);
        Assert.Equal(0.8f, steady[19]);
        Assert.Equal(10, source.FramesRead);

        // 15ms @ 48kHz = 720 frames
        dsp.BeginTransportFadeOut(durationMs: 15.0);
        var fadeOutBuf = new float[720 * 2];
        int nOut = dsp.Read(fadeOutBuf, 0, fadeOutBuf.Length);
        Assert.Equal(fadeOutBuf.Length, nOut);

        float prevL = 0.8f;
        for (int frame = 0; frame < 720; frame++)
        {
            float sL = fadeOutBuf[frame * 2];
            float sR = fadeOutBuf[frame * 2 + 1];
            Assert.Equal(sL, sR, 6);
            Assert.True(sL <= prevL + 1e-6f, $"Fade-out must be non-increasing at frame {frame}: prev={prevL}, cur={sL}");
            prevL = sL;
        }
        Assert.Equal(0.0f, fadeOutBuf[^2], 5);
        Assert.Equal(0.0f, fadeOutBuf[^1], 5);

        int framesReadAtFadeEnd = source.FramesRead;
        // Now drain silence hold buffers; source position MUST freeze while outputting zero samples
        var holdBuf = new float[1920 * 2];
        int nHold = dsp.Read(holdBuf, 0, holdBuf.Length);
        Assert.Equal(holdBuf.Length, nHold);
        Assert.All(holdBuf, s => Assert.Equal(0.0f, s));
        Assert.Equal(framesReadAtFadeEnd, source.FramesRead);
        Assert.True(dsp.HasDrainedPauseSilence(1920));

        // Resume fades smoothly up from 0.0f back to 0.8f
        dsp.BeginTransportFadeIn(durationMs: 15.0, startFromZero: true);
        var fadeInBuf = new float[720 * 2];
        int nIn = dsp.Read(fadeInBuf, 0, fadeInBuf.Length);
        Assert.Equal(fadeInBuf.Length, nIn);
        Assert.InRange(fadeInBuf[0], 0.0f, 0.01f);
        float prevIn = fadeInBuf[0];
        for (int frame = 1; frame < 720; frame++)
        {
            float sL = fadeInBuf[frame * 2];
            Assert.True(sL >= prevIn - 1e-6f, $"Fade-in must be non-decreasing at frame {frame}: prev={prevIn}, cur={sL}");
            prevIn = sL;
        }
        Assert.Equal(0.8f, fadeInBuf[^1], 5);
    }

    [Fact]
    public async Task SyncHostServer_DefaultRejectsPhonePlaylistUpload_WritesZeroFiles()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_oneway_pl_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempRoot);
            await using var server = new SyncHostServer(tempRoot, "pc-oneway");
            int port = await server.StartAsync(port: 0, enableMdns: false);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            var pairResp = await http.PostAsJsonAsync("/api/v2/pair", new
            {
                code = server.Store.CurrentPairingCode,
                device_id = "phone-oneway",
                device_name = "Phone",
            });
            pairResp.EnsureSuccessStatusCode();
            using var pairDoc = JsonDocument.Parse(await pairResp.Content.ReadAsStringAsync());
            string token = pairDoc.RootElement.GetProperty("token").GetString()!;
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var resp = await http.PostAsJsonAsync("/api/v1/playlists/merge", new
            {
                playlist_name = "Phone Local List",
                @base = Array.Empty<string>(),
                ours = Array.Empty<string>(),
                theirs = new[] { "Artist/Album/01.flac" },
            });
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

            string playlistsDir = Path.Combine(tempRoot, "Playlists");
            Assert.False(Directory.Exists(playlistsDir));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void AsyncPlaybackOpenCoordinator_PreservesPlayingAndTimelineAcrossTimerTicks_UntilEngineReady()
    {
        var coordinator = new AsyncPlaybackOpenCoordinator();

        var opened = coordinator.BeginTrackOpen(
            trackUid: "trk-playlist-01",
            fullPath: @"D:\Music\Album\01.flac",
            durationMs: 240_000,
            initialSeekFraction: 0.0,
            startPaused: false);

        Assert.True(opened.ExpectedIsPlaying);
        Assert.Equal(240.0, opened.DurationSeconds, 3);
        Assert.Equal(0.0, opened.ClampedPositionSeconds, 3);
        Assert.Equal(0.0, opened.ProgressFraction, 3);

        // Simulate multiple 150ms UI _progressTimer ticks while PlayFile is still opening WASAPI on a worker thread
        for (int tick = 0; tick < 4; tick++)
        {
            Assert.True(coordinator.TryGetPendingForTrack("trk-playlist-01", out var tickSnap));
            Assert.True(tickSnap.ExpectedIsPlaying);
            Assert.Equal(240.0, tickSnap.DurationSeconds, 3);
            Assert.Equal(0.0, tickSnap.ProgressFraction, 3);
        }

        Assert.True(coordinator.TryCaptureExecutionState(opened.RequestGen, out var execState));
        Assert.False(execState.StartPaused);

        // Worker finishes PlayFile and posts completion back to UI context
        Assert.True(coordinator.TryComplete(opened.RequestGen, out var finalState));
        Assert.True(finalState.ExpectedIsPlaying);
        Assert.False(coordinator.TryGetPendingForTrack("trk-playlist-01", out _));
        Assert.False(coordinator.TryComplete(opened.RequestGen, out _));
    }

    [Fact]
    public void AsyncPlaybackOpenCoordinator_LinearizesMidOpenPauseAndSeekIntents()
    {
        var coordinator = new AsyncPlaybackOpenCoordinator();
        var opened = coordinator.BeginTrackOpen(
            trackUid: "trk-playlist-02",
            fullPath: @"D:\Music\Album\02.flac",
            durationMs: 200_000,
            initialSeekFraction: 0.0,
            startPaused: false);

        // Worker captures initial execution parameters and enters blocking PlayFile()
        Assert.True(coordinator.TryCaptureExecutionState(opened.RequestGen, out var execState));
        Assert.False(execState.StartPaused);
        Assert.Equal(0, execState.SeekGeneration);

        // While PlayFile() is in flight, user scrubs to 50s and clicks Pause on the UI thread
        Assert.True(coordinator.TryUpdatePendingSeekSeconds("trk-playlist-02", 50.0, out var afterSeek));
        Assert.Equal(50.0, afterSeek.ClampedPositionSeconds, 3);
        Assert.Equal(0.25, afterSeek.ProgressFraction, 3);

        Assert.True(coordinator.TryTogglePendingPause("trk-playlist-02", out var afterPause));
        Assert.True(afterPause.StartPaused);
        Assert.False(afterPause.ExpectedIsPlaying);

        // UI progress refresh during the window reflects the updated user intent without flicker
        Assert.True(coordinator.TryGetPendingForTrack("trk-playlist-02", out var midTick));
        Assert.False(midTick.ExpectedIsPlaying);
        Assert.Equal(0.25, midTick.ProgressFraction, 3);

        // UI completion callback receives finalState diverging from execState so engine reconciles Pause + Seek
        Assert.True(coordinator.TryComplete(opened.RequestGen, out var finalState));
        Assert.NotEqual(execState.StartPaused, finalState.StartPaused);
        Assert.True(finalState.StartPaused);
        Assert.NotEqual(execState.SeekGeneration, finalState.SeekGeneration);
        Assert.Equal(0.25, finalState.ProgressFraction, 3);
    }

    [Fact]
    public void AsyncPlaybackOpenCoordinator_SupersedesStaleTrackRequests_AndHonorsCancel()
    {
        var coordinator = new AsyncPlaybackOpenCoordinator();
        var first = coordinator.BeginTrackOpen("trk-a", @"D:\Music\a.flac", 180_000, 0.0, startPaused: false);
        var second = coordinator.BeginTrackOpen("trk-b", @"D:\Music\b.flac", 300_000, 0.5, startPaused: false);

        Assert.NotEqual(first.RequestGen, second.RequestGen);
        Assert.False(coordinator.TryCaptureExecutionState(first.RequestGen, out _));
        Assert.False(coordinator.TryComplete(first.RequestGen, out _));
        Assert.False(coordinator.TryGetPendingForTrack("trk-a", out _));

        Assert.True(coordinator.TryGetPendingForTrack("trk-b", out var active));
        Assert.Equal(150.0, active.ClampedPositionSeconds, 3);
        Assert.Equal(0.5, active.ProgressFraction, 3);

        coordinator.CancelPending();
        Assert.False(coordinator.TryGetPendingForTrack("trk-b", out _));
        Assert.False(coordinator.TryComplete(second.RequestGen, out _));
    }

    [Fact]
    public void MainViewModelPlayback_GuardsRefreshProgressDuringAsyncOpen_AndSyncsOnCompletion()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml.cs")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);

        string playbackVmSource = File.ReadAllText(
            Path.Combine(dir!.FullName, "desktop", "src", "Tonewise.Desktop", "ViewModels", "MainViewModel.Playback.cs"));
        string mainWindowSource = File.ReadAllText(
            Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Desktop", "MainWindow.xaml.cs"));

        int guardIdx = playbackVmSource.IndexOf("_openCoordinator.TryGetPendingForTrack(CurrentTrack?.TrackUid, out var pendingOpen)", StringComparison.Ordinal);
        int nullFileCheckIdx = playbackVmSource.IndexOf("if (_engine.CurrentFilePath is null && CurrentTrack is not null)", guardIdx >= 0 ? guardIdx : 0, StringComparison.Ordinal);
        Assert.True(guardIdx >= 0, "RefreshProgress must guard pending async open state.");
        Assert.True(nullFileCheckIdx > guardIdx, "Pending open guard must run before null CurrentFilePath check.");

        Assert.Contains("ReconcilePostOpenEngineIntent(execState, finalState);", playbackVmSource);
        Assert.Contains("PlaybackTimelineSynced?.Invoke();", playbackVmSource);
        Assert.Contains("ViewModel.PlaybackTimelineSynced +=", mainWindowSource);
    }

    private sealed class FakeEndpointVolumeBackend : IAudioEndpointVolumeBackend
    {
        public int HardwareSupportMask { get; init; } =
            HardwareEndpointVolumeController.EndpointHardwareSupportVolume
            | HardwareEndpointVolumeController.EndpointHardwareSupportMute;
        public float MinDb { get; init; } = -96.0f;
        public float MaxDb { get; init; } = 0.0f;
        public float StepDb { get; init; } = 0.125f;
        public float MasterVolumeLevel { get; set; } = -34.2f;
        public bool Mute { get; set; } = true;
        public bool IsDisposed { get; private set; }
        public event Action<bool, float>? ExternalVolumeOrMuteChanged;

        public (float MinDb, float MaxDb, float StepDb) GetVolumeRange() => (MinDb, MaxDb, StepDb);

        public void SimulateOsMuteNotification(bool muted, float levelDb) =>
            ExternalVolumeOrMuteChanged?.Invoke(muted, levelDb);

        public void Dispose() => IsDisposed = true;
    }

    [Fact]
    public void HardwareEndpointVolumeController_PreservesSystemMuteAcrossTrackSwitch_AndUnmutesOnlyWhenExplicit()
    {
        var backend = new FakeEndpointVolumeBackend { Mute = true, MasterVolumeLevel = -20.0f };
        using var ctl = HardwareEndpointVolumeController.CreateForTesting(backend);
        Assert.True(ctl.IsSupported);
        Assert.True(ctl.IsMuteSupported);
        Assert.True(ctl.TryGetMute(out bool initialMute) && initialMute);

        // Passive track switch / stream init (allowUnmute: false) updates attenuation dB WITHOUT clearing OS Mute
        Assert.True(ctl.TrySetMasterVolumeDb(-34.2, muted: false, out float appliedDb, allowUnmute: false));
        Assert.Equal(-34.2f, appliedDb, 2);
        Assert.Equal(-34.2f, backend.MasterVolumeLevel, 2);
        Assert.True(backend.Mute);

        // DoP / toggle-off unity reset (allowUnmute: false) also preserves OS Mute
        Assert.True(ctl.TryResetToUnityDb(allowUnmute: false));
        Assert.Equal(0.0f, backend.MasterVolumeLevel, 2);
        Assert.True(backend.Mute);

        // Explicit user unmute action in Tonewise (allowUnmute: true) clears hardware Mute cleanly
        Assert.True(ctl.TrySetMasterVolumeDb(-28.0, muted: false, out _, allowUnmute: true));
        Assert.False(backend.Mute);
        Assert.Equal(-28.0f, backend.MasterVolumeLevel, 2);

        // Dragging volume slider to -80 dB floor sets hardware Mute, and dragging back up auto-restores ONLY self-floor mute
        Assert.True(ctl.TrySetMasterVolumeDb(-80.0, muted: false, out _, allowUnmute: false));
        Assert.True(backend.Mute);
        Assert.True(ctl.TrySetMasterVolumeDb(-18.0, muted: false, out _, allowUnmute: false));
        Assert.False(backend.Mute);
        Assert.Equal(-18.0f, backend.MasterVolumeLevel, 2);

        // If external OS mute arrives while at -80 dB floor, dragging volume back up must NOT unmute OS mute
        Assert.True(ctl.TrySetMasterVolumeDb(-80.0, muted: false, out _, allowUnmute: false));
        Assert.True(backend.Mute);
        backend.SimulateOsMuteNotification(true, -80.0f);
        Assert.True(ctl.TrySetMasterVolumeDb(-18.0, muted: false, out _, allowUnmute: false));
        Assert.True(backend.Mute);

        // Explicit user unmute clears it again
        Assert.True(ctl.TrySetMasterVolumeDb(-18.0, muted: false, out _, allowUnmute: true));
        Assert.False(backend.Mute);

        // External OS keyboard/taskbar mute notification propagates to subscribers until disposed
        bool? observedOsMute = null;
        ctl.ExternalVolumeOrMuteChanged += (m, _) => observedOsMute = m;
        backend.SimulateOsMuteNotification(true, -28.0f);
        Assert.Equal(true, observedOsMute);

        ctl.Dispose();
        Assert.True(backend.IsDisposed);
        backend.SimulateOsMuteNotification(false, -28.0f);
        Assert.Equal(true, observedOsMute);
    }

    [Fact]
    public void ReplayGainResolver_GuardsQuietClassicalMovementsAndUnverifiedPeakPositiveGains()
    {
        // Pathological quiet classical movement (+46.27 dB track RG, +3.01 dB album RG, tiny 0.0038 peak)
        // in dynamic mix/shuffle (!isAlbumContext) must stay bounded to albumDb + 4.0 dB (+7.01 dB)
        double adagioMixGain = ReplayGainResolver.ResolveGainDb(
            mode: "dynamic",
            trackDb: 46.27,
            albumDb: 3.01,
            isAlbumContext: false,
            preAmpWithTagDb: 0.0,
            preAmpWithoutTagDb: 0.0,
            peakLinear: 0.0038,
            preventClipping: true);
        Assert.Equal(7.01, adagioMixGain, 4);

        // Quiet prelude on a -1.49 dB album (+24.31 dB track RG) in dynamic shuffle caps at -1.49 + 4.0 = +2.51 dB
        double preludeMixGain = ReplayGainResolver.ResolveGainDb(
            mode: "dynamic",
            trackDb: 24.31,
            albumDb: -1.49,
            isAlbumContext: false,
            peakLinear: 0.0427,
            preventClipping: true);
        Assert.Equal(2.51, preludeMixGain, 4);

        // Corrupt extreme positive tag on both track and album caps at MaxPositiveTagGainDb (+9.0 dB)
        double extremeBoth = ReplayGainResolver.ResolveGainDb(
            mode: "album",
            trackDb: 31.51,
            albumDb: 31.51,
            isAlbumContext: true,
            peakLinear: 0.048,
            preventClipping: true);
        Assert.Equal(ReplayGainResolver.MaxPositiveTagGainDb, extremeBoth, 4);

        // Positive RG track missing REPLAYGAIN_TRACK_PEAK caps at +3.0 dB when preventClipping is enabled
        double missingPeakPos = ReplayGainResolver.ResolveGainDb(
            mode: "track",
            trackDb: 8.5,
            albumDb: null,
            isAlbumContext: false,
            peakLinear: null,
            preventClipping: true);
        Assert.Equal(ReplayGainResolver.MaxUnverifiedPeakPositiveGainDb, missingPeakPos, 4);

        // Loudness-war negative gain (-10.72 dB) remains completely unattenuated/exact
        double loudPop = ReplayGainResolver.ResolveGainDb(
            mode: "dynamic",
            trackDb: -10.72,
            albumDb: -9.80,
            isAlbumContext: false,
            peakLinear: 0.999,
            preventClipping: true);
        Assert.Equal(-10.72, loudPop, 4);

        // TargetLufs (-14.0 LUFS = +4.0 dB shift) MUST stay strictly 0.0 dB when mode == "off" (Bit-Perfect)
        Assert.Equal(0.0, ReplayGainResolver.ResolveGainDb(
            mode: "off",
            trackDb: -6.0,
            albumDb: -6.0,
            isAlbumContext: true,
            peakLinear: 0.95,
            preventClipping: true,
            targetLufs: -14.0), 6);

        // TargetLufs (-14.0 LUFS = +4.0 dB shift) MUST still obey peakLinear clipping ceiling (-20*log10(0.99) = +0.0873 dB)
        double lufsPeakClamped = ReplayGainResolver.ResolveGainDb(
            mode: "track",
            trackDb: -2.0,
            albumDb: null,
            isAlbumContext: false,
            peakLinear: 0.99,
            preventClipping: true,
            targetLufs: -14.0);
        Assert.InRange(lufsPeakClamped, 0.085, 0.090);
    }

    [Fact]
    public void ExclusiveFallbackRate_Decimates352k8DxdToSameFamily176k4_AndAvoidsSharedApoFallback()
    {
        var realtekExclusiveRates = new HashSet<int> { 44_100, 48_000, 88_200, 96_000, 176_400, 192_000 };

        // Native supported rates stay bit-perfect 1:1
        Assert.Equal(44_100, HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(44_100, realtekExclusiveRates.Contains));
        Assert.Equal(192_000, HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(192_000, realtekExclusiveRates.Contains));

        // 352.8 kHz DXD/DSD decimates 2:1 to 176.4 kHz (exact 44.1 kHz clock family) instead of 48 kHz Shared APO
        Assert.Equal(176_400, HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(352_800, realtekExclusiveRates.Contains));
        // 384 kHz PCM decimates 2:1 to 192 kHz (exact 48 kHz clock family)
        Assert.Equal(192_000, HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(384_000, realtekExclusiveRates.Contains));

        // 48 kHz-only HDMI exclusive endpoint still stays in Exclusive at 192 kHz rather than falling to Shared
        var hdmi48Only = new HashSet<int> { 48_000, 96_000, 192_000 };
        Assert.Equal(192_000, HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(352_800, hdmi48Only.Contains));
        Assert.Equal(192_000, HighPrecisionResamplerProvider.ResolveExclusiveFallbackRate(44_100, hdmi48Only.Contains));
    }

    [Fact]
    public void LibraryStore_BackfillReplayGainBatch_FillsNullLoudnessWithoutOverwritingExistingTags()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "tw_rg_backfill_" + Guid.NewGuid().ToString("N"));
        try
        {
            string twDir = Path.Combine(tempRoot, ".tonewise");
            Directory.CreateDirectory(twDir);
            string dbPath = Path.Combine(twDir, "manifest.db");

            using (var conn = TonewiseSqlite.OpenReadWrite(dbPath))
            {
                using (var init = conn.CreateCommand())
                {
                    init.CommandText = ManifestSchemaProvider.ManifestSql;
                    init.ExecuteNonQuery();
                }
                ManifestSchemaProvider.EnsureSchemaV3(conn);

                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO tracks (
                        track_uid, audio_frame_blake3, header_size, header_blake3, padding_bytes,
                        rel_path, file_size, mtime_ms, codec, sample_rate_hz, duration_ms, title,
                        artists_json, composers_json, conductors_json,
                        replaygain_track_db, replaygain_peak,
                        dj_scene_json, dj_scene_ts, dj_vocals_ts, dj_energy_ts, tempo_ts, mood_json, mood_ts
                    ) VALUES
                    ('uid-untagged', X'0101010101010101010101010101010101010101010101010101010101010101', 0, X'00', 0,
                     'a.mp3', 1000, 1, 'mp3', 44100, 180000, 'Untagged Pop', '[]', '[]', '[]',
                     NULL, NULL, '[]', 0, 0, 0, 0, '[]', 0),
                    ('uid-tagged', X'0202020202020202020202020202020202020202020202020202020202020202', 0, X'00', 0,
                     'b.flac', 2000, 1, 'flac', 44100, 200000, 'Tagged Track', '[]', '[]', '[]',
                     -7.50, 0.980000, '[]', 0, 0, 0, 0, '[]', 0);
                    """;
                ins.ExecuteNonQuery();
            }

            var store = new Tonewise.Desktop.Services.LibraryStore();
            int updated = store.BackfillReplayGainBatch(
                [
                    ("uid-untagged", -9.34, 0.9942),
                    ("uid-tagged", -2.10, 0.5000),
                ],
                explicitManifestDbPath: dbPath);
            Assert.Equal(1, updated);

            var loaded = store.LoadFromMusicRoot(tempRoot).ToDictionary(t => t.TrackUid, StringComparer.Ordinal);
            Assert.Equal(-9.34, loaded["uid-untagged"].ReplayGainTrackDb!.Value, 2);
            Assert.Equal(0.9942, loaded["uid-untagged"].ReplayGainPeak!.Value, 4);
            Assert.Equal(-7.50, loaded["uid-tagged"].ReplayGainTrackDb!.Value, 2);
            Assert.Equal(0.98, loaded["uid-tagged"].ReplayGainPeak!.Value, 4);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DesktopSettings_PersistsReplayGainTargetLufs_AndClearsStaleAbBypassOnColdRestore()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "tw_cfg_rg_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string cfgPath = Path.Combine(tempDir, "desktop_settings.json");

            var profiles = new Dictionary<string, DesktopDspChainConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["Default"] = new DesktopDspChainConfig(
                    PresetId: DesktopDspPresetId.ClassicalCrossfeed,
                    Enabled: true,
                    GainMatchedBypass: true,
                    CrossfeedEnabled: true),
            };
            var saved = new DesktopUserSettings(
                ReplayGainTargetLufs: -14.0,
                DeviceDspProfilesJson: DesktopDspChainConfig.SerializeDeviceProfileMap(profiles));
            DesktopSettingsStore.Save(saved, cfgPath);

            var loaded = DesktopSettingsStore.Load(cfgPath);
            Assert.Equal(-14.0, loaded.ReplayGainTargetLufs, 4);

            var coldRestoredMap = DesktopDspChainConfig.DeserializeDeviceProfileMap(
                loaded.DeviceDspProfilesJson,
                clearTransientAbBypass: true);
            Assert.False(coldRestoredMap["Default"].GainMatchedBypass);
            Assert.True(coldRestoredMap["Default"].Enabled);
            Assert.True(coldRestoredMap["Default"].CrossfeedEnabled);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HardwareEndpointVolumeController_AttenuationRoundTrip_HandlesZeroAndNonZeroMaxDb()
    {
        var zeroMaxBackend = new FakeEndpointVolumeBackend { MinDb = -96.0f, MaxDb = 0.0f, MasterVolumeLevel = -24.5f, Mute = false };
        using var zeroMaxCtl = HardwareEndpointVolumeController.CreateForTesting(zeroMaxBackend);
        Assert.True(zeroMaxCtl.TryGetAttenuationDb(out double attenZero));
        Assert.Equal(-24.5, attenZero, 2);
        Assert.Equal(-80.0, zeroMaxCtl.ConvertMasterDbToAttenuationDb(-96.0f), 2);
        Assert.Equal(0.0, zeroMaxCtl.ConvertMasterDbToAttenuationDb(3.0f), 2);

        var negMaxBackend = new FakeEndpointVolumeBackend { MinDb = -80.0f, MaxDb = -6.0f, MasterVolumeLevel = -26.0f, Mute = false };
        using var negMaxCtl = HardwareEndpointVolumeController.CreateForTesting(negMaxBackend);
        Assert.True(negMaxCtl.TryGetAttenuationDb(out double attenNeg));
        Assert.Equal(-20.0, attenNeg, 2);
        Assert.Equal(0.0, negMaxCtl.ConvertMasterDbToAttenuationDb(-6.0f), 2);

        var posMaxBackend = new FakeEndpointVolumeBackend { MinDb = -60.0f, MaxDb = 6.0f, MasterVolumeLevel = -15.5f, Mute = false };
        using var posMaxCtl = HardwareEndpointVolumeController.CreateForTesting(posMaxBackend);
        Assert.True(posMaxCtl.TryGetAttenuationDb(out double attenPos));
        Assert.Equal(-15.5, attenPos, 2);
        Assert.Equal(0.0, posMaxCtl.ConvertMasterDbToAttenuationDb(4.0f), 2);
    }

    [Fact]
    public void TonewiseAudioEngine_PassiveTrackSwitchAndUnityLock_NeverOverwritesOsHardwareVolume()
    {
        var backend = new FakeEndpointVolumeBackend { Mute = false, MasterVolumeLevel = -32.5f };
        var ctl = HardwareEndpointVolumeController.CreateForTesting(backend);
        using var engine = new TonewiseAudioEngine();
        using var dsp = new DspSampleProvider(new ConstantStereoSampleProvider(0.1f));

        engine.SetPreferencesBatch(
            preferExclusive: true,
            deviceId: null,
            profile: null,
            replayGainDb: 0.0,
            extendedDsp: new DesktopDspChainConfig(),
            iso226Enabled: false,
            referenceSplDb: 80.0,
            volumeAttenuationDb: 0.0,
            tpdfDitherEnabled: true,
            applyToActiveStream: false,
            useHardwareEndpointVolume: true,
            isVolumeLockedAtUnity: true);

        engine.SetDspForTesting(dsp);
        engine.AttachHardwareVolumeControllerForTesting(ctl, out bool? syncedMute, out double? syncedVol);
        Assert.Null(syncedMute);
        Assert.Null(syncedVol);

        // Passive track-open / ConfigureDspLocked path must never write 0 dB to OS endpoint volume
        engine.ApplyVolumeTargetForTesting(dsp, allowUnmute: false, writeHardwareVolume: false);
        Assert.Equal(-32.5f, backend.MasterVolumeLevel, 2);

        // Even explicit-flagged writes are blocked while Bit-Perfect unity lock is active
        engine.ApplyVolumeTargetForTesting(dsp, allowUnmute: false, writeHardwareVolume: true);
        Assert.Equal(-32.5f, backend.MasterVolumeLevel, 2);
        engine.VolumeAttenuationDb = 0.0;
        Assert.Equal(-32.5f, backend.MasterVolumeLevel, 2);

        // Toggling off UseHardwareEndpointVolume must NOT blast Windows volume back to 100% (0.0 dB)
        engine.SetPreferencesBatch(
            preferExclusive: true,
            deviceId: null,
            profile: null,
            replayGainDb: 0.0,
            extendedDsp: new DesktopDspChainConfig(),
            iso226Enabled: false,
            referenceSplDb: 80.0,
            volumeAttenuationDb: 0.0,
            tpdfDitherEnabled: true,
            applyToActiveStream: false,
            useHardwareEndpointVolume: false,
            isVolumeLockedAtUnity: true);
        Assert.Equal(-32.5f, backend.MasterVolumeLevel, 2);
        engine.SetDspForTesting(null);

        // Source-level invariant: TryResetToUnityDb must not appear inside SetPreferencesBatch
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "desktop", "src", "Tonewise.Audio", "TonewiseAudioEngine.cs")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        string engineSrc = File.ReadAllText(Path.Combine(dir!.FullName, "desktop", "src", "Tonewise.Audio", "TonewiseAudioEngine.cs"));
        int batchStart = engineSrc.IndexOf("public void SetPreferencesBatch(", StringComparison.Ordinal);
        int batchEnd = engineSrc.IndexOf("public void SetFirImpulseFile(", batchStart >= 0 ? batchStart : 0, StringComparison.Ordinal);
        Assert.True(batchStart >= 0 && batchEnd > batchStart);
        Assert.DoesNotContain("TryResetToUnityDb", engineSrc[batchStart..batchEnd]);
    }

    [Fact]
    public void TonewiseAudioEngine_SyncsInitialAndExternalOsHardwareVolume_WithoutResettingOnToggleOff()
    {
        var backend = new FakeEndpointVolumeBackend { Mute = false, MasterVolumeLevel = -27.5f };
        var ctl = HardwareEndpointVolumeController.CreateForTesting(backend);
        using var engine = new TonewiseAudioEngine();
        using var dsp = new DspSampleProvider(new ConstantStereoSampleProvider(0.1f));

        double? lastExternalVol = null;
        engine.ExternalVolumeChanged += v => lastExternalVol = v;

        engine.SetPreferencesBatch(
            preferExclusive: true,
            deviceId: null,
            profile: null,
            replayGainDb: 0.0,
            extendedDsp: new DesktopDspChainConfig(),
            iso226Enabled: false,
            referenceSplDb: 80.0,
            volumeAttenuationDb: 0.0,
            tpdfDitherEnabled: true,
            applyToActiveStream: false,
            useHardwareEndpointVolume: true,
            isVolumeLockedAtUnity: false);

        engine.SetDspForTesting(dsp);
        engine.AttachHardwareVolumeControllerForTesting(ctl, out _, out double? initialSyncedVol);
        Assert.NotNull(initialSyncedVol);
        Assert.Equal(-27.5, initialSyncedVol!.Value, 2);
        Assert.Equal(-27.5, engine.VolumeAttenuationDb, 2);

        // External OS volume wheel / taskbar change updates engine state & fires ExternalVolumeChanged
        backend.MasterVolumeLevel = -19.0f;
        backend.SimulateOsMuteNotification(false, -19.0f);
        Assert.Equal(-19.0, engine.VolumeAttenuationDb, 2);
        Assert.NotNull(lastExternalVol);
        Assert.Equal(-19.0, lastExternalVol!.Value, 2);

        // Passive apply keeps OS hardware at -19.0 dB
        engine.ApplyVolumeTargetForTesting(dsp, allowUnmute: false, writeHardwareVolume: false);
        Assert.Equal(-19.0f, backend.MasterVolumeLevel, 2);

        // Explicit unlocked user volume change writes through to OS hardware
        engine.VolumeAttenuationDb = -14.0;
        Assert.Equal(-14.0f, backend.MasterVolumeLevel, 2);

        // Toggling off UseHardwareEndpointVolume leaves OS hardware untouched at -14.0 dB
        engine.SetPreferencesBatch(
            preferExclusive: true,
            deviceId: null,
            profile: null,
            replayGainDb: 0.0,
            extendedDsp: new DesktopDspChainConfig(),
            iso226Enabled: false,
            referenceSplDb: 80.0,
            volumeAttenuationDb: -14.0,
            tpdfDitherEnabled: true,
            applyToActiveStream: false,
            useHardwareEndpointVolume: false,
            isVolumeLockedAtUnity: false);
        Assert.Equal(-14.0f, backend.MasterVolumeLevel, 2);
        engine.SetDspForTesting(null);
    }
}
