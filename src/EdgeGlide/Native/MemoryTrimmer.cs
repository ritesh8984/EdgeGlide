using System.Runtime;
using System.Runtime.InteropServices;
using EdgeGlide.Services;

namespace EdgeGlide.Native;

/// <summary>
/// Safely collects managed garbage and trims OS working set pages only while
/// EdgeGlide is idle (never on InputPumpThread and never during an active gesture).
/// </summary>
internal sealed class MemoryTrimmer : IDisposable
{
    private readonly Func<bool> _isBusy;
    private readonly AppLogger? _logger;
    private readonly Timer _debounceTimer;
    private readonly object _scheduleLock = new();

    private bool _pendingCompact;
    private string _pendingReason = string.Empty;
    private int _trimInProgress;
    private volatile bool _disposed;

    public MemoryTrimmer(Func<bool> isBusy, AppLogger? logger = null)
    {
        _isBusy = isBusy ?? throw new ArgumentNullException(nameof(isBusy));
        _logger = logger;
        _debounceTimer = new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void ScheduleTrim(TimeSpan delay, bool compact, string reason)
    {
        if (_disposed)
        {
            return;
        }

        int dueMs = (int)Math.Clamp(delay.TotalMilliseconds, 0.0, int.MaxValue);
        lock (_scheduleLock)
        {
            if (_disposed)
            {
                return;
            }

            _pendingCompact |= compact;
            _pendingReason = reason;
            _debounceTimer.Change(dueMs, Timeout.Infinite);
        }
    }

    public void CancelPending()
    {
        lock (_scheduleLock)
        {
            _pendingCompact = false;
            if (!_disposed)
            {
                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
    }

    private void OnDebounceTimerElapsed(object? _)
    {
        if (_disposed)
        {
            return;
        }

        bool compact;
        string reason;
        lock (_scheduleLock)
        {
            if (_disposed)
            {
                return;
            }

            compact = _pendingCompact;
            reason = _pendingReason;
            _pendingCompact = false;
            _pendingReason = string.Empty;
        }

        ExecuteTrim(compact, reason);
    }

    private void ExecuteTrim(bool compact, string reason)
    {
        if (_disposed || _isBusy())
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _trimInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (_disposed || _isBusy())
            {
                return;
            }

            if (compact)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }

            if (_disposed || _isBusy())
            {
                return;
            }

            if (!Kernel32.SetProcessWorkingSetSize(Kernel32.GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)))
            {
                int err = Marshal.GetLastWin32Error();
                _logger?.Warn(nameof(MemoryTrimmer), $"SetProcessWorkingSetSize({reason}) failed (Win32Error={err}).");
                return;
            }

            if (compact)
            {
                _logger?.Info(nameof(MemoryTrimmer), $"Trimmed working set ({reason}).");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _trimInProgress, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_scheduleLock)
        {
            _pendingCompact = false;
        }

        _debounceTimer.Dispose();
    }
}
