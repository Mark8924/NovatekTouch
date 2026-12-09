# NovatekTouch

> [!CAUTION]
> **分发声明：请勿将本项目及其发布文件发布或转载至酷安，严禁使用任何中国的网盘进行分发。**

Novatek NT36532E GENI SPI touchscreen, Precision Touchpad, and Xiaomi Pen stylus driver (`NovatekTouch.inf`, v2.4.5.1) for Windows 11 ARM64 on Xiaomi Pad 6S Pro (`sheng`).

## Xiaomi Focus Pen (M80p)

The touchscreen supplies pen coordinates. A paired standard Focus Pen supplies pressure over Bluetooth LE HID report 5. The user-mode bridge forwards pressure to the touchscreen's vendor HID collection (`Col06`) using feature report `0x0B`. The driver combines the two inputs into Windows pen report `0x0A`. Keep the bridge running for ink and pressure.

The firmware starts in finger scan mode. A fresh BLE pen sample (including a real zero-pressure sample) requests M80p scanning. A bridge clear or 250 ms without a sample requests finger scanning again, even if the panel never reported a pen in range.

In **Second screen only** mode, the dark tablet surface supports three selectable modes via [`tools/surface-mode`](tools/surface-mode) (`Col06` feature `0x0D` + `0x0E`):
- **Off (`0`)**: suppresses all touch, touchpad, and stylus input on the dark surface.
- **Touchpad (`1`, default)**: 12.4" 1:1 true-physical-size Windows Precision Touchpad.
- **Pen Tablet (`2`)**: full hover, 8192-level pressure, barrel/shortcut buttons, complete finger/palm rejection, and automatic aspect-ratio alignment (Q12 active-area crop) to match the external display with zero distortion.

Install the tray switcher with `tools\Build-PenTools.ps1` and `tools\Install-PenTasks.ps1 -SurfaceMode` (Task Scheduler: `Sheng M80p Surface Mode`). Switching back to the internal panel automatically restores normal finger touchscreen and 1:1 internal pen input. Both pen and finger input are suppressed when both displays are off.

Hover requires a pen report received within the last 250 ms, including zero-pressure samples. When upgrading from 2.3.x, rebuild the tools with `tools\Build-PenTools.ps1` and reinstall the enabled bridge tasks with `tools\Install-PenTasks.ps1 -Pressure -Buttons`. The old bridges target a different collection and report IDs.

