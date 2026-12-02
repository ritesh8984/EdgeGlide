# EdgeGlide — Phased Development Plan

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide |
| **Document Version** | 1.0 |
| **Execution Rule** | Build strictly **one phase at a time**. Complete Verification Test & update `docs/Memory.md` before advancing. |

---

## Phase Overview

1. **Phase 1:** Project Setup & Touchpad Raw Input Logger
2. **Phase 2:** Edge Gesture State Machine & Cursor Freeze Guard
3. **Phase 3:** Brightness & Volume Control Integration
4. **Phase 4:** Floating HUD Overlay & System Tray
5. **Phase 5:** Settings UI, Persistence & Startup
6. **Phase 6:** Edge-Case Hardening, Testing & Single-EXE Build

---

## Phase 1: Project Setup & Touchpad Raw Input Logger

### Goal
Scaffold the `.NET 8` WPF solution structure (`src/EdgeGlide/...`), implement the dedicated Win32 input pump (`NativeWindowHost`) and HID Raw Input parser (`RawTouchpadListener`), and verify live Precision Touchpad (`0x0D / 0x05`) coordinate bounds (`LogicalMin..Max`), normalized `(X, Y)`, and finger count (`ContactCount`) on actual laptop hardware.

### Dependencies
- Planning docs `01` through `06` reviewed and approved.
- `.NET 8 SDK` installed on development machine.

### Tasks
1. Initialize `docs/Memory.md` tracking Phase 1 start.
2. Create `EdgeGlide.sln`, `src/EdgeGlide/EdgeGlide.csproj` (`net8.0-windows`, `UseWPF=true`, `Nullable=enable`), and `app.manifest` (`PerMonitorV2`, `asInvoker`).
3. Create folder hierarchy (`Models/`, `Native/`, `Core/`, `Services/`, `UI/`, `Assets/`).
4. Implement Win32 Raw Input & HID P/Invoke definitions in `Native/User32.cs` and `Native/Hid.cs`.
5. Implement `Native/NativeWindowHost.cs` hosting a hidden top-level Win32 window on a dedicated `InputPumpThread`.
6. Implement `Models/TouchContact.cs`, `Models/TouchFrame.cs`, and `Core/RawTouchpadListener.cs` to enumerate PTP devices (`UsagePage = 0x0D`, `Usage = 0x05`), extract `LogicalMin`/`LogicalMax` for `X` and `Y`, parse `TipSwitch`, `ContactId`, `ContactCount`, and `Confidence`, and emit normalized `TouchFrame`s.
7. Implement `Services/AppLogger.cs` and wire a temporary Phase 1 diagnostic log/debug console window (or debug trace output) showing live `hDevice`, `X_raw (min..max)`, `Y_raw (min..max)`, normalized `(X, Y)`, `ContactCount`, and `Confidence`.

### Verification Test
1. Run `dotnet build EdgeGlide.sln` — `0` errors, `0` warnings.
2. Launch the app and perform the following manual trackpad inputs while observing diagnostic logs:
   - Touch top-left corner (`X ≈ 0.00`, `Y ≈ 0.00`) and bottom-right corner (`X ≈ 1.00`, `Y ≈ 1.00`).
   - Place 1, 2, and 3 fingers simultaneously and confirm `ContactCount` reports `1`, `2`, `3`, and `0` on full lift.
   - Minimize/defocus the app window (focus Notepad/Browser) and confirm `WM_INPUT` continues arriving via `RIDEV_INPUTSINK`.

### Definition of Done
- Solution compiles cleanly on `.NET 8`.
- Live normalized `(X, Y)` bounds (`0.00` to `1.00`), device detection status, and accurate contact counts are verified in real-time background logs from the physical Precision Touchpad.
- `docs/Memory.md` updated with Phase 1 results and verified device capabilities.

---

## Phase 2: Edge Gesture State Machine & Cursor Freeze Guard

### Goal
Implement the deterministic 5-state `EdgeGestureEngine` (`Idle`, `PendingEdge`, `ActiveBrightness`, `ActiveVolume`, `Bypassed`) and crash-safe `MouseHookGuard` (`WH_MOUSE_LL`), ensuring single-finger edge slides lock cleanly and freeze the cursor while normal mousing, taps, edge-to-center drags, and multi-finger gestures pass through untouched.

