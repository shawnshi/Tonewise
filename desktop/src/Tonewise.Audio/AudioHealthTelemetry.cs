namespace Tonewise.Audio;

/// <summary>
/// Real-time playback audio health & signal-path telemetry snapshot exposed by <see cref="TonewiseAudioEngine"/>.
/// </summary>
public sealed record AudioHealthTelemetry(
    long UnderrunCount,
    int BufferedMs,
    double BufferFillRatio,
    double PeakTruePeakDb,
    bool IsHighPrecisionResampling,
    int InputSampleRateHz,
    int OutputSampleRateHz,
    bool IsProAudioMmcssActive,
    bool IsTruePeakLimiterActive,
    bool IsNoiseShapingActive,
    long TruePeakClipCount = 0);

public enum AudioRecoveryAction
{
    None,
    RetryExclusiveWithBackoff,
    FallbackToShared,
    WaitAndRetryDevice,
}

public sealed record AudioRecoveryDecision(
    AudioRecoveryAction Action,
    int DelayMs,
    string Reason);

/// <summary>
/// Deterministic recovery classifier for WASAPI/ASIO playback interruptions (USB DAC hot-plug,
/// exclusive mode contention, Windows Audio service restarts, or unsupported sample-rate drops).
/// </summary>
public static class AudioInterruptionRecoveryPolicy
{
    public const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
    public const int AudclntEUnsupportedFormat = unchecked((int)0x88890008);
    public const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
    public const int AudclntEExclusiveModeNotAllowed = unchecked((int)0x8889000E);
    public const int AudclntEServiceNotRunning = unchecked((int)0x88890010);

    public static AudioRecoveryDecision Classify(AudioPlaybackInterruption interruption, int consecutiveAttempts)
    {
        ArgumentNullException.ThrowIfNull(interruption);

        if (consecutiveAttempts >= 3)
        {
            return new AudioRecoveryDecision(
                AudioRecoveryAction.None,
                0,
                "Recovery retry budget exhausted.");
        }

        int attempt = Math.Max(0, consecutiveAttempts);

        return interruption.HResult switch
        {
            AudclntEExclusiveModeNotAllowed => new AudioRecoveryDecision(
                AudioRecoveryAction.FallbackToShared,
                80,
                "Endpoint forbids WASAPI Exclusive mode; falling back to 64-bit Sinc Shared path."),

            AudclntEUnsupportedFormat when interruption.WasExclusive => new AudioRecoveryDecision(
                AudioRecoveryAction.FallbackToShared,
                50,
                "Exclusive format unsupported by endpoint; falling back to 64-bit Sinc Shared path."),

            AudclntEDeviceInUse when interruption.WasExclusive => new AudioRecoveryDecision(
                AudioRecoveryAction.FallbackToShared,
                120,
                "Exclusive endpoint is busy in another process; falling back to Shared mode."),

            AudclntEDeviceInUse => new AudioRecoveryDecision(
                AudioRecoveryAction.WaitAndRetryDevice,
                300 * (attempt + 1),
                "Audio endpoint temporarily busy; waiting to retry."),

            AudclntEDeviceInvalidated when attempt < 2 => new AudioRecoveryDecision(
                AudioRecoveryAction.WaitAndRetryDevice,
                250 * (attempt + 1),
                "Audio endpoint invalidated (device switch / USB reconnect); waiting to rebind."),

            AudclntEDeviceInvalidated => new AudioRecoveryDecision(
                AudioRecoveryAction.FallbackToShared,
                300,
                "Repeated endpoint invalidation; falling back to default Shared endpoint."),

            AudclntEServiceNotRunning => new AudioRecoveryDecision(
                AudioRecoveryAction.WaitAndRetryDevice,
                500 * (attempt + 1),
                "Windows Audio service restarting; waiting before reconnect."),

            _ when interruption.WasExclusive && attempt < 2 => new AudioRecoveryDecision(
                AudioRecoveryAction.RetryExclusiveWithBackoff,
                200 * (attempt + 1),
                $"Transient exclusive interruption (0x{interruption.HResult:X8}); retrying with backoff."),

            _ when attempt < 2 => new AudioRecoveryDecision(
                AudioRecoveryAction.WaitAndRetryDevice,
                250 * (attempt + 1),
                $"Transient playback interruption (0x{interruption.HResult:X8}); retrying."),

            _ => new AudioRecoveryDecision(
                AudioRecoveryAction.None,
                0,
                $"Unrecoverable playback interruption (0x{interruption.HResult:X8})."),
        };
    }
}
