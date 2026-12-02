using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Resources;
using EdgeGlide.Native;
using EdgeGlide.Services;

namespace EdgeGlide.UI;

/// <summary>
/// Manages the pure-Win32 Shell_NotifyIconW system tray icon, Explorer restart recovery,
/// WM_SETTINGCHANGE theme refresh notifications, and themed WPF ContextMenu.
/// </summary>
internal sealed class TrayManager : IDisposable
{
    private const uint TrayIconId = 1;
    private const uint WmTrayCallback = User32.WM_APP + 10;

    private readonly ThemeService _themeService;
    private readonly AppLogger _logger;
    private readonly HwndSource _trayWindow;
    private readonly IntPtr _trayWindowHandle;
    private readonly uint _taskbarCreatedMessage;
    private readonly ContextMenu _contextMenu;
    private readonly MenuItem _toggleItem;

    private IntPtr _activeIconHandle;
    private IntPtr _pausedIconHandle;
    private bool _iconAdded;
    private bool _isActive = true;
    private bool _disposed;

    public TrayManager(ThemeService themeService, AppLogger logger)
    {
        _themeService = themeService;
        _logger = logger;

        _taskbarCreatedMessage = User32.RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("EdgeGlideTrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _trayWindow = new HwndSource(parameters);
        _trayWindowHandle = _trayWindow.Handle;
        _trayWindow.AddHook(TrayWindowProc);

        _activeIconHandle = LoadIconHandle("pack://application:,,,/Assets/edgeglide-active.ico");
        _pausedIconHandle = LoadIconHandle("pack://application:,,,/Assets/edgeglide-paused.ico");

        _toggleItem = new MenuItem();
        _toggleItem.Click += (_, _) => ToggleActiveRequested?.Invoke();

        var settingsItem = new MenuItem { Header = "Settings..." };
        settingsItem.Click += (_, _) => OpenSettingsRequested?.Invoke();

        var diagnosticsItem = new MenuItem { Header = "Open Diagnostics" };
        diagnosticsItem.Click += (_, _) => OpenDiagnosticsRequested?.Invoke();

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => ExitRequested?.Invoke();

        Style? separatorStyle = Application.Current?.TryFindResource("EdgeGlideSeparatorStyle") as Style;

        _contextMenu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            StaysOpen = false
        };
        _contextMenu.Items.Add(_toggleItem);
        _contextMenu.Items.Add(CreateSeparator(separatorStyle));
        _contextMenu.Items.Add(settingsItem);
        _contextMenu.Items.Add(diagnosticsItem);
        _contextMenu.Items.Add(CreateSeparator(separatorStyle));
        _contextMenu.Items.Add(exitItem);

        if (Application.Current?.TryFindResource("EdgeGlideContextMenuStyle") is Style menuStyle)
        {
            _contextMenu.Style = menuStyle;
        }

        UpdateMenuAndIconText();
        RegisterTrayIcon();
    }

    private static Separator CreateSeparator(Style? style)
    {
        var sep = new Separator();
        if (style is not null)
        {
            sep.Style = style;
        }

        return sep;
    }

    public event Action? ToggleActiveRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenDiagnosticsRequested;
    public event Action? ExitRequested;

    public void SetActiveState(bool isActive)
    {
        if (_disposed)
        {
            return;
        }

        _isActive = isActive;
        UpdateMenuAndIconText();
        ModifyTrayIcon();
    }

    private void UpdateMenuAndIconText()
    {
        _toggleItem.Header = _isActive ? "Pause EdgeGlide" : "Resume EdgeGlide";
        _toggleItem.FontWeight = FontWeights.SemiBold;
    }

    private void RegisterTrayIcon()
    {
        if (_disposed)
        {
            return;
        }

        Shell32.NOTIFYICONDATAW data = BuildNotifyIconData();
        if (Shell32.Shell_NotifyIconW(Shell32.NIM_ADD, ref data))
        {
            _iconAdded = true;
            data.uTimeoutOrVersion = Shell32.NOTIFYICON_VERSION;
            _ = Shell32.Shell_NotifyIconW(Shell32.NIM_SETVERSION, ref data);
            _logger.Info(nameof(TrayManager), "System tray icon registered.");
        }
        else
        {
            _logger.Warn(nameof(TrayManager), $"Shell_NotifyIconW(NIM_ADD) failed (Win32Error={Marshal.GetLastWin32Error()}).");
        }
    }

    private void ModifyTrayIcon()
    {
        if (_disposed)
        {
            return;
        }

        if (!_iconAdded)
        {
            RegisterTrayIcon();
            return;
        }

        Shell32.NOTIFYICONDATAW data = BuildNotifyIconData();
        data.uFlags = Shell32.NIF_ICON | Shell32.NIF_TIP;
        if (!Shell32.Shell_NotifyIconW(Shell32.NIM_MODIFY, ref data))
        {
            _logger.Warn(nameof(TrayManager), $"Shell_NotifyIconW(NIM_MODIFY) failed (Win32Error={Marshal.GetLastWin32Error()}).");
        }
    }

