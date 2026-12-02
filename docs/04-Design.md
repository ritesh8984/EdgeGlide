# EdgeGlide — UI/UX & Visual Design System

| Metadata | Value |
| :--- | :--- |
| **Product Name** | EdgeGlide |
| **Document Version** | 1.0 |
| **Design Language** | Native Windows 11 Fluent Design System (Mica / Acrylic, Segoe UI Variable) |

---

## 1. User Journey & Core Flows

### 1.1 First-Run & Onboarding Flow
1. **Launch:** User runs `EdgeGlide.exe`. Single-instance check passes; app binds Raw Input (`0x0D / 0x05`) and installs tray icon.
2. **Hardware Pre-Check:**
   - **Precision Touchpad Detected:** App starts silently in the tray (or shows a brief first-run Settings/Welcome card once if `settings.json` did not exist previously, explaining *"Slide left edge for Brightness · Right edge for Volume"* with a live interactive test area).
   - **No Precision Touchpad Detected:** App displays a non-blocking Settings window with a clear **Unsupported Touchpad** info banner and diagnostic readout explaining what hardware was found.
3. **Ongoing Usage:** EdgeGlide lives silently in the system tray. User adjusts volume/brightness anywhere on Windows—even inside fullscreen videos or borderless games—seeing only the subtle floating HUD pill.

### 1.2 Live Edge Slide HUD Feedback Flow
1. User places one finger inside Left or Right edge and slides past the micro dead-zone.
2. Cursor remains frozen; `HudOverlayWindow` fades in (`120 ms` cubic-ease) at the chosen anchor.
3. Progress bar track width and tabular percentage text update continuously at display refresh smoothness (`< 16 ms`).
4. On finger lift, cursor unfreezes immediately; HUD stays visible for **`1200 ms`** of inactivity, then fades out (`200 ms` opacity ease) and hides (`Visibility.Collapsed`) so zero GPU/composition cost remains idle.

### 1.3 Settings & Diagnostics Flow
1. User clicks (or right-clicks → **Settings**) the tray icon.
2. `SettingsWindow` opens centered on the active monitor with Windows 11 Mica backdrop and live controls.
3. Every slider/toggle applies **immediately** (no "Apply" button friction) and persists debounced to `settings.json`.
4. At the bottom of the card, the **Live Touchpad Diagnostic** strip lets the user test their trackpad edges visually right inside Settings (showing a scaled touchpad preview box with live finger dots and highlighted active Left/Right edge zones).

---

## 2. Screen & Component Specifications

### 2.1 Floating HUD Pill (`HudOverlayWindow`)

| Property | Specification |
| :--- | :--- |
| **Window Flags** | `WindowStyle="None"`, `AllowsTransparency="True"`, `ShowInTaskbar="False"`, `Topmost="True"`, `ShowActivated="False"`, `Focusable="False"` |
| **Win32 ExStyles** | `WS_EX_TRANSPARENT` (`0x20`) + `WS_EX_NOACTIVATE` (`0x08000000`) + `WS_EX_TOOLWINDOW` (`0x80`) — completely click-through, never steals focus, hidden from Alt+Tab |
| **Layout (Horizontal Compact Pill — Default)** | `220 × 48 DIP` pill (`CornerRadius = 24`): `[ 20px Glyph ]  [ Track Bar (124px) ]  [ 38px Tabular % ]` |
| **Layout (Edge-Aligned Vertical Option / Placement)** | When `hudPosition == "EdgeAligned"`: Left-edge Brightness anchors `24 DIP` from primary/cursor monitor left work-area edge, vertically centered (or compact vertical pill `52 × 188 DIP` / sleek horizontal pill near left/right bottom corner—standardized to clean **compact horizontal pill (`220 × 48 DIP`)** anchored to left/right side at `75%` screen height, or `BottomCenter` `48 DIP` above taskbar, or `TopCenter` `32 DIP` from top). Keeping one consistent pill geometry (`220 × 48 DIP`) anchored cleanly by `EdgeAligned` (Left for Brightness, Right for Volume), `BottomCenter`, or `TopCenter` guarantees predictable visual polish! |
| **Visual Elements** | 1. **Icon Glyph** (`Segoe Fluent Icons` / vector geometry): Sun (`\uE706`) for Brightness; Speaker levels (`\uE992`–`\uE995`) or Muted (`\uE74F`) for Volume.<br>2. **Smooth Progress Track:** `4px` height rounded capsule track with system Accent fill (`ScaleX` / width animated smoothly without jitter).<br>3. **Percentage Text:** `0`–`100` (`13pt`, SemiBold, tabular figures so width never jumps between `9%` and `100%`). |
| **Auto-Hide Timing** | Resets `1200 ms` inactivity countdown on every `Active*` update; fades opacity `1.0 → 0.0` over `200 ms` and hides window. |

