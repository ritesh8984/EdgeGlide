# EdgeGlide — AI Coding Rules & Guardrails

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide |
| **Document Version** | 1.0 |
| **Enforcement** | Mandatory for all implementation sessions across Phases 1–6 |

---

## 1. Approved Stack & Libraries

Only the following runtimes, APIs, and NuGet packages are permitted in the shipped application (`src/EdgeGlide/EdgeGlide.csproj`):

| Layer | Approved Technology |
| :--- | :--- |
| **Runtime & Language** | `.NET 8` (`net8.0-windows`, C# 12, `<Nullable>enable</Nullable>`) |
| **UI Framework** | Native WPF (`<UseWPF>true</UseWPF>`) with custom Windows 11 `ResourceDictionary` styling |
| **Win32 P/Invoke** | `user32.dll` (Raw Input, `WH_MOUSE_LL`, window ex-styles), `hid.dll` (`HidP_*`), `dwmapi.dll` (`DwmSetWindowAttribute`), `shell32.dll` (`Shell_NotifyIconW`) |
| **Audio Control** | `NAudio` (`NAudio.CoreAudioApi` / WASAPI endpoint volume + `IMMNotificationClient`) |
| **Brightness Control** | `System.Management` (`root\WMI` `WmiMonitorBrightness` / `WmiMonitorBrightnessMethods`) |
| **Serialization & Logging** | `System.Text.Json` and lightweight custom local file logger (`AppLogger`) |
| **Unit Testing (`tests/` only)** | `Microsoft.NET.Test.Sdk` + `xunit` (strictly isolated in `tests/EdgeGlide.Tests/`, never referenced by `src/EdgeGlide`) |

---

## 2. Forbidden Libraries & Anti-Patterns

The AI **must never** introduce any of the following:
- **No Electron, WebView2, Tauri, or Python wrappers.**
- **No heavy third-party UI frameworks or theme packs** (e.g., MahApps.Metro, MaterialDesignInXAML, WPF-UI, DevExpress, Telerik, HandyControl).
- **No WinForms dependency (`<UseWindowsForms>`)** when pure Win32 `Shell_NotifyIconW` + WPF `ContextMenu` keeps the binary lighter and natively themed.
- **No external or embedded databases** (SQLite, LiteDB, EF Core). All persistence lives in `%AppData%\EdgeGlide\settings.json`.
- **No network calls, HTTP clients, telemetry SDKs, auto-updaters, or analytics.** EdgeGlide is 100% offline.
- **No keyboard hooks (`WH_KEYBOARD_LL`) or raw keyboard capture (`0x01 / 0x06`).**
- **No `<PublishTrimmed>true</PublishTrimmed>`** in `.csproj` (unsupported for `.NET 8` WPF and WMI COM reflection).
- **No blocking, synchronous, or allocating operations inside `WH_MOUSE_LL` (`LowLevelMouseProc`):**
  - Forbidden inside `LowLevelMouseProc`: `lock` statements, file I/O, logging, `Dispatcher.Invoke`, WMI/NAudio calls, LINQ allocations, or `Thread.Sleep`.
  - Required: read a single `volatile` / `Interlocked` flag and return in **`< 1 ms`** (`< 0.1 ms` target).

---

## 3. Mandatory Safety Rules for Hooks & Native Handles

1. **Always Install Multi-Layer Failsafes Around `WH_MOUSE_LL`:**
   - Dedicated `InputPumpThread` running a clean Win32 message loop (`GetMessage` / `DispatchMessage`) isolated from WPF UI layout/rendering delays.
   - `250 ms` watchdog timer inside `MouseHookGuard` that automatically clears pointer suppression and moves `EdgeGestureEngine` to `Bypassed` if no `WM_INPUT` packet arrives for `4000 ms` while frozen, or if any single freeze lasts `> 30000 ms`.
2. **Guaranteed Unhook on Every Exit Path:**
   - Wire `MouseHookGuard.Dispose()` (`UnhookWindowsHookEx`) into **all** of:
     - `Application.Current.Exit`
     - `AppDomain.CurrentDomain.ProcessExit`
     - `AppDomain.CurrentDomain.UnhandledException`
     - `Application.Current.DispatcherUnhandledException`
     - `WM_POWERBROADCAST` (`PBT_APMSUSPEND`) and `SystemEvents.SessionEnding`
   - Never leave a code path where an exception or sleep event leaves `_suppressMove == 1` or the hook dangling.
3. **Always Verify `LibraryImport` / `DllImport` Struct Layouts & Handle Lifetimes:**
   - Declare explicit `[StructLayout(LayoutKind.Sequential)]` sizes verified for **64-bit (`win-x64`)** pointers (`IntPtr` / `nint`, `UIntPtr` / `nuint`).
   - Free unmanaged buffers (`Marshal.FreeHGlobal` / `ArrayPool`) inside `try/finally` blocks; never leak preparsed HID buffers or device handles.

---

## 4. Workflow Rules (Phase Discipline & `Memory.md`)

1. **One Phase at a Time:**
   - Implement strictly the current active phase from `docs/05-Phases.md`. Do **not** skip ahead or bundle features from later phases (e.g., do not build `SettingsWindow` in Phase 1 or `HudOverlayWindow` in Phase 2).
2. **Mandatory Verification Gate:**
   - Every phase requires executing its **Verification Test** (actual `dotnet build` / `dotnet test` output + physical hardware test verification where applicable) before marking the phase complete.
   - Report only directly observed outputs—never fabricate or extrapolate test results.
3. **`docs/Memory.md` Lifecycle:**
   - Initialize `docs/Memory.md` at the **start of Phase 1** (never before coding begins).
   - Update `docs/Memory.md` after **every completed task/phase** with:
     - **Current Phase & Status**
     - **Completed Tasks & Verified Outputs**
     - **Files Created / Modified**
     - **Hardware Capabilities Observed** (e.g., PTP VID/PID, HID LogicalMin/Max, WMI brightness levels)
     - **Known Bugs / Open Issues**
     - **Exact Next Step**

---

## 5. Error Handling & Code Style Rules

- **Clean P/Invoke Isolation:** All `[DllImport]`/`[LibraryImport]` declarations, Win32 constants, and structs must live strictly inside `src/EdgeGlide/Native/`. Business logic (`Core/`, `Services/`) and UI (`UI/`) must never declare raw P/Invoke attributes inline.
- **Explicit Nullability:** Keep `<Nullable>enable</Nullable>` active project-wide with zero suppressed warnings (`#pragma warning disable` only with documented justification).
- **No Silent Catch Blocks:** Empty `catch { }` blocks are strictly forbidden. Catch specific exception types (`ManagementException`, `COMException`, `JsonException`, `IOException`), log structured context via `AppLogger`, and apply explicit safe fallback behavior (e.g., `IsSupported = false` or default config).
- **Single-Responsibility & Small Functions:** Keep `EdgeGestureEngine` pure and side-effect-free (no direct WMI/NAudio/WPF calls inside the FSM) so it remains 100% unit-testable without mocking Win32 windows.
- **Preserve Existing Behavior:** Never alter unrelated logic or remove existing comments/docstrings when advancing through phases.
