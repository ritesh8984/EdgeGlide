using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using EdgeGlide.Services;

namespace EdgeGlide.Native;

/// <summary>
/// Hosts a hidden top-level Win32 message window on a dedicated high-priority thread
/// so Raw Input and low-level hooks are never blocked by WPF layout or rendering.
/// </summary>
internal sealed class NativeWindowHost : IDisposable
{
    private const uint WmAppInvoke = User32.WM_APP + 1;

    private readonly AppLogger _logger;
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly List<Func<IntPtr, uint, IntPtr, IntPtr, bool>> _handlers = new();
    private readonly object _handlersLock = new();
    private readonly ConcurrentQueue<PendingInvocation> _invocations = new();

    private Thread? _pumpThread;
    private IntPtr _hwnd;
    private User32.WndProcDelegate? _wndProcDelegate;
    private string? _windowClassName;
    private Exception? _startupException;
    private volatile bool _disposed;

    public NativeWindowHost(AppLogger logger)
    {
        _logger = logger;
    }

    public IntPtr Hwnd => _hwnd;
    public bool IsOnPumpThread => Thread.CurrentThread == _pumpThread;

    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }

        if (IsOnPumpThread)
        {
            action();
            return;
        }

        _invocations.Enqueue(new PendingInvocation(action, done: null));
        _ = User32.PostMessageW(_hwnd, WmAppInvoke, IntPtr.Zero, IntPtr.Zero);
    }

    public void Invoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_disposed || _hwnd == IntPtr.Zero)
        {
            throw new ObjectDisposedException(nameof(NativeWindowHost));
        }

        if (IsOnPumpThread)
        {
            action();
            return;
        }

        using var done = new ManualResetEventSlim(false);
        var item = new PendingInvocation(action, done);
        _invocations.Enqueue(item);

        if (!User32.PostMessageW(_hwnd, WmAppInvoke, IntPtr.Zero, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to marshal action onto InputPumpThread.");
        }

        done.Wait();
        if (item.Exception is not null)
        {
            throw new InvalidOperationException("Action on InputPumpThread failed.", item.Exception);
        }
    }

    public void RegisterMessageHandler(Func<IntPtr, uint, IntPtr, IntPtr, bool> handler)
    {
        lock (_handlersLock)
        {
            _handlers.Add(handler);
        }
    }

    public void Start()
    {
        if (_pumpThread is not null)
        {
            return;
        }

        _pumpThread = new Thread(RunMessageLoop)
        {
            Name = "EdgeGlide.InputPumpThread",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _pumpThread.Start();

        _readyEvent.Wait();
        if (_startupException is not null)
        {
            throw new InvalidOperationException("Failed to start NativeWindowHost.", _startupException);
        }
    }

    private void RunMessageLoop()
    {
        IntPtr hInstance = Kernel32.GetModuleHandleW(null);
        _windowClassName = $"EdgeGlide_InputHost_{Guid.NewGuid():N}";
        _wndProcDelegate = WndProc;

        try
        {
            var wndClass = new User32.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<User32.WNDCLASSEXW>(),
                lpfnWndProc = _wndProcDelegate,
                hInstance = hInstance,
                lpszClassName = _windowClassName
            };

            ushort atom = User32.RegisterClassExW(ref wndClass);
            if (atom == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassExW failed.");
            }

            // Hidden 0x0 top-level window (not HWND_MESSAGE) receives both WM_INPUT and WM_POWERBROADCAST.
            _hwnd = User32.CreateWindowExW(
                User32.WS_EX_NOACTIVATE | User32.WS_EX_TOOLWINDOW,
                _windowClassName,
                "EdgeGlideInputHost",
                User32.WS_POPUP,
                0,
                0,
                0,
                0,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW failed.");
            }

            _logger.Info(nameof(NativeWindowHost), $"InputPumpThread started (HWND=0x{_hwnd.ToInt64():X}).");
        }
        catch (Exception ex)
        {
            _startupException = ex;
            _logger.Error(nameof(NativeWindowHost), "Native window startup failed.", ex);
            _readyEvent.Set();
            return;
        }

        _readyEvent.Set();

        while (!_disposed)
        {
            int result = User32.GetMessageW(out User32.MSG msg, IntPtr.Zero, 0, 0);
            if (result == 0)
            {
                break; // WM_QUIT
            }

            if (result == -1)
            {
                int err = Marshal.GetLastWin32Error();
                _logger.Error(nameof(NativeWindowHost), $"GetMessageW returned -1 (Win32Error={err}).");
                break;
            }

            User32.TranslateMessage(ref msg);
            User32.DispatchMessageW(ref msg);
        }

        CleanupWindow(hInstance);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmAppInvoke)
        {
            DrainPendingInvocations();
            return IntPtr.Zero;
        }

        if (msg == User32.WM_CLOSE)
        {
            DrainPendingInvocations();
            User32.DestroyWindow(hWnd);
            return IntPtr.Zero;
        }

        if (msg == User32.WM_DESTROY)
        {
            DrainPendingInvocations();
            _hwnd = IntPtr.Zero;
            User32.PostQuitMessage(0);
            return IntPtr.Zero;
        }

        Func<IntPtr, uint, IntPtr, IntPtr, bool>[] snapshot;
        lock (_handlersLock)
        {
            snapshot = _handlers.ToArray();
        }

        foreach (var handler in snapshot)
        {
            try
            {
                if (handler(hWnd, msg, wParam, lParam))
                {
                    return IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                _logger.Error(nameof(NativeWindowHost), $"Unhandled exception in message handler for 0x{msg:X4}.", ex);
            }
        }

        return User32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void DrainPendingInvocations()
    {
        while (_invocations.TryDequeue(out PendingInvocation? item))
        {
            try
            {
                item.Action();
            }
            catch (Exception ex)
            {
                if (item.Done is not null)
                {
                    item.Exception = ex;
                }
                else
                {
                    _logger.Error(nameof(NativeWindowHost), "Unhandled exception in posted InputPumpThread action.", ex);
                }
            }
            finally
            {
                item.Done?.Set();
            }
        }
    }

    private sealed class PendingInvocation
    {
        public PendingInvocation(Action action, ManualResetEventSlim? done)
        {
            Action = action;
            Done = done;
        }

        public Action Action { get; }
        public ManualResetEventSlim? Done { get; }
        public Exception? Exception { get; set; }
    }

    private void CleanupWindow(IntPtr hInstance)
    {
        if (_hwnd != IntPtr.Zero)
        {
            User32.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_windowClassName is not null)
        {
            User32.UnregisterClassW(_windowClassName, hInstance);
            _windowClassName = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        IntPtr hwnd = _hwnd;
        if (hwnd != IntPtr.Zero)
        {
            User32.PostMessageW(hwnd, User32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        if (_pumpThread is not null && _pumpThread != Thread.CurrentThread && _pumpThread.IsAlive)
        {
            if (!_pumpThread.Join(2000))
            {
                _logger.Warn(nameof(NativeWindowHost), "InputPumpThread did not exit within 2000ms.");
            }
        }

        _readyEvent.Dispose();
    }
}