    private Shell32.NOTIFYICONDATAW BuildNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<Shell32.NOTIFYICONDATAW>(),
        hWnd = _trayWindow.Handle,
        uID = TrayIconId,
        uFlags = Shell32.NIF_MESSAGE | Shell32.NIF_ICON | Shell32.NIF_TIP,
        uCallbackMessage = WmTrayCallback,
        hIcon = _isActive ? _activeIconHandle : _pausedIconHandle,
        szTip = _isActive ? "EdgeGlide — Active" : "EdgeGlide — Paused",
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr TrayWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmTrayCallback)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            switch (mouseMsg)
            {
                case User32.WM_RBUTTONUP:
                    ShowContextMenu();
                    handled = true;
                    break;

                case User32.WM_LBUTTONDBLCLK:
                    OpenSettingsRequested?.Invoke();
                    handled = true;
                    break;

                case User32.WM_MBUTTONUP:
                    ToggleActiveRequested?.Invoke();
                    handled = true;
                    break;
            }

            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && msg == (int)_taskbarCreatedMessage)
        {
            _logger.Info(nameof(TrayManager), "TaskbarCreated received; restoring tray icon.");
            RegisterTrayIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == User32.WM_SETTINGCHANGE)
        {
            _themeService.RefreshFromSystem();
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_disposed)
        {
            return;
        }

        // Foreground activation ensures clicking outside the WPF tray menu dismisses it cleanly.
        User32.SetForegroundWindow(_trayWindow.Handle);
        _contextMenu.IsOpen = true;
    }

    private IntPtr LoadIconHandle(string packUri)
    {
        try
        {
            StreamResourceInfo? resource = Application.GetResourceStream(new Uri(packUri, UriKind.Absolute));
            if (resource is null)
            {
                _logger.Warn(nameof(TrayManager), $"Tray icon resource not found: {packUri}");
                return IntPtr.Zero;
            }

            using Stream stream = resource.Stream;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] icoBytes = ms.ToArray();

            int cx = Math.Max(16, User32.GetSystemMetrics(User32.SM_CXSMICON));
            int cy = Math.Max(16, User32.GetSystemMetrics(User32.SM_CYSMICON));

            byte[]? entryPayload = ExtractBestIcoPayload(icoBytes, cx);
            if (entryPayload is null)
            {
                _logger.Warn(nameof(TrayManager), $"Invalid ICO header for {packUri}");
                return IntPtr.Zero;
            }

            IntPtr hIcon = User32.CreateIconFromResourceEx(
                entryPayload,
                (uint)entryPayload.Length,
                fIcon: true,
                dwVer: 0x00030000,
                cxDesired: cx,
                cyDesired: cy,
                Flags: User32.LR_DEFAULTCOLOR);

            if (hIcon == IntPtr.Zero)
            {
                _logger.Warn(nameof(TrayManager), $"CreateIconFromResourceEx failed for {packUri} (Win32Error={Marshal.GetLastWin32Error()}).");
            }

            return hIcon;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            _logger.Warn(nameof(TrayManager), $"Failed to load tray icon {packUri}: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    private static byte[]? ExtractBestIcoPayload(byte[] icoBytes, int desiredWidth)
    {
        if (icoBytes.Length < 6)
        {
            return null;
        }

        ushort type = BitConverter.ToUInt16(icoBytes, 2);
        ushort count = BitConverter.ToUInt16(icoBytes, 4);
        if (type != 1 || count == 0 || icoBytes.Length < 6 + (count * 16))
        {
            return null;
        }

        int bestScore = int.MaxValue;
        uint bestSize = 0;
        uint bestOffset = 0;

        for (int i = 0; i < count; i++)
        {
            int dirOffset = 6 + (i * 16);
            int width = icoBytes[dirOffset] == 0 ? 256 : icoBytes[dirOffset];
            uint size = BitConverter.ToUInt32(icoBytes, dirOffset + 8);
            uint offset = BitConverter.ToUInt32(icoBytes, dirOffset + 12);

            if (offset + size > icoBytes.Length)
            {
                continue;
            }

            int diff = width >= desiredWidth ? (width - desiredWidth) : ((desiredWidth - width) + 100);
            if (diff < bestScore)
            {
                bestScore = diff;
                bestSize = size;
                bestOffset = offset;
            }
        }

        if (bestSize == 0)
        {
            return null;
        }

        var payload = new byte[bestSize];
        Buffer.BlockCopy(icoBytes, (int)bestOffset, payload, 0, (int)bestSize);
        return payload;
    }

    public void RemoveIconOnly()
    {
        if (_iconAdded && _trayWindowHandle != IntPtr.Zero)
        {
            Shell32.NOTIFYICONDATAW data = new()
            {
                cbSize = (uint)Marshal.SizeOf<Shell32.NOTIFYICONDATAW>(),
                hWnd = _trayWindowHandle,
                uID = TrayIconId,
                szTip = string.Empty,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };
            _ = Shell32.Shell_NotifyIconW(Shell32.NIM_DELETE, ref data);
            _iconAdded = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveIconOnly();

        if (_activeIconHandle != IntPtr.Zero)
        {
            _ = User32.DestroyIcon(_activeIconHandle);
            _activeIconHandle = IntPtr.Zero;
        }

        if (_pausedIconHandle != IntPtr.Zero)
        {
            _ = User32.DestroyIcon(_pausedIconHandle);
            _pausedIconHandle = IntPtr.Zero;
        }

        _trayWindow.RemoveHook(TrayWindowProc);
        _trayWindow.Dispose();
    }
}
