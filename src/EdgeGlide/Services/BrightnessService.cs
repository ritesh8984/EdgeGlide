using System.Management;
using System.Runtime.InteropServices;

namespace EdgeGlide.Services;

/// <summary>
/// Controls internal laptop display brightness via root\WMI (WmiMonitorBrightness &amp; WmiMonitorBrightnessMethods).
/// Gracefully disables itself on unsupported displays (external monitors or desktops) without throwing.
/// </summary>
public sealed class BrightnessService : IBrightnessService
{
    private readonly AppLogger _logger;
    private readonly object _wmiLock = new();

    private ManagementScope? _scope;
    private string? _brightnessInstancePath;
    private ManagementObject? _cachedMethodsObject;
    private bool _isSupported;
    private bool _loggedUnsupportedOnce;
    private bool _disposed;

    public BrightnessService(AppLogger logger)
    {
        _logger = logger;
        RefreshSupport();
    }

    public bool IsSupported
    {
        get
        {
            lock (_wmiLock)
            {
                return _isSupported;
            }
        }
    }

    public string StatusSummary
    {
        get
        {
            lock (_wmiLock)
            {
                return _isSupported ? "WMI Display Available" : "Unavailable (External/Desktop Display)";
            }
        }
    }

    public void RefreshSupport()
    {
        lock (_wmiLock)
        {
            if (_disposed)
            {
                return;
            }

            ClearCachedObjectsLocked();

            try
            {
                _scope = new ManagementScope(@"\\.\root\WMI");
                _scope.Connect();

                string? activeInstanceName = null;
                string? matchedBrightnessPath = null;
                byte currentLevel = 0;
                int levelCount = 0;

                using (var brightnessSearcher = new ManagementObjectSearcher(_scope, new ObjectQuery("SELECT InstanceName, CurrentBrightness, Levels, Active FROM WmiMonitorBrightness")))
                using (ManagementObjectCollection brightnessResults = brightnessSearcher.Get())
                {
                    foreach (ManagementBaseObject item in brightnessResults)
                    {
                        using (item)
                        {
                            if (item is not ManagementObject mo)
                            {
                                continue;
                            }

                            bool isActive = mo["Active"] is bool b && b;
                            string? name = mo["InstanceName"]?.ToString();
                            if (string.IsNullOrEmpty(name))
                            {
                                continue;
                            }

                            if (activeInstanceName is null || isActive)
                            {
                                activeInstanceName = name;
                                matchedBrightnessPath = mo.Path.Path;
                                currentLevel = Convert.ToByte(mo["CurrentBrightness"]);
                                if (mo["Levels"] is byte[] levels)
                                {
                                    levelCount = levels.Length;
                                }

                                if (isActive)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(activeInstanceName) || string.IsNullOrEmpty(matchedBrightnessPath))
                {
                    MarkUnsupportedLocked("No WmiMonitorBrightness instances returned.");
                    return;
                }

                string? matchedMethodsPath = null;
                using (var methodsSearcher = new ManagementObjectSearcher(_scope, new ObjectQuery("SELECT InstanceName, Active FROM WmiMonitorBrightnessMethods")))
                using (ManagementObjectCollection methodsResults = methodsSearcher.Get())
                {
                    foreach (ManagementBaseObject item in methodsResults)
                    {
                        using (item)
                        {
                            if (item is ManagementObject mo &&
                                string.Equals(mo["InstanceName"]?.ToString(), activeInstanceName, StringComparison.OrdinalIgnoreCase))
                            {
                                matchedMethodsPath = mo.Path.Path;
                                break;
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(matchedMethodsPath))
                {
                    MarkUnsupportedLocked("WmiMonitorBrightnessMethods instance not found.");
                    return;
                }

                _brightnessInstancePath = matchedBrightnessPath;
                _cachedMethodsObject = new ManagementObject(_scope, new ManagementPath(matchedMethodsPath), null);
                _isSupported = true;
                _loggedUnsupportedOnce = false;

                _logger.Info(
                    nameof(BrightnessService),
                    $"WMI Brightness ready (Current={currentLevel}%, DiscreteLevels={levelCount}).");
            }
            catch (ManagementException ex)
            {
                MarkUnsupportedLocked($"ManagementException: {ex.Message}");
            }
            catch (COMException ex)
            {
                MarkUnsupportedLocked($"COMException (0x{ex.ErrorCode:X8}): {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                MarkUnsupportedLocked($"UnauthorizedAccessException: {ex.Message}");
            }
        }
    }

    public double? ReadBrightnessPercent()
    {
        lock (_wmiLock)
        {
            if (_disposed || !_isSupported || _scope is null || string.IsNullOrEmpty(_brightnessInstancePath))
            {
                return null;
            }

            try
            {
                using var obj = new ManagementObject(_scope, new ManagementPath(_brightnessInstancePath), null);
                obj.Get();
                byte current = Convert.ToByte(obj["CurrentBrightness"]);
                return Math.Clamp((double)current, 0.0, 100.0);
            }
            catch (ManagementException ex)
            {
                _logger.Warn(nameof(BrightnessService), $"WMI brightness read failed; refreshing support ({ex.Message}).");
            }
            catch (COMException ex)
            {
                _logger.Warn(nameof(BrightnessService), $"WMI brightness COM read failed (0x{ex.ErrorCode:X8}).");
            }
        }

        RefreshSupport();
        return null;
    }

    public bool SetBrightnessPercent(byte targetPercent)
    {
        byte clamped = Math.Clamp(targetPercent, (byte)0, (byte)100);

        lock (_wmiLock)
        {
            if (_disposed || !_isSupported || _cachedMethodsObject is null)
            {
                return false;
            }

            try
            {
                using ManagementBaseObject inParams = _cachedMethodsObject.GetMethodParameters("WmiSetBrightness");
                inParams["Timeout"] = (uint)1;
                inParams["Brightness"] = clamped;
                using ManagementBaseObject? _ = _cachedMethodsObject.InvokeMethod("WmiSetBrightness", inParams, null);
                return true;
            }
            catch (ManagementException ex)
            {
                _logger.Warn(nameof(BrightnessService), $"WmiSetBrightness failed ({ex.Message}); refreshing WMI target.");
            }
            catch (COMException ex)
            {
                _logger.Warn(nameof(BrightnessService), $"WmiSetBrightness COM failure (0x{ex.ErrorCode:X8}); refreshing WMI target.");
            }
        }

        // Attempt one automatic re-discovery (e.g., display wake or driver reset) before failing.
        RefreshSupport();
        lock (_wmiLock)
        {
            if (_disposed || !_isSupported || _cachedMethodsObject is null)
            {
                return false;
            }

            try
            {
                using ManagementBaseObject inParams = _cachedMethodsObject.GetMethodParameters("WmiSetBrightness");
                inParams["Timeout"] = (uint)1;
                inParams["Brightness"] = clamped;
                using ManagementBaseObject? _ = _cachedMethodsObject.InvokeMethod("WmiSetBrightness", inParams, null);
                return true;
            }
            catch (ManagementException ex)
            {
                MarkUnsupportedLocked($"Retry failed: {ex.Message}");
                return false;
            }
            catch (COMException ex)
            {
                MarkUnsupportedLocked($"Retry COM failed (0x{ex.ErrorCode:X8}): {ex.Message}");
                return false;
            }
        }
    }

    private void MarkUnsupportedLocked(string reason)
    {
        ClearCachedObjectsLocked();
        _isSupported = false;

        if (!_loggedUnsupportedOnce)
        {
            _loggedUnsupportedOnce = true;
            _logger.Warn(nameof(BrightnessService), $"WMI Brightness unavailable: {reason}");
        }
    }

    private void ClearCachedObjectsLocked()
    {
        _cachedMethodsObject?.Dispose();
        _cachedMethodsObject = null;
        _brightnessInstancePath = null;
        _scope = null;
    }

    public void Dispose()
    {
        lock (_wmiLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isSupported = false;
            ClearCachedObjectsLocked();
        }
    }
}
