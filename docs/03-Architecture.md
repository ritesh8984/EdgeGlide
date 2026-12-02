# EdgeGlide — System Architecture Document

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide |
| **Document Version** | 1.0 |
| **Target Framework** | `.NET 8` (`net8.0-windows`, WPF, `win-x64`) |
| **Design Philosophy** | Practical, low-latency, single-purpose Win32 + WPF architecture without over-engineering |

---

## 1. Tech Stack & Dependencies

### Core Runtime & UI
- **.NET 8 Desktop SDK (`net8.0-windows`):** Provides C# 12, `System.Text.Json`, high-resolution timers (`Stopwatch`, `PeriodicTimer`), and WPF (`<UseWPF>true</UseWPF>`).
- **WPF + Win32 P/Invoke:** Standard WPF windows enhanced via `dwmapi.dll` (`DwmSetWindowAttribute` for Windows 11 Mica/Acrylic and rounded corners), `user32.dll` (Raw Input, `WH_MOUSE_LL`, extended window flags), `hid.dll` (HID preparsed data parsing), and `shell32.dll` (`Shell_NotifyIconW` system tray icon paired with a themed WPF `ContextMenu`).

### Approved NuGet Dependencies (Minimal Set)
| Package | Purpose | Notes |
| :--- | :--- | :--- |
| `NAudio` (`NAudio.Core` / `NAudio.Wasapi`) | Windows Core Audio API wrapper (`MMDeviceEnumerator`, `AudioEndpointVolume`, `IMMNotificationClient`) | Actively maintained, clean COM lifecycle for master volume, mute, and default output switching. |
| `System.Management` | Windows Management Instrumentation (`root\WMI` `WmiMonitorBrightness` & `WmiMonitorBrightnessMethods`) | Official .NET Windows package for querying and setting internal laptop display brightness. |

> **Intentional Exclusions:** No MVVM frameworks, no IoC containers, no third-party WPF theme libraries (MahApps, MaterialDesign, WPF-UI), no WinForms dependency, and no external logging frameworks. Clean manual constructor injection in `App.xaml.cs` keeps startup under ~150 ms and idle RAM under 40 MB.

---

## 2. Project Folder & File Structure

```text
EdgeGlide/
├── EdgeGlide.sln
├── docs/
│   ├── 01-PRD.md
│   ├── 02-Requirements.md
│   ├── 03-Architecture.md
│   ├── 04-Design.md
│   ├── 05-Phases.md
│   ├── 06-Rules.md
│   └── Memory.md                      # Created when Phase 1 coding begins
└── src/
    └── EdgeGlide/
        ├── EdgeGlide.csproj           # net8.0-windows, UseWPF=true, Nullable=enable
        ├── app.manifest               # PerMonitorV2 DPI awareness + asInvoker
        ├── App.xaml                   # Theme resources + single-instance startup/shutdown
        ├── App.xaml.cs                # Composition root, crash-safe hook cleanup wiring
        ├── Assets/
        │   ├── edgeglide-active.ico
        │   └── edgeglide-paused.ico
        ├── Models/
        │   ├── AppSettings.cs         # Serializable settings record/class + validation bounds
        │   ├── TouchContact.cs        # Readonly struct: ContactId, X, Y, TipSwitch, Confidence
        │   ├── TouchFrame.cs          # Normalized frame: Contacts[], ContactCount, TimestampTicks
        │   ├── GestureState.cs        # Enum: Idle, PendingEdge, ActiveBrightness, ActiveVolume, Bypassed
        │   └── DiagnosticSnapshot.cs  # Live telemetry snapshot for Diagnostics UI
        ├── Native/
        │   ├── User32.cs              # RegisterRawInputDevices, GetRawInputData, SetWindowsHookEx, CreateWindowEx
        │   ├── Hid.cs                 # HidP_GetCaps, HidP_GetValueCaps, HidP_GetButtonCaps, HidP_GetUsageValue/Usages
        │   ├── Dwmapi.cs              # DwmSetWindowAttribute (Dark mode, Mica/Acrylic, Corner preference)
        │   ├── Shell32.cs             # Shell_NotifyIconW, NOTIFYICONDATAW
        │   └── NativeWindowHost.cs    # Dedicated lightweight Win32 message-pump thread + hidden HWND
        ├── Core/
        │   ├── RawTouchpadListener.cs # Enumerates PTP devices (0x0D/0x05) & parses WM_INPUT HID packets
        │   ├── EdgeGestureEngine.cs   # Deterministic 5-state FSM + relative ΔY scaling
        │   └── MouseHookGuard.cs      # WH_MOUSE_LL suppressor + lock-free flag + failsafe watchdog
        ├── Services/
        │   ├── SettingsService.cs     # Atomic JSON persistence (%AppData%\EdgeGlide\settings.json)
        │   ├── BrightnessService.cs   # Cached WMI brightness controller + 30 Hz throttled worker
        │   ├── AudioService.cs        # NAudio endpoint volume + IMMNotificationClient + 60 Hz throttled worker
        │   ├── StartupService.cs      # HKCU\...\Run registry toggle
        │   ├── ThemeService.cs        # Syncs Windows Dark/Light theme & applies DWM backdrops
        │   └── AppLogger.cs           # Lightweight rolling local file logger (%LocalAppData%\EdgeGlide\logs\)
        └── UI/
            ├── TrayManager.cs         # System tray icon lifecycle + themed WPF ContextMenu
            ├── HudOverlayWindow.xaml
            ├── HudOverlayWindow.xaml.cs
            ├── SettingsWindow.xaml
            └── SettingsWindow.xaml.cs
```

