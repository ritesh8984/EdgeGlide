# EdgeGlide — Product Requirements Document (PRD)

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide (Windows Precision Touchpad Edge Controller) |
| **Document Version** | 1.0 |
| **Target Platform** | Windows 10 (1903+) & Windows 11 (x64) |
| **Status** | Planning — Pre-Implementation |

---

## 1. Problem Statement

Windows 10 and 11 laptops lack fast, eyes-free, single-finger continuous control over two of the most frequently adjusted hardware settings: **display brightness** and **master system volume**.

Today, users must either:
1. Break typing/mousing posture to locate small `Fn` + function keys (which vary across OEM keyboards and frequently require `Fn`-lock toggling).
2. Move the cursor away from active work to click the system tray Quick Settings flyout and drag tiny sliders.

Unlike custom touchpad gestures in Windows Settings (which are restricted to 3- and 4-finger discrete taps/swipes), Windows offers no native way to turn the physical left and right edges of a Precision Touchpad into smooth analog sliders.

---

## 2. Target Users

- **Primary Persona:** Windows 10/11 laptop users equipped with a Microsoft **Precision Touchpad (PTP)** who frequently switch lighting environments (daylight/night, indoors/outdoors) or adjust media/call audio while browsing, coding, studying, or watching fullscreen video.
- **Secondary Persona:** Power users seeking a zero-bloat, offline, native system-tray utility that feels built into Windows 11 without replacing their OEM touchpad driver or consuming noticeable battery/RAM.

---

## 3. Product Goals & MVP Scope

### Goals
1. **Zero-Friction Continuous Control:** Adjust brightness and volume smoothly with a single vertical thumb/index slide along the touchpad edges without lifting hands from the trackpad.
2. **No Accidental Interference:** Normal pointing, tapping, edge-to-center drags, and 2/3/4-finger Precision Touchpad gestures must work identically to stock Windows behavior.
3. **Native Windows Feel:** Subtle, click-through floating HUD feedback and a minimal Windows 11 Settings card stored in the system tray.
4. **Featherweight Footprint:** Standalone offline utility requiring zero admin rights, zero telemetry, and negligible idle CPU/battery impact.

### MVP Scope (Strictly Focused)
EdgeGlide v1 ships **only** the core edge-slide experience:
- Left-edge vertical slide → internal display brightness (`0%–100%`).
- Right-edge vertical slide → master system volume (`0%–100%`, with optional edge swap).
- Active-gesture cursor freeze (`WH_MOUSE_LL`) so vertical edge slides never yank the pointer across the screen.
- Minimal floating HUD overlay showing current level and icon during adjustments.
- System tray icon with Pause/Resume toggle, Diagnostics check, Settings access, and Exit.
- Single-page Settings UI with Edge Zone Width (`5%–20%`), Sensitivity, Left/Right Swap, HUD Position, Run at Startup, and a Live Touchpad Diagnostic view.

---

## 4. Core Features

| ID | Feature | Description |
| :--- | :--- | :--- |
| **F-01** | **Left-Edge Brightness Slide** | Sliding one finger vertically along the left edge of the touchpad smoothly increases (slide up) or decreases (slide down) the laptop's built-in display brightness. |
| **F-02** | **Right-Edge Volume Slide** | Sliding one finger vertically along the right edge smoothly increases or decreases Windows master audio volume (and unmutes when sliding up from muted state). |
| **F-03** | **Active-Gesture Cursor Freeze** | While a single-finger edge slide is active, cursor pointer movement is suppressed so the pointer remains stationary where the user left it, releasing immediately upon finger lift. |
| **F-04** | **Floating Minimal HUD** | A Windows 11-styled floating pill displays the Brightness or Volume icon, smooth progress bar, and percentage (`0%–100%`) without stealing window focus or blocking clicks, fading out automatically after `1.2 s` of inactivity. |
| **F-05** | **System Tray Control** | Runs silently in the notification area with a context menu to **Pause / Resume**, open **Settings**, open **Touchpad Diagnostics**, or **Exit**, plus a visual icon indicator when paused. |
| **F-06** | **Customizable Edge & Sensitivity** | Users can tune Edge Zone Width (`5%–20%` of trackpad width per side), Slide Sensitivity, Left/Right edge assignment (swap), and HUD anchor position. |
| **F-07** | **Start with Windows** | Optional toggle to register/unregister per-user startup (`HKCU\...\Run`) so EdgeGlide launches minimized to the tray on sign-in. |

---

## 5. User Stories & Acceptance Criteria

### US-01: Adjust Brightness from Left Edge
- **As a** laptop user working in changing lighting, **I want to** slide one finger up or down along the left edge of my trackpad **so that** screen brightness adjusts smoothly without touching the keyboard or moving my cursor.
- **Acceptance Criteria:**
  - Single-finger vertical slide starting within the configured left edge zone changes brightness monotonically (`up` = brighter, `down` = dimmer).
  - Brightness clamps cleanly between `0%` and `100%`.
  - Screen cursor stays frozen at its pre-gesture coordinates throughout the slide and resumes normal movement within `< 16 ms` of finger lift.

### US-02: Adjust Volume from Right Edge
- **As a** user watching media or joining calls, **I want to** slide one finger up or down along the right edge of my trackpad **so that** system volume adjusts smoothly without leaving fullscreen apps.
- **Acceptance Criteria:**
  - Single-finger vertical slide starting within the configured right edge zone scales Windows master endpoint volume between `0%` and `100%`.
  - Fullscreen videos/games retain focus and do not minimize or pause when the HUD appears.
  - Switching audio output (e.g., speakers to headphones) updates the newly active default playback device seamlessly.

