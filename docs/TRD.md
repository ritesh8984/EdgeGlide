# EdgeGlide — Technical Requirements Document (TRD)

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide (Windows Precision Touchpad Edge Controller) |
| **Document Version** | 1.0 |
| **Target Runtime** | `.NET 8` (`net8.0-windows`, `win-x64`) |
| **Baseline Codebase** | Phase 1 implemented in `src/EdgeGlide/` (no contradictions with existing `EdgeGlide.csproj` or symbols) |

---

## 1. Platform, Toolchain & Dependency Contract

### 1.1 Operating System & Hardware Targets
- **Supported OS:** Windows 10 version 1903+ (Build `18362+`) and Windows 11 (`x64` architecture).
- **Input Hardware Requirement:** Integrated or external touchpad exposing a Windows Precision Touchpad (PTP) HID Top-Level Collection (`UsagePage = 0x0D` Digitizers, `Usage = 0x05` Touch Pad).
- **Observed Reference Hardware (`docs/Memory.md`):** `VID=0x2808`, `PID=0x0101`, `X=[0..1481]`, `Y=[0..911]`, `Slots=1` (hybrid multi-packet), `Confidence=Yes`.

### 1.2 `.NET` Project & Compiler Contract (`src/EdgeGlide/EdgeGlide.csproj`)
Matches the existing `EdgeGlide.csproj` and `EdgeGlide.sln` exactly:
- **SDK:** `Microsoft.NET.Sdk` (verified on `.NET SDK 8.0.428`)
- **OutputType:** `WinExe` (`AssemblyName = EdgeGlide`, `RootNamespace = EdgeGlide`)
- **TargetFramework:** `net8.0-windows` (`<UseWPF>true</UseWPF>`)
- **Language & Safety Flags:** C# 12 (`.NET 8` default), `<Nullable>enable</Nullable>`, `<ImplicitUsings>enable</ImplicitUsings>`, `<Deterministic>true</Deterministic>`
- **Processor Architecture:** `<PlatformTarget>x64</PlatformTarget>` (solution configurations `Debug|Any CPU` and `Release|Any CPU`, guaranteeing 64-bit pointer/struct layout across `dotnet build` and `dotnet run`)

### 1.3 Pinned NuGet Package Contract
| Project | Package ID | Version | Phase Introduced | Purpose & Constraints |
| :--- | :--- | :--- | :--- | :--- |
| `src/EdgeGlide` | `NAudio` | `2.2.1` | Phase 3 | Core Audio (`MMDeviceEnumerator`, `AudioEndpointVolume`, `IMMNotificationClient`). **Must stay on `2.x`** (`NAudio 3.x` requires `.NET 9+`). |
| `src/EdgeGlide` | `System.Management` | `8.0.0` | Phase 3 | WMI `root\WMI` brightness queries/methods. |
| `tests/EdgeGlide.Tests` | `Microsoft.NET.Test.Sdk` | `17.11.x` | Phase 2 | Test host (test project only; never referenced by `src/EdgeGlide`). |
| `tests/EdgeGlide.Tests` | `xunit` / `xunit.runner.visualstudio` | `2.9.x` / `2.8.x` | Phase 2 | Pure unit tests for `EdgeGestureEngine` and `SettingsService`. |

### 1.4 Application Manifest (`src/EdgeGlide/app.manifest`)
- **Privilege Level:** `<requestedExecutionLevel level="asInvoker" uiAccess="false"/>` (runs strictly at Medium Integrity Level).
- **OS Compatibility:** `<supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}"/>` (Windows 10/11).
- **DPI Awareness:** `<dpiAwareness xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">PerMonitorV2</dpiAwareness>`.

---

## 2. Raw Input & HID Touchpad Protocol Specification

### 2.1 Window Host & `RegisterRawInputDevices` Contract
Implemented in `EdgeGlide.Native.NativeWindowHost` and `EdgeGlide.Core.RawTouchpadListener`:
- **Registration Target:**
  ```csharp
  RAWINPUTDEVICE {
      usUsagePage = 0x0D, // User32.HID_USAGE_PAGE_DIGITIZER
      usUsage     = 0x05, // User32.HID_USAGE_DIGITIZER_TOUCH_PAD
      dwFlags     = 0x00000100 | 0x00002000, // RIDEV_INPUTSINK | RIDEV_DEVNOTIFY
      hwndTarget  = _windowHost.Hwnd
  }
  ```
