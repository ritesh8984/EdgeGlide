using System.Text;
using System.Windows;
using System.Windows.Media;
using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Native;
using EdgeGlide.Services;

namespace EdgeGlide.UI;

/// <summary>
/// Diagnostic verification window covering Raw Input (Phase 1), Gesture FSM / Hook Guard (Phase 2),
/// and Live/Dry-Run Brightness &amp; Volume controls (Phase 3).
/// Replaced by TrayManager and SettingsWindow in Phases 4-5.
/// </summary>
public partial class Phase1DiagnosticWindow : Window
{
    private const int MaxVisibleLogLines = 150;
    private static readonly SolidColorBrush BrushIdle = new(Color.FromRgb(0x8C, 0xD4, 0xFF));
    private static readonly SolidColorBrush BrushPending = new(Color.FromRgb(0xFC, 0xE1, 0x00));
    private static readonly SolidColorBrush BrushActive = new(Color.FromRgb(0x6C, 0xCB, 0x5F));
    private static readonly SolidColorBrush BrushBypassed = new(Color.FromRgb(0xFF, 0x99, 0xA4));
    private static readonly SolidColorBrush BrushFrozen = new(Color.FromRgb(0xFF, 0xA0, 0x40));

    private readonly RawTouchpadListener _listener;
    private readonly EdgeGestureEngine _engine;
    private readonly MouseHookGuard _hookGuard;
    private readonly IBrightnessService _brightnessService;
    private readonly IAudioService _audioService;
    private readonly SystemControlDispatcher _controlDispatcher;
    private readonly AppLogger _logger;
    private readonly Queue<string> _visibleLines = new();
    private readonly object _logLock = new();
    private readonly object _stateLock = new();

    private int _lastLoggedCount = -1;
    private int _uiLogUpdateQueued;
    private int _uiTouchUpdateQueued;
    private int _uiGestureUpdateQueued;
    private volatile int _latestCount;
    private volatile string _latestContactsSummary = "Waiting for touchpad contact...";

    private GestureState _latestState = GestureState.Idle;
    private EdgeSide _latestEdge = EdgeSide.None;
    private bool _latestFrozen;
    private double _displayBrightness = 50.0;
    private double _displayVolume = 50.0;
    private bool _displayMuted;
    private bool _displayDryRun;
    private volatile bool _isClosed;

    internal Phase1DiagnosticWindow(
        RawTouchpadListener listener,
        EdgeGestureEngine engine,
        MouseHookGuard hookGuard,
        IBrightnessService brightnessService,
        IAudioService audioService,
        SystemControlDispatcher controlDispatcher,
        AppLogger logger)
    {
        InitializeComponent();
        _listener = listener;
        _engine = engine;
        _hookGuard = hookGuard;
        _brightnessService = brightnessService;
        _audioService = audioService;
        _controlDispatcher = controlDispatcher;
        _logger = logger;

        LogPathText.Text = $"Log file: {_logger.LogFilePath}";
        FreezeEnabledCheckBox.IsChecked = _hookGuard.IsFreezeEnabled;
        DryRunCheckBox.IsChecked = _controlDispatcher.IsDryRun;
        _latestState = _engine.State;
        _latestEdge = _engine.ActiveEdge;
        _latestFrozen = _hookGuard.IsCursorFrozen;
        _displayBrightness = _controlDispatcher.CurrentBrightnessPercent;
        _displayVolume = _controlDispatcher.CurrentVolumePercent;
        _displayMuted = _controlDispatcher.IsVolumeMuted;
        _displayDryRun = _controlDispatcher.IsDryRun;

        UpdateDeviceSummary(_listener.GetDetectedDevices());
        UpdateHardwareEndpoints();
        QueueGestureUiRefresh();

        foreach (string existingLine in _logger.GetRecentEntriesFromDisk(MaxVisibleLogLines))
        {
            if (_visibleLines.Count >= MaxVisibleLogLines)
            {
                _visibleLines.Dequeue();
            }

            _visibleLines.Enqueue(existingLine);
        }

        if (_visibleLines.Count > 0)
        {
            LogOutputBox.Text = string.Join(Environment.NewLine, _visibleLines);
            LogOutputBox.ScrollToEnd();
        }

        _listener.DevicesChanged += OnDevicesChanged;
        _listener.TouchFrameReceived += OnTouchFrameReceived;
        _engine.GestureStateChanged += OnGestureStateChanged;
        _hookGuard.FreezeStateChanged += OnFreezeStateChanged;
        _controlDispatcher.BrightnessLevelChanged += OnBrightnessLevelChanged;
        _controlDispatcher.VolumeLevelChanged += OnVolumeLevelChanged;
        _audioService.EndpointChanged += OnAudioEndpointChanged;
        _logger.EntryLogged += OnEntryLogged;

        Closed += (_, _) =>
        {
            _isClosed = true;
            _listener.DevicesChanged -= OnDevicesChanged;
            _listener.TouchFrameReceived -= OnTouchFrameReceived;
            _engine.GestureStateChanged -= OnGestureStateChanged;
            _hookGuard.FreezeStateChanged -= OnFreezeStateChanged;
            _controlDispatcher.BrightnessLevelChanged -= OnBrightnessLevelChanged;
            _controlDispatcher.VolumeLevelChanged -= OnVolumeLevelChanged;
            _audioService.EndpointChanged -= OnAudioEndpointChanged;
            _logger.EntryLogged -= OnEntryLogged;

            lock (_logLock)
            {
                _visibleLines.Clear();
            }

            LogOutputBox.Clear();
            DeviceSummaryText.Text = string.Empty;
            LiveContactsText.Text = string.Empty;
        };
    }