### Dependencies
- Phase 1 verified (`RawTouchpadListener` reliably emits normalized `TouchFrame`s).

### Tasks
1. Create `Models/GestureState.cs` and `Models/AppSettings.cs` (default in-memory config: `10%` edge width, `1.0x` sensitivity).
2. Implement `Core/EdgeGestureEngine.cs` with:
   - Edge zone classification (`Left`, `Right`, `Center`).
   - `Idle → PendingEdge` entry on 1 confident contact in Left/Right zone.
   - Vertical dominance (`|ΔY| >= DeadZoneY` and `|ΔY| >= |ΔX| * 1.5`) transition to `ActiveBrightness` / `ActiveVolume`.
   - Horizontal escape, multi-finger (`ContactCount >= 2`), palm (`Confidence == 0`), or pending timeout transition to `Bypassed` until `ContactCount == 0`.
   - Relative vertical delta `ΔY` emission (`GestureStarted`, `DeltaApplied`, `GestureEnded`).
3. Implement `Core/MouseHookGuard.cs` on `InputPumpThread`:
   - `SetWindowsHookEx(WH_MOUSE_LL)` suppressing only `WM_MOUSEMOVE` when `_suppressMove == 1`.
   - `< 1 ms` lock-free `LowLevelMouseProc` callback.
   - `250 ms` watchdog timer (`4000 ms` stale-frame timeout + `30000 ms` max gesture freeze ceiling) auto-releasing to `Bypassed`.
   - Deterministic `Dispose()` wired to `ProcessExit`, `UnhandledException`, `DispatcherUnhandledException`, and `Application.Exit`.
4. Add unit tests (`tests/EdgeGlide.Tests/`) verifying all FSM transitions (`Idle`, `PendingEdge`, `Active*`, `Bypassed`, multi-finger lockout, horizontal escape, relative `ΔY` sign).

### Verification Test
1. Run `dotnet test` — all `EdgeGestureEngine` state machine unit tests pass.
2. Run live app and verify on hardware:
   - Vertical slide in Left/Right `10%` edge logs `ActiveBrightness` / `ActiveVolume` deltas and **freezes the visible cursor** until finger lift (`< 16 ms` release).
   - Touching Left/Right edge and dragging horizontally into the center abandons `PendingEdge → Bypassed` and moves the cursor normally.
   - 2-finger scroll/pinch near edges never freezes the cursor or triggers gestures.
   - Force-closing / throwing a test exception or holding stationary past failsafe unhooks/releases the mouse cursor safely.

### Definition of Done
- Unit tests pass 100% for all FSM rules.
- Live hardware test confirms smooth cursor freeze during edge slides, zero interference with center/multi-finger gestures, and zero stuck-cursor scenarios.
- `docs/Memory.md` updated.

---

## Phase 3: Brightness & Volume Control Integration

### Goal
Wire `BrightnessService` (`System.Management` / WMI) and `AudioService` (`NAudio` Core Audio) to `EdgeGestureEngine` with smooth relative `ΔY` scaling, `[0..100%]` clamping, unmute-on-volume-up behavior, and throttled background OS calls.

### Dependencies
- Phase 2 verified (`EdgeGestureEngine` emits clean `DeltaApplied` and `GestureStarted` events).

### Tasks
1. Add `NAudio` and `System.Management` NuGet packages to `EdgeGlide.csproj`.
2. Implement `Services/BrightnessService.cs`:
   - Cache `WmiMonitorBrightness` & `WmiMonitorBrightnessMethods` (`root\WMI`).
   - Gracefully detect unsupported displays (`IsSupported = false`, zero crashes on external monitors).
   - Sync current brightness on `GestureStarted`, accumulate floating-point deltas clamped `[0, 100]`, coalesce WMI `WmiSetBrightness` writes at `<= 30 Hz` (`33 ms`) only on integer value changes.
3. Implement `Services/AudioService.cs`:
   - Bind default `DataFlow.Render` / `Role.Multimedia` via `MMDeviceEnumerator`.
   - Implement `IMMNotificationClient` to handle speaker ↔ headphone default device swaps seamlessly.
   - Sync `MasterVolumeLevelScalar` on `GestureStarted`, clamp `[0.0, 1.0]`, auto-unmute on upward slide (`unmuteOnVolumeUp`), and commit volume changes at `<= 60 Hz` (`16 ms`).