- **Window Architecture Note (`NativeWindowHost.cs` vs `HWND_MESSAGE`):** `NativeWindowHost` deliberately creates an unshown `0×0` top-level `WS_POPUP` window (`WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`, `hWndParent = IntPtr.Zero`) rather than a strict `HWND_MESSAGE` (`-3`) child window. Under Win32, `HWND_MESSAGE` windows do not receive system broadcast messages (`WM_POWERBROADCAST`, `WM_SETTINGCHANGE`), whereas an unshown `0×0` `WS_POPUP` window receives `WM_INPUT`, `WM_INPUT_DEVICE_CHANGE`, `WM_POWERBROADCAST`, and `WM_SETTINGCHANGE` in one message loop (`GetMessageW` on `EdgeGlide.InputPumpThread`).
- **Teardown Registration:** On `Dispose()`, unregister with `dwFlags = RIDEV_REMOVE` (`0x00000001`) and `hwndTarget = IntPtr.Zero`.

### 2.2 Win32 & `hid.dll` Parsing Contract (`Native/User32.cs`, `Native/Hid.cs`)
1. **Device Enumeration:** `GetRawInputDeviceList` filters `dwType == RIM_TYPEHID (2)`. For each handle:
   - `GetRawInputDeviceInfoW(hDevice, RIDI_DEVICEINFO, ref RID_DEVICE_INFO, ref size)` (`cbSize = 32` on x64) verifies `usUsagePage == 0x0D && usUsage == 0x05`.
   - `GetRawInputDeviceInfoW(hDevice, RIDI_DEVICENAME, char[], ref charCount)` retrieves device path (`pcbSize` is in **UTF-16 characters**, not bytes).
   - `GetRawInputDeviceInfoW(hDevice, RIDI_PREPARSEDDATA, IntPtr, ref byteSize)` loads preparsed HID descriptor into an unmanaged `Marshal.AllocHGlobal` buffer (freed on `Dispose()`).
2. **Capability Extraction (`hid.dll`, verified `hidpi.h` x64 byte layouts):**
   - `HidP_GetCaps` (`HIDP_CAPS`, 64 bytes)
   - `HidP_GetValueCaps` (`HIDP_VALUE_CAPS`, 72 bytes, `HasNull`/`IsRange` are 1-byte `BOOLEAN` fields)
   - `HidP_GetButtonCaps` (`HIDP_BUTTON_CAPS`, 72 bytes)
3. **Packet Decoding on `WM_INPUT` (`0x00FF`):**
   - Call `GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, sizeof(RAWINPUTHEADER))` (`24` bytes on x64) to size reusable `_rawInputBuffer`.
   - Iterate `packetIndex = 0 .. dwCount - 1` (`dwSizeHid` at header offset `24`, `dwCount` at offset `28`, `bRawData` at offset `32`).
   - Ignore packets returning `HIDP_STATUS_INCOMPATIBLE_REPORT_ID` (`0xC011000A`, e.g., mouse-fallback report IDs on composite touchpads).

### 2.3 Required HID Usages & Link Collections

| Usage Page | Usage ID | Name | Link Collection | Access API | Notes |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `0x0D` | `0x54` | Contact Count | Top-level (`0`) | `HidP_GetUsageValue` | Drives single-packet vs hybrid multi-packet reassembly. |
| `0x0D` | `0x56` | Scan Time | Top-level (`0`) | `HidP_GetUsageValue` | Optional hardware timestamp (`100 µs` units); `Stopwatch.GetTimestamp()` is primary monotonic clock. |
| `0x0D` | `0x51` | Contact ID | Contact (`> 0`) | `HidP_GetUsageValue` | Falls back to `slot.LinkCollection` if omitted. |
| `0x0D` | `0x42` | Tip Switch | Contact (`> 0`) | `HidP_GetUsages` | Contact is active only when `TipSwitch == true`. |
| `0x0D` | `0x47` | Confidence | Contact (`> 0`) | `HidP_GetUsages` | Optional; defaults `true` if device omits cap. `false` flags palm touch. |
| `0x01` | `0x30` | Generic X | Contact (`> 0`) | `HidP_GetUsageValue` | Requires `LogicalMax > LogicalMin`. |
| `0x01` | `0x31` | Generic Y | Contact (`> 0`) | `HidP_GetUsageValue` | Requires `LogicalMax > LogicalMin`. |

