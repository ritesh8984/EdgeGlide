using System.Diagnostics;
using System.Threading.Channels;
using EdgeGlide.Models;
using EdgeGlide.Services;

namespace EdgeGlide.Core;

public enum HudControlKind
{
    Brightness = 0,
    Volume = 1
}

public readonly record struct HudFeedback(
    HudControlKind Kind,
    EdgeSide Edge,
    double Percent,
    bool IsMuted);

/// <summary>
/// Connects EdgeGestureEngine events to BrightnessService and AudioService via
/// non-blocking, latest-wins bounded Channels (DropOldest) with OS call throttling.
/// </summary>
public sealed class SystemControlDispatcher : IDisposable
{
    public const int DefaultBrightnessThrottleMs = 33; // <= 30 Hz WMI cap
    public const int DefaultVolumeThrottleMs = 16;     // <= 60 Hz Core Audio cap

    private readonly EdgeGestureEngine _engine;
    private readonly IBrightnessService _brightnessService;
    private readonly IAudioService _audioService;
    private readonly AppLogger? _logger;
    private readonly int _brightnessThrottleMs;
    private readonly int _volumeThrottleMs;

    private readonly Channel<bool> _brightnessSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<bool> _volumeSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly object _brightnessLock = new();
    private readonly object _volumeLock = new();
    private readonly CancellationTokenSource _cts = new();

    private AppSettings _settings;
    private volatile bool _isDryRun;
    private bool _brightnessResync;
    private bool _brightnessNotifyHud;
    private EdgeSide _brightnessEdge = EdgeSide.Left;
    private double _brightnessPendingDelta;
    private double _brightnessLevel = 50.0;
    private int _lastCommittedBrightness = -1;
    private long _lastBrightnessCommitTicks;

    private bool _volumeResync;
    private bool _volumeNotifyHud;
    private EdgeSide _volumeEdge = EdgeSide.Right;
    private double _volumePendingDelta;
    private double _volumeLevel = 50.0;
    private bool _volumeMuted;
    private double _lastCommittedVolume = -1.0;
    private long _lastVolumeCommitTicks;

    private Task? _brightnessTask;
    private Task? _volumeTask;
    private int _disposed;

    public SystemControlDispatcher(
        EdgeGestureEngine engine,
        IBrightnessService brightnessService,
        IAudioService audioService,
        AppSettings? initialSettings = null,
        AppLogger? logger = null,
        int brightnessThrottleMs = DefaultBrightnessThrottleMs,
        int volumeThrottleMs = DefaultVolumeThrottleMs)
    {
        _engine = engine;
        _brightnessService = brightnessService;
        _audioService = audioService;
        _settings = (initialSettings ?? new AppSettings()).CloneNormalized();
        _logger = logger;
        _brightnessThrottleMs = Math.Max(0, brightnessThrottleMs);
        _volumeThrottleMs = Math.Max(0, volumeThrottleMs);

        SyncEngineBrightnessSupport();

        _engine.GestureStateChanged += OnGestureStateChanged;
        _engine.EdgeSlideDelta += OnEdgeSlideDelta;
        _audioService.EndpointChanged += OnAudioEndpointChanged;
    }

    private void OnAudioEndpointChanged(string _)
    {
        lock (_volumeLock)
        {
            _volumeResync = true;
            _volumePendingDelta = 0.0;
            _lastCommittedVolume = -1.0;
        }

        _volumeSignal.Writer.TryWrite(true);
    }

    public event Action<double, bool>? BrightnessLevelChanged;
    public event Action<double, bool, bool>? VolumeLevelChanged;
    public event Action<HudFeedback>? HudFeedbackRequested;

    public double CurrentBrightnessPercent
    {
        get
        {
            lock (_brightnessLock)
            {
                return _brightnessLevel;
            }
        }
    }

    public double CurrentVolumePercent
    {
        get
        {
            lock (_volumeLock)
            {
                return _volumeLevel;
            }
        }
    }

    public bool IsVolumeMuted
    {
        get
        {
            lock (_volumeLock)
            {
                return _volumeMuted;
            }
        }
    }

    public bool IsDryRun
    {
        get => _isDryRun;
        set
        {
            if (_isDryRun != value)
            {
                _isDryRun = value;
                SyncEngineBrightnessSupport();
                _logger?.Info(nameof(SystemControlDispatcher), $"Control mode switched to {(value ? "Dry-Run Simulation" : "Live OS Control")}.");
                RequestInitialSync();
            }
        }
    }

