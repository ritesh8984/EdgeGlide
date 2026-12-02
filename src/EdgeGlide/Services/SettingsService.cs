using System.IO;
using System.Text;
using System.Text.Json;
using EdgeGlide.Models;

namespace EdgeGlide.Services;

/// <summary>
/// Outcome details returned when loading <see cref="AppSettings"/> from disk.
/// </summary>
public sealed record SettingsLoadOutcome(
    AppSettings Settings,
    bool WasCreatedFromDefaults,
    bool WasRecoveredFromCorruption,
    bool WasNormalized);

/// <summary>
/// Persists <see cref="AppSettings"/> atomically as JSON at %AppData%\EdgeGlide\settings.json
/// with automatic bounds clamping and corrupt-file recovery.
/// </summary>
public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly object _sync = new();
    private readonly AppLogger? _logger;

    public SettingsService(AppLogger? logger = null)
        : this(GetDefaultSettingsPath(), logger)
    {
    }

    public SettingsService(string settingsFilePath, AppLogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(settingsFilePath))
        {
            throw new ArgumentException("Settings file path must not be empty.", nameof(settingsFilePath));
        }

        SettingsFilePath = Path.GetFullPath(settingsFilePath);
        _logger = logger;
    }

    public string SettingsFilePath { get; }

    public static string GetDefaultSettingsPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "EdgeGlide",
            "settings.json");
    }

    public AppSettings Load() => LoadWithOutcome().Settings;

    public SettingsLoadOutcome LoadWithOutcome()
    {
        lock (_sync)
        {
            if (!File.Exists(SettingsFilePath))
            {
                var defaults = new AppSettings();
                TrySaveInternal(defaults);
                _logger?.Info(nameof(SettingsService), $"Created default settings at {SettingsFilePath}.");
                return new SettingsLoadOutcome(defaults, WasCreatedFromDefaults: true, WasRecoveredFromCorruption: false, WasNormalized: false);
            }

            try
            {
                string json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
                AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (parsed is null)
                {
                    return RecoverFromCorruptFile("Settings file deserialized to null.");
                }

                AppSettings normalized = parsed.CloneNormalized();
                bool wasNormalized = HasNormalizationChanges(parsed, normalized);
                if (wasNormalized)
                {
                    _logger?.Warn(nameof(SettingsService), $"Clamped out-of-range values in {SettingsFilePath} to safe defaults.");
                    TrySaveInternal(normalized);
                }

                return new SettingsLoadOutcome(normalized, WasCreatedFromDefaults: false, WasRecoveredFromCorruption: false, WasNormalized: wasNormalized);
            }
            catch (JsonException ex)
            {
                return RecoverFromCorruptFile($"Malformed JSON ({ex.Message}).");
            }
            catch (IOException ex)
            {
                _logger?.Warn(nameof(SettingsService), $"Unable to read {SettingsFilePath}: {ex.Message}. Using defaults.");
                return new SettingsLoadOutcome(new AppSettings(), WasCreatedFromDefaults: false, WasRecoveredFromCorruption: false, WasNormalized: false);
            }
        }
    }

    public AppSettings Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
        {
            AppSettings normalized = settings.CloneNormalized();
            WriteAtomicInternal(normalized);
            return normalized;
        }
    }

    public AppSettings ResetToDefaults()
    {
        return Save(new AppSettings());
    }

    private SettingsLoadOutcome RecoverFromCorruptFile(string reason)
    {
        _logger?.Warn(nameof(SettingsService), $"{reason} Backing up corrupt config and restoring defaults.");

        string backupPath = $"{SettingsFilePath}.corrupt.bak";
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                File.Copy(SettingsFilePath, backupPath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn(nameof(SettingsService), $"Could not create corrupt backup at {backupPath}: {ex.Message}");
        }

        var defaults = new AppSettings();
        TrySaveInternal(defaults);
        return new SettingsLoadOutcome(defaults, WasCreatedFromDefaults: true, WasRecoveredFromCorruption: true, WasNormalized: false);
    }

    private void TrySaveInternal(AppSettings settings)
    {
        try
        {
            WriteAtomicInternal(settings);
        }
        catch (Exception ex)
        {
            _logger?.Warn(nameof(SettingsService), $"Failed writing settings to {SettingsFilePath}: {ex.Message}");
        }
    }

    private void WriteAtomicInternal(AppSettings normalized)
    {
        string? directory = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{SettingsFilePath}.tmp";
        byte[] utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions);

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(utf8Bytes, 0, utf8Bytes.Length);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }

    private static bool HasNormalizationChanges(AppSettings raw, AppSettings normalized)
    {
        return raw.Version != normalized.Version
            || !double.IsFinite(raw.EdgeZoneWidthPercent)
            || Math.Abs(raw.EdgeZoneWidthPercent - normalized.EdgeZoneWidthPercent) > 1e-9
            || !double.IsFinite(raw.Sensitivity)
            || Math.Abs(raw.Sensitivity - normalized.Sensitivity) > 1e-9
            || !string.Equals(raw.HudPosition, normalized.HudPosition, StringComparison.Ordinal);
    }
}