### 2.4 Coordinate Normalization & Hybrid Reassembly
- **Signed Logical Extraction:** If `LogicalMin < 0` and `BitSize < 32`, perform two's complement sign extension (`(int)(raw << (32 - BitSize)) >> (32 - BitSize)`). Do **not** use `HidP_GetScaledUsageValue`, which rescales to physical units instead of `LogicalMin..LogicalMax`.
- **Normalization (`TouchContact.X`, `TouchContact.Y` $\in [0.0, 1.0]$):**
  $$x_{norm} = \text{clamp}\!\left(\frac{x_{raw} - X_{min}}{X_{max} - X_{min}},\; 0.0,\; 1.0\right), \quad y_{norm} = \text{clamp}\!\left(\frac{y_{raw} - Y_{min}}{Y_{max} - Y_{min}},\; 0.0,\; 1.0\right)$$
  where $(0.0, 0.0)$ is top-left and $(1.0, 1.0)$ is bottom-right.
- **Hybrid Multi-Packet Reassembly (`RawTouchpadListener.EmitFrameWithHybridSupport`):**
  - If `reportedContactCount <= slotsPerPacket` (including `1 <= 1` lift packets where `TipSwitch == 0`): emit immediately with `ContactCount = parsedContacts.Count`.
  - If `reportedContactCount > slotsPerPacket` (e.g., `Slots=1` hardware reporting `2+` fingers across continuation reports where subsequent packets have `reportedContactCount == 0`): accumulate slots until `PendingSlotsSeen >= PendingExpectedSlots`, then emit one merged `TouchFrame`.

### 2.5 Device Arrival & Removal (`WM_INPUT_DEVICE_CHANGE`)
- On `WM_INPUT_DEVICE_CHANGE` (`0x00FE`, `wParam = GIDC_ARRIVAL (1)` or `GIDC_REMOVAL (2)`), `RawTouchpadListener.RefreshDevices()` rebuilds cached `TouchpadParserState`s, frees disposed `PreparsedDataPtr` handles, and invokes `DevicesChanged` only when the active device handle set changes.

---

## 3. Edge Gesture State Machine & Math Specification

Implemented in `EdgeGlide.Core.EdgeGestureEngine` (Phase 2), consuming `TouchFrame`s synchronously on `InputPumpThread`.

### 3.1 State Table (`Models/GestureState.cs`)
Canonical enum values: `Idle`, `PendingEdge`, `ActiveBrightness`, `ActiveVolume`, `Bypassed` *(note: `Bypassed` is the canonical identifier for the `Rejected` lockout state across `02-Requirements.md`, `03-Architecture.md`, and `05-Phases.md`)*.

| Current State | Trigger / Condition | Next State | Action & Cursor Freeze |
| :--- | :--- | :--- | :--- |
| **`Idle`** | `enabled == true`, `ContactCount == 1`, `TipSwitch == true`, `Confidence == true`, `x` in Left `[0, W]` or Right `[1-W, 1]` | **`PendingEdge`** | Record `anchorX = x`, `anchorY = y`, `lastY = y`, `activeContactId`, `startEdge`, `pendingStartTicks`. Set `_suppressMove = 1`. |
| **`Idle`** | `ContactCount >= 2`, OR single contact starts in Center `(W, 1-W)`, OR `Confidence == false` | **`Bypassed`** | Ensure `_suppressMove = 0`. Lock out until all fingers lift. |
| **`PendingEdge`** | `ContactCount == 0` (finger lifted before `DeadZoneY`) | **`Idle`** | Clear `_suppressMove = 0` (allows normal edge tap-to-click). |
| **`PendingEdge`** | `ContactCount != 1` OR `Confidence == false` OR `contact.ContactId != activeContactId` OR `elapsedMs > 300` | **`Bypassed`** | Clear `_suppressMove = 0`. |
| **`PendingEdge`** | Horizontal escape: `x` exits `[0, W + 0.03]` / `[1 - W - 0.03, 1]`, OR `(\|x - anchorX\| > 0.020 && \|x - anchorX\| > \|y - anchorY\|)` | **`Bypassed`** | Clear `_suppressMove = 0` (seamless edge-to-center pointer drag). |
| **`PendingEdge`** | `\|y - anchorY\| >= 0.025` AND `\|y - anchorY\| >= \|x - anchorX\| * 1.5` AND `x` inside entry hysteresis band | **`ActiveBrightness`** or **`ActiveVolume`** | Select target by `startEdge` + `SwapLeftRightEdges` (skip `ActiveBrightness` if `!BrightnessService.IsSupported`). Keep `_suppressMove = 1`. Set `lastY = y`; raise `GestureStarted`. |
| **`Active*`** | `ContactCount == 1`, `Confidence == true`, `contact.ContactId == activeContactId`, within active corridor `W + 0.15` | **`Active*`** | Compute `Δy_norm = lastY - y`, update `lastY = y`, emit `DeltaApplied(target, Δy_norm)`. |
| **`Active*`** | `ContactCount >= 2` OR `Confidence == false` OR `x` exceeds `W + 0.15` from starting edge OR watchdog trip | **`Bypassed`** | Clear `_suppressMove = 0`; raise `GestureEnded`. |
| **`Active*`** | `ContactCount == 0` | **`Idle`** | Clear `_suppressMove = 0`; raise `GestureEnded`. |
| **`Bypassed`** | `ContactCount == 0` | **`Idle`** | Remain `_suppressMove = 0` until every finger lifts (`ContactCount == 0`). |

