using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Services;

namespace EdgeGlide.UI;

/// <summary>
/// Single-page Windows 11 Settings UI supporting live hot-reload, hardware diagnostics preview,
/// and Light/Dark theme synchronization.
/// </summary>
public partial class SettingsWindow : Window
{
    private const double PadCanvasWidth = 220.0;
    private const double PadCanvasHeight = 125.0;
    private const double DotDiameter = 12.0;
    private const int MaxPreviewContacts = 5;

    private readonly RawTouchpadListener _touchpadListener;
    private readonly EdgeGestureEngine _gestureEngine;
    private readonly IBrightnessService _brightnessService;
    private readonly ThemeService _themeService;
    private readonly AppLogger _logger;
    private readonly List<Ellipse> _contactDots = new(MaxPreviewContacts);
    private readonly object _telemetryLock = new();

    private bool _isSyncingUi;
    private bool _isClosed;
    private int _uiTouchUpdateQueued;
    private int _uiGestureUpdateQueued;
    private TouchFrame? _latestTouchFrame;
    private GestureState _latestState;
    private EdgeSide _latestEdge;
    private bool _hasTouchpad;

    internal SettingsWindow(
        AppSettings initialSettings,
        RawTouchpadListener touchpadListener,
        EdgeGestureEngine gestureEngine,
        IBrightnessService brightnessService,
        ThemeService themeService,
        AppLogger logger)
    {
        InitializeComponent();

        _touchpadListener = touchpadListener;
        _gestureEngine = gestureEngine;
        _brightnessService = brightnessService;
        _themeService = themeService;
        _logger = logger;

        InitializeContactDots();

        _latestState = _gestureEngine.State;
        _latestEdge = _gestureEngine.ActiveEdge;

        SyncFromSettings(initialSettings);
        UpdateDeviceStatus(_touchpadListener.GetDetectedDevices());
        UpdateBrightnessBanner();
        UpdateFsmDisplay();

        SourceInitialized += OnWindowSourceInitialized;
        _themeService.ThemeChanged += OnThemeChanged;
        _touchpadListener.DevicesChanged += OnDevicesChanged;
        _touchpadListener.TouchFrameReceived += OnTouchFrameReceived;
        _gestureEngine.GestureStateChanged += OnGestureStateChanged;
    }

    public event Action<AppSettings>? SettingsChanged;
    public event Action? OpenDiagnosticsRequested;
    public event Action? ResetToDefaultsRequested;

