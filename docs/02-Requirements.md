# EdgeGlide — Software Requirements Specification (SRS)

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide (Windows Precision Touchpad Edge Controller) |
| **Document Version** | 1.0 |
| **Scope** | Functional, Gesture, Data, Error Handling, Security, and Performance Requirements |

---

## 1. Functional Requirements

### 1.1 Touchpad Raw Input Capture
- **FR-01 (Device Discovery):** On startup and on device change (`WM_INPUT_DEVICE_CHANGE`), EdgeGlide shall enumerate Raw Input devices via `GetRawInputDeviceList` / `GetRawInputDeviceInfo` and identify HID devices matching `usUsagePage = 0x0D` (Digitizers) and `usUsage = 0x05` (Touch Pad).
- **FR-02 (Global Registration):** EdgeGlide shall register for Raw Input (`RegisterRawInputDevices`) with `RIDEV_INPUTSINK | RIDEV_DEVNOTIFY` targeting a dedicated hidden Win32 window so HID reports arrive regardless of which standard application holds foreground focus.
- **FR-03 (HID Descriptor Parsing):** Using `hid.dll` (`HidP_GetCaps`, `HidP_GetValueCaps`, `HidP_GetButtonCaps`), EdgeGlide shall extract logical min/max bounds per device for:
  - Contact `X` (`UsagePage = 0x01`, `Usage = 0x30`)
  - Contact `Y` (`UsagePage = 0x01`, `Usage = 0x31`)
  - `Contact Count` (`UsagePage = 0x0D`, `Usage = 0x54`)
  - `Contact ID` (`UsagePage = 0x0D`, `Usage = 0x51`)
  - `Tip Switch` (`UsagePage = 0x0D`, `Usage = 0x42`)
  - `Confidence` (`UsagePage = 0x0D`, `Usage = 0x47`, optional if device exposes it)
- **FR-04 (Coordinate Normalization):** Raw integer `X` and `Y` values shall be normalized to `[0.0, 1.0]` using `(raw - LogicalMin) / (double)(LogicalMax - LogicalMin)` clamped to `[0.0, 1.0]`, where `X = 0.0` is the left edge and `Y = 0.0` is the top edge.

### 1.2 Edge-Zone Detection & Gesture State Machine
- **FR-05 (Edge Zone Boundaries):** Let `W` be the configured `EdgeZoneWidthPercent / 100.0` (`0.05 <= W <= 0.20`).
  - Left zone: `0.0 <= X <= W`
  - Right zone: `(1.0 - W) <= X <= 1.0`
  - Center zone: `W < X < (1.0 - W)`
- **FR-06 (State Machine Transitions):** The `EdgeGestureEngine` shall operate deterministically across five states: `Idle`, `PendingEdge`, `ActiveBrightness`, `ActiveVolume`, and `Bypassed`.
  - `Idle → PendingEdge`: Exactly 1 confident active contact (`TipSwitch == 1`, `Confidence == 1` if supported, `ContactCount == 1`) enters with initial `startX` inside the Left or Right edge zone. Record `anchorX`, `anchorY`, `lastY`, and `activeContactId`.
  - `Idle → Bypassed`: Any contact enters in the Center zone, `ContactCount >= 2`, or a palm (`Confidence == 0`) is reported.
  - `PendingEdge → ActiveBrightness / ActiveVolume`: Total vertical displacement `|Y - anchorY| >= DeadZoneY` (default `0.025`, i.e. `2.5%` of pad height) AND vertical travel dominates horizontal drift (`|Y - anchorY| >= |X - anchorX| * 1.5`) AND `X` remains within `EdgeWidth + EntryHysteresis` (`W + 0.03`). Assignment to Brightness vs. Volume respects `SwapLeftRightEdges`.
  - `PendingEdge → Bypassed`: `ContactCount != 1`, `Confidence == 0`, `ContactId` changes unexpectedly, horizontal drift escapes edge (`|X - anchorX| > DeadZoneX` with `|X - anchorX| > |Y - anchorY|`, or `X` exits `W + 0.03`), or pending dwell exceeds `PendingTimeoutMs` (`300 ms`) without crossing `DeadZoneY`.
  - `PendingEdge → Idle`: Finger lifts (`ContactCount == 0`) before activation (supports normal edge taps/clicks).
  - `Active* → Bypassed`: Second finger touches down (`ContactCount >= 2`), palm detected (`Confidence == 0`), or finger crosses far outside the active edge corridor (`> W + 0.15` from the starting edge).
  - `Active* → Idle`: Finger lifts (`ContactCount == 0`).
  - `Bypassed → Idle`: Only when `ContactCount == 0` (all fingers lifted off the surface).