### 3.2 Mathematical Constants & Delta Mapping

| Parameter | Symbol / Property | Default | Allowed Range / Formula |
| :--- | :--- | :--- | :--- |
| Edge Zone Width | `W` (`EdgeZoneWidthPercent / 100.0`) | `0.10` (`10%`) | `[0.05, 0.20]` (`5%–20%`) |
| Entry Hysteresis | `EntryHysteresis` | `0.03` (`3%`) | Left valid up to `W + 0.03`; Right down to `1.0 - W - 0.03` |
| Active Corridor Limit | `ActiveCorridorOverflow` | `0.15` (`15%`) | Left abort `x > W + 0.15`; Right abort `x < 1.0 - W - 0.15` |
| Vertical Activation Dead-Zone | `DeadZoneY` | `0.025` (`2.5%`) | Minimum `\|y - anchorY\|` to lock gesture |
| Horizontal Escape Dead-Zone | `DeadZoneX` | `0.020` (`2.0%`) | Horizontal dominance threshold in `PendingEdge` |
| Vertical Dominance Ratio | `VerticalDominanceRatio` | `1.5` | Requires `\|Δy_anchor\| >= 1.5 * \|Δx_anchor\|` |
| Pending Timeout | `PendingTimeoutMs` | `300 ms` | Max dwell in `PendingEdge` before transition to `Bypassed` |
| Base Scale Factor | `BaseFullScaleFactor` | `1.15` | Full vertical sweep maps `~100%` at `Sensitivity = 1.0` |
| User Sensitivity | `Sensitivity` | `1.0` | `[0.3, 2.5]` |

**Step Calculation & Clamping:**
$$\Delta s = (y_{prev} - y_{curr}) \times \text{Sensitivity} \times 1.15$$
- **Brightness (`[0.0, 100.0]`):** $B_{target} = \text{clamp}(B_{target} + \Delta s \times 100.0,\; 0.0,\; 100.0)$; OS write occurs only when `Math.Round(B_target)` changes.
- **Volume (`[0.0f, 1.0f]`):** $V_{target} = \text{clamp}(V_{target} + (float)\Delta s,\; 0.0f,\; 1.0f)$; fractional remainder stays in the floating-point accumulator across frames so slow slides never lose sub-percent motion.

---

## 4. Low-Level Mouse Hook (`WH_MOUSE_LL`) & Failsafe Specification

Implemented in `EdgeGlide.Core.MouseHookGuard` + `EdgeGlide.Native.User32` (Phase 2).