---

## 3. System Components & Responsibilities

### 3.1 Dedicated Input Pump & Synchronization Strategy
A critical real-world pitfall when combining `WM_INPUT` (Precision Touchpad) and `WH_MOUSE_LL` (cursor freeze) is **UI-thread contention**:
- If `WH_MOUSE_LL` runs on the WPF Dispatcher thread, opening/animating the Settings window or running a WMI call could delay `LowLevelMouseProc` past Windows' `LowLevelHooksTimeout`, causing Windows to silently unhook it—or cause cursor movement (`WM_MOUSEMOVE`) to leak through before a Dispatcher-queued `WM_INPUT` updates the freeze flag.
- **Solution:** `NativeWindowHost` creates **one dedicated, high-priority Win32 message-loop thread (`InputPumpThread`)** hosting a hidden top-level Win32 window (`WS_POPUP`, `0x0` size—not `HWND_MESSAGE`, so it receives both `WM_INPUT` and system `WM_POWERBROADCAST` / `WM_SETTINGCHANGE` messages).
- `RawTouchpadListener`, `EdgeGestureEngine`, and `MouseHookGuard` execute directly on `InputPumpThread`:
  1. `WM_INPUT` parses HID coordinates and steps `EdgeGestureEngine` immediately in microseconds.
  2. `EdgeGestureEngine` updates `MouseHookGuard.SetSuppress(bool)` synchronously via a `Volatile`/`Interlocked` field before returning from `WM_INPUT`.
  3. `LowLevelMouseProc` reads only that `volatile` integer flag and immediately returns `(IntPtr)1` (suppress `WM_MOUSEMOVE`) or calls `CallNextHookEx` (`< 0.05 ms` callback time).
  4. Brightness/Volume deltas and HUD updates are dispatched asynchronously to dedicated throttled workers and the WPF `Dispatcher` so `InputPumpThread` never blocks on COM/WMI/UI work.

### 3.2 Component Breakdown

1. **`RawTouchpadListener` (`Core/RawTouchpadListener.cs`)**
   - Queries `GetRawInputDeviceList` and filters HID devices (`RIM_TYPEHID`) where `usUsagePage == 0x0D` and `usUsage == 0x05`.
   - Caches parsed `HIDP_CAPS`, `HIDP_VALUE_CAPS` (`X`, `Y`, `ContactId`, `ContactCount`), and `HIDP_BUTTON_CAPS` (`TipSwitch`, `Confidence`) per `hDevice` handle in a dictionary (refreshed on `WM_INPUT_DEVICE_CHANGE` or resume).
   - Calls `RegisterRawInputDevices` with `RIDEV_INPUTSINK | RIDEV_DEVNOTIFY`.
   - On `WM_INPUT`, calls `GetRawInputData`, iterates batched reports (`dwCount`), extracts normalized `TouchContact` values (`[0.0, 1.0]`), and emits a `TouchFrame` directly to `EdgeGestureEngine` (and throttled snapshots to Diagnostics UI when open).

