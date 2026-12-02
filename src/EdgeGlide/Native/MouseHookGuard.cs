using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Services;

namespace EdgeGlide.Native;

/// <summary>
/// Installs WH_MOUSE_LL on the dedicated InputPumpThread and suppresses WM_MOUSEMOVE
/// strictly while a lock-free volatile flag indicates an active or pending edge gesture.
/// Enforces multi-layer watchdog and exit failsafes so the cursor can never remain stuck.
/// </summary>
internal sealed class MouseHookGuard : IDisposable
{
    public const double StaleHidTimeoutMs = 4000.0;
    public const double MaxFreezeCeilingMs = 30000.0;
    private const nuint WatchdogTimerId = 1;
    private const uint WatchdogIntervalMs = 100;

    private readonly NativeWindowHost _windowHost;
    private readonly AppLogger _logger;
    private readonly User32.LowLevelMouseProc _hookProc;

    private EdgeGestureEngine? _engine;
    private IntPtr _hookHandle;
    private int _suppressMove;
    private int _freezeEnabled = 1;
    private int _watchdogActive;
    private long _lastHidFrameTicks;
    private long _freezeStartTicks;
    private long _freezeForegroundHwnd;
    private volatile bool _disposed;

    public MouseHookGuard(NativeWindowHost windowHost, AppLogger logger)
    {
        _windowHost = windowHost;
        _logger = logger;
        // Keep delegate rooted in an instance field for the entire hook lifetime.
        _hookProc = LowLevelMouseCallback;
        _windowHost.RegisterMessageHandler(HandleWindowMessage);
    }

    public event Action<bool>? FreezeStateChanged;

    public bool IsHookInstalled => Volatile.Read(ref _hookHandle) != IntPtr.Zero;
    public bool IsCursorFrozen => Volatile.Read(ref _suppressMove) == 1;

    public bool IsFreezeEnabled
    {
        get => Volatile.Read(ref _freezeEnabled) == 1;
        set
        {
            int next = value ? 1 : 0;
            int prev = Interlocked.Exchange(ref _freezeEnabled, next);
            if (prev != next)
            {
                _logger.Info(nameof(MouseHookGuard), $"Cursor freeze {(value ? "enabled" : "paused")} by user toggle.");
                if (!value)
                {
                    SetSuppress(false);
                }
            }
        }
    }

    public void AttachEngine(EdgeGestureEngine engine)
    {
        _engine = engine;
    }

    public void Install()
    {
        if (_disposed || IsHookInstalled)
        {
            return;
        }

        _windowHost.Invoke(() =>
        {
            if (_disposed || IsHookInstalled)
            {
                return;
            }

            IntPtr moduleHandle = Kernel32.GetModuleHandleW(null);
            IntPtr handle = User32.SetWindowsHookExW(User32.WH_MOUSE_LL, _hookProc, moduleHandle, 0);
            if (handle == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWindowsHookExW(WH_MOUSE_LL) failed.");
            }

            Interlocked.Exchange(ref _hookHandle, handle);
            _logger.Info(nameof(MouseHookGuard), $"WH_MOUSE_LL installed on InputPumpThread (Hook=0x{handle.ToInt64():X}).");
        });
    }

    public void NotifyHidActivity(long timestampTicks)
    {
        Interlocked.Exchange(ref _lastHidFrameTicks, timestampTicks);
    }

    public void SetSuppress(bool suppress)
    {
        int desired = (suppress && Volatile.Read(ref _freezeEnabled) == 1 && !_disposed) ? 1 : 0;
        int previous = Interlocked.Exchange(ref _suppressMove, desired);

        if (suppress)
        {
            if (_windowHost.IsOnPumpThread)
            {
                StartWatchdogOnPumpThread();
            }
        }

        if (desired == 1)
        {
            long now = Stopwatch.GetTimestamp();
            if (previous == 0)
            {
                Interlocked.Exchange(ref _freezeStartTicks, now);
                Interlocked.Exchange(ref _lastHidFrameTicks, now);
                Interlocked.Exchange(ref _freezeForegroundHwnd, User32.GetForegroundWindow().ToInt64());
            }
        }
        else
        {
            Interlocked.Exchange(ref _freezeForegroundHwnd, 0);
            if (!suppress && _windowHost.IsOnPumpThread)
            {
                StopWatchdogOnPumpThread();
            }
        }

        if (previous != desired)
        {
            FreezeStateChanged?.Invoke(desired == 1);
        }
    }

