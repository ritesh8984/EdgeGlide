# EdgeGlide

**Control Windows laptop brightness and system volume by sliding one finger vertically along the left and right edges of your Precision Touchpad.**

EdgeGlide is a lightweight, 100% offline C# / `.NET 8` WPF system tray utility for Windows 10 and Windows 11. It reads Windows Precision Touchpad HID packets directly via Raw Input (`WM_INPUT`), freezes cursor drift strictly while an edge slide is active (`WH_MOUSE_LL`), and displays a native Windows 11 click-through HUD pill without interrupting fullscreen apps or normal trackpad gestures.

---

## Key Features

- **Left-Edge Display Brightness (`0%–100%`):** Slide vertically along the left edge of your trackpad to dim or brighten the internal laptop display via WMI (`WmiMonitorBrightnessMethods`).
- **Right-Edge Master Volume (`0%–100%`):** Slide vertically along the right edge to adjust Windows master endpoint volume via Core Audio (`NAudio` WASAPI), with automatic audio output switching (`IMMNotificationClient`) and optional auto-unmute on upward slide.
- **Zero-Lag Active Cursor Freeze (`WH_MOUSE_LL`):** Keeps the pointer anchored while sliding along an edge and releases instantly on finger lift—while preserving normal pointing, tapping, edge-to-center drags, palm rejection (`Confidence`), and 2/3/4-finger gestures.
- **Floating Windows 11 HUD Overlay:** Click-through, non-focus-stealing pill (`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW`) aligned to the active monitor work area with PerMonitorV2 DPI scaling, automatic Light/Dark + accent sync, and `1.2 s` auto-hide.
- **Native System Tray & Single-Page Settings UI:** Quiet background operation with **Pause / Resume**, **Settings...**, **Open Full Diagnostics...**, and **Exit**. Customize **Edge Zone Width** (`5%–20%`), **Slide Sensitivity** (`0.3x–2.5x`), **Swap Left & Right Edges**, **HUD Position** (`EdgeAligned`, `BottomCenter`, `TopCenter`), and **Start with Windows** (`HKCU\...\Run`).
- **Sleep, Hibernate & Topology Hardening:** Automatically clears any cursor freeze and recovers Raw Input, audio, and brightness bindings across sleep/hibernate (`WM_POWERBROADCAST`), lock/unlock (`SessionSwitch`), display changes (`WM_DISPLAYCHANGE`), touchpad hot-plugs (`WM_INPUT_DEVICE_CHANGE`), and elevated/UAC focus changes.

---

## System Requirements

- **OS:** Windows 10 version 1903+ (`Build 18362+`) or Windows 11 (`x64`)
- **Touchpad:** A **Windows Precision Touchpad** (exposing HID Usage Page `0x0D`, Usage `0x05`)
- **Privilege:** Standard user account (`asInvoker` — no Administrator rights required)

### How to Check for a Precision Touchpad
- **Windows 11:** Open **Settings → Bluetooth & devices → Touchpad** and verify *"Your PC has a precision touchpad"* appears at the top.
- **Windows 10:** Open **Settings → Devices → Touchpad** and verify the Precision Touchpad notice is shown.

---

## Option A — Quick Install (End Users)