- **FR-07 (Relative Vertical Delta Mapping):** While in `ActiveBrightness` or `ActiveVolume`, each frame computes `ΔY = lastY - currentY` (positive when sliding upward, negative when sliding downward).
  - Normalized change = `ΔY * Sensitivity * BaseFullScaleFactor` (default `BaseFullScaleFactor = 1.15`, meaning a full top-to-bottom edge stroke at `1.0x` sensitivity traverses ~100% of range).
  - Using relative `ΔY` ensures sliding starts smoothly from the current OS brightness/volume without sudden jumps on initial touch.

### 1.3 Cursor Freeze (`WH_MOUSE_LL`)
- **FR-08 (Conditional Pointer Suppression):** `MouseHookGuard` shall install a global low-level mouse hook (`WH_MOUSE_LL`). It shall suppress **only** `WM_MOUSEMOVE` (`0x0200`) messages when the gesture engine is in `PendingEdge`, `ActiveBrightness`, or `ActiveVolume`.
- **FR-09 (Click & Normal Input Passthrough):** Mouse button events (`WM_LBUTTONDOWN/UP`, `WM_RBUTTONDOWN/UP`, `WM_MBUTTONDOWN/UP`, `WM_XBUTTONDOWN/UP`) and wheel events (`WM_MOUSEWHEEL`, `WM_MOUSEHWHEEL`) shall **never** be suppressed.
- **FR-10 (Immediate Release):** On any transition out of `PendingEdge`/`Active*` to `Idle` or `Bypassed`, or when EdgeGlide is paused, `MouseHookGuard` shall immediately clear the suppression flag (`< 1 ms`).

### 1.4 System Control Mapping & Clamping
- **FR-11 (Brightness Clamping & Sync):** On transition into `ActiveBrightness`, `BrightnessService` refreshes the current display brightness from WMI (`0–100`), maintains a floating-point accumulator clamped strictly to `[0.0, 100.0]`, and writes integer levels `[0, 100]` via `WmiMonitorBrightnessMethods.WmiSetBrightness` throttled to at most `30 Hz` (`~33 ms` interval) and only when the integer percentage changes.
- **FR-12 (Volume Clamping & Unmute Rule):** On transition into `ActiveVolume`, `AudioService` reads `AudioEndpointVolume.MasterVolumeLevelScalar` (`0.0f–1.0f`), accumulates deltas clamped strictly to `[0.0, 1.0]`, writes back throttled to at most `60 Hz` (`~16 ms`), and automatically sets `Mute = false` if the system is muted and the user slides upward (`ΔY > 0` resulting in level `> 0`).

### 1.5 Tray, HUD, and Settings Controls
- **FR-13 (Floating HUD):** Entering or updating `ActiveBrightness` / `ActiveVolume` shows `HudOverlayWindow` positioned at the user's configured screen anchor, displays the appropriate glyph (Brightness / Volume / Muted), progress bar, and integer percentage (`0%–100%`), and starts/resets a `1200 ms` fade-out timer.
- **FR-14 (Tray Controls):** `TrayManager` exposes: **Active / Paused** toggle (double-click or menu click), **Settings...**, **Touchpad Diagnostics...**, and **Exit**. Pausing immediately clears cursor suppression and disables gesture activation.
- **FR-15 (Settings Controls):** `SettingsWindow` provides live controls for Enable/Pause, Edge Zone Width (`5%–20%`, step `1%`), Sensitivity (`0.3x–2.5x`), Swap Left/Right Edges, HUD Position (`EdgeAligned`, `BottomCenter`, `TopCenter`), Run at Startup, and a Live Touchpad Diagnostic panel displaying real-time normalized `(X, Y)`, `ContactCount`, active edge zone, and Precision Touchpad detection status.

