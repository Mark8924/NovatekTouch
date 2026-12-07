# NovatekTouch

> [!CAUTION]
> **分发声明：请勿将本项目及其发布文件发布或转载至酷安，严禁使用任何中国的网盘进行分发。**

Novatek NT36532E GENI SPI touchscreen, THP, and Xiaomi Pen stylus KMDF/HID driver (`NovatekTouch.inf`, v2.2.2.0) for Windows 11 ARM64 on Xiaomi Pad 6S Pro (`sheng`).

## Contents

- **NT36532E Multi-Touch & Stylus Stack** (`src/NovatekTouch.c`, `src/NvtTouchCore.c`, `src/NvtProtocol.c`, `src/GeniSpi.c`, `src/SmmuBypass.h`, `src/TouchBoard.h`):
  - GENI SPI high-rate touch & Xiaomi Pen stylus HID reporting
  - GSIV 240 ISR stray-IRQ defense and wedged `1/1/0` GIC-600 self-heal on `DISP_OFF` (25 ms confirm window)

Part of [`SharkyWoA/SharkyWoA-sheng`](https://github.com/SharkyWoA/SharkyWoA-sheng).

## License

This project is free software: you can redistribute it and/or modify it under the terms of the **GNU Affero General Public License** as published by the Free Software Foundation, either **version 3** of the License, or (at your option) any later version (`AGPL-3.0-or-later`).

This program is distributed in the hope that it will be useful, but **WITHOUT ANY WARRANTY**; without even the implied warranty of **MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE**. See the [LICENSE](LICENSE) file for the full GNU Affero General Public License v3.0 text.
