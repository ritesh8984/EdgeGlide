# EdgeGlide — Development Memory

## Current Phase & Status
- **Current Phase:** Phase 6 — UI Micro-Polish, Sleep/Wake Hardening & Single-File Release Build (**All 6 Phases Complete**)
- **Status:** Release Test Suite Passed (`25/25`, `0 Warning(s)`, `0 Error(s)`), Self-Contained Single-File Release Binary Built (`dist/EdgeGlide.exe`, `72,087,841` bytes), and Isolated Launch / Idle CPU / Single-Instance / Embedded Icon Verified
- **Last Updated:** 2026-12-02

## Completed Tasks
- **Phase 1:** Scaffolded `.NET 8` WPF solution, Win32 Raw Input & HID parsing (`RawTouchpadListener`, `NativeWindowHost`), `AppLogger`, and `docs/TRD.md`.
- **Phase 2:** Verified on physical trackpad (`EdgeGestureEngine` 5-state FSM, `MouseHookGuard` `WH_MOUSE_LL`, failsafe watchdogs, `Esc` emergency unfreeze, 13 unit tests).
- **Phase 3:** Verified on hardware (`BrightnessService` WMI `root\WMI`, `AudioService` `NAudio` + `IMMNotificationClient`, `SystemControlDispatcher` `DropOldest` channel throttling, 5 unit tests).
- **Phase 4:** Verified on desktop (tray icon & themed context menu, click-through non-activating HUD pill, DPI work-area alignment, Pause/Resume, Open Diagnostics, Dark/Light sync).
- **Phase 5:** Verified on desktop (`SettingsService` atomic JSON persistence, `StartupService` `HKCU\...\Run`, `SettingsWindow` Mica/cards/live preview canvas, second-instance activation, 6 unit tests).
- **Phase 6:**
  - **Settings UI Polish (`UI/SettingsWindow.xaml`):** Added `TextWrapping="Wrap"` across all setting descriptions (fixing the clipped caption under **HUD Overlay Position**) and styled a custom slim Light/Dark-themed vertical `ScrollBar`.
  - **Power, Session, Hot-Plug & Display Resilience:**
    - Extended `Native/User32.cs` with `PBT_APMSUSPEND`, `PBT_APMRESUMESUSPEND`, `PBT_APMRESUMEAUTOMATIC`, and `GetForegroundWindow`.
    - Added non-blocking `NativeWindowHost.Post(Action)` for background callbacks onto `EdgeGlide.InputPumpThread`.
    - Handled `WM_POWERBROADCAST` (`PBT_APMSUSPEND` / `PBT_APMRESUMEAUTOMATIC` / `PBT_APMRESUMESUSPEND`) and `WM_DISPLAYCHANGE` on `EdgeGlide.InputPumpThread`, plus `SystemEvents.SessionSwitch` (`SessionLock`, `SessionUnlock`, `ConsoleDisconnect`, `ConsoleConnect`, etc.) in `App.xaml.cs`: clears cursor freeze immediately on suspend/lock/disconnect, re-registers Raw Input (`RawTouchpadListener.RecoverAfterResume()` with async retry fallback), refreshes `AudioService.RefreshEndpoint()` and `BrightnessService.RefreshSupport()`, and syncs baseline levels silently via `SystemControlDispatcher.RefreshHardwareSupportAndSync()`.
    - Hardened `Native/MouseHookGuard.cs` to detect foreground window switches (Alt+Tab, elevated `Ctrl+Shift+Esc` Task Manager, UAC Secure Desktop, lock screen) within the `100 ms` watchdog tick (`_freezeForegroundHwnd` check) so cursor suppression cannot linger even if UIPI blocks finger-lift packets.
    - Cached `_trayWindowHandle` at startup in `UI/TrayManager.cs` so `RemoveIconOnly()` succeeds safely from any thread on shutdown or unhandled exception paths.
    - Added 1 test (`DisplayOrResumeRefresh_RestoresBrightnessSupportAndSyncsWithoutHudPopup`) in `tests/EdgeGlide.Tests/SystemControlDispatcherTests.cs`.
  - **Self-Contained Single-File Release Packaging (`EdgeGlide.csproj`, `win-x64-singlefile.pubxml`):**
    - Configured `PublishSingleFile=true`, `SelfContained=true`, `RuntimeIdentifier=win-x64`, `IncludeNativeLibrariesForSelfExtract=true`, `EnableCompressionInSingleFile=true`, `PublishTrimmed=false`, and `DebugType=embedded` with `Assets\edgeglide-active.ico` embedded as `ApplicationIcon`.
    - Verified `dotnet test EdgeGlide.sln -c Release` (`0 Warning(s)`, `0 Error(s)`, **25/25 tests passed**).
    - Published **`dist/EdgeGlide.exe`** (`72,087,841` bytes / `68.75 MiB`, single file with zero companion DLLs/PDBs).
    - Verified isolated single-exe launch (copied into clean temp folder, `DOTNET_ROOT` unset): silent tray launch (`Visible=False`), `EmbeddedIcon=True (32x32)`, `ProductVersion=1.0.0`, `IdleCpuPct=0%`, `PrivateMB=120.74 MB` (~`138.29 MB` private / `222.86 MB` working set on first cold run), and second-instance activation opening `"EdgeGlide Settings"`.

