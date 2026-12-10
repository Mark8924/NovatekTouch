# ShengSurfaceMode (Second-Screen-Only Surface Mode Switcher)

Tray & CLI companion utility for **Xiaomi Pad 6S Pro (`sheng`)** that lets you choose how the dark internal tablet surface behaves whenever an external DisplayPort monitor is connected in **Second screen only** (`Win+P`) mode:

| Mode | Value | Behavior (Second-screen-only) |
| --- | --- | --- |
| **关闭 (`Off`)** | `0` | All touch, touchpad, and stylus input on the dark tablet surface is suppressed (zero accidental touches, M80p scan disabled). |
| **触摸板 (`Touchpad`)** | `1` | 12.4" 1:1 true-physical-size Windows Precision Touchpad (default). |
| **数位板 (`Pen Tablet`)** | `2` | Full active Pen Tablet mode: hover, 8192-level BLE pressure, barrel & shortcut buttons, **full finger/palm rejection**, and **automatic aspect-ratio alignment** to the external monitor (physical circles remain exact circles with zero stretching). |

## How Aspect-Ratio Alignment Works

The Xiaomi Pad 6S Pro digitizer is **3:2** (`30480 × 20320`, `263.5 × 175.7 mm`). `ShengSurfaceMode` queries the active external display's true pixel dimensions via Win32 `EnumDisplaySettings` (immune to Windows DPI scaling) whenever the display topology or resolution changes, encodes `W / H` as Q12 fixed-point (`round(W * 4096 / H)`), and sends it to `NovatekTouch` (`Col06` Feature Report `0x0E`, 3 bytes). `NovatekTouch` center-crops the matching sub-rectangle on the tablet surface and scales it to the full HID pen range:

- **16:9 (e.g. `3840×2160` / `2560×1440` / `1920×1080`)**: active area `263.5 × 148.2 mm` (top/bottom margins centered).
- **16:10 (e.g. `2560×1600`)**: active area `263.5 × 164.7 mm`.
- **21:9 (e.g. `3440×1440`)**: active area `263.5 × 110.3 mm`.
- **9:16 portrait (`2160×3840`)**: active area `98.8 × 175.7 mm` (left/right margins centered).

> Note: Together with the matching `Adreno740-KMD` guard, entering **Second screen only** automatically lowers the dark internal NT36532E TDDI panel from 144 Hz to 120 Hz (`B2=91, B3=40`) so the Focus Pen uplink sync beacon always works regardless of your internal screen refresh rate, and restores 144 Hz automatically when returning to the internal display.

## Build & Install

From the root of `NovatekTouch` in Windows PowerShell:

```powershell
.\tools\Build-PenTools.ps1
.\tools\Install-PenTasks.ps1 -SurfaceMode
```

### CLI Usage

```powershell
.\out\ShengSurfaceMode.exe --status
.\out\ShengSurfaceMode.exe --mode off
.\out\ShengSurfaceMode.exe --mode touchpad
.\out\ShengSurfaceMode.exe --mode pen
.\out\ShengSurfaceMode.exe --area 35
.\out\ShengSurfaceMode.exe --backlight 40
.\out\ShengSurfaceMode.exe --backlight off
.\out\ShengSurfaceMode.exe --backlight toggle
```

## Keyboard Backlight (Unified Tray Integration)

When paired with `NanosicKeyboard` (`v2.6.7+`, exposing vendor HID collection `UsagePage=0xFF56 / Usage=0x01`, Feature Report `0x1F`), `ShengSurfaceMode` also includes a **键盘背光** submenu in the same bottom-right tray icon (`0% / 20% / 40% / 70% / 100%` plus `±10%` stepping), remembers your preferred level in `HKCU\Software\Sheng\SurfaceMode`, and automatically re-applies it on logon or whenever the magnetic keyboard is re-attached.
