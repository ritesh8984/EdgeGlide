using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Native;

namespace EdgeGlide.UI;

/// <summary>
/// Minimal Windows 11-style floating pill HUD that never steals focus (WS_EX_NOACTIVATE),
/// passes clicks through (WS_EX_TRANSPARENT), and auto-hides after 1200 ms of inactivity.
/// </summary>
public partial class HudOverlayWindow : Window
{
    private const double PillWidth = 220.0;
    private const double PillHeight = 48.0;
    private const double ShadowMargin = 12.0;
    private const int AutoHideDelayMs = 1200;
    private const int FadeInMs = 120;
    private const int FadeOutMs = 200;

    private readonly DispatcherTimer _hideTimer;
    private readonly DoubleAnimation _fadeInAnimation;
    private readonly DoubleAnimation _fadeOutAnimation;
    private string _hudPosition = "EdgeAligned";
    private bool _isFadingOut;

    public HudOverlayWindow()
    {
        InitializeComponent();

        _hideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(AutoHideDelayMs)
        };
        _hideTimer.Tick += OnHideTimerTick;

        _fadeInAnimation = new DoubleAnimation
        {
            To = 1.0,
            Duration = TimeSpan.FromMilliseconds(FadeInMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };

        _fadeOutAnimation = new DoubleAnimation
        {
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(FadeOutMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.HoldEnd
        };
        _fadeOutAnimation.Completed += OnFadeOutCompleted;
    }

    public event Action? FadeOutSettled;

    public void UpdatePositionSetting(string hudPosition)
    {
        _hudPosition = hudPosition is "EdgeAligned" or "BottomCenter" or "TopCenter"
            ? hudPosition
            : "EdgeAligned";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            long exStyle = User32.GetWindowLongPtrW(hwnd, User32.GWL_EXSTYLE).ToInt64();
            exStyle |= User32.WS_EX_TRANSPARENT
                     | User32.WS_EX_TOOLWINDOW
                     | User32.WS_EX_NOACTIVATE
                     | User32.WS_EX_TOPMOST;
            User32.SetWindowLongPtrW(hwnd, User32.GWL_EXSTYLE, new IntPtr(exStyle));
        }
    }

    public void ShowFeedback(HudFeedback feedback)
    {
        double clamped = Math.Clamp(feedback.Percent, 0.0, 100.0);
        int rounded = (int)Math.Round(clamped);

        if (feedback.Kind == HudControlKind.Brightness)
        {
            GlyphText.Text = "\uE706"; // Sun / Brightness
            PercentText.Text = $"{rounded}%";
        }
        else
        {
            GlyphText.Text = ResolveVolumeGlyph(rounded, feedback.IsMuted);
            PercentText.Text = $"{rounded}%";
        }

        ProgressScale.ScaleX = clamped / 100.0;

        PositionForActiveMonitor(feedback.Edge, feedback.Kind);

        _hideTimer.Stop();
        _hideTimer.Start();

        if (Visibility != Visibility.Visible || _isFadingOut || Opacity < 0.99)
        {
            _isFadingOut = false;
            BeginAnimation(OpacityProperty, null);
            if (Visibility != Visibility.Visible)
            {
                Opacity = 0.0;
                Visibility = Visibility.Visible;
                // Re-align if moving across mixed-DPI monitors triggered WM_DPICHANGED on Show.
                PositionForActiveMonitor(feedback.Edge, feedback.Kind);
            }

            BeginAnimation(OpacityProperty, _fadeInAnimation);
        }
    }

    private static string ResolveVolumeGlyph(int roundedPercent, bool isMuted)
    {
        if (isMuted || roundedPercent <= 0)
        {
            return "\uE74F"; // Muted
        }

        if (roundedPercent <= 33)
        {
            return "\uE993"; // Volume 1
        }

        if (roundedPercent <= 66)
        {
            return "\uE994"; // Volume 2
        }

        return "\uE995"; // Volume 3
    }

    private void PositionForActiveMonitor(EdgeSide edge, HudControlKind kind)
    {
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();

        if (!User32.GetCursorPos(out User32.POINT cursorPt))
        {
            cursorPt = new User32.POINT { x = 0, y = 0 };
        }

        IntPtr monitor = User32.MonitorFromPoint(cursorPt, User32.MONITOR_DEFAULTTONEAREST);
        var mi = new User32.MONITORINFO
        {
            cbSize = (uint)Marshal.SizeOf<User32.MONITORINFO>()
        };

        double workLeft;
        double workTop;
        double workWidth;
        double workHeight;

        if (monitor != IntPtr.Zero && User32.GetMonitorInfoW(monitor, ref mi))
        {
            uint dpi = User32.GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            workLeft = mi.rcWork.left / scale;
            workTop = mi.rcWork.top / scale;
            workWidth = (mi.rcWork.right - mi.rcWork.left) / scale;
            workHeight = (mi.rcWork.bottom - mi.rcWork.top) / scale;
        }
        else
        {
            Rect area = SystemParameters.WorkArea;
            workLeft = area.Left;
            workTop = area.Top;
            workWidth = area.Width;
            workHeight = area.Height;
        }

        double pillLeft;
        double pillTop;

        switch (_hudPosition)
        {
            case "BottomCenter":
                pillLeft = workLeft + ((workWidth - PillWidth) / 2.0);
                pillTop = workTop + workHeight - PillHeight - 48.0;
                break;

            case "TopCenter":
                pillLeft = workLeft + ((workWidth - PillWidth) / 2.0);
                pillTop = workTop + 32.0;
                break;

            default: // EdgeAligned
                bool alignLeft = edge != EdgeSide.None
                    ? edge == EdgeSide.Left
                    : kind == HudControlKind.Brightness;

                pillLeft = alignLeft
                    ? workLeft + 24.0
                    : workLeft + workWidth - PillWidth - 24.0;
                pillTop = workTop + (workHeight * 0.75) - (PillHeight / 2.0);
                break;
        }

        Left = pillLeft - ShadowMargin;
        Top = pillTop - ShadowMargin;
    }

    private void OnHideTimerTick(object? sender, EventArgs e)
    {
        _hideTimer.Stop();
        _isFadingOut = true;
        BeginAnimation(OpacityProperty, _fadeOutAnimation);
    }

    private void OnFadeOutCompleted(object? sender, EventArgs e)
    {
        if (_isFadingOut)
        {
            _isFadingOut = false;
            BeginAnimation(OpacityProperty, null);
            Opacity = 0.0;
            Visibility = Visibility.Collapsed;
            FadeOutSettled?.Invoke();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _hideTimer.Stop();
        _hideTimer.Tick -= OnHideTimerTick;
        _fadeOutAnimation.Completed -= OnFadeOutCompleted;
        base.OnClosed(e);
    }

    public void ForceHideImmediate()
    {
        _hideTimer.Stop();
        _isFadingOut = false;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0.0;
        Visibility = Visibility.Collapsed;
    }
}
