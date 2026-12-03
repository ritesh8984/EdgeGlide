using EdgeGlide.Core;
using EdgeGlide.Models;
using Xunit;

namespace EdgeGlide.Tests;

public sealed class EdgeGestureEngineTests
{
    private const long TicksPerSecond = 1000; // 1 tick = 1 ms for deterministic test timing

    private static TouchFrame SingleTouch(double x, double y, long timeMs, int contactId = 1, bool confidence = true)
    {
        var contact = new TouchContact(contactId, (int)(x * 1000), (int)(y * 1000), x, y, TipSwitch: true, confidence);
        return new TouchFrame(IntPtr.Zero, [contact], 1, timeMs);
    }

    private static TouchFrame MultiTouch(int count, double x1, double y1, long timeMs)
    {
        var contacts = new List<TouchContact>(count);
        for (int i = 0; i < count; i++)
        {
            contacts.Add(new TouchContact(i + 1, (int)(x1 * 1000), (int)(y1 * 1000), x1, y1, TipSwitch: true, Confidence: true));
        }

        return new TouchFrame(IntPtr.Zero, contacts, count, timeMs);
    }

    private static TouchFrame Lift(long timeMs) =>
        new(IntPtr.Zero, Array.Empty<TouchContact>(), 0, timeMs);

    [Fact]
    public void LeftEdge_VerticalSlideUp_LocksBrightnessFreezesCursorAndEmitsPositiveDelta()
    {
        var freezeHistory = new List<bool>();
        var deltas = new List<(EdgeSide Edge, double Delta)>();
        var engine = new EdgeGestureEngine(new AppSettings(), freezeHistory.Add, TicksPerSecond);
        engine.EdgeSlideDelta += (side, delta) => deltas.Add((side, delta));

        // Land inside default 10% left edge
        engine.ProcessFrame(SingleTouch(0.05, 0.70, 0));
        Assert.Equal(GestureState.PendingEdge, engine.State);
        Assert.True(freezeHistory[^1]);

        // Cross vertical dead-zone upward (Y decreases)
        engine.ProcessFrame(SingleTouch(0.05, 0.66, 20));
        Assert.Equal(GestureState.ActiveBrightness, engine.State);
        Assert.True(freezeHistory[^1]);

        // Slide upward further (ΔY = +0.20 * 1.0 * 1.15 = +0.23)
        engine.ProcessFrame(SingleTouch(0.05, 0.46, 40));
        Assert.Single(deltas);
        Assert.Equal(EdgeSide.Left, deltas[0].Edge);
        Assert.Equal(0.20 * EdgeGestureEngine.BaseFullScaleFactor, deltas[0].Delta, precision: 6);

        // Lift finger -> Idle and cursor released
        engine.ProcessFrame(Lift(60));
        Assert.Equal(GestureState.Idle, engine.State);
        Assert.False(freezeHistory[^1]);
    }

    [Fact]
    public void RightEdge_VerticalSlideDown_LocksVolumeAndEmitsNegativeDelta()
    {
        bool frozen = false;
        var deltas = new List<(EdgeSide Edge, double Delta)>();
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);
        engine.EdgeSlideDelta += (side, delta) => deltas.Add((side, delta));

        engine.ProcessFrame(SingleTouch(0.95, 0.20, 0));
        Assert.Equal(GestureState.PendingEdge, engine.State);
        Assert.True(frozen);

        engine.ProcessFrame(SingleTouch(0.95, 0.24, 15));
        Assert.Equal(GestureState.ActiveVolume, engine.State);

        engine.ProcessFrame(SingleTouch(0.95, 0.34, 30));
        Assert.Single(deltas);
        Assert.Equal(EdgeSide.Right, deltas[0].Edge);
        Assert.True(deltas[0].Delta < 0);