### 2.2 Settings Window (`SettingsWindow`)

- **Geometry:** Fixed clean single-page dialog (`480 × 640 DIP`, resizable height optional or compact scrollable card stack if screen height is small, `MinWidth = 440`, `MinHeight = 560`).
- **Header:** App icon + `"EdgeGlide"` title + `"Precision Touchpad Edge Controller"` subtitle + live status pill (`Active` green / `Paused` amber / `Hardware Unavailable` red).
- **Card Sections (Single-Page Vertical Stack, `12px` card spacing):**
  1. **Master Control Card:**
     - **Enable EdgeGlide** (`ToggleSwitch`): Mirrors Tray Pause/Resume state immediately.
     - **Run at Windows Startup** (`ToggleSwitch`): Toggles `HKCU\...\Run`.
  2. **Touchpad Zones & Feel Card:**
     - **Edge Zone Width** (`Slider`, `5%` to `20%`, step `1%`, live readout e.g. `10% per side`).
     - **Slide Sensitivity** (`Slider`, `0.3×` to `2.5×`, step `0.1×`, live readout e.g. `1.0×`).
     - **Swap Left & Right Edges** (`ToggleSwitch`, label dynamically shows `"Left: Brightness · Right: Volume"` vs `"Left: Volume · Right: Brightness"`).
  3. **HUD Overlay Card:**
     - **HUD Position** (`ComboBox` / segmented selector): `Edge-Aligned` (Left/Right side), `Bottom Center`, `Top Center`.
     - **Unmute When Sliding Volume Up** (`ToggleSwitch`, default `On`).
  4. **Live Touchpad Diagnostic Card:**
     - Mini scaled trackpad canvas (`220 × 125 DIP` rounded rectangle) showing translucent shaded Left & Right edge zones updating live as the user drags the **Edge Zone Width** slider!
     - Live contact dot(s) (`X`, `Y`) rendered in real time while touching the touchpad, plus text readout: `State: ActiveBrightness | Fingers: 1 | X: 0.06 Y: 0.42 | Device: HID PTP`.
     - Direct `"Reset to Defaults"` subtle link button in footer alongside app version (`v1.0`).

### 2.3 System Tray Icon & Context Menu (`TrayManager`)