### 4.1 P/Invoke Signatures & 64-Bit Struct Layout (`Native/User32.cs`)
```csharp
public const int WH_MOUSE_LL = 14;
public const int WM_MOUSEMOVE = 0x0200;

public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

[StructLayout(LayoutKind.Sequential)] // 32 bytes on win-x64 (20 bytes + 4B pad + 8B nuint)
public struct MSLLHOOKSTRUCT
{
    public POINT pt;
    public uint mouseData;
    public uint flags;
    public uint time;
    public nuint dwExtraInfo;
}

[DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

[DllImport("user32.dll", SetLastError = true)]
[return: MarshalAs(UnmanagedType.Bool)]
public static extern bool UnhookWindowsHookEx(IntPtr hhk);

[DllImport("user32.dll")]
public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
```
- The `LowLevelMouseProc` delegate instance **must** be held in a class field on `MouseHookGuard` for the entire lifetime of the hook to prevent GC relocation/collection.

### 4.2 Callback Latency Budget & Suppression Contract
- **Hard Execution Budget:** `< 1.0 ms` (`< 0.1 ms` target) — strictly non-blocking: **zero heap allocations, zero locks, zero file I/O, zero logging, zero Dispatcher calls**.
- **Suppression Predicate:**
  ```csharp
  if (nCode >= 0 && wParam == (IntPtr)User32.WM_MOUSEMOVE && Volatile.Read(ref _suppressMove) == 1)
  {
      return (IntPtr)1;
  }
  return User32.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
  ```
- Mouse clicks (`WM_LBUTTONDOWN/UP`, `WM_RBUTTONDOWN/UP`, `WM_MBUTTONDOWN/UP`, `WM_XBUTTONDOWN/UP`) and scroll events (`WM_MOUSEWHEEL`, `WM_MOUSEHWHEEL`) are **never** suppressed.

### 4.3 Mandatory Cursor-Freeze Failsafes
1. **`PendingEdge` Dwell Limit (`300 ms`):** Prevents hovering/resting a finger inside an edge zone from locking pointer movement indefinitely before vertical confirmation.
2. **Watchdog Timer (`SetTimer` / `WM_TIMER` at `250 ms` on `InputPumpThread`):**
   - Tracks `LastHidFrameTicks` and `FreezeStartTicks` via `Interlocked`.
   - If `_suppressMove == 1` and `(now - LastHidFrameTicks) >= 4000 ms` (per `06-Rules.md` §3 — preserves stationary mid-drag pauses on event-driven PTPs while catching dropped lift packets or UIPI/UAC focus loss) OR continuous freeze duration exceeds `30000 ms`, immediately sets `_suppressMove = 0` and resets `EdgeGestureEngine` to `Bypassed`.
3. **Deterministic Exit & Power Unhook:** `ShutdownServices()` / `MouseHookGuard.Dispose()` unhooks `WH_MOUSE_LL` on `Application.Exit`, `AppDomain.ProcessExit`, `AppDomain.UnhandledException`, `DispatcherUnhandledException`, `PBT_APMSUSPEND`, `SystemEvents.SessionEnding`, and Tray **Pause / Exit**.

---

## 5. System Control API Contracts (Audio & Brightness)

### 5.1 Audio Control (`Services/AudioService.cs`, `NAudio 2.2.1`)
- **COM Interfaces:** `MMDeviceEnumerator` (`GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)`), `MMDevice.AudioEndpointVolume` (`MasterVolumeLevelScalar`, `Mute`).
- **Clamping & Mute Policy:**
  - Read `MasterVolumeLevelScalar` at `GestureStarted` to sync accumulator (`[0.0f, 1.0f]`).
  - Commit clamped scalar `[0.0f, 1.0f]` at `<= 60 Hz` (`16 ms` coalesced cadence).
  - If `Mute == true` and `settings.UnmuteOnVolumeUp == true` and upward slide produces `targetScalar > 0.0f`, set `Mute = false`.
- **Hot-Swap Endpoint Rebinding:** Implement `NAudio.CoreAudioApi.Interfaces.IMMNotificationClient`:
  - On `OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)` where `flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console)`, enqueue endpoint re-acquisition on the background audio worker under lock, disposing the previous `MMDevice` safely.
  - Handle missing/disabled endpoints (`COMException` `0x80070490` `Element Not Found`) by setting `IsAvailable = false` without throwing.

### 5.2 Display Brightness Control (`Services/BrightnessService.cs`, `System.Management 8.0.0`)
- **WMI Namespace & Classes:** `root\WMI`
  - Read current level: `WmiMonitorBrightness` (`CurrentBrightness`, `Levels[]`, `Active == true`).
  - Write target level: `WmiMonitorBrightnessMethods` → `InvokeMethod("WmiSetBrightness", [1u, targetByte])` (`Timeout = 1`, `Brightness ∈ [0, 100]`).
