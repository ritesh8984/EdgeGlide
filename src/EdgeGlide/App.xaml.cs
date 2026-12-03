using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using EdgeGlide.Core;
using EdgeGlide.Models;
using EdgeGlide.Native;
using EdgeGlide.Services;
using EdgeGlide.UI;
using Microsoft.Win32;

namespace EdgeGlide;

/// <summary>
/// Application composition root running quietly in the Windows System Tray with single-instance
/// protection, click-through floating HUD feedback, and crash-safe hook teardown.
/// </summary>
public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\EdgeGlide_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\EdgeGlide_Activate_Event";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWaitRegistration;

    private AppLogger? _logger;
    private SettingsService? _settingsService;
    private StartupService? _startupService;
    private ThemeService? _themeService;
    private NativeWindowHost? _windowHost;
    private MouseHookGuard? _mouseHookGuard;
    private EdgeGestureEngine? _gestureEngine;
    private BrightnessService? _brightnessService;
    private AudioService? _audioService;
    private SystemControlDispatcher? _controlDispatcher;
    private RawTouchpadListener? _touchpadListener;
    private HudOverlayWindow? _hudWindow;
    private TrayManager? _trayManager;
    private MemoryTrimmer? _memoryTrimmer;
    private SettingsWindow? _settingsWindow;
    private Phase1DiagnosticWindow? _diagnosticWindow;

    private AppSettings _settings = new();
    private int _shutdownExecuted;
    private long _lastHardwareRefreshTicks;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Force WPF software rasterizer before loading any windows/resources to avoid Direct3D9 GPU heap overhead.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            TrySignalExistingInstance();
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        _logger = new AppLogger();
        _logger.Info(nameof(App), "EdgeGlide v1.1.0 starting silently in System Tray...");

        try
        {
            _settingsService = new SettingsService(_logger);
            _startupService = new StartupService(_logger);
            _settings = _settingsService.Load();

            // Reconcile HKCU startup state in case the user removed or edited the Run key outside EdgeGlide.
            bool actualStartupState = _startupService.IsEnabled();
            if (_settings.RunAtStartup != actualStartupState)
            {
                _settings.RunAtStartup = actualStartupState;
                _settings = _settingsService.Save(_settings);
                _logger.Info(nameof(App), $"Synchronized RunAtStartup setting with HKCU Run key ({actualStartupState}).");
            }

            _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            _activateWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _activateEvent,
                OnActivateSignalReceived,
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);

            _themeService = new ThemeService(_logger);

            _windowHost = new NativeWindowHost(_logger);
            _windowHost.Start();
            _windowHost.RegisterMessageHandler(HandleSystemBroadcastMessage);

            _mouseHookGuard = new MouseHookGuard(_windowHost, _logger);
            _gestureEngine = new EdgeGestureEngine(_settings, suppress => _mouseHookGuard.SetSuppress(suppress));
            _mouseHookGuard.AttachEngine(_gestureEngine);
            _mouseHookGuard.Install();

            _brightnessService = new BrightnessService(_logger);
            _audioService = new AudioService(_logger);
            _controlDispatcher = new SystemControlDispatcher(
                _gestureEngine,
                _brightnessService,
                _audioService,
                _settings,
                _logger);
            _controlDispatcher.HudFeedbackRequested += OnHudFeedbackRequested;
            _controlDispatcher.Start();

            _touchpadListener = new RawTouchpadListener(_windowHost, _logger);
            _touchpadListener.TouchFrameReceived += OnTouchFrameReceived;
            _touchpadListener.DevicesChanged += OnTouchpadDevicesChanged;
            _touchpadListener.Initialize();

            _memoryTrimmer = new MemoryTrimmer(IsTrimUnsafeBusy, _logger);

            _trayManager = new TrayManager(_themeService, _logger);
            _trayManager.SetActiveState(_settings.Enabled);
            _trayManager.ToggleActiveRequested += OnToggleActiveRequested;
            _trayManager.OpenSettingsRequested += ShowSettingsWindow;
            _trayManager.OpenDiagnosticsRequested += ShowDiagnosticWindow;
            _trayManager.ExitRequested += () => Shutdown(0);

            _memoryTrimmer.ScheduleTrim(TimeSpan.FromSeconds(5), compact: true, "StartupSettle");
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(App), "Fatal startup error.", ex);
            ShutdownServices();
            MessageBox.Show(
                $"EdgeGlide failed to initialize:\n{ex.Message}",
                "EdgeGlide Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static void TrySignalExistingInstance()
    {
        try
        {
            using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
            existingEvent.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            // Existing instance is still starting or shutting down.
        }
        catch (UnauthorizedAccessException)
        {
            // Different privilege boundary; ignore gracefully.
        }
    }

    private void OnActivateSignalReceived(object? state, bool timedOut)
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return;
        }

        Dispatcher.BeginInvoke(ShowSettingsWindow);
    }

    private void OnTouchFrameReceived(TouchFrame frame)
    {
        _mouseHookGuard?.NotifyHidActivity(frame.TimestampTicks);
        _gestureEngine?.ProcessFrame(frame);
    }

    private void OnTouchpadDevicesChanged(IReadOnlyList<TouchpadDeviceInfo> devices)
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return;
        }

        // Clear any active gesture immediately if a touchpad is disconnected, docked, or re-enumerated.
        _gestureEngine?.ForceIdle();
        _mouseHookGuard?.SetSuppress(false);
        Dispatcher.BeginInvoke(() =>
        {
            if (Volatile.Read(ref _shutdownExecuted) == 0)
            {
                _hudWindow?.ForceHideImmediate();
            }
        });
    }

    private bool HandleSystemBroadcastMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return false;
        }

        if (msg == User32.WM_POWERBROADCAST)
        {
            int powerEvent = unchecked((int)wParam.ToInt64());
            if (powerEvent == User32.PBT_APMSUSPEND)
            {
                _logger?.Info(nameof(App), "Power suspend detected (PBT_APMSUSPEND); resetting FSM and releasing cursor freeze.");
                _gestureEngine?.ForceIdle();
                _mouseHookGuard?.SetSuppress(false);
                Dispatcher.BeginInvoke(() => _hudWindow?.ForceHideImmediate());
            }
            else if (powerEvent is User32.PBT_APMRESUMEAUTOMATIC or User32.PBT_APMRESUMESUSPEND)
            {
                _logger?.Info(nameof(App), $"Power resume detected (0x{powerEvent:X}); recovering Raw Input and hardware endpoints.");
                _gestureEngine?.ForceIdle();
                _mouseHookGuard?.SetSuppress(false);

                bool recovered = _touchpadListener?.RecoverAfterResume() ?? true;
                if (!recovered)
                {
                    _ = Task.Delay(600).ContinueWith(_ =>
                    {
                        if (Volatile.Read(ref _shutdownExecuted) == 0)
                        {
                            _windowHost?.Post(() => _touchpadListener?.RecoverAfterResume());
                        }
                    });
                }

                TriggerHardwareRefreshAsync("PowerResume");
            }
        }
        else if (msg == User32.WM_DISPLAYCHANGE)
        {
            _logger?.Info(nameof(App), "WM_DISPLAYCHANGE received; scheduling brightness topology refresh.");
            Dispatcher.BeginInvoke(() => _hudWindow?.ForceHideImmediate());
            TriggerHardwareRefreshAsync("DisplayChange");
        }

        return false;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return;
        }

        switch (e.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.SessionLogoff:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                _logger?.Info(nameof(App), $"Session transition ({e.Reason}); releasing cursor freeze.");
                _windowHost?.Post(() =>
                {
                    _gestureEngine?.ForceIdle();
                    _mouseHookGuard?.SetSuppress(false);
                });
                Dispatcher.BeginInvoke(() => _hudWindow?.ForceHideImmediate());
                break;

            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                _logger?.Info(nameof(App), $"Session active ({e.Reason}); verifying Raw Input and hardware endpoints.");
                _windowHost?.Post(() =>
                {
                    _gestureEngine?.ForceIdle();
                    _mouseHookGuard?.SetSuppress(false);
                    _touchpadListener?.RecoverAfterResume();
                });
                TriggerHardwareRefreshAsync($"Session-{e.Reason}");
                break;
        }
    }

    private void TriggerHardwareRefreshAsync(string reason)
    {
        long now = Stopwatch.GetTimestamp();
        long prev = Interlocked.Read(ref _lastHardwareRefreshTicks);
        if (prev != 0 && ((now - prev) * 1000.0 / Stopwatch.Frequency) < 500.0)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastHardwareRefreshTicks, now, prev) != prev)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref _shutdownExecuted) == 1)
            {
                return;
            }

            try
            {
                _brightnessService?.RefreshSupport();
                _audioService?.RefreshEndpoint();
                _controlDispatcher?.RefreshHardwareSupportAndSync();

                Dispatcher.BeginInvoke(() =>
                {
                    if (Volatile.Read(ref _shutdownExecuted) == 0)
                    {
                        _settingsWindow?.RefreshHardwareStatus();
                    }
                });

                _logger?.Info(nameof(App), $"Completed hardware endpoint refresh ({reason}).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.Warn(nameof(App), $"Hardware refresh error ({reason}): {ex.Message}");
            }
        });
    }

    private void OnHudFeedbackRequested(HudFeedback feedback)
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return;
        }

        _memoryTrimmer?.CancelPending();

        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (Volatile.Read(ref _shutdownExecuted) == 0 && _settings.Enabled)
            {
                EnsureHudWindow().ShowFeedback(feedback);
            }
        });
    }

    private HudOverlayWindow EnsureHudWindow()
    {
        if (_hudWindow is null)
        {
            var hud = new HudOverlayWindow();
            hud.UpdatePositionSetting(_settings.HudPosition);
            hud.FadeOutSettled += OnHudFadeOutSettled;
            _hudWindow = hud;
        }

        return _hudWindow;
    }

    private void OnHudFadeOutSettled()
    {
        if (Volatile.Read(ref _shutdownExecuted) == 0)
        {
            _memoryTrimmer?.ScheduleTrim(TimeSpan.FromSeconds(15), compact: false, "HudIdle");
        }
    }

    private bool IsTrimUnsafeBusy()
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return true;
        }

        if (_mouseHookGuard?.IsCursorFrozen == true)
        {
            return true;
        }

        GestureState? state = _gestureEngine?.State;
        return state is GestureState.PendingEdge or GestureState.ActiveBrightness or GestureState.ActiveVolume;
    }

    private void OnToggleActiveRequested()
    {
        _settings.Enabled = !_settings.Enabled;
        if (_settingsService is not null)
        {
            _settings = _settingsService.Save(_settings);
        }

        ApplyLiveSettingsToServices(_settings);
        _settingsWindow?.SyncFromSettings(_settings);
        _logger?.Info(nameof(App), $"EdgeGlide {(_settings.Enabled ? "Resumed" : "Paused")} from System Tray.");
    }

    private void OnSettingsChangedFromUi(AppSettings updated)
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return;
        }

        if (updated.RunAtStartup != _settings.RunAtStartup && _startupService is not null)
        {
            if (!_startupService.SetEnabled(updated.RunAtStartup))
            {
                updated.RunAtStartup = _startupService.IsEnabled();
                _settingsWindow?.SyncFromSettings(updated);
            }
        }

        _settings = _settingsService?.Save(updated) ?? updated.CloneNormalized();
        ApplyLiveSettingsToServices(_settings);
    }

    private void OnResetToDefaultsRequested()
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1)
        {
            return;
        }

        _startupService?.SetEnabled(false);
        _settings = _settingsService?.ResetToDefaults() ?? new AppSettings();
        ApplyLiveSettingsToServices(_settings);
        _settingsWindow?.SyncFromSettings(_settings);
    }

    private void ApplyLiveSettingsToServices(AppSettings settings)
    {
        _gestureEngine?.UpdateSettings(settings);
        _controlDispatcher?.UpdateSettings(settings);
        _hudWindow?.UpdatePositionSetting(settings.HudPosition);

        if (!settings.Enabled)
        {
            _mouseHookGuard?.SetSuppress(false);
            _hudWindow?.ForceHideImmediate();
        }

        _trayManager?.SetActiveState(settings.Enabled);
    }

    private void ShowSettingsWindow()
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1 ||
            _touchpadListener is null ||
            _gestureEngine is null ||
            _brightnessService is null ||
            _themeService is null ||
            _logger is null)
        {
            return;
        }

        if (_settingsWindow is not null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
            {
                _settingsWindow.WindowState = WindowState.Normal;
            }

            _settingsWindow.RefreshHardwareStatus();
            _settingsWindow.Activate();
            return;
        }

        var win = new SettingsWindow(
            _settings,
            _touchpadListener,
            _gestureEngine,
            _brightnessService,
            _themeService,
            _logger);

        win.SettingsChanged += OnSettingsChangedFromUi;
        win.OpenDiagnosticsRequested += ShowDiagnosticWindow;
        win.ResetToDefaultsRequested += OnResetToDefaultsRequested;
        win.Closed += (_, _) =>
        {
            win.SettingsChanged -= OnSettingsChangedFromUi;
            win.OpenDiagnosticsRequested -= ShowDiagnosticWindow;
            win.ResetToDefaultsRequested -= OnResetToDefaultsRequested;
            _settingsWindow = null;
            _memoryTrimmer?.ScheduleTrim(TimeSpan.FromMilliseconds(300), compact: true, "SettingsClosed");
        };

        _settingsWindow = win;
        win.Show();
        win.Activate();
    }

    private void ShowDiagnosticWindow()
    {
        if (Volatile.Read(ref _shutdownExecuted) == 1 ||
            _touchpadListener is null ||
            _gestureEngine is null ||
            _mouseHookGuard is null ||
            _brightnessService is null ||
            _audioService is null ||
            _controlDispatcher is null ||
            _logger is null)
        {
            return;
        }

        if (_diagnosticWindow is not null)
        {
            if (_diagnosticWindow.WindowState == WindowState.Minimized)
            {
                _diagnosticWindow.WindowState = WindowState.Normal;
            }

            _diagnosticWindow.Activate();
            return;
        }

        var win = new Phase1DiagnosticWindow(
            _touchpadListener,
            _gestureEngine,
            _mouseHookGuard,
            _brightnessService,
            _audioService,
            _controlDispatcher,
            _logger);

        win.SourceInitialized += (_, _) => _themeService?.ApplyWindowChrome(win, applyMica: false);
        win.Closed += (_, _) =>
        {
            _diagnosticWindow = null;
            _memoryTrimmer?.ScheduleTrim(TimeSpan.FromMilliseconds(300), compact: true, "DiagnosticsClosed");
        };

        _diagnosticWindow = win;
        win.Show();
        win.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ShutdownServices();
        base.OnExit(e);
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        ShutdownServices();
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        ShutdownServices();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error(nameof(App), "Unhandled Dispatcher exception.", e.Exception);
        ShutdownServices();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger?.Error(nameof(App), "Unhandled AppDomain exception.", ex);
        }

        ShutdownServices();
    }

    private void ShutdownServices()
    {
        if (Interlocked.Exchange(ref _shutdownExecuted, 1) == 1)
        {
            return;
        }

        SystemEvents.SessionEnding -= OnSessionEnding;
        SystemEvents.SessionSwitch -= OnSessionSwitch;

        // Unhook mouse hook immediately first so cursor suppression can never linger.
        _mouseHookGuard?.Dispose();

        if (_touchpadListener is not null)
        {
            _touchpadListener.TouchFrameReceived -= OnTouchFrameReceived;
            _touchpadListener.DevicesChanged -= OnTouchpadDevicesChanged;
            _touchpadListener.Dispose();
        }

        if (_controlDispatcher is not null)
        {
            _controlDispatcher.HudFeedbackRequested -= OnHudFeedbackRequested;
            _controlDispatcher.Dispose();
        }

        _memoryTrimmer?.Dispose();
        _memoryTrimmer = null;

        if (Dispatcher.CheckAccess())
        {
            _trayManager?.Dispose();
            if (_hudWindow is not null)
            {
                _hudWindow.FadeOutSettled -= OnHudFadeOutSettled;
                _hudWindow.Close();
                _hudWindow = null;
            }

            _settingsWindow?.Close();
            _settingsWindow = null;
            _diagnosticWindow?.Close();
            _diagnosticWindow = null;
        }
        else
        {
            _trayManager?.RemoveIconOnly();
        }

        _audioService?.Dispose();
        _brightnessService?.Dispose();
        _windowHost?.Dispose();
        _themeService?.Dispose();

        _activateWaitRegistration?.Unregister(null);
        _activateEvent?.Dispose();

        if (_singleInstanceMutex is not null)
        {
            try
            {
                _singleInstanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Ignore if already released or not owned on this thread.
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }

        _logger?.Info(nameof(App), "EdgeGlide shutdown complete.");
        _logger?.Dispose();
    }
}
