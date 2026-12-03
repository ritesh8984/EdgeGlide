using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace EdgeGlide.Services;

/// <summary>
/// Controls Windows master audio volume and mute state via NAudio Core Audio (WASAPI),
/// automatically rebinding via IMMNotificationClient when default playback endpoints change.
/// </summary>
public sealed class AudioService : IAudioService, IMMNotificationClient
{
    private readonly AppLogger _logger;
    private readonly object _comLock = new();

    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _activeDevice;
    private string _activeDeviceName = "Scanning...";
    private bool _isAvailable;
    private int _needsRebind;
    private bool _disposed;

    public AudioService(AppLogger logger)
    {
        _logger = logger;
        InitializeEnumerator();
    }

    public bool IsAvailable
    {
        get
        {
            lock (_comLock)
            {
                return _isAvailable;
            }
        }
    }

    public string ActiveDeviceName
    {
        get
        {
            lock (_comLock)
            {
                return _activeDeviceName;
            }
        }
    }

    public event Action<string>? EndpointChanged;

    private void InitializeEnumerator()
    {
        string? changedName = null;

        lock (_comLock)
        {
            try
            {
                _enumerator = new MMDeviceEnumerator();
                _enumerator.RegisterEndpointNotificationCallback(this);
                changedName = RebindDefaultEndpointLocked();
            }
            catch (COMException ex)
            {
                _isAvailable = false;
                _activeDeviceName = "Unavailable";
                _logger.Error(nameof(AudioService), $"Failed to initialize MMDeviceEnumerator (0x{ex.ErrorCode:X8}).", ex);
            }
        }

        if (changedName is not null)
        {
            EndpointChanged?.Invoke(changedName);
        }
    }

    public (double VolumePercent, bool IsMuted)? ReadVolume()
    {
        string? changedName = null;
        (double VolumePercent, bool IsMuted)? result = null;

        lock (_comLock)
        {
            if (_disposed)
            {
                return null;
            }

            if (Interlocked.Exchange(ref _needsRebind, 0) == 1 || _activeDevice is null)
            {
                changedName = RebindDefaultEndpointLocked();
            }

            if (_activeDevice is not null)
            {
                try
                {
                    float scalar = _activeDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                    bool muted = _activeDevice.AudioEndpointVolume.Mute;
                    result = (Math.Clamp(scalar * 100.0, 0.0, 100.0), muted);
                }
                catch (COMException ex)
                {
                    _logger.Warn(nameof(AudioService), $"Audio read COMException (0x{ex.ErrorCode:X8}); rebinding endpoint.");
                    changedName = RebindDefaultEndpointLocked();
                    if (_activeDevice is not null)
                    {
                        try
                        {
                            float scalar = _activeDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                            bool muted = _activeDevice.AudioEndpointVolume.Mute;
                            result = (Math.Clamp(scalar * 100.0, 0.0, 100.0), muted);
                        }
                        catch (COMException retryEx)
                        {
                            _logger.Warn(nameof(AudioService), $"Audio read retry failed (0x{retryEx.ErrorCode:X8}).");
                        }
                    }
                }
            }
        }

        if (changedName is not null)
        {
            EndpointChanged?.Invoke(changedName);
        }

        return result;
    }

    public bool SetVolumePercent(double targetPercent, bool unmuteIfMuted)
    {
        float scalarTarget = (float)Math.Clamp(targetPercent / 100.0, 0.0, 1.0);
        string? changedName = null;
        bool success = false;

        lock (_comLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (Interlocked.Exchange(ref _needsRebind, 0) == 1 || _activeDevice is null)
            {
                changedName = RebindDefaultEndpointLocked();
            }

            if (_activeDevice is not null)
            {
                success = TryWriteEndpointLocked(scalarTarget, unmuteIfMuted);
                if (!success)
                {
                    changedName = RebindDefaultEndpointLocked();
                    if (_activeDevice is not null)
                    {
                        success = TryWriteEndpointLocked(scalarTarget, unmuteIfMuted);
                    }
                }
            }
        }

        if (changedName is not null)
        {
            EndpointChanged?.Invoke(changedName);
        }

        return success;
    }

