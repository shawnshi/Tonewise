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
}
