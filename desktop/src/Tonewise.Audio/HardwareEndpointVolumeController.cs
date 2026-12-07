using NAudio.CoreAudioApi;

namespace Tonewise.Audio;

/// <summary>
/// Safe wrapper around Windows <see cref="AudioEndpointVolume"/> for UAC2 DAC / endpoint hardware volume control.
/// Keeps 24-bit digital SNR intact when hardware volume is supported, falling back silently if unavailable.
/// </summary>
public sealed class HardwareEndpointVolumeController
{
    private readonly AudioEndpointVolume? _endpointVolume;

    public HardwareEndpointVolumeController(MMDevice? device)
    {
        if (device is null) return;
        try
        {
            _endpointVolume = device.AudioEndpointVolume;
        }
        catch
        {
            _endpointVolume = null;
        }
    }

    public bool IsSupported => _endpointVolume is not null;

    public bool TryGetVolumeRange(out float minDb, out float maxDb, out float stepDb)
    {
        minDb = 0f;
        maxDb = 0f;
        stepDb = 0f;
        if (_endpointVolume is null) return false;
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
        if (_endpointVolume is null) return false;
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
        if (_endpointVolume is null) return false;
        try
        {
            if (!TryGetVolumeRange(out float minDb, out float maxDb, out _))
            {
                return false;
            }
            _endpointVolume.Mute = muted;
            if (muted)
            {
                appliedDb = minDb;
                return true;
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
}