- **Coalescing & Caching:**
  - Cache the active WMI `ManagementObject` instance path (`RefreshDevice()` on startup, `WM_DISPLAYCHANGE`, `PBT_APMRESUMEAUTOMATIC`, or WMI failure).
  - Dispatch writes through a coalescing `1`-slot channel/timer capped at **`33 ms`** (`<= 30 Hz`), writing only when `(byte)Math.Clamp(Math.Round(_targetBrightness), 0, 100)` differs from the last committed byte.
- **Fallback Behavior:** If `ManagementObjectSearcher` yields `0` instances or throws `ManagementException` (`NotSupported` — desktop monitors, external HDMI/DP displays, or VMs), set `IsSupported = false`, log once, and disable `ActiveBrightness` transitions while keeping `ActiveVolume` active.

---

## 6. Threading Model, Concurrency & Performance Budgets

### 6.1 Three-Tier Thread Ownership

| Thread | Owner / Entry | Responsibilities | Blocking Allowed? |
| :--- | :--- | :--- | :--- |
| **1. `EdgeGlide.InputPumpThread`** (`AboveNormal`) | `NativeWindowHost` | Hidden `WS_POPUP` `GetMessageW` loop (`WM_INPUT`, `WM_INPUT_DEVICE_CHANGE`, `WM_POWERBROADCAST`, `WM_TIMER` watchdog), `RawTouchpadListener`, `EdgeGestureEngine`, `MouseHookGuard` (`WH_MOUSE_LL`). | **No (`< 1 ms` per message)** |
| **2. WPF UI Dispatcher Thread** (`STA`) | `App` (`Application.Current.Dispatcher`) | `HudOverlayWindow`, `SettingsWindow`, `TrayManager` (`Shell_NotifyIconW`), `ThemeService`. | **No heavy WMI/COM I/O** |
| **3. Dedicated Background Workers** | `BrightnessService`, `AudioService`, `AppLogger` | Coalesced WMI & Core Audio COM calls; async disk log appends (`BlockingCollection<string>`). | **Yes (isolated)** |

> **Why `InputPumpThread` is separated from the WPF Dispatcher:** Running `WH_MOUSE_LL` and `WM_INPUT` together on `InputPumpThread` guarantees WPF layout passes or `SettingsWindow` creation never delay `LowLevelMouseProc` past Windows' `LowLevelHooksTimeout` and eliminates cross-thread dispatch races between `WM_INPUT` freeze activation and `WM_MOUSEMOVE`.

### 6.2 Concurrency Primitives
- **Hook Freeze Flag:** `int _suppressMove` accessed strictly via `Volatile.Read` / `Volatile.Write` / `Interlocked`.
- **Latest-Value OS Dispatch (`BrightnessService`, `AudioService`):** `Channel.CreateBounded<ControlCommand>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true })` ensures slow WMI calls never backlog stale intermediate levels.
- **UI Coalescing:** `Interlocked.Exchange(ref _uiUpdateQueued, 1) == 0` guard before `Dispatcher.BeginInvoke(DispatcherPriority.Render, ...)` (already used in `Phase1DiagnosticWindow.xaml.cs`).

### 6.3 Hard Performance Budgets

| Metric | Target | Enforcement |
| :--- | :--- | :--- |
| `WH_MOUSE_LL` callback time | `< 1.0 ms` (`< 0.1 ms` typical) | Lock-free flag read only |
| Input-to-HUD latency | `< 16 ms` | Direct channel + `DispatcherPriority.Render` |
| Idle CPU | `< 1.0%` (`< 0.2%` target) | Blocking `GetMessageW` + dormant hidden HUD |
| Active slide CPU | `< 3.0%` | Throttled WMI (`<= 30 Hz`) & Audio (`<= 60 Hz`) |
| Idle Private Working Set RAM | `< 40 MB` | Lazy `SettingsWindow`, zero heavy UI libs |

---

## 7. HUD Overlay, Tray & Win32 Window Interop Specification