---

## 2. Business & Gesture Rules

| Rule ID | Rule | Rationale |
| :--- | :--- | :--- |
| **GR-01** | Gesture **must start** inside the left or right edge zone (`Idle → PendingEdge`). | Prevents center-pad vertical drags from accidentally changing volume/brightness. |
| **GR-02** | Any multi-finger contact (`ContactCount >= 2`) immediately forces `Bypassed` until all fingers lift (`ContactCount == 0`). | Guarantees zero interference with 2-finger scrolling, pinch zoom, or 3/4-finger Windows gestures. |
| **GR-03** | Horizontal inward swipes starting in the edge zone are rejected in `PendingEdge` before crossing `DeadZoneY`. | Allows users to initiate normal pointer movement from the edges of the touchpad. |
| **GR-04** | Contacts flagged with HID `Confidence == 0` (when supported by device) are treated as palm touches and transition to `Bypassed`. | Prevents palm brushing while typing from firing edge controls or freezing the cursor. |
| **GR-05** | Touching down again after reaching the top/bottom of the touchpad continues adjustment from the current value (relative `ΔY`). | Short laptop touchpads can traverse the full `0%–100%` range even at lower sensitivity. |
| **GR-06** | Pause state completely disengages gesture processing and pointer suppression. | Gives users an instant one-click kill switch during fullscreen gaming or drawing. |

---

## 3. Data Requirements & `settings.json` Schema

Configuration is stored locally in `%AppData%\EdgeGlide\settings.json` using UTF-8 JSON (`System.Text.Json`, indented, camelCase). No cloud storage, registry settings blob, or database is used.

### JSON Schema & Validation Bounds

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

| Field | Type | Default | Valid Range / Enum | Behavior if Invalid / Missing |
| :--- | :--- | :--- | :--- | :--- |
| `version` | `int` | `1` | `1` | Upgrade or reset to defaults if unsupported future version |
| `enabled` | `bool` | `true` | `true \| false` | Fallback to `true` |
| `edgeZoneWidthPercent` | `double` | `10.0` | `5.0` to `20.0` | Clamp to `[5.0, 20.0]` |
| `sensitivity` | `double` | `1.0` | `0.3` to `2.5` | Clamp to `[0.3, 2.5]` |
| `swapLeftRightEdges` | `bool` | `false` | `true \| false` | Fallback to `false` |
| `hudPosition` | `string` | `"EdgeAligned"` | `"EdgeAligned"`, `"BottomCenter"`, `"TopCenter"` | Fallback to `"EdgeAligned"` |
| `runAtStartup` | `bool` | `false` | `true \| false` | Reconcile with `HKCU\...\Run` entry |
| `unmuteOnVolumeUp` | `bool` | `true` | `true \| false` | Fallback to `true` |

### Persistence Rules
- **Atomic Saves:** Write to `settings.json.tmp` first, flush to disk, then replace `settings.json` atomically (`File.Move(..., overwrite: true)`).
- **Corrupt Config Recovery:** If `settings.json` fails JSON deserialization, copy the corrupt file to `settings.json.corrupt.bak`, log a warning, and regenerate default `settings.json`.

---

## 4. Error Handling & Edge Cases