1. Download the standalone **`EdgeGlide.exe`** from the [Releases](https://github.com/ritesh8984/EdgeGlide/releases) page (self-contained; no separate `.NET` runtime required).
2. Move `EdgeGlide.exe` into a permanent folder such as `%LocalAppData%\EdgeGlide\`.
3. Double-click `EdgeGlide.exe` — it starts quietly in the Windows system tray.
4. Click or double-click the EdgeGlide tray icon (or right-click → **Settings...**) to configure zones, sensitivity, or enable **Start with Windows**.

> **Windows SmartScreen Note:** Because release binaries are currently unsigned, Windows Defender SmartScreen may show *"Windows protected your PC"* on first launch. Click **More info → Run anyway**, or compile directly from source below using Option B.

---

## Option B — Developer Setup (Build & Run From Source)

### Prerequisites
- Windows 10 (1903+) or Windows 11 (`x64`)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`net8.0-windows` Desktop workload)

### Build, Test & Run Commands

```powershell
# 1. Clone the repository
git clone https://github.com/ritesh8984/EdgeGlide.git
cd EdgeGlide

# 2. Restore NuGet dependencies and run the full unit test suite (Release)
dotnet restore EdgeGlide.sln
dotnet test EdgeGlide.sln -c Release

# 3. Run EdgeGlide from source (starts in System Tray; run again or use tray icon for Settings)
dotnet run --project src/EdgeGlide/EdgeGlide.csproj

# 4. Publish standalone self-contained single-file binary to dist\EdgeGlide.exe
dotnet publish src/EdgeGlide/EdgeGlide.csproj -c Release -r win-x64 -o dist
```

You can also publish using the included Visual Studio / MSBuild publish profile:

```powershell
dotnet publish src/EdgeGlide/EdgeGlide.csproj -p:PublishProfile=win-x64-singlefile
```

> **Note:** `<PublishTrimmed>` intentionally remains `false` in [EdgeGlide.csproj](src/EdgeGlide/EdgeGlide.csproj) because `.NET 8` WPF XAML and `System.Management` WMI COM interop do not support IL trimming.

---

## Architecture Snapshot

```text
Precision Touchpad (HID 0x0D/0x05)
   │  WM_INPUT (RIDEV_INPUTSINK) on dedicated EdgeGlide.InputPumpThread
   ▼
RawTouchpadListener ──▶ EdgeGestureEngine (5-State FSM)
                           ├── PendingEdge / Active* ─▶ MouseHookGuard (WH_MOUSE_LL freeze + failsafes)
                           ├── ActiveBrightness      ─▶ BrightnessService (root\WMI, <= 30 Hz)
                           └── ActiveVolume          ─▶ AudioService (NAudio WASAPI, <= 60 Hz)
                                                            │
                                                            ▼
                                                     HudOverlayWindow (WPF Dispatcher, 1.2 s auto-fade)
```

- **UI-Isolated Input Thread (`EdgeGlide.InputPumpThread`):** [NativeWindowHost](src/EdgeGlide/Native/NativeWindowHost.cs) hosts an unshown `0×0` `WS_POPUP` window on an `AboveNormal` thread so Raw Input packets, `WM_POWERBROADCAST`, and the `WH_MOUSE_LL` hook callback never contend with WPF layout/rendering or WMI/COM calls.
- **Deterministic 5-State Gesture FSM:** [EdgeGestureEngine](src/EdgeGlide/Core/EdgeGestureEngine.cs) evaluates `Idle → PendingEdge → ActiveBrightness | ActiveVolume | Bypassed` with entry hysteresis, vertical dominance (`>= 1.5x` over horizontal drift), `300 ms` edge dwell timeout, multi-finger/palm rejection, and per-gesture OS baseline synchronization.
- **Multi-Layer Cursor-Freeze Failsafes:** [MouseHookGuard](src/EdgeGlide/Native/MouseHookGuard.cs) uses lock-free `Volatile`/`Interlocked` reads inside `LowLevelMouseProc` paired with a `100 ms` watchdog timer (`4000 ms` stale-HID timeout, `30000 ms` max freeze ceiling, immediate foreground-switch/UAC release, emergency `Esc` release, suspend/lock resets, and deterministic exit unhooks).

For full specifications and module details, see:
- [System Architecture](docs/03-Architecture.md)
- [Technical Requirements Document (TRD)](docs/TRD.md)
- [Product Requirements Document (PRD)](docs/01-PRD.md)
- [Development Memory](docs/Memory.md)

---

## Privacy & Troubleshooting

### 100% Local & Offline
EdgeGlide performs **zero network requests**, includes **zero telemetry or update daemons**, installs **zero keyboard hooks**, and executes strictly at standard user privilege (`asInvoker`).
- Settings: `%AppData%\EdgeGlide\settings.json` (atomic temp-file write + `.corrupt.bak` recovery)
- Rotating local log (`<= 2 MB` + 1 backup): `%LocalAppData%\EdgeGlide\logs\edgeglide.log`

### Common Troubleshooting
- **No Precision Touchpad detected:** Older legacy Synaptics/ELAN/Alps PS/2 drivers do not expose HID Precision Touchpad reports (`0x0D / 0x05`). Open tray → **Open Full Diagnostics...** to verify whether your trackpad reports coordinates.
- **Volume works, but Brightness does nothing:** Windows `WmiMonitorBrightnessMethods` controls internal laptop displays (`eDP`/`LVDS`) only. External monitors over HDMI/DisplayPort/USB-C do not expose WMI brightness; EdgeGlide surfaces a non-blocking warning in Settings while keeping volume slides active.
- **Edge slide pauses over Task Manager or UAC prompts:** Windows UIPI isolates elevated (`High IL`) windows from standard-user (`Medium IL`) hooks and Raw Input. EdgeGlide detects the foreground transition and releases cursor suppression immediately so your pointer never sticks, and resumes automatically once focus returns to normal apps.
- **Manual emergency release:** Pressing `Esc` during a slide immediately aborts into `Bypassed` and releases cursor movement.

---

## License

Released under the [MIT License](LICENSE).