2. **`EdgeGestureEngine` (`Core/EdgeGestureEngine.cs`)**
   - Implements the 5-state finite state machine:
     - `Idle` → `PendingEdge` → `ActiveBrightness` / `ActiveVolume`
     - Any invalidation (`ContactCount >= 2`, horizontal center drag, palm `Confidence == 0`, timeout) → `Bypassed` until `ContactCount == 0`.
   - Computes relative vertical delta `ΔY = lastY - currentY`, scaled by `Sensitivity` and `BaseFullScaleFactor` (`1.15`).
   - Controls `MouseHookGuard.SetSuppress(true/false)` immediately on state transitions.
   - Emits lightweight events (`GestureStarted`, `DeltaApplied`, `GestureEnded`) consumed by `BrightnessService`, `AudioService`, and `HudOverlayWindow`.

3. **`MouseHookGuard` (`Core/MouseHookGuard.cs`)**
   - Installs `WH_MOUSE_LL` via `SetWindowsHookEx` on `InputPumpThread`.
   - Callback checks `wParam == WM_MOUSEMOVE` (`0x0200`) AND `Volatile.Read(ref _suppressMove) == 1`. Only in that case returns `(IntPtr)1`. All clicks and non-suppressed moves pass to `CallNextHookEx`.
   - Includes a **Failsafe Watchdog** (Win32 timer `WM_TIMER` on `InputPumpThread` ticking every `250 ms` while suppressed):
     - Auto-releases freeze and transitions engine to `Bypassed` if no `WM_INPUT` packet has arrived for `4000 ms` (or if single continuous freeze exceeds `30000 ms`), protecting against UAC focus switch, driver reset, or dropped lift packets.
   - `Dispose()` unhooks deterministically on app exit, unhandled exceptions, or `PBT_APMSUSPEND`.

4. **`BrightnessService` (`Services/BrightnessService.cs`)**
   - Uses `System.Management` against `root\WMI` (`WmiMonitorBrightness` to read current level; `WmiMonitorBrightnessMethods` to invoke `WmiSetBrightness(1, targetByte)`).
   - Caches the active `ManagementObject` and gracefully marks `IsSupported = false` on external/desktop monitors if `NotSupported` or empty result occurs.
   - Uses a coalescing channel/lock + background `PeriodicTimer` / task loop capped at `30 Hz` (`33 ms`): accumulates fractional `ΔY` deltas on top of the gesture-start brightness level, clamps `[0.0, 100.0]`, and invokes WMI only when the rounded byte changes.

5. **`AudioService` (`Services/AudioService.cs`)**
   - Uses `NAudio.CoreAudioApi` (`MMDeviceEnumerator`) targeting default `DataFlow.Render`, `Role.Multimedia`.
   - Implements `IMMNotificationClient` to detect default endpoint switching (e.g., Speakers ↔ Headphones) and safely swap the cached `MMDevice` under a lightweight lock.
   - Accumulates fractional `ΔY` deltas clamped `[0.0, 1.0]`, unmutes when `unmuteOnVolumeUp == true` and sliding up from muted state, and commits `AudioEndpointVolume.MasterVolumeLevelScalar` via a `60 Hz` (`16 ms`) coalesced background loop.

6. **`HudOverlayWindow`, `SettingsWindow`, & `TrayManager` (`UI/`)**
   - `HudOverlayWindow`: Transparent click-through (`WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`) floating pill updated via `Dispatcher.BeginInvoke` (`DispatcherPriority.Render`), fading out after `1200 ms` of inactivity.
   - `SettingsWindow`: Single-page configuration window loaded on demand (closed/disposed when dismissed so idle memory stays minimal), including Live Touchpad Diagnostics.
   - `TrayManager`: Pure Win32 `Shell_NotifyIconW` icon hosted on the WPF dispatcher window handle with a themed WPF `ContextMenu`.

---

## 4. End-to-End Data Flow

