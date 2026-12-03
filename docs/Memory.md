# EdgeGlide — Development Memory

## Current Phase & Status
- **Current Phase:** v1.1.0 Low-Memory Optimization & Leak Audit (**All 6 Phases Complete + v1.1.0 Optimized**)
- **Status:** Release Test Suite Passed (`26/26`, `0 Warning(s)`, `0 Error(s)`), Self-Contained Single-File Release Binary Built (`dist/EdgeGlide.exe`, `72,108,116` bytes), and Idle Working Set / Leak Cleanup Benchmarked (`5.12 MB` idle working set after settle trim)
- **Last Updated:** 2026-12-03

## Completed Tasks
- **Phase 1:** Scaffolded `.NET 8` WPF solution, Win32 Raw Input & HID parsing (`RawTouchpadListener`, `NativeWindowHost`), `AppLogger`, and `docs/TRD.md`.
- **Phase 2:** Verified on physical trackpad (`EdgeGestureEngine` 5-state FSM, `MouseHookGuard` `WH_MOUSE_LL`, failsafe watchdogs, `Esc` emergency unfreeze, 13 unit tests).
- **Phase 3:** Verified on hardware (`BrightnessService` WMI `root\WMI`, `AudioService` `NAudio` + `IMMNotificationClient`, `SystemControlDispatcher` `DropOldest` channel throttling, 5 unit tests).
- **Phase 4:** Verified on desktop (tray icon & themed context menu, click-through non-activating HUD pill, DPI work-area alignment, Pause/Resume, Open Diagnostics, Dark/Light sync).
- **Phase 5:** Verified on desktop (`SettingsService` atomic JSON persistence, `StartupService` `HKCU\...\Run`, `SettingsWindow` Mica/cards/live preview canvas, second-instance activation, 6 unit tests).
- **Phase 6:** UI micro-polish (wrapped descriptions + slim scrollbar), sleep/hibernate/session-lock/display recovery (`WM_POWERBROADCAST`, `WM_DISPLAYCHANGE`, `SessionSwitch`), `GetForegroundWindow()` watchdog failsafe, and standalone `win-x64` single-file packaging (1 display/resume test).
- **v1.1.0 Memory & Leak Optimization Pass:**
  - **Software WPF Rendering (`App.xaml.cs`):** Set `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` at startup before `base.OnStartup(e)` to eliminate Direct3D9/GPU swapchain heap allocation (~20–23 MB saved immediately at cold start).
  - **Low-Memory .NET 8 GC Config (`EdgeGlide.csproj`, `runtimeconfig.template.json`):** Enabled `ServerGarbageCollection=false`, `RetainVMGarbageCollection=false`, and `"System.GC.ConserveMemory": 9` (verified in generated `EdgeGlide.runtimeconfig.json`).
  - **Lazy HUD & Zero-Leak Window Lifecycles (`App.xaml.cs`, `HudOverlayWindow.xaml.cs`, `SettingsWindow.xaml.cs`, `Phase1DiagnosticWindow.xaml.cs`):** Removed eager startup creation of `HudOverlayWindow` (now lazily constructed via `EnsureHudWindow()` on first slide); guarded queued dispatcher callbacks with `_isClosed`; cleared canvas/telemetry/log buffers and unsubscribed all event handlers and timers on window close.
  - **Allocation & Native Handle Hygiene (`AppLogger.cs`, `BrightnessService.cs`, `AudioService.cs`, `TouchFrame.cs`, `RawTouchpadListener.cs`):**
    - Removed `AppLogger`'s permanent `_recentLines` in-memory buffer (`GetRecentEntriesFromDisk(150)` reads log tail only when Diagnostics opens).
    - Disposed WMI `ManagementBaseObject` return objects from `InvokeMethod("WmiSetBrightness", ...)` and ensured `MMDevice` handles are disposed on bind exceptions.
    - Eliminated per-packet `List<TouchContact>` and `TouchContact[]` allocations on 0- and 1-contact HID reports via `TouchpadParserState.ScratchContacts` and `TouchFrame` inline `IReadOnlyList<TouchContact>` (`CreateEmpty` / `CreateSingle` + 1 unit test).
  - **Idle Working-Set Trimming (`Native/Kernel32.cs`, `Native/MemoryTrimmer.cs`):** Added thread-safe debounced trimmer (`GC.Collect` + `SetProcessWorkingSetSize(-1, -1)`) guarded by `!IsTrimUnsafeBusy()` (never runs on `InputPumpThread` or during active gestures), triggered ~5 s post-startup, ~300 ms after Settings/Diagnostics close, and ~15 s after HUD fade-out.
  - **Before / After Memory Benchmark (`dist/EdgeGlide.exe`):**
    - *v1.0.0 Baseline:* `222.86 MB` Working Set / `138.29 MB` Private at `T+2.5s` (`120.74 MB` Private settled isolated).
    - *v1.1.0 Optimized:* **`199.61 MB` WS / `117.51 MB` Private** at `T+2.5s` pre-trim; **`5.12 MB` WS / `114.10 MB` Private** at `T+6.7s` after `StartupSettle` trim; **`92.80 MB` WS / `123.52 MB` Private** with `SettingsWindow` open; **`8.90 MB` WS / `121.55 MB` Private** after Settings closed + `SettingsClosed` trim.

