using NAudio.CoreAudioApi;

namespace Tonewise.Audio;

internal interface IAudioEndpointVolumeBackend : IDisposable
{
    int HardwareSupportMask { get; }
    (float MinDb, float MaxDb, float StepDb) GetVolumeRange();
    float MasterVolumeLevel { get; set; }
    bool Mute { get; set; }
    event Action<bool, float>? ExternalVolumeOrMuteChanged;
}

internal sealed class NaudioEndpointVolumeBackend : IAudioEndpointVolumeBackend
{
    private readonly AudioEndpointVolume _endpointVolume;
    private readonly Guid _selfContextGuid = Guid.NewGuid();
    private readonly AudioEndpointVolumeNotificationDelegate _notificationHandler;
    private int _inSelfWrite;
    private int _disposed;

    public NaudioEndpointVolumeBackend(AudioEndpointVolume endpointVolume)
    {
        _endpointVolume = endpointVolume ?? throw new ArgumentNullException(nameof(endpointVolume));
        try
        {
            _endpointVolume.NotificationGuid = _selfContextGuid;
        }
        catch
        {
            // Virtual drivers rejecting custom NotificationGuid still suppress synchronous self-writes via _inSelfWrite.
        }
        _notificationHandler = OnEndpointVolumeNotification;
        _endpointVolume.OnVolumeNotification += _notificationHandler;
    }

    public int HardwareSupportMask => (int)_endpointVolume.HardwareSupport;

    public (float MinDb, float MaxDb, float StepDb) GetVolumeRange()
    {
        var r = _endpointVolume.VolumeRange;
        return (r.MinDecibels, r.MaxDecibels, r.IncrementDecibels);
    }

    public float MasterVolumeLevel
    {
        get => _endpointVolume.MasterVolumeLevel;
        set
        {
            Interlocked.Increment(ref _inSelfWrite);
            try
            {
                _endpointVolume.MasterVolumeLevel = value;
            }
            finally
            {
                Interlocked.Decrement(ref _inSelfWrite);
            }
        }
    }

    public bool Mute
    {
        get => _endpointVolume.Mute;
        set
        {
            Interlocked.Increment(ref _inSelfWrite);
            try
            {
                _endpointVolume.Mute = value;
            }
            finally
            {
                Interlocked.Decrement(ref _inSelfWrite);
            }
        }
    }

    public event Action<bool, float>? ExternalVolumeOrMuteChanged;

    private void OnEndpointVolumeNotification(AudioVolumeNotificationData data)
    {
        if (Volatile.Read(ref _disposed) != 0 || data is null) return;
        if (data.EventContext == _selfContextGuid || Volatile.Read(ref _inSelfWrite) > 0) return;
        float currentDb;
        try
        {
            currentDb = _endpointVolume.MasterVolumeLevel;
        }
        catch
        {
            // Never report a fabricated 0 dB full-scale level when COM device disconnects/invalidates.
            return;
        }
        if (!float.IsFinite(currentDb)) return;
        ExternalVolumeOrMuteChanged?.Invoke(data.Muted, currentDb);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _endpointVolume.OnVolumeNotification -= _notificationHandler;
        }
        catch
        {
            // Endpoint may already be invalidated after hot-unplug.
        }
    }
}

/// <summary>
/// Safe wrapper around Windows <see cref="AudioEndpointVolume"/> for UAC2 DAC / endpoint hardware volume control.
/// Verifies actual <c>ENDPOINT_HARDWARE_SUPPORT_VOLUME</c> capability so software-only mixers are never
/// mistaken for DAC hardware attenuators in WASAPI Exclusive mode, and preserves OS-level mute across track switches.
/// </summary>
public sealed class HardwareEndpointVolumeController : IDisposable
{
    internal const int EndpointHardwareSupportVolume = 0x1;
    internal const int EndpointHardwareSupportMute = 0x2;

    private readonly IAudioEndpointVolumeBackend? _backend;
    private readonly bool _hasHardwareVolume;
    private readonly bool _hasHardwareMute;
    private volatile bool _mutedByZeroVolume;
    private int _disposed;

    public HardwareEndpointVolumeController(MMDevice? device)
    {
        if (device is null) return;
        try
        {
            var ep = device.AudioEndpointVolume;
            if (ep is null) return;
            int supportMask = (int)ep.HardwareSupport;
            _hasHardwareVolume = (supportMask & EndpointHardwareSupportVolume) != 0;
            _hasHardwareMute = (supportMask & EndpointHardwareSupportMute) != 0;
            if (_hasHardwareVolume || _hasHardwareMute)
            {
                _backend = new NaudioEndpointVolumeBackend(ep);
                _backend.ExternalVolumeOrMuteChanged += HandleBackendNotification;
            }
        }
        catch
        {
            _backend?.Dispose();
            _backend = null;
            _hasHardwareVolume = false;
            _hasHardwareMute = false;
        }
    }

    private HardwareEndpointVolumeController(IAudioEndpointVolumeBackend? backend, bool _)
    {
        if (backend is null) return;
        try
        {
            int supportMask = backend.HardwareSupportMask;
            _hasHardwareVolume = (supportMask & EndpointHardwareSupportVolume) != 0;
            _hasHardwareMute = (supportMask & EndpointHardwareSupportMute) != 0;
            if (_hasHardwareVolume || _hasHardwareMute)
            {
                _backend = backend;
                _backend.ExternalVolumeOrMuteChanged += HandleBackendNotification;
            }
        }
        catch
        {
            _backend = null;
            _hasHardwareVolume = false;
            _hasHardwareMute = false;
        }
    }

