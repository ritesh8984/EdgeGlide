using Microsoft.Win32;

namespace EdgeGlide.Services;

/// <summary>
/// Abstracts HKCU Run registry storage so <see cref="StartupService"/> can be unit-tested cleanly.
/// </summary>
public interface IRunRegistryStore
{
    string? ReadRunValue(string valueName);
    void WriteRunValue(string valueName, string valueData);
    void DeleteRunValue(string valueName);
}

internal sealed class HkcuRunRegistryStore : IRunRegistryStore
{
    private const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? ReadRunValue(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
        return key?.GetValue(valueName) as string;
    }

    public void WriteRunValue(string valueName, string valueData)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunSubKeyPath, writable: true);
        key.SetValue(valueName, valueData, RegistryValueKind.String);
    }

    public void DeleteRunValue(string valueName)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
        key?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// Manages EdgeGlide's user-scoped Windows startup entry under
/// HKCU\Software\Microsoft\Windows\CurrentVersion\Run (no administrator privileges required).
/// </summary>
public sealed class StartupService
{
    public const string StartupValueName = "EdgeGlide";

    private readonly IRunRegistryStore _store;
    private readonly Func<string?> _executablePathProvider;
    private readonly AppLogger? _logger;

    public StartupService(AppLogger? logger = null)
        : this(new HkcuRunRegistryStore(), () => Environment.ProcessPath, logger)
    {
    }

    public StartupService(
        IRunRegistryStore store,
        Func<string?>? executablePathProvider = null,
        AppLogger? logger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath);
        _logger = logger;
    }

    public string? GetRegisteredCommand()
    {
        try
        {
            return _store.ReadRunValue(StartupValueName);
        }
        catch (Exception ex)
        {
            _logger?.Warn(nameof(StartupService), $"Failed to read HKCU Run entry '{StartupValueName}': {ex.Message}");
            return null;
        }
    }

    public bool IsEnabled()
    {
        string? command = GetRegisteredCommand();
        return !string.IsNullOrWhiteSpace(command);
    }

    public string? BuildExpectedCommand()
    {
        string? exePath = _executablePathProvider();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        return $"\"{exePath}\" --minimized";
    }

    public bool SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                string? command = BuildExpectedCommand();
                if (string.IsNullOrWhiteSpace(command))
                {
                    _logger?.Warn(nameof(StartupService), "Cannot register startup entry because executable path could not be resolved.");
                    return false;
                }

                _store.WriteRunValue(StartupValueName, command);
                _logger?.Info(nameof(StartupService), $"Registered HKCU startup entry: {command}");
                return true;
            }

            _store.DeleteRunValue(StartupValueName);
            _logger?.Info(nameof(StartupService), $"Removed HKCU startup entry '{StartupValueName}'.");
            return true;
        }
        catch (Exception ex)
        {
            _logger?.Error(nameof(StartupService), $"Failed to update HKCU startup entry (enabled={enabled})", ex);
            return false;
        }
    }
}