## Key Files Created / Modified
- `src/EdgeGlide/runtimeconfig.template.json` — Low-memory GC (`System.GC.Server=false`, `System.GC.ConserveMemory=9`, `System.GC.RetainVM=false`).
- `src/EdgeGlide/EdgeGlide.csproj` — Version `1.1.0`, `ServerGarbageCollection=false`, `RetainVMGarbageCollection=false`.
- `src/EdgeGlide/Native/Kernel32.cs`, `MemoryTrimmer.cs` — `GetCurrentProcess`, `SetProcessWorkingSetSize`, and idle-guarded debounced trimmer.
- `src/EdgeGlide/App.xaml.cs` — `RenderMode.SoftwareOnly`, lazy `HudOverlayWindow`, startup/window-close/HUD-idle trim scheduling.
- `src/EdgeGlide/Services/AppLogger.cs` — Removed in-memory log queue; on-demand `GetRecentEntriesFromDisk(150)` for Diagnostics.
- `src/EdgeGlide/Services/BrightnessService.cs`, `AudioService.cs` — Deterministic disposal of WMI `InvokeMethod` outputs and failed `MMDevice` binds.
- `src/EdgeGlide/Models/TouchFrame.cs`, `Core/RawTouchpadListener.cs` — Reusable scratch list + zero-array inline 0/1-contact `TouchFrame` factory.
- `src/EdgeGlide/UI/HudOverlayWindow.xaml.cs`, `SettingsWindow.xaml.cs`, `SettingsWindow.xaml`, `Phase1DiagnosticWindow.xaml.cs` — `FadeOutSettled` hook, `_isClosed` guards, full close cleanup, `v1.1` footer.
- `tests/EdgeGlide.Tests/EdgeGestureEngineTests.cs` — Added `TouchFrame_CreateEmptyAndCreateSingle_BehaveAsImmutableReadOnlyList` (26 total tests).
- `dist/EdgeGlide.exe` — Standalone single-file Release deliverable (`72,108,116` bytes).
- `docs/Memory.md` — Updated with v1.1.0 optimization details and before/after RAM telemetry.

## Hardware Notes
- **Precision Touchpad:** `VID=0x2808`, `PID=0x0101`, `X=[0..1481]`, `Y=[0..911]`, `Slots=1`, `Confidence=Yes`
- **Display Brightness:** `WMI Brightness ready` (`Current=80%` observed during v1.1.0 verification)
- **Audio Output:** `Speakers (Realtek(R) Audio)`
- **Sandbox Desktop Note:** Agent `run_command` executes on isolated secondary desktop (`DesktopName=exebox-...`, `Shell_TrayWnd=0`), so interactive visual checks remain verified by the user on the primary desktop.

## Known Issues / Blockers
- **Self-Contained Private Commit Floor:** While `RenderMode.SoftwareOnly`, `ConserveMemory=9`, lazy HUD creation, and `SetProcessWorkingSetSize(-1, -1)` reduce resident physical **Working Set** to **`5.12 MB`** idle (`8.90 MB` after Settings open/close), virtual private commit (`PrivateMemorySize64`) remains ~`114–121 MB` because the self-contained single-file binary maps bundled `.NET 8`/WPF runtime libraries & WMI assemblies into process virtual memory.

## Immediate Next Step
- Run `.\dist\EdgeGlide.exe` on your desktop (`v1.1.0`) and verify the Settings window UI, tray icon, and HUD fade smoothly under `RenderMode.SoftwareOnly`.