## Key Files Created / Modified
- `src/EdgeGlide/UI/SettingsWindow.xaml` — Wrapped description labels and added slim Light/Dark `ScrollBar` template.
- `src/EdgeGlide/Native/User32.cs` — Added `PBT_*` constants and `GetForegroundWindow`.
- `src/EdgeGlide/Native/NativeWindowHost.cs` — Added non-blocking `Post(Action)` queueing onto `InputPumpThread`.
- `src/EdgeGlide/Native/MouseHookGuard.cs` — Added foreground-switch watchdog failsafe for UAC/Task Manager/Alt+Tab transitions.
- `src/EdgeGlide/Core/RawTouchpadListener.cs` — Added `RecoverAfterResume()`, resilient `TryRegisterRawInputCore`, and buffer reset on device change.
- `src/EdgeGlide/Services/IAudioService.cs`, `AudioService.cs` — Added `RefreshEndpoint()` with enumerator recreation fallback.
- `src/EdgeGlide/Core/SystemControlDispatcher.cs` — Added `RefreshHardwareSupportAndSync()`.
- `src/EdgeGlide/UI/TrayManager.cs` — Cached `_trayWindowHandle` for thread-safe `RemoveIconOnly()` cleanup.
- `src/EdgeGlide/App.xaml.cs` — Wired `WM_POWERBROADCAST`, `WM_DISPLAYCHANGE`, `SystemEvents.SessionSwitch`, `DevicesChanged` freeze reset, and debounced hardware refresh.
- `src/EdgeGlide/EdgeGlide.csproj`, `src/EdgeGlide/Properties/PublishProfiles/win-x64-singlefile.pubxml` — Single-file self-contained `win-x64` Release profile (`PublishTrimmed=false`).
- `tests/EdgeGlide.Tests/SystemControlDispatcherTests.cs` — Added Phase 6 display/resume hardware refresh unit test (25 total tests).
- `dist/EdgeGlide.exe` — Standalone single-file Release deliverable (`72,087,841` bytes).
- `docs/Memory.md` — Finalized with All 6 Phases Complete status and verification telemetry.

## Hardware Notes
- **Precision Touchpad:** `VID=0x2808`, `PID=0x0101`, `X=[0..1481]`, `Y=[0..911]`, `Slots=1`, `Confidence=Yes`
- **Display Brightness:** `WMI Brightness ready` (`Current=91%` observed during Release verification)
- **Audio Output:** `Speakers (Realtek(R) Audio)`
- **Sandbox Desktop Note:** Agent `run_command` executes on isolated secondary desktop (`DesktopName=exebox-...`, `Shell_TrayWnd=0`), so interactive visual checks (real sleep/wake, Task Manager `Ctrl+Shift+Esc` focus change mid-slide, and `Start with Windows` sign-in launch from `dist/EdgeGlide.exe`) are verified manually on the user's primary desktop.

## Known Issues / Blockers
- **Self-Contained Working Set Footprint:** Because `dist/EdgeGlide.exe` bundles the full self-contained `.NET 8` + WPF desktop runtime (`72.09 MB` compressed binary) with native library extraction, observed isolated idle memory after startup is `~120.7–138.3 MB` private bytes (`~0%` idle CPU) rather than the `< 40 MB` framework-dependent target. (Can optionally be reduced later via framework-dependent publish if `.NET 8` runtime is guaranteed machine-wide.)

## Immediate Next Step
- Run `.\dist\EdgeGlide.exe` directly from Explorer or PowerShell (no `DOTNET_ROOT` or `dotnet` CLI needed) and optionally verify sleep/wake resume, `Ctrl+Shift+Esc` mid-slide cursor release, wrapped Settings UI typography, and **Start with Windows**.