    public void SyncFromSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        AppSettings normalized = settings.CloneNormalized();
        _isSyncingUi = true;
        try
        {
            EnabledToggle.IsChecked = normalized.Enabled;
            RunAtStartupToggle.IsChecked = normalized.RunAtStartup;
            EdgeWidthSlider.Value = Math.Round(normalized.EdgeZoneWidthPercent, 0);
            SensitivitySlider.Value = Math.Round(normalized.Sensitivity, 1);
            SwapEdgesToggle.IsChecked = normalized.SwapLeftRightEdges;
            HudPositionCombo.SelectedValue = normalized.HudPosition;
            UnmuteOnVolumeUpToggle.IsChecked = normalized.UnmuteOnVolumeUp;

            UpdateValueLabelsAndCanvas(normalized);
            UpdateStatusPill(normalized.Enabled);
        }
        finally
        {
            _isSyncingUi = false;
        }
    }

    public void RefreshHardwareStatus()
    {
        UpdateDeviceStatus(_touchpadListener.GetDetectedDevices());
        UpdateBrightnessBanner();
        UpdateStatusPill(EnabledToggle.IsChecked == true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        SourceInitialized -= OnWindowSourceInitialized;
        _themeService.ThemeChanged -= OnThemeChanged;
        _touchpadListener.DevicesChanged -= OnDevicesChanged;
        _touchpadListener.TouchFrameReceived -= OnTouchFrameReceived;
        _gestureEngine.GestureStateChanged -= OnGestureStateChanged;

        lock (_telemetryLock)
        {
            _latestTouchFrame = null;
        }

        _contactDots.Clear();
        DiagnosticPadCanvas.Children.Clear();

        base.OnClosed(e);
    }

    private void InitializeContactDots()
    {
        for (int i = 0; i < MaxPreviewContacts; i++)
        {
            var dot = new Ellipse
            {
                Width = DotDiameter,
                Height = DotDiameter,
                StrokeThickness = 1.5,
                Visibility = Visibility.Collapsed
            };
            dot.SetResourceReference(Shape.FillProperty, "ThemeAccentFill");
            dot.SetResourceReference(Shape.StrokeProperty, "ThemeSurfaceCard");
            DiagnosticPadCanvas.Children.Add(dot);
            _contactDots.Add(dot);
        }
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        _themeService.ApplyWindowChrome(this, applyMica: true);
    }

    private void OnThemeChanged(bool isDark)
    {
        if (_isClosed)
        {
            return;
        }

        _themeService.ApplyWindowChrome(this, applyMica: true);
        UpdateStatusPill(EnabledToggle.IsChecked == true);
    }

    private void OnSettingControlChanged(object sender, RoutedEventArgs e)
    {
        EmitCurrentSettingsIfReady();
    }

    private void OnSliderSettingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        EmitCurrentSettingsIfReady();
    }

    private void EmitCurrentSettingsIfReady()
    {
        if (_isSyncingUi || !IsLoaded)
        {
            return;
        }

        AppSettings updated = ReadSettingsFromUi();
        UpdateValueLabelsAndCanvas(updated);
        UpdateStatusPill(updated.Enabled);
        SettingsChanged?.Invoke(updated);
    }

    private AppSettings ReadSettingsFromUi()
    {
        string hudPos = HudPositionCombo.SelectedValue as string ?? "EdgeAligned";

        return new AppSettings
        {
            Version = 1,
            Enabled = EnabledToggle.IsChecked == true,
            RunAtStartup = RunAtStartupToggle.IsChecked == true,
            EdgeZoneWidthPercent = Math.Round(EdgeWidthSlider.Value, 0),
            Sensitivity = Math.Round(SensitivitySlider.Value, 1),
            SwapLeftRightEdges = SwapEdgesToggle.IsChecked == true,
            HudPosition = hudPos,
            UnmuteOnVolumeUp = UnmuteOnVolumeUpToggle.IsChecked == true
        }.CloneNormalized();
    }

    private void UpdateValueLabelsAndCanvas(AppSettings settings)
    {
        EdgeWidthValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{settings.EdgeZoneWidthPercent:0}%");
        SensitivityValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{settings.Sensitivity:0.0}x");

        EdgeMappingSummaryText.Text = settings.SwapLeftRightEdges
            ? "Left edge: Volume  \u2022  Right edge: Brightness"
            : "Left edge: Brightness  \u2022  Right edge: Volume";

        double zoneWidthPx = PadCanvasWidth * (settings.EdgeZoneWidthPercent / 100.0);
        LeftZoneRect.Width = zoneWidthPx;
        RightZoneRect.Width = zoneWidthPx;
        Canvas.SetLeft(RightZoneRect, PadCanvasWidth - zoneWidthPx);

        LeftZoneBoundary.X1 = zoneWidthPx;
        LeftZoneBoundary.X2 = zoneWidthPx;
        RightZoneBoundary.X1 = PadCanvasWidth - zoneWidthPx;
        RightZoneBoundary.X2 = PadCanvasWidth - zoneWidthPx;

        LeftZoneLabel.Text = settings.SwapLeftRightEdges ? "V" : "B";
        RightZoneLabel.Text = settings.SwapLeftRightEdges ? "B" : "V";
    }

    private void UpdateStatusPill(bool isEnabled)
    {
        if (!_hasTouchpad)
        {
            StatusPillText.Text = "No Touchpad";
            StatusPillBorder.SetResourceReference(Border.BackgroundProperty, "ThemeBadgeErrorBg");
            StatusPillDot.SetResourceReference(Shape.FillProperty, "ThemeStatusError");
            StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeStatusError");
            return;
        }

        if (isEnabled)
        {
            StatusPillText.Text = "Active";
            StatusPillBorder.SetResourceReference(Border.BackgroundProperty, "ThemeBadgeSuccessBg");
            StatusPillDot.SetResourceReference(Shape.FillProperty, "ThemeStatusSuccess");
            StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeStatusSuccess");
        }
        else
        {
            StatusPillText.Text = "Paused";
            StatusPillBorder.SetResourceReference(Border.BackgroundProperty, "ThemeBadgeWarningBg");
            StatusPillDot.SetResourceReference(Shape.FillProperty, "ThemeStatusWarning");
            StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "ThemeStatusWarning");
        }
    }

    private void UpdateDeviceStatus(IReadOnlyList<TouchpadDeviceInfo> devices)
    {
        _hasTouchpad = devices.Count > 0;
        TouchpadWarningBanner.Visibility = _hasTouchpad ? Visibility.Collapsed : Visibility.Visible;

        if (_hasTouchpad)
        {
            TouchpadDeviceInfo primary = devices[0];
            TouchpadDeviceSummaryText.Text =
                $"VID 0x{primary.VendorId:X4} \u2022 PID 0x{primary.ProductId:X4} ({primary.XMax} \u00D7 {primary.YMax})";
        }
        else
        {
            TouchpadDeviceSummaryText.Text = "No Precision Touchpad detected";
        }

        UpdateStatusPill(EnabledToggle.IsChecked == true);
    }

    private void UpdateBrightnessBanner()
    {
        if (_brightnessService.IsSupported)
        {
            BrightnessWarningBanner.Visibility = Visibility.Collapsed;
        }
        else
        {
            BrightnessWarningText.Text = $"{_brightnessService.StatusSummary} Volume edge control remains active.";
            BrightnessWarningBanner.Visibility = Visibility.Visible;
        }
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
                UpdateDeviceStatus(devices);
            }
        });
    }

    private void OnTouchFrameReceived(TouchFrame frame)
    {
        if (_isClosed)
        {
            return;
        }

        lock (_telemetryLock)
        {
            _latestTouchFrame = frame;
        }

        if (Interlocked.Exchange(ref _uiTouchUpdateQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(RenderLatestTouchFrame);
        }
    }

    private void RenderLatestTouchFrame()
    {
        Interlocked.Exchange(ref _uiTouchUpdateQueued, 0);
        if (_isClosed)
        {
            return;
        }

        TouchFrame? frame;
        lock (_telemetryLock)
        {
            frame = _latestTouchFrame;
        }

        if (frame is null || frame.Contacts.Count == 0)
        {
            for (int i = 0; i < _contactDots.Count; i++)
            {
                _contactDots[i].Visibility = Visibility.Collapsed;
            }

            ContactCoordsText.Text = "Fingers: 0  |  X=\u2014, Y=\u2014";
            return;
        }

        bool isActive = _latestState is GestureState.ActiveBrightness or GestureState.ActiveVolume;
        string brushKey = isActive ? "ThemeStatusSuccess" : "ThemeAccentFill";

        int rendered = Math.Min(frame.Contacts.Count, _contactDots.Count);
        for (int i = 0; i < _contactDots.Count; i++)
        {
            Ellipse dot = _contactDots[i];
            if (i < rendered)
            {
                TouchContact contact = frame.Contacts[i];
                double cx = Math.Clamp(contact.X, 0.0, 1.0) * PadCanvasWidth - (DotDiameter * 0.5);
                double cy = Math.Clamp(contact.Y, 0.0, 1.0) * PadCanvasHeight - (DotDiameter * 0.5);
                Canvas.SetLeft(dot, cx);
                Canvas.SetTop(dot, cy);
                dot.SetResourceReference(Shape.FillProperty, brushKey);
                dot.Visibility = Visibility.Visible;
            }
            else
            {
                dot.Visibility = Visibility.Collapsed;
            }
        }

        TouchContact first = frame.Contacts[0];
        ContactCoordsText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"Fingers: {frame.ContactCount}  |  X={first.X:0.00}, Y={first.Y:0.00}");
    }

    private void OnGestureStateChanged(GestureState state, EdgeSide edge)
    {
        if (_isClosed)
        {
            return;
        }

        lock (_telemetryLock)
        {
            _latestState = state;
            _latestEdge = edge;
        }

        if (Interlocked.Exchange(ref _uiGestureUpdateQueued, 1) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _uiGestureUpdateQueued, 0);
                if (!_isClosed)
                {
                    UpdateFsmDisplay();
                }
            });
        }
    }

    private void UpdateFsmDisplay()
    {
        GestureState state;
        EdgeSide edge;
        lock (_telemetryLock)
        {
            state = _latestState;
            edge = _latestEdge;
        }

        FsmStateText.Text = edge == EdgeSide.None
            ? $"State: {state}"
            : $"State: {state} ({edge} edge)";
    }

    private void OnRetryScanClick(object sender, RoutedEventArgs e)
    {
        _logger.Info(nameof(SettingsWindow), "Manual device rescan requested from Settings.");
        _touchpadListener.RefreshDevices();
        _brightnessService.RefreshSupport();
        _gestureEngine.IsBrightnessSupported = _brightnessService.IsSupported;
        RefreshHardwareStatus();
    }

    private void OnOpenDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        OpenDiagnosticsRequested?.Invoke();
    }

    private void OnResetToDefaultsClick(object sender, RoutedEventArgs e)
    {
        _logger.Info(nameof(SettingsWindow), "Reset to Defaults clicked in Settings.");
        ResetToDefaultsRequested?.Invoke();
    }
}
