namespace EdgeGlide.Services;

/// <summary>
/// Abstraction for Windows Core Audio master endpoint volume and mute control.
/// </summary>
public interface IAudioService : IDisposable
{
    bool IsAvailable { get; }
    string ActiveDeviceName { get; }

    event Action<string>? EndpointChanged;

    (double VolumePercent, bool IsMuted)? ReadVolume();
    bool SetVolumePercent(double targetPercent, bool unmuteIfMuted);
    void RefreshEndpoint();
}