    private void OnDevicesChanged(IReadOnlyList<TouchpadDeviceInfo> devices)
    {
        if (_isClosed)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed)
            {
                UpdateDeviceSummary(devices);
            }
        });
    }

    private void OnAudioEndpointChanged(string deviceName)
    {
        if (_isClosed)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed)
            {
                UpdateHardwareEndpoints();
            }
        });
    }

    private void UpdateHardwareEndpoints()
    {
        BrightnessStatusText.Text = $"Brightness: {_brightnessService.StatusSummary}";
        BrightnessStatusText.Foreground = _brightnessService.IsSupported ? BrushActive : BrushPending;

        AudioStatusText.Text = $"Audio: {_audioService.ActiveDeviceName}";
        AudioStatusText.Foreground = _audioService.IsAvailable ? BrushIdle : BrushBypassed;
    }

    private void UpdateDeviceSummary(IReadOnlyList<TouchpadDeviceInfo> devices)
    {
        if (devices.Count == 0)
        {
            DeviceSummaryText.Text = "No Windows Precision Touchpad (HID 0x0D / 0x05) detected.";
            return;
        }

        var sb = new StringBuilder();
        for (int i = 0; i < devices.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine($"[{i + 1}] {devices[i].FormatSummary()}");
            sb.Append($"    {devices[i].DeviceName}");
        }

        DeviceSummaryText.Text = sb.ToString();
    }

    private void OnTouchFrameReceived(TouchFrame frame)
    {
        if (_isClosed)
        {
            return;
        }

        var sb = new StringBuilder();
        if (frame.Contacts.Count == 0)
        {
            sb.Append("All fingers lifted (0 active contacts).");
        }
        else
        {
            for (int i = 0; i < frame.Contacts.Count; i++)
            {
                TouchContact c = frame.Contacts[i];
                if (i > 0)
                {
                    sb.AppendLine();
                }

                sb.Append(
                    $"Contact#{c.ContactId} | Tip={(c.TipSwitch ? 1 : 0)} | Conf={(c.Confidence ? 1 : 0)} | " +
                    $"Raw=({c.RawX}, {c.RawY}) | Norm=({c.X:F4}, {c.Y:F4})");
            }
        }

        if (_lastLoggedCount != frame.ContactCount)
        {
            _lastLoggedCount = frame.ContactCount;
            _logger.Info(
                "TouchInput",
                $"hDev=0x{frame.DeviceHandle.ToInt64():X} Count={frame.ContactCount} | {sb.ToString().Replace(Environment.NewLine, " ; ")}");
        }

        _latestCount = frame.ContactCount;
        _latestContactsSummary = sb.ToString();

        if (Interlocked.Exchange(ref _uiTouchUpdateQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiTouchUpdateQueued, 0);
                if (!_isClosed)
                {
                    ContactCountText.Text = $"ContactCount: {_latestCount}";
                    LiveContactsText.Text = _latestContactsSummary;
                }
            });
        }
    }

    private void OnGestureStateChanged(GestureState state, EdgeSide side)
    {
        _logger.Info("GestureFSM", $"State={state} Edge={side} Frozen={_hookGuard.IsCursorFrozen}");

        lock (_stateLock)
        {
            _latestState = state;
            _latestEdge = side;
        }

        QueueGestureUiRefresh();
    }

    private void OnBrightnessLevelChanged(double percent, bool isDryRun)
    {
        lock (_stateLock)
        {
            _displayBrightness = percent;
            _displayDryRun = isDryRun;
        }

        QueueGestureUiRefresh();
    }

    private void OnVolumeLevelChanged(double percent, bool isMuted, bool isDryRun)
    {
        lock (_stateLock)
        {
            _displayVolume = percent;
            _displayMuted = isMuted;
            _displayDryRun = isDryRun;
        }

        QueueGestureUiRefresh();
    }

    private void OnFreezeStateChanged(bool frozen)
    {
        lock (_stateLock)
        {
            _latestFrozen = frozen;
        }

        QueueGestureUiRefresh();
    }

    private void QueueGestureUiRefresh()
    {
        if (_isClosed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _uiGestureUpdateQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiGestureUpdateQueued, 0);
                if (_isClosed)
                {
                    return;
                }

                GestureState state;
                EdgeSide edge;
                bool frozen;
                double brightness;
                double volume;
                bool muted;
                bool dryRun;

                lock (_stateLock)
                {
                    state = _latestState;
                    edge = _latestEdge;
                    frozen = _latestFrozen;
                    brightness = _displayBrightness;
                    volume = _displayVolume;
                    muted = _displayMuted;
                    dryRun = _displayDryRun;
                }

                FsmStateText.Text = edge == EdgeSide.None ? state.ToString() : $"{state} ({edge})";
                FsmStateText.Foreground = state switch
                {
                    GestureState.PendingEdge => BrushPending,
                    GestureState.ActiveBrightness or GestureState.ActiveVolume => BrushActive,
                    GestureState.Bypassed => BrushBypassed,
                    _ => BrushIdle
                };

                CursorFrozenText.Text = frozen ? "True" : "False";
                CursorFrozenText.Foreground = frozen ? BrushFrozen : BrushActive;

                BrightnessLabelText.Text = dryRun ? "Brightness (Dry-Run Sim)" : "Brightness (Live WMI)";
                VolumeLabelText.Text = dryRun ? "Volume (Dry-Run Sim)" : "Volume (Live Core Audio)";

                if (!dryRun && !_brightnessService.IsSupported)
                {
                    SimBrightnessText.Text = "N/A";
                    SimBrightnessBar.Value = 0;
                }
                else
                {
                    SimBrightnessText.Text = $"{brightness:F0}%";
                    SimBrightnessBar.Value = brightness;
                }

                if (!dryRun && !_audioService.IsAvailable)
                {
                    SimVolumeText.Text = "N/A";
                    SimVolumeBar.Value = 0;
                }
                else
                {
                    SimVolumeText.Text = muted ? $"{volume:F0}% [MUTED]" : $"{volume:F0}%";
                    SimVolumeBar.Value = volume;
                }

                ControlModeBannerText.Text = dryRun
                    ? "Mode: Dry-Run Simulation (No OS brightness or volume calls made)"
                    : "Mode: Live OS Control (Left Edge → Screen Brightness | Right Edge → System Volume)";
                ControlModeBannerText.Foreground = dryRun ? BrushPending : BrushActive;
            });
        }
    }

    private void OnEntryLogged(string line)
    {
        if (_isClosed)
        {
            return;
        }

        lock (_logLock)
        {
            if (_visibleLines.Count >= MaxVisibleLogLines)
            {
                _visibleLines.Dequeue();
            }

            _visibleLines.Enqueue(line);
        }

        if (Interlocked.Exchange(ref _uiLogUpdateQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiLogUpdateQueued, 0);
                if (_isClosed)
                {
                    return;
                }

                string snapshot;
                lock (_logLock)
                {
                    snapshot = string.Join(Environment.NewLine, _visibleLines);
                }

                LogOutputBox.Text = snapshot;
                LogOutputBox.ScrollToEnd();
            });
        }
    }

    private void OnFreezeToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _hookGuard.IsFreezeEnabled = FreezeEnabledCheckBox.IsChecked == true;
    }

    private void OnDryRunToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        bool dryRun = DryRunCheckBox.IsChecked == true;
        _controlDispatcher.IsDryRun = dryRun;
        lock (_stateLock)
        {
            _displayDryRun = dryRun;
        }

        QueueGestureUiRefresh();
    }

    private void OnResetSimClick(object sender, RoutedEventArgs e)
    {
        _controlDispatcher.ResetDryRunCounters(50.0);
    }

    private void OnRefreshDevicesClick(object sender, RoutedEventArgs e)
    {
        _listener.RefreshDevices();
        _brightnessService.RefreshSupport();
        _controlDispatcher.RequestInitialSync();
        UpdateHardwareEndpoints();
    }

    private void OnClearViewClick(object sender, RoutedEventArgs e)
    {
        lock (_logLock)
        {
            _visibleLines.Clear();
        }

        LogOutputBox.Clear();
    }
}
