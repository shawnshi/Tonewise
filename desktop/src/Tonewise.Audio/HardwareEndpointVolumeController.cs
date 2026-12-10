using NAudio.CoreAudioApi;

namespace Tonewise.Audio;

/// <summary>
/// Safe wrapper around Windows <see cref="AudioEndpointVolume"/> for UAC2 DAC / endpoint hardware volume control.
/// Verifies actual <c>ENDPOINT_HARDWARE_SUPPORT_VOLUME</c> capability so software-only mixers are never
/// mistaken for DAC hardware attenuators in WASAPI Exclusive mode.
/// </summary>
public sealed class HardwareEndpointVolumeController
{
    private const int EndpointHardwareSupportVolume = 0x1;
    private const int EndpointHardwareSupportMute = 0x2;

    private readonly AudioEndpointVolume? _endpointVolume;
    private readonly bool _hasHardwareVolume;
    private readonly bool _hasHardwareMute;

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
            if (_hasHardwareVolume)
            {
                _endpointVolume = ep;
            }
        }
        catch
        {
            _endpointVolume = null;
            _hasHardwareVolume = false;
            _hasHardwareMute = false;
        }
    }

    public bool IsSupported => _endpointVolume is not null && _hasHardwareVolume;

    public bool IsMuteSupported => _endpointVolume is not null && _hasHardwareMute;

    public bool TryGetVolumeRange(out float minDb, out float maxDb, out float stepDb)
    {
        minDb = 0f;
        maxDb = 0f;
        stepDb = 0f;
        if (!IsSupported || _endpointVolume is null) return false;
        try
        {
            var range = _endpointVolume.VolumeRange;
            minDb = range.MinDecibels;
            maxDb = range.MaxDecibels;
            stepDb = range.IncrementDecibels;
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
        if (!IsSupported || _endpointVolume is null) return false;
        try
        {
            float level = _endpointVolume.MasterVolumeLevel;
            if (!float.IsFinite(level)) return false;
            currentDb = level;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TrySetMasterVolumeDb(double attenuationDb, bool muted, out float appliedDb)
    {
        appliedDb = 0f;
        if (!IsSupported || _endpointVolume is null) return false;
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
                    _endpointVolume.Mute = true;
                    appliedDb = minDb;
                    return true;
                }
                // Hardware lacks mute support and minDb may only reach -64 dB; return false
                // so caller mutes cleanly in digital domain instead of leaking audio.
                return false;
            }
            if (_hasHardwareMute)
            {
                _endpointVolume.Mute = false;
            }
            // Endpoint maxDb is typically 0.0 dB (occasionally positive); map 0 dB software attenuation to min(0, maxDb)
            double referenceZeroDb = Math.Min(0.0, maxDb);
            float target = (float)Math.Clamp(referenceZeroDb + attenuationDb, minDb, maxDb);
            _endpointVolume.MasterVolumeLevel = target;
            appliedDb = target;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryResetToUnityDb()
    {
        if (!IsSupported || _endpointVolume is null) return false;
        try
        {
            if (!TryGetVolumeRange(out float minDb, out float maxDb, out _)) return false;
            if (_hasHardwareMute)
            {
                _endpointVolume.Mute = false;
            }
            float unity = (float)Math.Clamp(0.0, minDb, maxDb);
            _endpointVolume.MasterVolumeLevel = unity;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
