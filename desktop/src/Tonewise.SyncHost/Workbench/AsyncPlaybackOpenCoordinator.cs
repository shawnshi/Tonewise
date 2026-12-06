namespace Tonewise.SyncHost.Workbench;

public readonly record struct PendingPlaybackOpenState(
    long RequestGen,
    string TrackUid,
    string FullPath,
    double DurationSeconds,
    double TargetPositionSeconds,
    double TargetSeekFraction,
    bool UseExplicitPosition,
    bool StartPaused,
    long SeekGeneration)
{
    public bool ExpectedIsPlaying => !StartPaused;

    public double ClampedPositionSeconds =>
        DurationSeconds > 0
            ? Math.Clamp(TargetPositionSeconds, 0.0, DurationSeconds)
            : Math.Max(0.0, TargetPositionSeconds);

    public double ProgressFraction =>
        DurationSeconds > 0
            ? Math.Clamp(ClampedPositionSeconds / DurationSeconds, 0.0, 1.0)
            : Math.Clamp(TargetSeekFraction, 0.0, 1.0);
}

/// <summary>
/// Serializes optimistic UI playback state while <c>TonewiseAudioEngine.PlayFile</c> opens WASAPI/ASIO
/// asynchronously on a worker thread, preventing the 150ms UI progress timer from clobbering
/// <c>IsPlaying</c> back to <c>false</c> and stopping itself before audio output starts.
/// </summary>
public sealed class AsyncPlaybackOpenCoordinator
{
    private readonly Lock _gate = new();
    private long _requestGen;
    private PendingPlaybackOpenState? _pending;

    public long CurrentRequestGen
    {
        get
        {
            lock (_gate)
            {
                return _requestGen;
            }
        }
    }

    public PendingPlaybackOpenState BeginTrackOpen(
        string trackUid,
        string fullPath,
        int durationMs,
        double initialSeekFraction,
        bool startPaused)
    {
        lock (_gate)
        {
            long gen = ++_requestGen;
            double durSec = Math.Max(0.0, durationMs / 1000.0);
            double clampedFrac = double.IsFinite(initialSeekFraction) ? Math.Clamp(initialSeekFraction, 0.0, 1.0) : 0.0;
            double posSec = durSec * clampedFrac;
            var state = new PendingPlaybackOpenState(
                RequestGen: gen,
                TrackUid: trackUid ?? "",
                FullPath: fullPath ?? "",
                DurationSeconds: durSec,
                TargetPositionSeconds: posSec,
                TargetSeekFraction: clampedFrac,
                UseExplicitPosition: false,
                StartPaused: startPaused,
                SeekGeneration: 0);
            _pending = state;
            return state;
        }
    }

    public PendingPlaybackOpenState BeginOutputReopen(
        string trackUid,
        string fullPath,
        double durationSeconds,
        TimeSpan initialPosition,
        bool startPaused)
    {
        lock (_gate)
        {
            long gen = ++_requestGen;
            double safeDur = double.IsFinite(durationSeconds) ? Math.Max(0.0, durationSeconds) : 0.0;
            double initSec = initialPosition.TotalSeconds;
            double posSec = double.IsFinite(initSec) ? Math.Max(0.0, initSec) : 0.0;
            if (safeDur > 0)
            {
                posSec = Math.Clamp(posSec, 0.0, safeDur);
            }
            double frac = safeDur > 0 ? Math.Clamp(posSec / safeDur, 0.0, 1.0) : 0.0;
            var state = new PendingPlaybackOpenState(
                RequestGen: gen,
                TrackUid: trackUid ?? "",
                FullPath: fullPath ?? "",
                DurationSeconds: safeDur,
                TargetPositionSeconds: posSec,
                TargetSeekFraction: frac,
                UseExplicitPosition: posSec > 0.0,
                StartPaused: startPaused,
                SeekGeneration: 0);
            _pending = state;
            return state;
        }
    }

