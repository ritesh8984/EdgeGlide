using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using EdgeGlide.Native;
using Microsoft.Win32;

namespace EdgeGlide.Services;

/// <summary>
/// Synchronizes WPF theme resource brushes and Windows 11 DWM attributes with the OS Light/Dark mode.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private readonly AppLogger _logger;
    private bool _isDarkMode;
    private bool _disposed;

    public ThemeService(AppLogger logger)
    {
        _logger = logger;
        _isDarkMode = ReadSystemDarkMode();
        ApplyResources(_isDarkMode);

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public bool IsDarkMode => _isDarkMode;

    public event Action<bool>? ThemeChanged;

    public void RefreshFromSystem()
    {
        bool dark = ReadSystemDarkMode();
        if (dark != _isDarkMode)
        {
            _isDarkMode = dark;
            ApplyResources(dark);
            _logger.Info(nameof(ThemeService), $"System theme changed to {(dark ? "Dark" : "Light")}.");
            ThemeChanged?.Invoke(dark);
        }
        else
        {
            // Refresh accent color even if Light/Dark polarity stayed the same.
            ApplyResources(dark);
        }
    }

    public void ApplyWindowChrome(Window window, bool applyMica = false)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            int darkVal = _isDarkMode ? 1 : 0;
            _ = Dwmapi.DwmSetWindowAttribute(hwnd, Dwmapi.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                int cornerPref = Dwmapi.DWMWCP_ROUND;
                _ = Dwmapi.DwmSetWindowAttribute(hwnd, Dwmapi.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }

            if (applyMica && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            {
                int backdrop = Dwmapi.DWMSBT_MAINWINDOW;
                int backdropHr = Dwmapi.DwmSetWindowAttribute(hwnd, Dwmapi.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

                var margins = new Dwmapi.MARGINS(-1);
                int extendHr = Dwmapi.DwmExtendFrameIntoClientArea(hwnd, ref margins);

                HwndSource? source = HwndSource.FromHwnd(hwnd);
                if (backdropHr == 0 && extendHr == 0 && source?.CompositionTarget is not null)
                {
                    source.CompositionTarget.BackgroundColor = Colors.Transparent;
                    window.Background = Brushes.Transparent;
                    return;
                }
            }

            if (applyMica)
            {
                window.SetResourceReference(Control.BackgroundProperty, "ThemeSurfaceWindowFallback");
            }
        }
        catch (COMException ex)
        {
            _logger.Warn(nameof(ThemeService), $"DwmSetWindowAttribute warning (0x{ex.ErrorCode:X8}).");
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Application.Current?.Dispatcher.BeginInvoke(RefreshFromSystem);
        }
    }

    private bool ReadSystemDarkMode()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
            object? value = key?.GetValue("AppsUseLightTheme");
            if (value is int intVal)
            {
                return intVal == 0;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            _logger.Warn(nameof(ThemeService), $"Could not read AppsUseLightTheme ({ex.Message}); defaulting to Dark.");
        }

        return true;
    }

    private static void ApplyResources(bool dark)
    {
        ResourceDictionary? resources = Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        Color accent = ResolveReadableAccent(dark);

        if (dark)
        {
            resources["ThemeSurfaceHudPill"] = CreateFrozenBrush(Color.FromArgb(0xEE, 0x1F, 0x1F, 0x1F));
            resources["ThemeSurfaceWindowFallback"] = CreateFrozenBrush(Color.FromRgb(0x20, 0x20, 0x20));
            resources["ThemeSurfaceCard"] = CreateFrozenBrush(Color.FromArgb(0xDC, 0x2B, 0x2B, 0x2B));
            resources["ThemeBorderSubtle"] = CreateFrozenBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            resources["ThemeTextPrimary"] = CreateFrozenBrush(Color.FromRgb(0xFF, 0xFF, 0xFF));
            resources["ThemeTextSecondary"] = CreateFrozenBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
            resources["ThemeTrackBackground"] = CreateFrozenBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
            resources["ThemeControlBackground"] = CreateFrozenBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            resources["ThemeControlHover"] = CreateFrozenBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
            resources["ThemeControlPressed"] = CreateFrozenBrush(Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF));
            resources["ThemeControlBorder"] = CreateFrozenBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
            resources["ThemeMenuBackground"] = CreateFrozenBrush(Color.FromRgb(0x2C, 0x2C, 0x2C));
            resources["ThemeMenuBorder"] = CreateFrozenBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
            resources["ThemeMenuHover"] = CreateFrozenBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
            resources["ThemeMenuDisabledText"] = CreateFrozenBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF));
            resources["ThemeStatusSuccess"] = CreateFrozenBrush(Color.FromRgb(0x6C, 0xCB, 0x5F));
            resources["ThemeStatusWarning"] = CreateFrozenBrush(Color.FromRgb(0xFC, 0xE1, 0x00));
            resources["ThemeStatusError"] = CreateFrozenBrush(Color.FromRgb(0xFF, 0x99, 0xA4));
            resources["ThemeBadgeSuccessBg"] = CreateFrozenBrush(Color.FromArgb(0x26, 0x6C, 0xCB, 0x5F));
            resources["ThemeBadgeWarningBg"] = CreateFrozenBrush(Color.FromArgb(0x24, 0xFC, 0xE1, 0x00));
            resources["ThemeBadgeErrorBg"] = CreateFrozenBrush(Color.FromArgb(0x26, 0xFF, 0x99, 0xA4));
            resources["ThemePadSurface"] = CreateFrozenBrush(Color.FromRgb(0x1B, 0x1B, 0x1B));
        }
        else
        {
            resources["ThemeSurfaceHudPill"] = CreateFrozenBrush(Color.FromArgb(0xF2, 0xFC, 0xFC, 0xFC));
            resources["ThemeSurfaceWindowFallback"] = CreateFrozenBrush(Color.FromRgb(0xF3, 0xF3, 0xF3));
            resources["ThemeSurfaceCard"] = CreateFrozenBrush(Color.FromArgb(0xF4, 0xFF, 0xFF, 0xFF));
            resources["ThemeBorderSubtle"] = CreateFrozenBrush(Color.FromArgb(0x1F, 0x00, 0x00, 0x00));
            resources["ThemeTextPrimary"] = CreateFrozenBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
            resources["ThemeTextSecondary"] = CreateFrozenBrush(Color.FromArgb(0x99, 0x00, 0x00, 0x00));
            resources["ThemeTrackBackground"] = CreateFrozenBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00));
            resources["ThemeControlBackground"] = CreateFrozenBrush(Color.FromArgb(0x0B, 0x00, 0x00, 0x00));
            resources["ThemeControlHover"] = CreateFrozenBrush(Color.FromArgb(0x14, 0x00, 0x00, 0x00));
            resources["ThemeControlPressed"] = CreateFrozenBrush(Color.FromArgb(0x1D, 0x00, 0x00, 0x00));
            resources["ThemeControlBorder"] = CreateFrozenBrush(Color.FromArgb(0x24, 0x00, 0x00, 0x00));
            resources["ThemeMenuBackground"] = CreateFrozenBrush(Color.FromRgb(0xF9, 0xF9, 0xF9));
            resources["ThemeMenuBorder"] = CreateFrozenBrush(Color.FromArgb(0x22, 0x00, 0x00, 0x00));
            resources["ThemeMenuHover"] = CreateFrozenBrush(Color.FromArgb(0x12, 0x00, 0x00, 0x00));
            resources["ThemeMenuDisabledText"] = CreateFrozenBrush(Color.FromArgb(0x70, 0x00, 0x00, 0x00));
            resources["ThemeStatusSuccess"] = CreateFrozenBrush(Color.FromRgb(0x0F, 0x7B, 0x0F));
            resources["ThemeStatusWarning"] = CreateFrozenBrush(Color.FromRgb(0x9D, 0x5D, 0x00));
            resources["ThemeStatusError"] = CreateFrozenBrush(Color.FromRgb(0xC4, 0x2B, 0x1C));
            resources["ThemeBadgeSuccessBg"] = CreateFrozenBrush(Color.FromArgb(0x1E, 0x0F, 0x7B, 0x0F));
            resources["ThemeBadgeWarningBg"] = CreateFrozenBrush(Color.FromArgb(0x20, 0x9D, 0x5D, 0x00));
            resources["ThemeBadgeErrorBg"] = CreateFrozenBrush(Color.FromArgb(0x1E, 0xC4, 0x2B, 0x1C));
            resources["ThemePadSurface"] = CreateFrozenBrush(Color.FromRgb(0xE8, 0xE8, 0xE8));
        }

        double accentLuminance = (0.299 * accent.R) + (0.587 * accent.G) + (0.114 * accent.B);
        resources["ThemeAccentFill"] = CreateFrozenBrush(accent);
        resources["ThemeAccentText"] = CreateFrozenBrush(accentLuminance > 155 ? Color.FromRgb(0x10, 0x10, 0x10) : Color.FromRgb(0xFF, 0xFF, 0xFF));
        resources["ThemeZoneShade"] = CreateFrozenBrush(Color.FromArgb(0x36, accent.R, accent.G, accent.B));
    }

    private static Color ResolveReadableAccent(bool dark)
    {
        try
        {
            Color glass = SystemParameters.WindowGlassColor;
            double luminance = (0.299 * glass.R) + (0.587 * glass.G) + (0.114 * glass.B);
            if (dark && luminance < 90)
            {
                return Color.FromRgb(0x60, 0xCD, 0xFF);
            }

            if (!dark && luminance > 190)
            {
                return Color.FromRgb(0x00, 0x67, 0xC0);
            }

            return Color.FromRgb(glass.R, glass.G, glass.B);
        }
        catch (Exception)
        {
            return dark ? Color.FromRgb(0x60, 0xCD, 0xFF) : Color.FromRgb(0x00, 0x67, 0xC0);
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }
}