### US-03: Zero Accidental Triggers During Normal Mousing
- **As a** user pointing, clicking, or scrolling normally, **I want** normal cursor drags and multi-finger gestures to behave natively **so that** EdgeGlide never interrupts my workflow.
- **Acceptance Criteria:**
  - Any gesture starting in the center region (`[EdgeWidth, 1 - EdgeWidth]`) never triggers brightness/volume or freezes the cursor.
  - Any 2-, 3-, or 4-finger touch (scrolling, pinch-to-zoom, desktop swipe) never triggers edge controls.
  - A single finger starting in an edge zone that immediately moves horizontally toward the center abandons edge-gesture detection and releases the cursor without altering brightness or volume.

### US-04: Safe Pause & Custom Configuration
- **As a** user gaming or drafting CAD, **I want to** pause EdgeGlide from the tray or adjust edge width and sensitivity **so that** I have full control over trackpad behavior.
- **Acceptance Criteria:**
  - Clicking **Pause** in the tray immediately disables edge gesture interception and ensures the mouse hook passes all movement through; tray icon reflects paused state.
  - Changing Edge Width (`5%–20%`), Sensitivity, Swap Left/Right, or HUD Position applies live and persists across app restarts in `%AppData%\EdgeGlide\settings.json`.
  - Toggling **Start with Windows** adds/removes only the current user's startup Registry entry without requesting UAC elevation.

### US-05: Clear Feedback on Unsupported Hardware
- **As a** user on a desktop PC or legacy non-Precision touchpad, **I want** EdgeGlide to inform me clearly **so that** I know why edge slides are unavailable instead of thinking the app is broken.
- **Acceptance Criteria:**
  - If no Precision Touchpad (`UsagePage = 0x0D`, `Usage = 0x05`) is detected, the Settings/Diagnostics view displays a clear unsupported-touchpad banner while keeping the app stable.
  - If WMI brightness is unavailable (e.g., desktop monitor only), EdgeGlide reports brightness control unavailable while keeping right-edge volume functional.

---

## 6. Success Metrics

| Metric | Target | Measurement Method |
| :--- | :--- | :--- |
| **Input-to-HUD Latency** | `< 16 ms` (1 frame @ 60 Hz) | Timestamp delta from `WM_INPUT` HID packet arrival to HUD visual update |
| **Idle CPU Utilization** | `< 1.0%` (target `< 0.2%`) | Windows Task Manager / PerfMon average over 5 minutes idle |
| **Working Set RAM** | `< 40 MB` idle | Task Manager private working set with HUD hidden |
| **Hook Callback Execution** | `< 1 ms` per `WM_MOUSEMOVE` | High-resolution `Stopwatch` diagnostic trace around `WH_MOUSE_LL` |
| **Accidental Trigger Rate** | `0` false activations during normal mousing | 15-minute mixed browsing/typing/multi-finger scroll acceptance test |
| **Cursor Lock Safety** | `0` stuck-cursor incidents | Crash, sleep/wake, UAC switch, and disconnect stress tests |

---

## 7. Assumptions & Hardware Risks

### Assumptions
- User's laptop runs Windows 10 (1903+) or Windows 11 with a **Microsoft Precision Touchpad** driver exposing standard HID Digitizer Touch Pad reports (`0x0D / 0x05`).
- Internal laptop panel supports standard Windows brightness interfaces (`WmiMonitorBrightnessMethods`).
- User operates under a standard Windows user session (no Administrator privileges required).

### Hardware & OS Risks
1. **Non-Precision / Legacy OEM Touchpads:** Older Synaptics/ELAN/Alps PS/2 drivers or disabled PTP devices do not emit `0x0D / 0x05` Raw Input packets. *Mitigation:* Detect PTP capability on startup and surface a clear status banner + Live Diagnostics screen.
2. **Palm & Edge Resting False Triggers:** Resting a thumb/palm near the edge while typing could look like an edge touch. *Mitigation:* Respect the HID `Confidence` flag (`0x0D / 0x47`), enforce a minimum vertical dead-zone (`ΔY`) before activation, and reject dominant-horizontal motion.
3. **External Monitors & Desktop Displays:** WMI brightness controls only internal laptop eDP/LVDS panels; external HDMI/DisplayPort/USB-C monitors ignore `WmiMonitorBrightnessMethods`. *Mitigation:* Gracefully detect WMI support, inform the user, and keep volume slide active.
4. **UAC / Elevated Windows (UIPI):** Windows User Interface Privilege Isolation blocks non-elevated `WM_INPUT` and `WH_MOUSE_LL` callbacks while an Administrator window or UAC prompt has focus. *Mitigation:* Ensure any active cursor freeze is immediately cleared on stale input / focus loss and resumes cleanly when returning to standard windows.

---

## 8. Explicit Out-of-Scope Features (v1)

To prevent scope creep and keep EdgeGlide fast, predictable, and maintainable, the following are **explicitly excluded from v1**:
- Multi-finger custom macros, 3/4-finger gestures, or keyboard shortcut bindings.
- Horizontal top/bottom edge gestures (e.g., timeline scrubbing or tab switching).
- External monitor brightness control via DDC/CI (`dxva2.dll`) or multi-monitor per-display brightness sliders.
- Per-application volume mixing (`ISimpleAudioVolume`) or microphone gain control.
- Cloud sync, user accounts, telemetry/analytics, or auto-updater background services.
- Support for macOS, Linux, or Windows ARM32/x86-32bit legacy builds.