    public long CancelPending()
    {
        lock (_gate)
        {
            long gen = ++_requestGen;
            _pending = null;
            return gen;
        }
    }

    public bool TryGetPendingForTrack(string? currentTrackUid, out PendingPlaybackOpenState state)
    {
        lock (_gate)
        {
            if (_pending is { } p
                && p.RequestGen == _requestGen
                && !string.IsNullOrEmpty(currentTrackUid)
                && string.Equals(p.TrackUid, currentTrackUid, StringComparison.Ordinal))
            {
                state = p;
                return true;
            }
            state = default;
            return false;
        }
    }

    public bool TryCaptureExecutionState(long requestGen, out PendingPlaybackOpenState state)
    {
        lock (_gate)
        {
            if (_pending is { } p && p.RequestGen == requestGen && _requestGen == requestGen)
            {
                state = p;
                return true;
            }
            state = default;
            return false;
        }
    }

    public bool TryTogglePendingPause(string? currentTrackUid, out PendingPlaybackOpenState updated)
    {
        lock (_gate)
        {
            if (_pending is { } p
                && p.RequestGen == _requestGen
                && !string.IsNullOrEmpty(currentTrackUid)
                && string.Equals(p.TrackUid, currentTrackUid, StringComparison.Ordinal))
            {
                updated = p with { StartPaused = !p.StartPaused };
                _pending = updated;
                return true;
            }
            updated = default;
            return false;
        }
    }

    public bool TryUpdatePendingSeekFraction(string? currentTrackUid, double fraction, out PendingPlaybackOpenState updated)
    {
        lock (_gate)
        {
            if (_pending is { } p
                && p.RequestGen == _requestGen
                && !string.IsNullOrEmpty(currentTrackUid)
                && string.Equals(p.TrackUid, currentTrackUid, StringComparison.Ordinal))
            {
                if (!double.IsFinite(fraction))
                {
                    updated = p;
                    return false;
                }
                double clampedFrac = Math.Clamp(fraction, 0.0, 0.995);
                double posSec = p.DurationSeconds * clampedFrac;
                updated = p with
                {
                    TargetSeekFraction = clampedFrac,
                    TargetPositionSeconds = posSec,
                    UseExplicitPosition = false,
                    SeekGeneration = p.SeekGeneration + 1,
                };
                _pending = updated;
                return true;
            }
            updated = default;
            return false;
        }
    }

    public bool TryUpdatePendingSeekSeconds(string? currentTrackUid, double seconds, out PendingPlaybackOpenState updated)
    {
        lock (_gate)
        {
            if (_pending is { } p
                && p.RequestGen == _requestGen
                && !string.IsNullOrEmpty(currentTrackUid)
                && string.Equals(p.TrackUid, currentTrackUid, StringComparison.Ordinal))
            {
                if (!double.IsFinite(seconds))
                {
                    updated = p;
                    return false;
                }
                double clampedSec = p.DurationSeconds > 0
                    ? Math.Clamp(seconds, 0.0, p.DurationSeconds * 0.995)
                    : Math.Max(0.0, seconds);
                double frac = p.DurationSeconds > 0
                    ? Math.Clamp(clampedSec / p.DurationSeconds, 0.0, 0.995)
                    : 0.0;
                updated = p with
                {
                    TargetPositionSeconds = clampedSec,
                    TargetSeekFraction = frac,
                    UseExplicitPosition = clampedSec > 0.0,
                    SeekGeneration = p.SeekGeneration + 1,
                };
                _pending = updated;
                return true;
            }
            updated = default;
            return false;
        }
    }

    public bool TryComplete(long requestGen, out PendingPlaybackOpenState finalState)
    {
        lock (_gate)
        {
            if (_pending is { } p && p.RequestGen == requestGen && _requestGen == requestGen)
            {
                finalState = p;
                _pending = null;
                return true;
            }
            finalState = default;
            return false;
        }
    }
}