4. Connect `EdgeGestureEngine` outputs to `BrightnessService` and `AudioService`.

### Verification Test
1. Left-edge slide smoothly raises/lowers internal laptop screen brightness (`0%–100%`) matching Windows Quick Settings brightness slider without lag or UI stutter.
2. Right-edge slide smoothly adjusts Windows master volume (`0%–100%`), and sliding up while muted unmutes audio.
3. Plug/unplug headphones (or switch default playback device in Windows Sound Settings) and verify next right-edge slide immediately controls the new active device.
4. Confirm CPU usage stays `< 1%` during continuous rapid edge scrubbing.

### Definition of Done
- Brightness and volume respond smoothly, accurately, and monotonically to relative edge slides without skipping or spiking CPU.
- Unsupported brightness or missing audio devices fail gracefully with logged status.
- `docs/Memory.md` updated.

---

## Phase 4: Floating HUD Overlay & System Tray

### Goal
Build the native Windows 11-styled `HudOverlayWindow` (click-through, non-focus-stealing, auto-hide after `1.2 s`) and `TrayManager` (`Shell_NotifyIconW` + themed WPF `ContextMenu` with Pause/Resume).

### Dependencies
- Phase 3 verified (brightness and volume services expose live level & mute events).

### Tasks
1. Create active & paused `.ico` assets in `src/EdgeGlide/Assets/`.
2. Implement `Native/Dwmapi.cs`, `Native/Shell32.cs`, and `Services/ThemeService.cs` (reads `AppsUseLightTheme`, applies Dark/Light resource dictionary + `DWMWA_USE_IMMERSIVE_DARK_MODE` + Mica/Acrylic).
3. Build `UI/HudOverlayWindow.xaml` & `.xaml.cs`:
   - Apply `WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW` in `OnSourceInitialized`.
   - Implement icon switching (Sun / Volume levels / Muted), smooth progress bar, tabular percentage readout, DPI-aware positioning (`EdgeAligned`, `BottomCenter`, `TopCenter`), `120 ms` fade-in, `1200 ms` inactivity timer, and `200 ms` fade-out.
4. Build `UI/TrayManager.cs`:
   - Register `Shell_NotifyIconW` icon with dynamic tooltip (`EdgeGlide — Active` / `Paused`).
   - Build themed WPF `ContextMenu` with **Active / Paused** toggle, **Settings...**, **Touchpad Diagnostics...**, and **Exit**.
   - Wire Pause toggle to immediately disable `EdgeGestureEngine` and release `MouseHookGuard`.

### Verification Test
1. Slide left/right edge while watching a fullscreen YouTube video or typing in a focused editor:
   - HUD appears cleanly (`< 16 ms`) without minimizing fullscreen video or stealing keyboard cursor focus.
   - Clicking directly over the HUD passes the click to the underlying window (`WS_EX_TRANSPARENT`).
   - HUD fades out `1.2 s` after finger lift.
2. Toggle **Pause** from the tray menu: icon switches to paused indicator and edge slides no longer activate or freeze the cursor; toggle **Resume** and confirm immediate restoration.
3. Switch Windows between Dark Mode and Light Mode and confirm HUD and tray menu adapt automatically.

### Definition of Done
- Floating HUD and System Tray look native to Windows 11, follow system Dark/Light theme, never steal focus, and auto-hide reliably.
- Pause/Resume and Exit cleanly control engine and icon lifecycle.
- `docs/Memory.md` updated.

---

## Phase 5: Settings UI, Persistence & Startup

### Goal
Deliver the single-page `SettingsWindow` (including the Live Touchpad Diagnostic visualizer), atomic JSON config persistence (`%AppData%\EdgeGlide\settings.json`), single-instance enforcement, and `HKCU` Run-at-Startup support.

### Dependencies
- Phase 4 verified (HUD and Tray UI operational).

### Tasks
1. Implement `Services/SettingsService.cs`:
   - Load/validate/clamp values from `%AppData%\EdgeGlide\settings.json`.
   - Atomic temp-file write + corrupt config `.bak` recovery.
   - Add unit tests in `tests/EdgeGlide.Tests/` for clamping, defaults, and corrupt JSON fallback.