    private bool TryWriteEndpointLocked(float scalarTarget, bool unmuteIfMuted)
    {
        if (_activeDevice is null)
        {
            return false;
        }

        try
        {
            AudioEndpointVolume endpoint = _activeDevice.AudioEndpointVolume;
            if (unmuteIfMuted && scalarTarget > 0.0f && endpoint.Mute)
            {
                endpoint.Mute = false;
            }

            endpoint.MasterVolumeLevelScalar = scalarTarget;
            return true;
        }
        catch (COMException ex)
        {
            _logger.Warn(nameof(AudioService), $"Audio write COMException (0x{ex.ErrorCode:X8}); will rebind.");
            return false;
        }
        catch (InvalidComObjectException ex)
        {
            _logger.Warn(nameof(AudioService), $"Audio endpoint COM object invalidated ({ex.Message}); will rebind.");
            return false;
        }
    }

    public void RefreshEndpoint()
    {
        string? changedName = null;

        lock (_comLock)
        {
            if (_disposed)
            {
                return;
            }

            Interlocked.Exchange(ref _needsRebind, 0);
            if (_enumerator is null)
            {
                try
                {
                    _enumerator = new MMDeviceEnumerator();
                    _enumerator.RegisterEndpointNotificationCallback(this);
                }
                catch (COMException ex)
                {
                    _isAvailable = false;
                    _activeDeviceName = "Unavailable";
                    _logger.Warn(nameof(AudioService), $"Failed recreating MMDeviceEnumerator on refresh (0x{ex.ErrorCode:X8}).");
                    return;
                }
            }

            changedName = RebindDefaultEndpointLocked();
        }

        if (changedName is not null)
        {
            EndpointChanged?.Invoke(changedName);
        }
    }

    private string? RebindDefaultEndpointLocked()
    {
        if (_disposed || _enumerator is null)
        {
            return null;
        }

        _activeDevice?.Dispose();
        _activeDevice = null;

        MMDevice? device = null;
        try
        {
            device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            // Touch AudioEndpointVolume eagerly so availability is verified on bind.
            _ = device.AudioEndpointVolume.MasterVolumeLevelScalar;

            _activeDevice = device;
            device = null;
            _activeDeviceName = _activeDevice.FriendlyName;
            _isAvailable = true;

            _logger.Info(nameof(AudioService), $"Bound default audio render endpoint: {_activeDeviceName}");
            return _activeDeviceName;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException)
        {
            device?.Dispose();
            _isAvailable = false;
            _activeDeviceName = "No active audio output";
            int code = ex is COMException comEx ? comEx.ErrorCode : ex.HResult;
            _logger.Warn(nameof(AudioService), $"No default audio render endpoint available (0x{code:X8}).");
            return _activeDeviceName;
        }
    }

    // IMMNotificationClient callbacks execute on COM RPC threads; never perform heavy rebinding inline.
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (_disposed || flow != DataFlow.Render || (role != Role.Multimedia && role != Role.Console))
        {
            return;
        }

        Interlocked.Exchange(ref _needsRebind, 1);
        _ = Task.Run(() =>
        {
            string? newName = null;
            lock (_comLock)
            {
                if (!_disposed && Interlocked.Exchange(ref _needsRebind, 0) == 1)
                {
                    newName = RebindDefaultEndpointLocked();
                }
            }

            if (newName is not null)
            {
                EndpointChanged?.Invoke(newName);
            }
        });
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (!_disposed)
        {
            Interlocked.Exchange(ref _needsRebind, 1);
        }
    }

    public void OnDeviceAdded(string pwstrDeviceId)
    {
    }

    public void OnDeviceRemoved(string pwstrDeviceId)
    {
        if (!_disposed)
        {
            Interlocked.Exchange(ref _needsRebind, 1);
        }
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
    }

    public void Dispose()
    {
        MMDeviceEnumerator? enumeratorToDispose = null;

        lock (_comLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isAvailable = false;

            _activeDevice?.Dispose();
            _activeDevice = null;

            enumeratorToDispose = _enumerator;
            _enumerator = null;
        }

        if (enumeratorToDispose is not null)
        {
            try
            {
                enumeratorToDispose.UnregisterEndpointNotificationCallback(this);
            }
            catch (COMException ex)
            {
                _logger.Warn(nameof(AudioService), $"UnregisterEndpointNotificationCallback warning (0x{ex.ErrorCode:X8}).");
            }

            enumeratorToDispose.Dispose();
        }
    }
}
