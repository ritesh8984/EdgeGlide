using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Services;
using Xunit;

namespace EdgeGlide.Tests;

public sealed class SystemControlDispatcherTests
{
    private const long TicksPerSecond = 1000;

    private static TouchFrame SingleTouch(double x, double y, long timeMs) =>
        new(IntPtr.Zero, [new TouchContact(1, (int)(x * 1000), (int)(y * 1000), x, y, true, true)], 1, timeMs);

    private static TouchFrame Lift(long timeMs) =>
        new(IntPtr.Zero, Array.Empty<TouchContact>(), 0, timeMs);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 1500)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs)
            {
                throw new TimeoutException("Timed out waiting for async dispatcher worker.");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Brightness_SyncsFromOsBaseline_ScalesRelativeDeltaAndClamps()
    {
        var fakeBrightness = new FakeBrightnessService { Supported = true, CurrentBrightness = 30 };
        var fakeAudio = new FakeAudioService();
        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);

        using var dispatcher = new SystemControlDispatcher(
            engine,
            fakeBrightness,
            fakeAudio,
            new AppSettings(),
            brightnessThrottleMs: 0,
            volumeThrottleMs: 0);
        dispatcher.Start();

        // Gesture 1: starts at 30%, slide up ΔY = 0.20 (+23.0% at 1.15x) -> 53%
        engine.ProcessFrame(SingleTouch(0.05, 0.70, 0));
        engine.ProcessFrame(SingleTouch(0.05, 0.66, 20)); // locks ActiveBrightness at Y=0.66
        engine.ProcessFrame(SingleTouch(0.05, 0.46, 40)); // ΔY = 0.20 -> +23%
        await WaitUntilAsync(() => fakeBrightness.CurrentBrightness == 53);
        engine.ProcessFrame(Lift(60));

        // External OS brightness changes to 15% between gestures -> next slide down clamps cleanly at 0%
        fakeBrightness.CurrentBrightness = 15;
        engine.ProcessFrame(SingleTouch(0.05, 0.20, 100));
        engine.ProcessFrame(SingleTouch(0.05, 0.24, 120)); // locks at Y=0.24
        engine.ProcessFrame(SingleTouch(0.05, 0.74, 140)); // ΔY = -0.50 -> -57.5% -> clamped 0%
        await WaitUntilAsync(() => fakeBrightness.CurrentBrightness == 0);
        engine.ProcessFrame(Lift(160));

        Assert.Equal(0, fakeBrightness.CurrentBrightness);
    }

    [Fact]
    public async Task Volume_ClampsAt100_ReversesDirectionSmoothly_AndUnmutesOnUpwardSlide()
    {
        var fakeBrightness = new FakeBrightnessService { Supported = true, CurrentBrightness = 50 };
        var fakeAudio = new FakeAudioService { VolumePercent = 90.0, IsMuted = true };
        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);

        using var dispatcher = new SystemControlDispatcher(
            engine,
            fakeBrightness,
            fakeAudio,
            new AppSettings { UnmuteOnVolumeUp = true },
            brightnessThrottleMs: 0,
            volumeThrottleMs: 0);
        dispatcher.Start();

        engine.ProcessFrame(SingleTouch(0.95, 0.70, 0));
        engine.ProcessFrame(SingleTouch(0.95, 0.66, 20)); // locks ActiveVolume at Y=0.66

        // Slide up +0.20 (+23% -> 90 + 23 = 113 -> clamped 100%, unmutes)
        engine.ProcessFrame(SingleTouch(0.95, 0.46, 40));
        await WaitUntilAsync(() => Math.Abs(fakeAudio.VolumePercent - 100.0) < 0.01 && !fakeAudio.IsMuted);

        // Reverse downward without lifting: ΔY = -0.130434... -> ~ -15% -> ~85%
        engine.ProcessFrame(SingleTouch(0.95, 0.5904347826, 60));
        await WaitUntilAsync(() => Math.Abs(fakeAudio.VolumePercent - 85.0) < 0.5);

        Assert.False(fakeAudio.IsMuted);
        Assert.InRange(fakeAudio.VolumePercent, 84.5, 85.5);
    }

    [Fact]
    public async Task RapidDeltas_CoalesceThroughDropOldestChannel_WithThrottledWrites()
    {
        var fakeBrightness = new FakeBrightnessService { Supported = true, CurrentBrightness = 10 };
        var fakeAudio = new FakeAudioService();
        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);

        using var dispatcher = new SystemControlDispatcher(
            engine,
            fakeBrightness,
            fakeAudio,
            new AppSettings(),
            brightnessThrottleMs: 40,
            volumeThrottleMs: 16);
        dispatcher.Start();

        engine.ProcessFrame(SingleTouch(0.05, 0.90, 0));
        engine.ProcessFrame(SingleTouch(0.05, 0.85, 20)); // locks at Y=0.85

        // Fire 50 rapid micro-updates totaling ΔY = +0.50 (+57.5% -> 10 + 57.5 = 67.5 -> 68%)
        double y = 0.85;
        for (int i = 1; i <= 50; i++)
        {
            y -= 0.01;
            engine.ProcessFrame(SingleTouch(0.05, y, 20 + i));
        }

        await WaitUntilAsync(() => fakeBrightness.CurrentBrightness == 68);
        engine.ProcessFrame(Lift(100));

        // Coalescing + 40 ms throttle avoids 50 separate WMI invocations while preserving final target.
        Assert.InRange(fakeBrightness.WriteCount, 1, 5);
        Assert.Equal(68, fakeBrightness.CurrentBrightness);
    }

    [Fact]
    public async Task DryRunMode_PreventsRealOsCalls_AndUnsupportedBrightnessAllowsDryRun()
    {
        var fakeBrightness = new FakeBrightnessService { Supported = false, CurrentBrightness = 50 };
        var fakeAudio = new FakeAudioService { VolumePercent = 40.0 };
        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);

        double? observedSimBrightness = null;
        using var dispatcher = new SystemControlDispatcher(
            engine,
            fakeBrightness,
            fakeAudio,
            new AppSettings(),
            brightnessThrottleMs: 0,
            volumeThrottleMs: 0);
        dispatcher.BrightnessLevelChanged += (pct, dryRun) =>
        {
            if (dryRun)
            {
                observedSimBrightness = pct;
            }
        };
        dispatcher.Start();

        // In live mode with WMI unsupported, left edge is bypassed
        Assert.False(engine.IsBrightnessSupported);

        // Switching to Dry-Run enables simulated left-edge testing without touching OS
        dispatcher.IsDryRun = true;
        Assert.True(engine.IsBrightnessSupported);

        engine.ProcessFrame(SingleTouch(0.05, 0.60, 0));
        engine.ProcessFrame(SingleTouch(0.05, 0.56, 20));
        engine.ProcessFrame(SingleTouch(0.05, 0.36, 40));
        await WaitUntilAsync(() => observedSimBrightness is > 70.0);

        Assert.Equal(0, fakeBrightness.WriteCount);
        Assert.Equal(0, fakeAudio.WriteCount);
    }

    [Fact]
    public async Task AudioEndpointHotSwap_ResyncsToNewlyBoundDeviceVolume()
    {
        var fakeBrightness = new FakeBrightnessService { Supported = true, CurrentBrightness = 50 };
        var fakeAudio = new FakeAudioService { VolumePercent = 75.0 };
        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);

        double latestVolume = -1;
        using var dispatcher = new SystemControlDispatcher(
            engine,
            fakeBrightness,
            fakeAudio,
            new AppSettings(),
            brightnessThrottleMs: 0,
            volumeThrottleMs: 0);
        dispatcher.VolumeLevelChanged += (pct, _, _) => latestVolume = pct;
        dispatcher.Start();

        await WaitUntilAsync(() => Math.Abs(latestVolume - 75.0) < 0.01);

        // Simulate plugging in Bluetooth headphones at 22% volume
        fakeAudio.VolumePercent = 22.0;
        fakeAudio.SimulateEndpointChanged("Headphones (Bluetooth)");

        await WaitUntilAsync(() => Math.Abs(latestVolume - 22.0) < 0.01);
        Assert.Equal(22.0, latestVolume, precision: 2);
    }

    [Fact]
    public async Task DisplayOrResumeRefresh_RestoresBrightnessSupportAndSyncsWithoutHudPopup()
    {
        var fakeBrightness = new FakeBrightnessService { Supported = false, CurrentBrightness = 64 };
        var fakeAudio = new FakeAudioService { VolumePercent = 40.0 };
        var engine = new EdgeGestureEngine(new AppSettings(), null, TicksPerSecond);

        int hudNotifications = 0;
        using var dispatcher = new SystemControlDispatcher(
            engine,
            fakeBrightness,
            fakeAudio,
            new AppSettings(),
            brightnessThrottleMs: 0,
            volumeThrottleMs: 0);
        dispatcher.HudFeedbackRequested += _ => Interlocked.Increment(ref hudNotifications);
        dispatcher.Start();

        Assert.False(engine.IsBrightnessSupported);

        // Simulate display wake / monitor topology change bringing internal panel back online.
        fakeBrightness.Supported = true;
        fakeBrightness.CurrentBrightness = 64;
        dispatcher.RefreshHardwareSupportAndSync();

        Assert.True(engine.IsBrightnessSupported);
        await WaitUntilAsync(() => Math.Abs(dispatcher.CurrentBrightnessPercent - 64.0) < 0.01);
        Assert.Equal(0, hudNotifications);
    }

    private sealed class FakeBrightnessService : IBrightnessService
    {
        public bool Supported { get; set; } = true;
        public byte CurrentBrightness { get; set; } = 50;
        public int WriteCount { get; private set; }

        public bool IsSupported => Supported;
        public string StatusSummary => Supported ? "Fake WMI OK" : "Fake WMI Unsupported";

        public void RefreshSupport()
        {
        }

        public double? ReadBrightnessPercent() => Supported ? CurrentBrightness : null;

        public bool SetBrightnessPercent(byte targetPercent)
        {
            if (!Supported)
            {
                return false;
            }

            WriteCount++;
            CurrentBrightness = targetPercent;
            return true;
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeAudioService : IAudioService
    {
        public bool Available { get; set; } = true;
        public string DeviceName { get; set; } = "Fake Speakers";
        public double VolumePercent { get; set; } = 50.0;
        public bool IsMuted { get; set; }
        public int WriteCount { get; private set; }

        public bool IsAvailable => Available;
        public string ActiveDeviceName => DeviceName;

        public event Action<string>? EndpointChanged;

        public (double VolumePercent, bool IsMuted)? ReadVolume() =>
            Available ? (VolumePercent, IsMuted) : null;

        public bool SetVolumePercent(double targetPercent, bool unmuteIfMuted)
        {
            if (!Available)
            {
                return false;
            }

            WriteCount++;
            if (unmuteIfMuted && targetPercent > 0.0)
            {
                IsMuted = false;
            }

            VolumePercent = Math.Clamp(targetPercent, 0.0, 100.0);
            return true;
        }

        public void RefreshEndpoint()
        {
        }

        public void SimulateEndpointChanged(string newName)
        {
            DeviceName = newName;
            EndpointChanged?.Invoke(newName);
        }

        public void Dispose()
        {
        }
    }
}