```mermaid
flowchart TD
    A["Precision Touchpad Hardware<br/>(HID 0x0D / 0x05)"] -->|"WM_INPUT (RIDEV_INPUTSINK)"| B["RawTouchpadListener<br/>(InputPumpThread)"]
    B -->|"Normalized TouchFrame (X, Y, Count, Confidence)"| C{"EdgeGestureEngine<br/>(5-State FSM)"}
    C -->|"PendingEdge / Active*"| D["MouseHookGuard<br/>(WH_MOUSE_LL suppress WM_MOUSEMOVE)"]
    C -->|"Idle / Bypassed"| D2["MouseHookGuard<br/>(Release pointer freeze < 1ms)"]
    C -->|"ActiveBrightness: ΔY"| E["BrightnessService<br/>(30 Hz Coalesced WMI Write)"]
    C -->|"ActiveVolume: ΔY"| F["AudioService<br/>(60 Hz Coalesced NAudio COM Write)"]
    E -->|"Clamped Level 0..100%"| G["HudOverlayWindow<br/>(Dispatcher.BeginInvoke + 1.2s Auto-Hide)"]
    F -->|"Clamped Level 0..100% + Mute"| G
```

### Step-by-Step Pipeline
1. **HID Packet Arrival:** Finger touches touchpad edge → Windows PTP driver emits `WM_INPUT` to `NativeWindowHost` on `InputPumpThread`.
2. **Packet Decoding:** `RawTouchpadListener` unpacks raw HID `X`, `Y`, `ContactCount`, `TipSwitch`, `ContactId`, and `Confidence`, normalizing coordinates to `[0.0, 1.0]`.
3. **FSM Evaluation:** `EdgeGestureEngine` verifies single-finger start in edge zone (`Idle → PendingEdge`), sets `MouseHookGuard` freeze synchronously, and once vertical `ΔY >= DeadZoneY` dominates horizontal drift, transitions to `ActiveBrightness` or `ActiveVolume`.
4. **Pointer Suppression:** Meanwhile, `WM_MOUSEMOVE` events generated by the OS pointer stack hit `MouseHookGuard.LowLevelMouseProc`, see `_suppressMove == 1`, and return `(IntPtr)1` in `< 0.05 ms`—keeping the visible cursor anchored.
5. **Throttled OS Control:** `EdgeGestureEngine` forwards `ΔY` deltas to `BrightnessService` or `AudioService`, which updates its clamped float target immediately (for instant HUD feedback) and commits the OS WMI/COM write on its coalesced background worker (`30 Hz` / `60 Hz`).
6. **HUD Display & Fade-Out:** WPF `HudOverlayWindow` pops into view (without stealing focus) showing icon, bar, and integer percentage, resetting a `1200 ms` `DispatcherTimer` on each update.
7. **Finger Lift:** When `ContactCount == 0` arrives in `WM_INPUT`, `EdgeGestureEngine` transitions to `Idle`, clears `_suppressMove = 0` immediately, and the `1200 ms` HUD fade-out completes cleanly.

---

## 5. Cross-Cutting Concerns

### Local Configuration & Diagnostics Storage
- **Config:** `%AppData%\EdgeGlide\settings.json` (atomic temp-file + `File.Move` replacement).
- **Logs:** `%LocalAppData%\EdgeGlide\logs\edgeglide.log` — plain structured lines (`ISO-8601 | LEVEL | Component | Message`), capped with simple single-file size rotation (max `2 MB`, keep 1 backup `edgeglide.prev.log`) so disk usage never grows unbounded.

### Crash-Safe Hook Cleanup
Every exit path invokes a shared idempotent `ShutdownServices()` method:
- `Application.Current.Exit`
- `AppDomain.CurrentDomain.ProcessExit`
- `AppDomain.CurrentDomain.UnhandledException`
- `Application.Current.DispatcherUnhandledException` (logs exception, unhooks `WH_MOUSE_LL`, allows clean exit)
- `TaskScheduler.UnobservedTaskException` (logs without crashing unless fatal)
- `WM_POWERBROADCAST` (`PBT_APMSUSPEND`) and `SystemEvents.SessionEnding`

### Single-File `.exe` Publishing Strategy
- **Target Profile:** Self-contained single-file executable for `win-x64`:
  ```powershell
  dotnet publish src/EdgeGlide/EdgeGlide.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded
  ```
- **Important `.NET 8` WPF Constraint:** `<PublishTrimmed>` **must remain `false`** (unsupported for WPF + `System.Management` WMI COM reflection in .NET 8).
- **Optional Framework-Dependent Build:** Developers or users with .NET 8 Desktop Runtime already installed can build `--self-contained false -p:PublishSingleFile=true` for a `< 5 MB` binary, while the primary release artifact uses `--self-contained true` for zero-prerequisite portability.