- **Tray Icon:** Crisp vector-rendered `.ico` with distinct **Active** (full contrast) and **Paused** (dimmed/slash badge) glyphs, plus Light/Dark taskbar legibility.
- **Left-Click / Double-Click:**
  - Single-click or Double-click opens `SettingsWindow` (standard Windows utility ergonomics: single left-click toggles or opens Settings; right-click opens menu; let's define: **Left double-click** opens `Settings`, **Middle-click** toggles Pause/Resume, **Right-click** opens themed `ContextMenu`).
- **Context Menu Items:**
  1. `● EdgeGlide Active` / `○ Paused — Resume` (bold/checkable primary toggle)
  2. *Separator*
  3. `Settings...`
  4. `Touchpad Diagnostics...` (opens `SettingsWindow` scrolled/focused to Diagnostics card)
  5. *Separator*
  6. `Exit EdgeGlide` (unhooks `WH_MOUSE_LL`, removes tray icon, shuts down)

---

## 3. Visual Tokens & Theme System

Theme syncs automatically with Windows `AppsUseLightTheme` (`HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize`) and updates live on `WM_SETTINGCHANGE` (`"ImmersiveColorSet"`).

### 3.1 Surface & Color Palette

| Token | Windows 11 Dark Theme | Windows 11 Light Theme | Usage |
| :--- | :--- | :--- | :--- |
| `SurfaceWindow` | Mica (`DWMSBT_MAINWINDOW`, fallback `#202020`) | Mica (`DWMSBT_MAINWINDOW`, fallback `#F3F3F3`) | Settings window background |
| `SurfaceCard` | `#2B2B2B` (`85%` alpha) | `#FFFFFF` (`90%` alpha) | Settings grouped cards |
| `SurfaceHudPill` | `#EE1F1F1F` (subtle backdrop blur / dark acrylic feel) | `#F2FCFCFC` (frosted light pill) | Floating HUD pill background |
| `BorderSubtle` | `#1FFFFFFF` (`1px`) | `#14000000` (`1px`) | Card & HUD hairline stroke |
| `TextPrimary` | `#FFFFFF` | `#1A1A1A` | Headings, percentages, labels |
| `TextSecondary` | `#B3FFFFFF` (`70%`) | `#99000000` (`60%`) | Descriptions, diagnostic metrics |
| `AccentFill` | Windows System Accent (`SystemParameters.WindowGlassBrush`, fallback `#0078D4` / `#60CDFF` in Dark) | Windows System Accent (fallback `#0067C0`) | Sliders, toggles, HUD bar fill |
| `TrackBackground` | `#33FFFFFF` | `#1F000000` | HUD progress track unfilled |
| `StatusSuccess` | `#6CCB5F` | `#0F7B0F` | Active / PTP Connected badge |
| `StatusWarning` | `#FCE100` | `#9D5D00` | Paused / Brightness N/A badge |
| `StatusError` | `#FF99A4` | `#C42B1C` | No PTP Detected banner |

### 3.2 Typography Scale (`Segoe UI Variable`)
- **Primary Font Family:** `"Segoe UI Variable Text", "Segoe UI", sans-serif` (fallback cleanly to `Segoe UI` on Windows 10).
- **Icons Font Family:** `"Segoe Fluent Icons", "Segoe MDL2 Assets"` (built-in on Win11 / Win10).
- **Scale:**
  - Window Title: `20pt`, `SemiBold`
  - Section Card Title: `13pt`, `SemiBold`
  - Body / Control Label: `13pt`, `Regular`
  - Helper / Diagnostic Caption: `11.5pt`, `Regular`
  - HUD Percentage Readout: `13pt`, `SemiBold`, `Typography.NumeralAlignment="Tabular"`

### 3.3 Spacing, Radii & Motion
- **Grid Unit:** `4px` base (`8px` inner padding, `16px` card padding, `20px` window outer margin).
- **Corner Radii:**
  - Settings Window: OS native `DWMWCP_ROUND` (`8px` visual radius)
  - Settings Cards: `8px`
  - HUD Pill: `24px` (full stadium capsule at `48px` height)
  - Progress Bar Track: `2px` (`4px` height)
- **Motion & Timings:**
  - HUD Fade-In: `120 ms`, `CubicEase (EaseOut)` (`Opacity 0 → 1`)
  - HUD Inactivity Hold: `1200 ms`
  - HUD Fade-Out: `200 ms`, `CubicEase (EaseIn)` (`Opacity 1 → 0`)
  - HUD Progress Bar: Direct immediate binding or `<= 35 ms` micro-smoothing so sliding feels 1:1 responsive with fingers.

---

## 4. Empty, Error & Unsupported-Hardware States

| State | Visual Presentation | User Action Available |
| :--- | :--- | :--- |
| **No Precision Touchpad Detected** | Top inline alert banner (`StatusError` tint + warning icon) in `SettingsWindow`: *"No Precision Touchpad found. EdgeGlide requires a Windows Precision Touchpad driver (`HID 0x0D / 0x05`)."* Tray tooltip appends `(No Touchpad)`. | Open Diagnostics to view enumerated HID devices or Retry Scan button. |
| **External Monitor / Brightness Unsupported** | Subtle `StatusWarning` inline pill inside Zones card & Diagnostics: *"Internal display brightness control is unavailable on your active monitor setup. Right-edge Volume remains active."* Left-edge gesture does not hijack cursor when brightness is unsupported. | Optionally swap Volume to Left edge or continue using Volume-only mode. |
| **Paused by User** | Tray icon switches to paused badge; Settings header status pill turns amber `"Paused"`; Live Diagnostics still previews raw touches (tagged `Paused — Gestures Disabled`) so users can calibrate zones even while paused. | One-click **Resume** from Tray or Settings toggle. |
| **Elevated / UAC Window Active** | No disruptive modal popup; cursor freeze automatically clears cleanly. Once user exits the elevated app, EdgeGlide resumes transparently. | None needed (automatic recovery). |