| Edge Case / Failure Mode | Required System Behavior |
| :--- | :--- |
| **EC-01: Non-Precision Touchpad / No PTP Detected** | App launches without throwing exceptions; Tray & Settings display `"No Windows Precision Touchpad detected"` warning; gesture engine remains dormant (`MouseHookGuard` stays inactive/unfrozen); Live Diagnostics lists enumerated HID digitizer devices for troubleshooting. |
| **EC-02: UAC Prompts & Elevated (Admin) Window Focus** | Because EdgeGlide runs at standard Medium Integrity Level (no admin rights), Windows UIPI blocks `WM_INPUT` (`RIDEV_INPUTSINK`) and `WH_MOUSE_LL` over High-IL windows or secure UAC desktops. EdgeGlide must ensure any active cursor freeze clears immediately (via stale-frame watchdog / foreground check) when focus moves to an elevated window and resumes automatically once focus returns to a normal window. |
| **EC-03: Sleep / Hibernate / Resume (`WM_POWERBROADCAST`)** | On `PBT_APMSUSPEND`, immediately unfreeze cursor and reset FSM to `Idle`. On `PBT_APMRESUMEAUTOMATIC` / `PBT_APMRESUMESUSPEND`, re-verify and re-register `RegisterRawInputDevices` (`0x0D / 0x05`) and refresh WMI brightness & NAudio device references. |
| **EC-04: Audio Device Switching (Speakers ↔ Headphones / Bluetooth)** | Implement `IMMNotificationClient.OnDefaultDeviceChanged` in `AudioService`. When the default `DataFlow.Render` (`Role.Multimedia`) endpoint changes, release the prior `MMDevice` reference and re-acquire the new default endpoint safely without crashing mid-gesture. If no audio output device exists, fail gracefully and display `--%` or unavailable status in Diagnostics. |
| **EC-05: WMI Brightness Unavailable (Desktop / External Monitors)** | Catch `ManagementException` (`NotSupported` / empty `WmiMonitorBrightnessMethods` result set). Mark `BrightnessService.IsSupported = false`, surface an informational note in Settings/Diagnostics (`"Internal display brightness control unavailable on current display"`), and continue supporting Volume gestures cleanly. |
| **EC-06: Touchpad Disconnect / Driver Restart** | Listen for `WM_INPUT_DEVICE_CHANGE` (`GIDC_ARRIVAL` / `GIDC_REMOVAL`). On removal of active PTP device, immediately transition FSM to `Idle`, clear cursor freeze, and re-scan devices on arrival. |
| **EC-07: Single-Instance Enforcement** | Use a named Windows `Mutex` (`Local\EdgeGlide_SingleInstance_Mutex`). Launching a second instance signals the existing instance (via named event/message) to open its Settings window and exits cleanly without installing duplicate hooks. |

---

## 5. Security & Privilege Boundaries

- **Least Privilege (Medium IL):** EdgeGlide **must not** require Administrator privileges (`requestedExecutionLevel level="asInvoker"` in `app.manifest`).
- **Startup Registration:** "Start with Windows" uses strictly `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (never `HKLM`).
- **Zero Network & Zero Telemetry:** EdgeGlide opens zero outbound/inbound sockets, collects zero usage analytics, and performs zero keylogging (never installs `WH_KEYBOARD_LL`, never inspects HID keyboard Usage Pages `0x01 / 0x06`).
- **Crash-Safe Cursor Guarantee:**
  1. `MouseHookGuard` uses a lock-free `Volatile` / `Interlocked` suppression flag evaluated in `< 1 ms`.
  2. A dedicated watchdog enforces a maximum continuous freeze timeout (`4000 ms` without HID input updates and `30000 ms` hard single-gesture ceiling), auto-releasing to `Bypassed`.
  3. `AppDomain.CurrentDomain.ProcessExit`, `Application.Exit`, `DispatcherUnhandledException`, and `AppDomain.CurrentDomain.UnhandledException` handlers unconditionally invoke `UnhookWindowsHookEx` so a crash or termination never leaves the cursor frozen.

---

## 6. Performance Targets

| Requirement ID | Metric | Target | Enforcement Mechanism |
| :--- | :--- | :--- | :--- |
| **PF-01** | `WH_MOUSE_LL` callback duration | `< 1.0 ms` (target `< 0.1 ms`) | Dedicated Win32 message thread; zero allocations, zero locks, zero I/O inside `LowLevelMouseProc`. |
| **PF-02** | Input-to-HUD response time | `< 16 ms` | Direct state update from raw HID handler + coalesced `Dispatcher.BeginInvoke` at `Render` priority. |
| **PF-03** | Idle CPU usage | `< 1.0%` | Blocking Win32 `GetMessage` / WPF event loop; zero polling loops when no touch occurs. |
| **PF-04** | Memory footprint (idle) | `< 40 MB` working set | Minimal WPF visual tree; HUD window created lazily or hidden without timers running; zero heavy third-party UI libraries. |
| **PF-05** | OS API call rate during active slide | Brightness `<= 30 Hz`, Volume `<= 60 Hz` | Time-gated coalescing worker discards intermediate duplicate levels while preserving final target value. |
