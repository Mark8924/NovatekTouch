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
.\out\ShengSurfaceMode.exe --posture auto
.\out\ShengSurfaceMode.exe --posture desktop
.\out\ShengSurfaceMode.exe --posture tablet
.\out\ShengSurfaceMode.exe --posture toggle
.\out\ShengSurfaceMode.exe --fix-icons
.\out\ShengSurfaceMode.exe --touch-high on
.\out\ShengSurfaceMode.exe --touch-high off
```

## Unified Hardware Assistant Features

In addition to Second-screen-only Touchpad / Pen Tablet mode and Focus Pen side buttons, `ShengSurfaceMode` (**小米平板 6S Pro 硬件助手**) integrates:
- **Tablet / Desktop Posture Switch (`PNP0C60` + `NanosicKeyboard` `SlatePolicy`)**: Switch between **自动跟随磁吸键盘 (`auto`)**, **锁定桌面模式 (`desktop`)**, and **锁定平板模式 (`tablet`)** from the same tray menu, with automatic Windows 11 desktop icon spacing (`-1128`) repair.
- **Touch High-Response Mode (`NovatekTouch` `Col06` Feature `0x10`)**: Single toggle switching NT36532E between Standard Doze power-save (`op_mode=2, game_mode=0`) and continuous Active 144 Hz + GameMode (`op_mode=1, game_mode=1`) to eliminate idle Doze first-touch wake latency.
- **WN8030 Keyboard Backlight (`NanosicKeyboard` `v2.6.7+`)**: Controls vendor HID collection `UsagePage=0xFF56 / Usage=0x01` (Feature Report `0x1F`) with presets (`0% / 20% / 40% / 70% / 100%`) plus `±10%` stepping, remembering your preferred brightness across reboots and magnetic keyboard re-attachments.