### 7.1 `HudOverlayWindow` Win32 Interop (`UI/HudOverlayWindow.xaml.cs`, `Native/Dwmapi.cs`)
- **WPF Window Properties:** `WindowStyle="None"`, `AllowsTransparency="True"`, `Background="Transparent"`, `ShowInTaskbar="False"`, `ShowActivated="False"`, `Focusable="False"`, `Topmost="True"`.
- **Win32 Extended Styles applied in `OnSourceInitialized` via `SetWindowLongPtrW(hwnd, GWL_EXSTYLE)`:**
  - `WS_EX_TRANSPARENT` (`0x00000020`) — mouse clicks pass through
  - `WS_EX_TOOLWINDOW` (`0x00000080`) — omitted from Alt+Tab and taskbar
  - `WS_EX_NOACTIVATE` (`0x08000000`) — never steals focus from fullscreen apps/games
  - `WS_EX_TOPMOST` (`0x00000008`) — reinforced above normal windows
- **Auto-Hide & Animation Contract:** `120 ms` fade-in (`0 → 1`), `1200 ms` `DispatcherTimer` reset on every `DeltaApplied`, `200 ms` fade-out (`1 → 0`) transitioning to `Visibility.Collapsed`.
- **DPI & Positioning:** Position computed from primary/cursor monitor `MONITORINFO.rcWork` converted to WPF DIPs via `PresentationSource.CompositionTarget.TransformFromDevice`.

### 7.2 System Tray (`UI/TrayManager.cs`, `Native/Shell32.cs`) & Theme Sync (`Services/ThemeService.cs`)
- **Tray Icon:** `Shell_NotifyIconW` (`NOTIFYICONDATAW`, `NIF_MESSAGE | NIF_ICON | NIF_TIP`) attached to a WPF `HwndSource`; registers `"TaskbarCreated"` (`RegisterWindowMessageW`) to automatically re-add the tray icon if `explorer.exe` restarts.
- **Theme Sync:** Subscribes to `WM_SETTINGCHANGE` (`lParam == "ImmersiveColorSet"`) and reads `HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize\AppsUseLightTheme`, updating WPF `ResourceDictionary` brushes and `DwmSetWindowAttribute` (`DWMWA_USE_IMMERSIVE_DARK_MODE = 20`, `DWMWA_WINDOW_CORNER_PREFERENCE = 33`, `DWMWA_SYSTEMBACKDROP_TYPE = 38` on Win11 `22621+`).

---

## 8. Configuration, Logging, Power Events & Security

### 8.1 Configuration Schema & Atomic Persistence (`%AppData%\EdgeGlide\settings.json`)
```json
{
  "version": 1,
  "enabled": true,
  "edgeZoneWidthPercent": 10.0,
  "sensitivity": 1.0,
  "swapLeftRightEdges": false,
  "hudPosition": "EdgeAligned",
  "runAtStartup": false,
  "unmuteOnVolumeUp": true
}
```
- **Validation & Clamping:** `edgeZoneWidthPercent` clamped `[5.0, 20.0]`; `sensitivity` clamped `[0.3, 2.5]`; `hudPosition` validated against `{EdgeAligned, BottomCenter, TopCenter}` (fallback `"EdgeAligned"`).
- **Atomic Write:** Serialize to `settings.json.tmp` (`FileStream` with `WriteThrough`), flush, then `File.Move(tmpPath, settingsPath, overwrite: true)`. On `JsonException` during load, copy corrupt file to `settings.json.corrupt.bak` and regenerate defaults.

### 8.2 Startup Registry Contract (`Services/StartupService.cs`)
- **Key:** `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`
- **Value Name:** `"EdgeGlide"`
- **Value Data:** `"\"<Environment.ProcessPath>\" --minimized"` (removed cleanly when `runAtStartup == false`).

### 8.3 Power Management Recovery (`WM_POWERBROADCAST = 0x0218`)
- `PBT_APMSUSPEND` (`0x0004`): Immediately clear `_suppressMove = 0` and reset `EdgeGestureEngine` to `Idle`.
- `PBT_APMRESUMEAUTOMATIC` (`0x0012`) / `PBT_APMRESUMESUSPEND` (`0x0007`): Re-run `RawTouchpadListener.Initialize()` (re-enumerating devices and re-invoking `RegisterRawInputDevices`), refresh `BrightnessService` WMI handle, and verify `AudioService` endpoint binding.

