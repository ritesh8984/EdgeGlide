namespace EdgeGlide.Models;

/// <summary>
/// Runtime configuration model matching the schema and bounds defined in docs/TRD.md.
/// Persisted to %AppData%\EdgeGlide\settings.json starting in Phase 5.
/// </summary>
public sealed class AppSettings
{
    public const double MinEdgeZoneWidthPercent = 5.0;
    public const double MaxEdgeZoneWidthPercent = 20.0;
    public const double MinSensitivity = 0.3;
    public const double MaxSensitivity = 2.5;

    public int Version { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public double EdgeZoneWidthPercent { get; set; } = 10.0;
    public double Sensitivity { get; set; } = 1.0;
    public bool SwapLeftRightEdges { get; set; }
    public string HudPosition { get; set; } = "EdgeAligned";
    public bool RunAtStartup { get; set; }
    public bool UnmuteOnVolumeUp { get; set; } = true;

    public AppSettings CloneNormalized()
    {
        string normalizedHud = HudPosition is "EdgeAligned" or "BottomCenter" or "TopCenter"
            ? HudPosition
            : "EdgeAligned";

        double edgeWidth = double.IsFinite(EdgeZoneWidthPercent)
            ? Math.Clamp(EdgeZoneWidthPercent, MinEdgeZoneWidthPercent, MaxEdgeZoneWidthPercent)
            : 10.0;

        double sensitivity = double.IsFinite(Sensitivity)
            ? Math.Clamp(Sensitivity, MinSensitivity, MaxSensitivity)
            : 1.0;

        return new AppSettings
        {
            Version = Version > 0 ? Version : 1,
            Enabled = Enabled,
            EdgeZoneWidthPercent = edgeWidth,
            Sensitivity = sensitivity,
            SwapLeftRightEdges = SwapLeftRightEdges,
            HudPosition = normalizedHud,
            RunAtStartup = RunAtStartup,
            UnmuteOnVolumeUp = UnmuteOnVolumeUp
        };
    }
}
