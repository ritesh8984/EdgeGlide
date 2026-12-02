using System.IO;
using System.Text.Json;
using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Services;
using Xunit;

namespace EdgeGlide.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public SettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"EdgeGlideTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _settingsPath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock in temp folder.
        }
    }

    [Fact]
    public void Load_WhenMissing_CreatesDefaultsWithExpectedCamelCaseSchema()
    {
        var service = new SettingsService(_settingsPath);

        SettingsLoadOutcome outcome = service.LoadWithOutcome();

        Assert.True(outcome.WasCreatedFromDefaults);
        Assert.False(outcome.WasRecoveredFromCorruption);
        Assert.False(outcome.WasNormalized);
        Assert.True(File.Exists(_settingsPath));

        string json = File.ReadAllText(_settingsPath);
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        Assert.Equal(1, root.GetProperty("version").GetInt32());
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(10.0, root.GetProperty("edgeZoneWidthPercent").GetDouble());
        Assert.Equal(1.0, root.GetProperty("sensitivity").GetDouble());
        Assert.False(root.GetProperty("swapLeftRightEdges").GetBoolean());
        Assert.Equal("EdgeAligned", root.GetProperty("hudPosition").GetString());
        Assert.False(root.GetProperty("runAtStartup").GetBoolean());
        Assert.True(root.GetProperty("unmuteOnVolumeUp").GetBoolean());
    }

    [Fact]
    public void SaveAndLoad_RoundTripsCustomValues_WithoutLeavingTempFile()
    {
        var service = new SettingsService(_settingsPath);
        var custom = new AppSettings
        {
            Version = 1,
            Enabled = false,
            EdgeZoneWidthPercent = 16.0,
            Sensitivity = 1.9,
            SwapLeftRightEdges = true,
            HudPosition = "TopCenter",
            RunAtStartup = true,
            UnmuteOnVolumeUp = false
        };

        service.Save(custom);

        Assert.False(File.Exists($"{_settingsPath}.tmp"));

        var reloadService = new SettingsService(_settingsPath);
        AppSettings reloaded = reloadService.Load();

        Assert.Equal(1, reloaded.Version);
        Assert.False(reloaded.Enabled);
        Assert.Equal(16.0, reloaded.EdgeZoneWidthPercent);
        Assert.Equal(1.9, reloaded.Sensitivity);
        Assert.True(reloaded.SwapLeftRightEdges);
        Assert.Equal("TopCenter", reloaded.HudPosition);
        Assert.True(reloaded.RunAtStartup);
        Assert.False(reloaded.UnmuteOnVolumeUp);
    }

    [Fact]
    public void Load_WhenCorruptJson_CreatesBackupAndRestoresDefaults()
    {
        const string badJson = "{ \"enabled\": true, CORRUPT_PAYLOAD ";
        File.WriteAllText(_settingsPath, badJson);

        var service = new SettingsService(_settingsPath);
        SettingsLoadOutcome outcome = service.LoadWithOutcome();

        Assert.True(outcome.WasRecoveredFromCorruption);
        Assert.True(outcome.Settings.Enabled);
        Assert.Equal(10.0, outcome.Settings.EdgeZoneWidthPercent);
        Assert.Equal("EdgeAligned", outcome.Settings.HudPosition);

        string backupPath = $"{_settingsPath}.corrupt.bak";
        Assert.True(File.Exists(backupPath));
        Assert.Equal(badJson, File.ReadAllText(backupPath));

        // Clean replacement file should now parse cleanly.
        SettingsLoadOutcome secondRead = service.LoadWithOutcome();
        Assert.False(secondRead.WasRecoveredFromCorruption);
    }

    [Fact]
    public void Load_OutOfRangeValues_ClampsToBoundsAndPersists()
    {
        const string outOfRangeJson = """
            {
              "version": 0,
              "enabled": true,
              "edgeZoneWidthPercent": 45.0,
              "sensitivity": 0.05,
              "swapLeftRightEdges": false,
              "hudPosition": "InvalidCorner",
              "runAtStartup": false,
              "unmuteOnVolumeUp": true
            }
            """;
        File.WriteAllText(_settingsPath, outOfRangeJson);

        var service = new SettingsService(_settingsPath);
        SettingsLoadOutcome outcome = service.LoadWithOutcome();

        Assert.True(outcome.WasNormalized);
        Assert.False(outcome.WasRecoveredFromCorruption);
        Assert.Equal(1, outcome.Settings.Version);
        Assert.Equal(AppSettings.MaxEdgeZoneWidthPercent, outcome.Settings.EdgeZoneWidthPercent);
        Assert.Equal(AppSettings.MinSensitivity, outcome.Settings.Sensitivity);
        Assert.Equal("EdgeAligned", outcome.Settings.HudPosition);

        // Second load finds clean clamped config.
        SettingsLoadOutcome cleanReload = service.LoadWithOutcome();
        Assert.False(cleanReload.WasNormalized);
    }

    [Fact]
    public void StartupService_EnableAndDisable_ManagesRegistryValueCleanly()
    {
        var store = new FakeRunRegistryStore();
        const string fakeExe = @"C:\Program Files\EdgeGlide\EdgeGlide.exe";
        var startup = new StartupService(store, () => fakeExe);

        Assert.False(startup.IsEnabled());

        Assert.True(startup.SetEnabled(true));
        Assert.True(startup.IsEnabled());
        Assert.Equal($"\"{fakeExe}\" --minimized", store.ReadRunValue(StartupService.StartupValueName));

        // Simulate user deleting HKCU Run key externally.
        store.DeleteRunValue(StartupService.StartupValueName);
        Assert.False(startup.IsEnabled());

        // Re-enable and verify clean removal via SetEnabled(false).
        Assert.True(startup.SetEnabled(true));
        Assert.True(startup.SetEnabled(false));
        Assert.False(startup.IsEnabled());
        Assert.Null(store.ReadRunValue(StartupService.StartupValueName));
    }

    [Fact]
    public void LiveHotReload_UpdatesGestureEngineWidthSwapAndSensitivity()
    {
        var service = new SettingsService(_settingsPath);
        AppSettings initial = service.Load();

        var engine = new EdgeGestureEngine(initial, null, ticksPerSecond: 1000);
        double lastDelta = 0.0;
        engine.EdgeSlideDelta += (_, delta) => lastDelta = delta;

        // With default 10% edge width, touch at X=0.14 starts in center -> Bypassed until lift.
        engine.ProcessFrame(SingleTouch(0.14, 0.70, 0));
        Assert.Equal(GestureState.Bypassed, engine.State);
        engine.ProcessFrame(Lift(10));
        Assert.Equal(GestureState.Idle, engine.State);

        // Hot-reload to 18% width, 2.0x sensitivity, swapped left/right edges.
        AppSettings saved = service.Save(new AppSettings
        {
            Enabled = true,
            EdgeZoneWidthPercent = 18.0,
            Sensitivity = 2.0,
            SwapLeftRightEdges = true,
            HudPosition = "BottomCenter",
            RunAtStartup = false,
            UnmuteOnVolumeUp = true
        });
        engine.UpdateSettings(saved);

        // Now X=0.14 enters left edge zone and swaps Left -> ActiveVolume.
        engine.ProcessFrame(SingleTouch(0.14, 0.70, 20));
        Assert.Equal(GestureState.PendingEdge, engine.State);

        engine.ProcessFrame(SingleTouch(0.14, 0.65, 35));
        Assert.Equal(GestureState.ActiveVolume, engine.State);
        Assert.Equal(EdgeSide.Left, engine.ActiveEdge);

        engine.ProcessFrame(SingleTouch(0.14, 0.55, 50)); // deltaY = +0.10 * BaseFullScaleFactor(1.15) * 2.0 = +0.23
        Assert.Equal(0.10 * EdgeGestureEngine.BaseFullScaleFactor * 2.0, lastDelta, precision: 5);

        engine.ProcessFrame(Lift(60));
        Assert.Equal(GestureState.Idle, engine.State);

        // Reset to defaults and verify X=0.14 goes back to center Bypassed behavior.
        AppSettings reset = service.ResetToDefaults();
        engine.UpdateSettings(reset);
        engine.ProcessFrame(SingleTouch(0.14, 0.70, 80));
        Assert.Equal(GestureState.Bypassed, engine.State);
        engine.ProcessFrame(Lift(90));
        Assert.Equal(GestureState.Idle, engine.State);
    }

    private static TouchFrame SingleTouch(double x, double y, long timeMs) =>
        new(IntPtr.Zero, [new TouchContact(1, (int)(x * 1000), (int)(y * 1000), x, y, true, true)], 1, timeMs);

    private static TouchFrame Lift(long timeMs) =>
        new(IntPtr.Zero, Array.Empty<TouchContact>(), 0, timeMs);

    private sealed class FakeRunRegistryStore : IRunRegistryStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? ReadRunValue(string valueName) =>
            _values.TryGetValue(valueName, out string? value) ? value : null;

        public void WriteRunValue(string valueName, string valueData) =>
            _values[valueName] = valueData;

        public void DeleteRunValue(string valueName) =>
            _values.Remove(valueName);
    }
}