### 8.4 Rolling Local Log Specification (`Services/AppLogger.cs`)
- **Path:** `%LocalAppData%\EdgeGlide\logs\edgeglide.log`
- **Format:** `yyyy-MM-ddTHH:mm:ss.fffK | LEVEL | Component | Message`
- **Rotation & Retention:** Max `2 MB` (`2 * 1024 * 1024` bytes) before moving to single backup `edgeglide.prev.log` (`<= 4 MB` total disk footprint). Non-blocking bounded `BlockingCollection<string>` (`4096` capacity) with background writer thread.

### 8.5 Security, Privilege & UIPI Boundary
- Runs strictly at **Medium Integrity Level** (`asInvoker`); zero elevation prompts, zero network sockets/telemetry, zero keyboard hooks (`WH_KEYBOARD_LL`).
- **UIPI Limitation:** When a High-IL (Administrator) window or UAC secure desktop takes foreground focus, Windows UIPI blocks Medium-IL `WM_INPUT` (`RIDEV_INPUTSINK`) and `WH_MOUSE_LL` callbacks. The `4000 ms` watchdog (plus suspend/focus reset) guarantees cursor suppression clears if UIPI transitions mid-slide, and edge gestures resume automatically upon returning to standard-user windows.

---

## 9. Build, Packaging & Technical Verification Matrix

### 9.1 `dotnet publish` Profiles
1. **Primary Standalone Single-File (`win-x64` Self-Contained):**
   ```powershell
   dotnet publish src/EdgeGlide/EdgeGlide.csproj -c Release -r win-x64 --self-contained true `
     -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded
   ```
2. **Optional Compact Framework-Dependent (`win-x64`, requires .NET 8 Desktop Runtime):**
   ```powershell
   dotnet publish src/EdgeGlide/EdgeGlide.csproj -c Release -r win-x64 --self-contained false `
     -p:PublishSingleFile=true -p:DebugType=embedded
   ```
- **Constraint:** `<PublishTrimmed>` must remain **`false`** (`net8.0-windows` WPF + WMI COM interop is incompatible with IL trimming).

### 9.2 Phase-Mapped Technical Verification Matrix

| Test ID | Phase | Test Case | Pass Criteria |
| :--- | :--- | :--- | :--- |
| **VT-01** | Phase 1 | PTP Discovery & HID Bounds | Log confirms `0x0D/0x05`, valid `XMin..XMax`, `YMin..YMax`, normalized `(0,0)` to `(1,1)`, accurate 1/2/3 finger `ContactCount`, and background `WM_INPUT` when unfocused. |
| **VT-02** | Phase 2 | FSM Unit & Edge Isolation | `dotnet test` passes 100%: center touches, multi-finger (`>= 2`), palm (`Confidence=0`), and horizontal edge-to-center drags transition to `Bypassed` with `_suppressMove == 0`. |
| **VT-03** | Phase 2 | `WH_MOUSE_LL` Failsafe | Simulated unhandled exception, pause toggle, and stationary hold past watchdog (`4000 ms`) release cursor cleanly; measured callback `< 1 ms`. |
| **VT-04** | Phase 3 | Audio Hot-Swap & Mute | Right-edge slide tracks `0%–100%`; upward slide unmutes when `UnmuteOnVolumeUp=true`; plugging/unplugging headphones switches active endpoint immediately. |
| **VT-05** | Phase 3 | WMI Brightness & Fallback | Left-edge slide matches Windows Quick Settings smoothly (`<= 30 Hz`); disabling/external-only display sets `IsSupported=false` without crash. |
| **VT-06** | Phase 4 | HUD Focus & Click-Through | Fullscreen video keeps focus; clicks over HUD pass through; HUD auto-hides after `1200 ms`; Dark/Light system toggle updates theme live. |
| **VT-07** | Phase 5 | Config Persistence & Startup | Edits persist atomically in `settings.json`; corrupt JSON backs up to `.corrupt.bak` and restores defaults; Startup adds/removes `HKCU\...\Run`; second launch focuses Settings. |
| **VT-08** | Phase 6 | Sleep/Wake, UAC & Stress | Edge slides recover immediately after sleep/resume; opening Task Manager (`Ctrl+Shift+Esc`) never leaves cursor frozen; rapid edge-swipe stress test keeps idle CPU `< 1%`, active CPU `< 3%`, RAM `< 40 MB`, and standalone `EdgeGlide.exe` runs from an isolated directory. |