    // Strictly lock-free, allocation-free, I/O-free (< 0.1 ms typical).
    private IntPtr LowLevelMouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 &&
            wParam == (IntPtr)User32.WM_MOUSEMOVE &&
            Volatile.Read(ref _suppressMove) == 1 &&
            Volatile.Read(ref _freezeEnabled) == 1)
        {
            return (IntPtr)1;
        }

        return User32.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private bool HandleWindowMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == User32.WM_TIMER && wParam == (IntPtr)WatchdogTimerId)
        {
            RunWatchdogTick();
            return true;
        }

        return false;
    }

    private void RunWatchdogTick()
    {
        EdgeGestureEngine? engine = _engine;
        if (engine is null)
        {
            StopWatchdogOnPumpThread();
            return;
        }

        long now = Stopwatch.GetTimestamp();

        // Non-blocking emergency escape check polled at 100ms outside LowLevelMouseCallback.
        if (Volatile.Read(ref _suppressMove) == 1 &&
            (User32.GetAsyncKeyState(User32.VK_ESCAPE) & 0x8000) != 0)
        {
            _logger.Warn(nameof(MouseHookGuard), "Emergency Esc key detected while cursor frozen; forcing Bypassed.");
            engine.ForceBypass();
            StopWatchdogOnPumpThread();
            return;
        }

        if (engine.CheckTimeouts(now))
        {
            _logger.Info(nameof(MouseHookGuard), "PendingEdge 300ms dwell timeout expired; cursor released.");
        }

        if (Volatile.Read(ref _suppressMove) == 1)
        {
            long initialFg = Interlocked.Read(ref _freezeForegroundHwnd);
            long currentFg = User32.GetForegroundWindow().ToInt64();
            if (initialFg != 0 && currentFg != initialFg)
            {
                _logger.Info(nameof(MouseHookGuard), "Foreground changed (Alt+Tab/UAC/TaskMgr/Lock) while cursor frozen; releasing cursor.");
                engine.ForceIdle();
                StopWatchdogOnPumpThread();
                return;
            }

            long lastHid = Interlocked.Read(ref _lastHidFrameTicks);
            long freezeStart = Interlocked.Read(ref _freezeStartTicks);
            double sinceLastHidMs = (now - lastHid) * 1000.0 / Stopwatch.Frequency;
            double totalFreezeMs = (now - freezeStart) * 1000.0 / Stopwatch.Frequency;

            if (sinceLastHidMs >= StaleHidTimeoutMs)
            {
                _logger.Warn(nameof(MouseHookGuard), $"Active-slide stale watchdog tripped ({sinceLastHidMs:F0} ms without HID input); forcing Idle.");
                engine.ForceIdle();
                StopWatchdogOnPumpThread();
                return;
            }

            if (totalFreezeMs >= MaxFreezeCeilingMs)
            {
                _logger.Warn(nameof(MouseHookGuard), $"Max continuous freeze ceiling reached ({totalFreezeMs:F0} ms); forcing Bypassed.");
                engine.ForceBypass();
                StopWatchdogOnPumpThread();
                return;
            }
        }

        if (engine.State is GestureState.Idle or GestureState.Bypassed &&
            Volatile.Read(ref _suppressMove) == 0)
        {
            StopWatchdogOnPumpThread();
        }
    }

    private void StartWatchdogOnPumpThread()
    {
        if (Interlocked.Exchange(ref _watchdogActive, 1) == 0 && _windowHost.Hwnd != IntPtr.Zero)
        {
            User32.SetTimer(_windowHost.Hwnd, WatchdogTimerId, WatchdogIntervalMs, IntPtr.Zero);
        }
    }

    private void StopWatchdogOnPumpThread()
    {
        if (Interlocked.Exchange(ref _watchdogActive, 0) == 1 && _windowHost.Hwnd != IntPtr.Zero)
        {
            User32.KillTimer(_windowHost.Hwnd, WatchdogTimerId);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        int wasFrozen = Interlocked.Exchange(ref _suppressMove, 0);
        if (wasFrozen == 1)
        {
            FreezeStateChanged?.Invoke(false);
        }

        if (_windowHost.IsOnPumpThread)
        {
            StopWatchdogOnPumpThread();
        }

        IntPtr handle = Interlocked.Exchange(ref _hookHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            bool unhooked = User32.UnhookWindowsHookEx(handle);
            if (!unhooked)
            {
                int err = Marshal.GetLastWin32Error();
                _logger.Warn(nameof(MouseHookGuard), $"UnhookWindowsHookEx returned false (Win32Error={err}).");
            }
            else
            {
                _logger.Info(nameof(MouseHookGuard), "WH_MOUSE_LL unhooked cleanly.");
            }
        }
    }
}