    public void Start()
    {
        if (_brightnessTask is not null)
        {
            return;
        }

        _brightnessTask = Task.Run(() => ProcessBrightnessLoopAsync(_cts.Token));
        _volumeTask = Task.Run(() => ProcessVolumeLoopAsync(_cts.Token));
        RequestInitialSync();
    }

    public void UpdateSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings.CloneNormalized();
    }

    public void RefreshHardwareSupportAndSync()
    {
        SyncEngineBrightnessSupport();
        RequestInitialSync();
    }

    public void ResetDryRunCounters(double percent = 50.0)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);

        lock (_brightnessLock)
        {
            _brightnessLevel = clamped;
            _brightnessPendingDelta = 0.0;
            _lastCommittedBrightness = -1;
        }

        lock (_volumeLock)
        {
            _volumeLevel = clamped;
            _volumePendingDelta = 0.0;
            _volumeMuted = false;
            _lastCommittedVolume = -1.0;
        }

        if (_isDryRun)
        {
            BrightnessLevelChanged?.Invoke(clamped, true);
            VolumeLevelChanged?.Invoke(clamped, false, true);
        }
    }

    public void RequestInitialSync()
    {
        lock (_brightnessLock)
        {
            _brightnessResync = true;
            _brightnessPendingDelta = 0.0;
            _lastCommittedBrightness = -1;
        }

        lock (_volumeLock)
        {
            _volumeResync = true;
            _volumePendingDelta = 0.0;
            _lastCommittedVolume = -1.0;
        }

        _brightnessSignal.Writer.TryWrite(true);
        _volumeSignal.Writer.TryWrite(true);
    }

    private void SyncEngineBrightnessSupport()
    {
        _engine.IsBrightnessSupported = _isDryRun || _brightnessService.IsSupported;
    }

    // Executes synchronously on InputPumpThread: strictly non-blocking TryWrite only.
    private void OnGestureStateChanged(GestureState state, EdgeSide side)
    {
        if (state == GestureState.ActiveBrightness)
        {
            lock (_brightnessLock)
            {
                _brightnessResync = true;
                _brightnessNotifyHud = true;
                _brightnessEdge = side;
                _brightnessPendingDelta = 0.0;
                _lastCommittedBrightness = -1;
            }

            _brightnessSignal.Writer.TryWrite(true);
        }
        else if (state == GestureState.ActiveVolume)
        {
            lock (_volumeLock)
            {
                _volumeResync = true;
                _volumeNotifyHud = true;
                _volumeEdge = side;
                _volumePendingDelta = 0.0;
                _lastCommittedVolume = -1.0;
            }

            _volumeSignal.Writer.TryWrite(true);
        }
    }

    // Executes synchronously on InputPumpThread: accumulates delta and signals DropOldest channel.
    private void OnEdgeSlideDelta(EdgeSide side, double normalizedDeltaY)
    {
        GestureState target = _engine.ResolveTargetState(side);
        double deltaPercent = normalizedDeltaY * 100.0;

        if (target == GestureState.ActiveBrightness)
        {
            lock (_brightnessLock)
            {
                _brightnessNotifyHud = true;
                _brightnessEdge = side;
                _brightnessPendingDelta += deltaPercent;
            }

            _brightnessSignal.Writer.TryWrite(true);
        }
        else if (target == GestureState.ActiveVolume)
        {
            lock (_volumeLock)
            {
                _volumeNotifyHud = true;
                _volumeEdge = side;
                _volumePendingDelta += deltaPercent;
            }

            _volumeSignal.Writer.TryWrite(true);
        }
    }

    private async Task ProcessBrightnessLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _brightnessSignal.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_brightnessSignal.Reader.TryRead(out _))
                {
                }

                await WaitRemainingThrottleAsync(_lastBrightnessCommitTicks, _brightnessThrottleMs, ct).ConfigureAwait(false);

                bool resync;
                bool notifyHud;
                EdgeSide edge;
                double delta;
                bool dryRun = _isDryRun;

                lock (_brightnessLock)
                {
                    resync = _brightnessResync;
                    _brightnessResync = false;
                    notifyHud = _brightnessNotifyHud;
                    _brightnessNotifyHud = false;
                    edge = _brightnessEdge;
                    delta = _brightnessPendingDelta;
                    _brightnessPendingDelta = 0.0;
                }

                if (resync && !dryRun)
                {
                    double? osLevel = _brightnessService.ReadBrightnessPercent();
                    if (osLevel.HasValue)
                    {
                        _brightnessLevel = osLevel.Value;
                        _lastCommittedBrightness = (int)Math.Round(osLevel.Value);
                    }
                    else
                    {
                        SyncEngineBrightnessSupport();
                    }
                }

                bool hasDelta = Math.Abs(delta) > 1e-6;
                if (hasDelta)
                {
                    _brightnessLevel = Math.Clamp(_brightnessLevel + delta, 0.0, 100.0);
                }

                if (!dryRun && hasDelta)
                {
                    byte targetByte = (byte)Math.Clamp((int)Math.Round(_brightnessLevel), 0, 100);
                    if (targetByte != _lastCommittedBrightness)
                    {
                        if (_brightnessService.SetBrightnessPercent(targetByte))
                        {
                            _lastCommittedBrightness = targetByte;
                        }
                        else
                        {
                            SyncEngineBrightnessSupport();
                        }

                        _lastBrightnessCommitTicks = Stopwatch.GetTimestamp();
                    }
                }

                if (resync || hasDelta)
                {
                    BrightnessLevelChanged?.Invoke(_brightnessLevel, dryRun);
                }

                if (notifyHud && (resync || hasDelta))
                {
                    HudFeedbackRequested?.Invoke(new HudFeedback(HudControlKind.Brightness, edge, _brightnessLevel, false));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task ProcessVolumeLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _volumeSignal.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_volumeSignal.Reader.TryRead(out _))
                {
                }

                await WaitRemainingThrottleAsync(_lastVolumeCommitTicks, _volumeThrottleMs, ct).ConfigureAwait(false);

                bool resync;
                bool notifyHud;
                EdgeSide edge;
                double delta;
                bool dryRun = _isDryRun;

                lock (_volumeLock)
                {
                    resync = _volumeResync;
                    _volumeResync = false;
                    notifyHud = _volumeNotifyHud;
                    _volumeNotifyHud = false;
                    edge = _volumeEdge;
                    delta = _volumePendingDelta;
                    _volumePendingDelta = 0.0;
                }

                if (resync && !dryRun)
                {
                    (double VolumePercent, bool IsMuted)? current = _audioService.ReadVolume();
                    if (current.HasValue)
                    {
                        _volumeLevel = current.Value.VolumePercent;
                        _volumeMuted = current.Value.IsMuted;
                        _lastCommittedVolume = current.Value.VolumePercent;
                    }
                }

                bool hasDelta = Math.Abs(delta) > 1e-6;
                if (hasDelta)
                {
                    _volumeLevel = Math.Clamp(_volumeLevel + delta, 0.0, 100.0);
                }

                bool shouldUnmute = _settings.UnmuteOnVolumeUp && delta > 0.0 && _volumeLevel > 0.0;

                if (!dryRun && hasDelta)
                {
                    bool endpointSnap = _volumeLevel is 0.0 or 100.0;
                    if (Math.Abs(_volumeLevel - _lastCommittedVolume) >= 0.2 || endpointSnap || (shouldUnmute && _volumeMuted))
                    {
                        if (_audioService.SetVolumePercent(_volumeLevel, shouldUnmute))
                        {
                            _lastCommittedVolume = _volumeLevel;
                            if (shouldUnmute && _volumeLevel > 0.0)
                            {
                                _volumeMuted = false;
                            }
                        }

                        _lastVolumeCommitTicks = Stopwatch.GetTimestamp();
                    }
                }
                else if (dryRun && shouldUnmute)
                {
                    _volumeMuted = false;
                }

                if (resync || hasDelta)
                {
                    VolumeLevelChanged?.Invoke(_volumeLevel, _volumeMuted, dryRun);
                }

                if (notifyHud && (resync || hasDelta))
                {
                    HudFeedbackRequested?.Invoke(new HudFeedback(HudControlKind.Volume, edge, _volumeLevel, _volumeMuted));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private static async Task WaitRemainingThrottleAsync(long lastCommitTicks, int throttleMs, CancellationToken ct)
    {
        if (throttleMs <= 0 || lastCommitTicks == 0)
        {
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - lastCommitTicks) * 1000.0 / Stopwatch.Frequency;
        int remainingMs = (int)Math.Ceiling(throttleMs - elapsedMs);
        if (remainingMs > 0)
        {
            await Task.Delay(remainingMs, ct).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _engine.GestureStateChanged -= OnGestureStateChanged;
        _engine.EdgeSlideDelta -= OnEdgeSlideDelta;
        _audioService.EndpointChanged -= OnAudioEndpointChanged;

        _cts.Cancel();
        _brightnessSignal.Writer.TryComplete();
        _volumeSignal.Writer.TryComplete();

        try
        {
            Task.WhenAll(
                _brightnessTask ?? Task.CompletedTask,
                _volumeTask ?? Task.CompletedTask).Wait(1500);
        }
        catch (AggregateException)
        {
            // Ignore cancellation on teardown.
        }

        _cts.Dispose();
    }
}