        engine.ProcessFrame(Lift(50));
        Assert.Equal(GestureState.Idle, engine.State);
        Assert.False(frozen);
    }

    [Fact]
    public void SwapLeftRightEdges_RoutesLeftToVolumeAndRightToBrightness()
    {
        var settings = new AppSettings { SwapLeftRightEdges = true };
        var engine = new EdgeGestureEngine(settings, _ => { }, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 0));
        engine.ProcessFrame(SingleTouch(0.05, 0.45, 20));
        Assert.Equal(GestureState.ActiveVolume, engine.State);

        engine.ProcessFrame(Lift(40));

        engine.ProcessFrame(SingleTouch(0.95, 0.50, 60));
        engine.ProcessFrame(SingleTouch(0.95, 0.45, 80));
        Assert.Equal(GestureState.ActiveBrightness, engine.State);
    }

    [Fact]
    public void CenterZoneStart_BypassesWithoutFreezingCursorUntilLift()
    {
        var freezeHistory = new List<bool>();
        var engine = new EdgeGestureEngine(new AppSettings(), freezeHistory.Add, TicksPerSecond);

        // Start in center then drag into left edge: must remain Bypassed until lift
        engine.ProcessFrame(SingleTouch(0.50, 0.50, 0));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.All(freezeHistory, f => Assert.False(f));

        engine.ProcessFrame(SingleTouch(0.05, 0.40, 20));
        engine.ProcessFrame(SingleTouch(0.05, 0.20, 40));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.All(freezeHistory, f => Assert.False(f));

        engine.ProcessFrame(Lift(60));
        Assert.Equal(GestureState.Idle, engine.State);
    }

    [Fact]
    public void PendingEdge_HorizontalInwardDrag_RejectsToBypassedAndReleasesCursor()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 0));
        Assert.True(frozen);

        // Move horizontally > DeadZoneX (0.020) inward toward center
        engine.ProcessFrame(SingleTouch(0.08, 0.502, 15));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);
    }

    [Fact]
    public void PendingEdge_EdgeTapLift_ReturnsToIdleAndUnfreezes()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 0));
        Assert.Equal(GestureState.PendingEdge, engine.State);
        Assert.True(frozen);

        engine.ProcessFrame(Lift(50));
        Assert.Equal(GestureState.Idle, engine.State);
        Assert.False(frozen);
    }

    [Fact]
    public void PendingEdge_DwellTimeout300ms_RejectsToBypassedAndUnfreezes()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 100));
        Assert.Equal(GestureState.PendingEdge, engine.State);
        Assert.True(frozen);

        Assert.False(engine.CheckTimeouts(350));
        Assert.Equal(GestureState.PendingEdge, engine.State);

        Assert.True(engine.CheckTimeouts(400));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);
    }

    [Fact]
    public void MultiFingerTouch_DuringActiveSlide_AbortsImmediatelyAndUnfreezesUntilFullLift()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.95, 0.60, 0));
        engine.ProcessFrame(SingleTouch(0.95, 0.55, 20));
        Assert.Equal(GestureState.ActiveVolume, engine.State);
        Assert.True(frozen);

        // 2nd finger lands
        engine.ProcessFrame(MultiTouch(2, 0.95, 0.54, 30));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);

        // Lifting 1 finger leaving 1 finger stays Bypassed (must not start mid-scroll)
        engine.ProcessFrame(SingleTouch(0.95, 0.50, 40));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);

        // Lifting all fingers resets to Idle
        engine.ProcessFrame(Lift(60));
        Assert.Equal(GestureState.Idle, engine.State);
    }

    [Fact]
    public void PalmContact_ConfidenceFalse_BypassesWithoutFreezing()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.04, 0.50, 0, confidence: false));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);
    }

    [Fact]
    public void ActiveSlide_MotionlessPauseFor1500ms_ContinuesSmoothlyWithoutDropping()
    {
        bool frozen = false;
        var deltas = new List<double>();
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);
        engine.EdgeSlideDelta += (_, delta) => deltas.Add(delta);

        engine.ProcessFrame(SingleTouch(0.05, 0.70, 0));
        engine.ProcessFrame(SingleTouch(0.05, 0.65, 20));
        Assert.Equal(GestureState.ActiveBrightness, engine.State);

        // No packets for 1500 ms (simulating Slots=1 motionless pause), check timeouts -> stays active
        Assert.False(engine.CheckTimeouts(1520));
        Assert.Equal(GestureState.ActiveBrightness, engine.State);
        Assert.True(frozen);

        // Resume sliding upward
        engine.ProcessFrame(SingleTouch(0.05, 0.55, 1600));
        Assert.Equal(GestureState.ActiveBrightness, engine.State);
        Assert.Single(deltas);
        Assert.True(deltas[0] > 0);
    }

    [Fact]
    public void BrightnessUnsupported_BypassesLeftEdgeWhileVolumeRemainsActive()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond)
        {
            IsBrightnessSupported = false
        };

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 0));
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);

        engine.ProcessFrame(Lift(20));

        engine.ProcessFrame(SingleTouch(0.95, 0.50, 30));
        engine.ProcessFrame(SingleTouch(0.95, 0.45, 50));
        Assert.Equal(GestureState.ActiveVolume, engine.State);
        Assert.True(frozen);
    }

    [Fact]
    public void WatchdogFailsafes_ForceIdleAndForceBypass_ReleaseFreeze()
    {
        bool frozen = false;
        var engine = new EdgeGestureEngine(new AppSettings(), f => frozen = f, TicksPerSecond);

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 0));
        engine.ProcessFrame(SingleTouch(0.05, 0.45, 20));
        Assert.True(frozen);

        engine.ForceIdle();
        Assert.Equal(GestureState.Idle, engine.State);
        Assert.False(frozen);

        engine.ProcessFrame(SingleTouch(0.05, 0.50, 100));
        engine.ProcessFrame(SingleTouch(0.05, 0.45, 120));
        Assert.True(frozen);

        engine.ForceBypass();
        Assert.Equal(GestureState.Bypassed, engine.State);
        Assert.False(frozen);
    }

    [Fact]
    public void AppSettings_CloneNormalized_ClampsOutOfRangeValues()
    {
        var raw = new AppSettings
        {
            Version = 0,
            EdgeZoneWidthPercent = 45.0,
            Sensitivity = 0.05,
            HudPosition = "InvalidPos"
        };

        AppSettings norm = raw.CloneNormalized();
        Assert.Equal(1, norm.Version);
        Assert.Equal(AppSettings.MaxEdgeZoneWidthPercent, norm.EdgeZoneWidthPercent);
        Assert.Equal(AppSettings.MinSensitivity, norm.Sensitivity);
        Assert.Equal("EdgeAligned", norm.HudPosition);
    }

    [Fact]
    public void TouchFrame_CreateEmptyAndCreateSingle_BehaveAsImmutableReadOnlyList()
    {
        TouchFrame empty = TouchFrame.CreateEmpty(IntPtr.Zero, 100);
        Assert.Equal(0, empty.ContactCount);
        Assert.Empty(empty.Contacts);
        Assert.Throws<ArgumentOutOfRangeException>(() => empty.Contacts[0]);

        var contact = new TouchContact(7, 50, 400, 0.05, 0.45, true, true);
        TouchFrame single = TouchFrame.CreateSingle(IntPtr.Zero, contact, 200);
        Assert.Equal(1, single.ContactCount);
        Assert.Single(single.Contacts);
        Assert.Equal(contact, single.Contacts[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => single.Contacts[1]);

        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);
        engine.ProcessFrame(single);
        Assert.Equal(GestureState.PendingEdge, engine.State);
        engine.ProcessFrame(empty);
        Assert.Equal(GestureState.Idle, engine.State);
    }
}