    internal static HardwareEndpointVolumeController CreateForTesting(IAudioEndpointVolumeBackend? backend) =>
        new(backend, true);

    public event Action<bool, float>? ExternalVolumeOrMuteChanged;

    private void HandleBackendNotification(bool muted, float masterDb)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (muted)
        {
            _mutedByZeroVolume = false;
        }
        ExternalVolumeOrMuteChanged?.Invoke(muted, masterDb);
    }

    public bool IsSupported => Volatile.Read(ref _disposed) == 0 && _backend is not null && _hasHardwareVolume;

    public bool IsMuteSupported => Volatile.Read(ref _disposed) == 0 && _backend is not null && _hasHardwareMute;

    public bool TryGetMute(out bool isMuted)
    {
        isMuted = false;
        if (Volatile.Read(ref _disposed) != 0 || !IsMuteSupported || _backend is null) return false;
        try
        {
            isMuted = _backend.Mute;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetVolumeRange(out float minDb, out float maxDb, out float stepDb)
    {
        minDb = 0f;
        maxDb = 0f;
        stepDb = 0f;
        if (Volatile.Read(ref _disposed) != 0 || !IsSupported || _backend is null) return false;
        try
        {
            (minDb, maxDb, stepDb) = _backend.GetVolumeRange();
            return float.IsFinite(minDb) && float.IsFinite(maxDb) && maxDb >= minDb;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetMasterVolumeDb(out float currentDb)
    {
        currentDb = 0f;
        if (Volatile.Read(ref _disposed) != 0 || !IsSupported || _backend is null) return false;
        try
        {
            float level = _backend.MasterVolumeLevel;
            if (!float.IsFinite(level)) return false;
            currentDb = level;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryGetAttenuationDb(out double attenuationDb)
    {
        attenuationDb = 0.0;
        if (!TryGetMasterVolumeDb(out float currentDb)) return false;
        attenuationDb = ConvertMasterDbToAttenuationDb(currentDb);
        return true;
    }

    public double ConvertMasterDbToAttenuationDb(float masterDb)
    {
        if (!float.IsFinite(masterDb)) return 0.0;
        double referenceZeroDb = 0.0;
        if (TryGetVolumeRange(out _, out float maxDb, out _))
        {
            referenceZeroDb = Math.Min(0.0, maxDb);
        }
        return Math.Clamp(masterDb - referenceZeroDb, -80.0, 0.0);
    }

    public bool TrySetMasterVolumeDb(double attenuationDb, bool muted, out float appliedDb, bool allowUnmute = false)
    {
        appliedDb = 0f;
        if (!double.IsFinite(attenuationDb)) return false;
        if (Volatile.Read(ref _disposed) != 0 || !IsSupported || _backend is null) return false;
        try
        {
            if (!TryGetVolumeRange(out float minDb, out float maxDb, out _))
            {
                return false;
            }
            bool effectivelySilent = muted || attenuationDb <= -79.5;
            if (effectivelySilent)
            {
                if (_hasHardwareMute)
                {
                    if (!_backend.Mute)
                    {
                        _mutedByZeroVolume = !muted;
                        _backend.Mute = true;
                    }
                    else if (muted)
                    {
                        _mutedByZeroVolume = false;
                    }
                    appliedDb = minDb;
                    return true;
                }
                // Hardware lacks mute support and minDb may only reach -64 dB; return false
                // so caller mutes cleanly in digital domain instead of leaking audio.
                return false;
            }

            // Clear hardware Mute ONLY when Tonewise explicitly transitions muted -> unmuted (allowUnmute)
            // or when restoring from a zero-volume slider floor mute (_mutedByZeroVolume) that we initiated ourselves.
            if (_hasHardwareMute && (allowUnmute || _mutedByZeroVolume))
            {
                _mutedByZeroVolume = false;
                if (_backend.Mute)
                {
                    _backend.Mute = false;
                }
            }

            double referenceZeroDb = Math.Min(0.0, maxDb);
            float target = (float)Math.Clamp(referenceZeroDb + attenuationDb, minDb, maxDb);
            if (!TryGetMasterVolumeDb(out float current) || Math.Abs(current - target) > 0.02f)
            {
                _backend.MasterVolumeLevel = target;
            }
            appliedDb = target;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryResetToUnityDb(bool allowUnmute = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsSupported || _backend is null) return false;
        try
        {
            if (!TryGetVolumeRange(out float minDb, out float maxDb, out _)) return false;
            if (_hasHardwareMute && (allowUnmute || _mutedByZeroVolume))
            {
                _mutedByZeroVolume = false;
                if (_backend.Mute)
                {
                    _backend.Mute = false;
                }
            }
            float unity = (float)Math.Clamp(0.0, minDb, maxDb);
            if (!TryGetMasterVolumeDb(out float current) || Math.Abs(current - unity) > 0.02f)
            {
                _backend.MasterVolumeLevel = unity;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _mutedByZeroVolume = false;
        if (_backend is not null)
        {
            _backend.ExternalVolumeOrMuteChanged -= HandleBackendNotification;
            _backend.Dispose();
        }
    }
}