2. Implement `Services/StartupService.cs` managing `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (`"EdgeGlide"` value, `--minimized` argument).
3. Implement single-instance `Mutex` + activation signaling in `App.xaml.cs` so launching twice opens the existing `SettingsWindow`.
4. Build `UI/SettingsWindow.xaml` & `.xaml.cs` (Mica backdrop, rounded corners, Enable toggle, Run at Startup toggle, Edge Zone Width `5%–20%` slider, Sensitivity `0.3x–2.5x` slider, Swap Left/Right toggle, HUD Position selector, Unmute-on-up toggle, Hardware Status Banners, and Live Touchpad Diagnostic canvas showing live `(X, Y)` contacts and shaded edge bands).
5. Wire live two-way updates between `SettingsWindow`, `SettingsService`, `EdgeGestureEngine`, `HudOverlayWindow`, and `TrayManager`.

### Verification Test
1. `dotnet test` passes all unit tests (FSM + Settings clamping/recovery).
2. Adjust Edge Zone Width to `15%` and Sensitivity to `1.8x` in Settings:
   - Diagnostic preview bands widen live; physical edge slide immediately uses `15%` zone and faster `1.8x` scaling.
   - Close and restart app; verify settings persist in `%AppData%\EdgeGlide\settings.json`.
3. Corrupt `settings.json` manually and restart; verify safe fallback to defaults and `.corrupt.bak` creation.
4. Toggle **Run at Startup** on/off and inspect `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` without UAC prompts.
5. Launch second `EdgeGlide.exe` instance; verify it activates existing Settings window and exits cleanly.

### Definition of Done
- Every control in `SettingsWindow` applies live, persists safely across restarts, and passes unit + manual verification.
- Single-instance behavior, hardware status banners, and Live Diagnostics operate smoothly.
- `docs/Memory.md` updated.

---

## Phase 6: Edge-Case Hardening, Testing & Single-EXE Build

### Goal
Harden EdgeGlide against sleep/hibernate, UAC/elevated window focus transitions, touchpad hot-plugging, and high-DPI / multi-monitor shifts; validate resource targets (`< 1%` idle CPU, `< 40 MB` RAM); and publish the standalone release `.exe`.

### Dependencies
- Phase 5 verified (feature-complete application).

### Tasks
1. Wire `WM_POWERBROADCAST` (`PBT_APMSUSPEND`, `PBT_APMRESUMEAUTOMATIC`, `PBT_APMRESUMESUSPEND`) in `NativeWindowHost`:
   - Suspend: release cursor freeze, reset FSM to `Idle`.
   - Resume: re-register Raw Input devices (`0x0D / 0x05`), refresh WMI brightness & NAudio endpoints.
2. Wire `WM_INPUT_DEVICE_CHANGE` and `WM_DISPLAYCHANGE` for touchpad disconnect/reconnect and display topology / DPI changes.
3. Verify UAC / Elevated window transition behavior (ensure failsafe timer / foreground shift clears any active freeze so mouse never hangs when opening Task Manager or UAC prompt).
4. Execute full stress & performance validation suite (idle CPU, idle RAM, `< 1 ms` hook timing trace, 15-minute normal mousing false-trigger test).
5. Build and test standalone single-file executable via `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded`.
6. Verify published standalone `.exe` runs cleanly from a clean folder outside `bin/` with zero external `.dll` dependencies.

### Verification Test
1. Run `dotnet test` — 100% pass.
2. Sleep laptop and wake it: perform left-edge and right-edge slide immediately after unlock — both work without restarting app.
3. Start an edge slide and press `Ctrl+Shift+Esc` (open elevated Task Manager) — cursor remains responsive, no stuck freeze; return to desktop and resume edge sliding.
4. Measure Task Manager working set (`< 40 MB` idle with Settings closed) and idle CPU (`< 1%`).
5. Copy standalone `EdgeGlide.exe` to an isolated folder (e.g. `Desktop\EdgeGlideTest\EdgeGlide.exe`), run it, and verify tray icon, HUD, brightness, volume, and settings creation work end-to-end.

### Definition of Done
- All Phase 6 hardening checks pass on physical hardware.
- Performance targets (`< 16 ms` HUD, `< 1 ms` hook, `< 1%` idle CPU, `< 40 MB` RAM) verified and logged in `docs/Memory.md`.
- Clean standalone `EdgeGlide.exe` release artifact built and verified.