Build from this repository on Windows ARM64 with Zig 0.15.2 and a checkout of [SM8550Kit](https://github.com/SharkyWoA/SM8550Kit). The build runs the synthetic decoder tests and produces `out/NovatekTouch.sys`. Package it with `NovatekTouch.inf` and a signed `NovatekTouch.cat` using your driver signing workflow.

```powershell
.\tools\Build-M80p.ps1 -Zig <path-to-zig.exe> -KitPath <path-to-SM8550Kit>
.\tools\Build-PenTools.ps1
```

### Pair or re-pair your pen

On Windows 11 ARM64, enable Bluetooth and open Windows PowerShell at the root of this checkout. For first-time pairing, or after choosing **Remove device** in Windows, run the same command:

```powershell
.\tools\Pair-FocusPen.ps1
```

Briefly dock and undock your pen during the 20-second scan. The tool lists nearby pens by their advertised name and Bluetooth address. Enter your pen's number, then dock and undock it again when prompted. Look for `Pairing result=Paired` or `Paired=True`. If you miss the scan window, run the command again. You can use the displayed address later for optional battery notifications.

Windows manages reconnection while the pen remains paired. To have the pressure bridge wait for the HID interfaces at sign-in, use `tools\Install-PenTasks.ps1 -Pressure`. To check whether Windows currently exposes the pen and touchscreen interfaces, run `tools\Start-PenBridge.ps1 -ListOnly`.

Hardware testing covered the standard M80p on `sheng` at 120 Hz, finger touch, hover, strokes with distinct lift-off, variable Windows pen pressure, and press-and-hold to right-click. Sleep/resume, reconnect behavior and other pen models need further testing.

### Pressure at sign-in and pen battery notifications

In Windows PowerShell, run `tools\Build-PenTools.ps1` and `tools\Install-PenTasks.ps1 -Pressure` to start the pressure bridge at sign-in. The task waits for the pen and retries after the bridge exits.

Both the pressure bridge and the optional dock notification task start silently at sign-in.

The optional [dock and battery tools](tools/pen-dock) use tablet-side Hall and transmitter readings from [QcomAudio 2.3.5.1](https://github.com/ks114514/QcomAudio/tree/feat/m80p-pen-dock). The watcher reads the driver's volatile `PenTelemetry\SampleV1` registry value. The earlier 2.3.3.1 diagnostics build is supported through its `[PEN]` log records. After updating these tools, reinstall the `-Dock` task to deploy the matching reader.

With that driver installed and Bluetooth enabled, run `tools\Build-PenTools.ps1` followed by `tools\Install-PenTasks.ps1 -Dock`. Each confirmed attach or detach starts a background Bluetooth lookup. With an optional `-PenAddress` the watcher targets that pen directly. Otherwise it scans for nearby devices advertising as `Xiaomi Focus Pen`. A new pen prompts for confirmation, and a previously paired pen can reconnect silently. If multiple pens advertise, use `tools\Pair-FocusPen.ps1` to select one. The first sensor reading establishes the starting position. Repeated readings do not launch more lookups.

Run `tools\Install-PenTasks.ps1 -Dock -PenAddress <12-hex-digit-Bluetooth-address>` for a Windows notification on each confirmed attach or detach. The address enables an uncached Bluetooth battery read when the tablet has no current percentage. If that read is unavailable, the notification labels the last known percentage with its timestamp. Use `Get-PenDockState.ps1` from `%LOCALAPPDATA%\Sheng\M80pPenDock` for a one-time query. The two tasks appear in Task Scheduler as `Sheng M80p Pressure Bridge` and `Sheng M80p Pen Dock Notifications`.

### Windows pen buttons

On the standard M80p, hold the screenshot button to use the Windows pen barrel switch. The quick-note button sends the Windows pen shortcut for a single click, double-click or long press. Choose the corresponding actions in **Settings → Bluetooth & devices → Pen & Windows Ink**.

Install `NovatekTouch` 2.3.0.12 or newer and the signed `M80pKeys.inf` extension from `tools/pen-buttons`. Build the extension with `Build-PenKeyFilter.ps1` in an ARM64-targeting Visual Studio developer shell with the Windows SDK and WDK installed. The script produces the unsigned filter package in `out/pen-buttons`. Sign and install it with your driver signing workflow. After `tools/Build-PenTools.ps1`, run `tools/Install-PenTasks.ps1 -Buttons` to enable the silent sign-in task. Restart Windows if requested by the driver installer.

The extension matches only the M80p Bluetooth keyboard collection (`Col02`). Report 2 carries `4B` for screenshot, `4E` for quick note, and `00` on release. The filter translates the two presses to F13/F14 for the device-specific bridge. The bridge forwards the barrel state using feature report `0x0C` and sends Win+F20/F19/F18 for the three shortcut gestures.

## Contents

- **NT36532E Multi-Touch & Stylus Stack** (`src/NovatekTouch.c`, `src/NvtTouchCore.c`, `src/NvtProtocol.c`, `src/GeniSpi.c`, `src/SmmuBypass.h`, `src/TouchBoard.h`):
  - GENI SPI high-rate touch & Xiaomi Pen stylus HID reporting
  - GSIV 240 ISR stray-IRQ defense and wedged `1/1/0` GIC-600 self-heal on `DISP_OFF` (25 ms confirm window)

Part of [`SharkyWoA/SharkyWoA-sheng`](https://github.com/SharkyWoA/SharkyWoA-sheng).

## License

This project is free software: you can redistribute it and/or modify it under the terms of the **GNU Affero General Public License** as published by the Free Software Foundation, either **version 3** of the License, or (at your option) any later version (`AGPL-3.0-or-later`).

This program is distributed in the hope that it will be useful, but **WITHOUT ANY WARRANTY**; without even the implied warranty of **MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE**. See the [LICENSE](LICENSE) file for the full GNU Affero General Public License v3.0 text.
