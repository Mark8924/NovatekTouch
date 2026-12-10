/* SPDX-License-Identifier: Apache-2.0
 * Aspect-ratio active-area mapping for Second-screen-only Pen Tablet mode.
 *
 * The Xiaomi Pad 6S Pro NT36532E digitizer spans 30480 x 20320 logical units
 * across 263.5 x 175.7 mm (exact 3:2 aspect ratio, 1:1 square units).
 * When mapping onto an external monitor with aspect ratio W/H encoded as Q12
 * fixed-point (ratio_q12 = round(W * 4096 / H), where 3:2 == 6144), we crop a
 * centered sub-rectangle matching W:H and linearly rescale it to full HID
 * logical bounds [0..30479, 0..20319] so Windows maps physical circles 1:1.
 */
#pragma once
#include <stdint.h>

#define NVT_PEN_X_MAX           30479U
#define NVT_PEN_Y_MAX           20319U
#define NVT_PEN_PANEL_RATIO_Q12 6144U   /* (30480 * 4096) / 20320 == 6144 */
#define NVT_PEN_RATIO_Q12_MIN   512U    /* 1:8 portrait clamp */
#define NVT_PEN_RATIO_Q12_MAX   32767U  /* ~8:1 ultrawide clamp (fits 0x7FFF HID max) */
#define NVT_PEN_AREA_PCT_MIN    25U     /* 25% (~66x37 mm at 16:9, ultra-compact) */
#define NVT_PEN_AREA_PCT_MAX    100U    /* 100% (full 263.5mm tablet width) */

static inline uint16_t nvt_pen_encode_ratio_q12(uint32_t width, uint32_t height) {
    if (width == 0U || height == 0U) return 0U;
    uint64_t q = ((uint64_t)width * 4096ULL + (uint64_t)(height / 2U)) / (uint64_t)height;
    if (q < NVT_PEN_RATIO_Q12_MIN) q = NVT_PEN_RATIO_Q12_MIN;
    if (q > NVT_PEN_RATIO_Q12_MAX) q = NVT_PEN_RATIO_Q12_MAX;
    return (uint16_t)q;
}

static inline uint16_t nvt_pen_rescale_axis(uint16_t raw, uint32_t min_v,
                                            uint32_t span, uint32_t full_max) {
    if ((uint32_t)raw <= min_v) return 0U;
    uint32_t rel = (uint32_t)raw - min_v;
    if (rel >= span) return (uint16_t)full_max;
    uint64_t scaled = ((uint64_t)rel * (uint64_t)full_max + (uint64_t)(span / 2U)) / (uint64_t)span;
    return scaled >= full_max ? (uint16_t)full_max : (uint16_t)scaled;
}

static inline void nvt_pen_map_aspect(uint16_t *x, uint16_t *y, uint16_t ratio_q12) {
    if (!x || !y) return;
    if (ratio_q12 < NVT_PEN_RATIO_Q12_MIN || ratio_q12 > NVT_PEN_RATIO_Q12_MAX ||
        ratio_q12 == NVT_PEN_PANEL_RATIO_Q12) {
        return;
    }
    if (ratio_q12 > NVT_PEN_PANEL_RATIO_Q12) {
        /* External monitor is wider than 3:2 (e.g. 16:9, 16:10, 21:9):
         * keep full horizontal width and center-crop vertical height. */
        uint32_t y_span = (uint32_t)(((uint64_t)NVT_PEN_X_MAX * 4096ULL + (uint64_t)(ratio_q12 / 2U)) /
                                     (uint64_t)ratio_q12);
        if (y_span < 1U) y_span = 1U;
        if (y_span > NVT_PEN_Y_MAX) y_span = NVT_PEN_Y_MAX;
        uint32_t y_min = (NVT_PEN_Y_MAX - y_span) / 2U;
        *y = nvt_pen_rescale_axis(*y, y_min, y_span, NVT_PEN_Y_MAX);
    } else {
        /* External monitor is taller than 3:2 (e.g. 4:3, 9:16 portrait):
         * keep full vertical height and center-crop horizontal width. */
        uint32_t x_span = (uint32_t)(((uint64_t)NVT_PEN_Y_MAX * (uint64_t)ratio_q12 + 2048ULL) / 4096ULL);
        if (x_span < 1U) x_span = 1U;
        if (x_span > NVT_PEN_X_MAX) x_span = NVT_PEN_X_MAX;
        uint32_t x_min = (NVT_PEN_X_MAX - x_span) / 2U;
        *x = nvt_pen_rescale_axis(*x, x_min, x_span, NVT_PEN_X_MAX);
    }
}

/* Aspect-matched centered active-area zoom (area_pct = 25..100, 0 = 100%).
 * Preserves exact 1:1 physical circle aspect ratio while letting Pen Tablet
 * users shrink active travel (e.g. 50% = ~132x74mm, 35% = ~92x52mm) on the
 * large 12.4-inch panel without distorting circles or shrinking display UI. */
static inline void nvt_pen_map_area(uint16_t *x, uint16_t *y,
                                    uint16_t ratio_q12, uint16_t area_pct) {
    if (!x || !y) return;
    nvt_pen_map_aspect(x, y, ratio_q12);
    if (area_pct < NVT_PEN_AREA_PCT_MIN || area_pct >= NVT_PEN_AREA_PCT_MAX) return;
    uint32_t x_span = ((uint32_t)NVT_PEN_X_MAX * (uint32_t)area_pct + 50U) / 100U;
    uint32_t y_span = ((uint32_t)NVT_PEN_Y_MAX * (uint32_t)area_pct + 50U) / 100U;
    if (x_span < 1U) x_span = 1U;
    if (y_span < 1U) y_span = 1U;
    uint32_t x_min = (NVT_PEN_X_MAX - x_span) / 2U;
    uint32_t y_min = (NVT_PEN_Y_MAX - y_span) / 2U;
    *x = nvt_pen_rescale_axis(*x, x_min, x_span, NVT_PEN_X_MAX);
    *y = nvt_pen_rescale_axis(*y, y_min, y_span, NVT_PEN_Y_MAX);
}

/* Compute the inclusive 60x40 electrode search ROI matching (ratio_q12, area_pct)
 * padded by `margin` electrodes (~5mm each) on all four sides. When area_pct < 100%,
 * restricting hover peak search to this ROI prevents a resting right palm (bottom-right)
 * or left hand (top-left) outside the active box from ever hijacking the cursor and
 * clamping it into a monitor corner. */
static inline void nvt_pen_active_roi(uint16_t ratio_q12, uint16_t area_pct, int margin,
                                      int *x_lo, int *x_hi, int *y_lo, int *y_hi) {
    uint32_t ax_min = 0U, ax_span = NVT_PEN_X_MAX;
    uint32_t ay_min = 0U, ay_span = NVT_PEN_Y_MAX;
    if (ratio_q12 >= NVT_PEN_RATIO_Q12_MIN && ratio_q12 <= NVT_PEN_RATIO_Q12_MAX &&
        ratio_q12 != NVT_PEN_PANEL_RATIO_Q12) {
        if (ratio_q12 > NVT_PEN_PANEL_RATIO_Q12) {
            uint32_t s = (uint32_t)(((uint64_t)NVT_PEN_X_MAX * 4096ULL + (uint64_t)(ratio_q12 / 2U)) /
                                    (uint64_t)ratio_q12);
            if (s < 1U) s = 1U;
            if (s > NVT_PEN_Y_MAX) s = NVT_PEN_Y_MAX;
            ay_min = (NVT_PEN_Y_MAX - s) / 2U;
            ay_span = s;
        } else {
            uint32_t s = (uint32_t)(((uint64_t)NVT_PEN_Y_MAX * (uint64_t)ratio_q12 + 2048ULL) / 4096ULL);
            if (s < 1U) s = 1U;
            if (s > NVT_PEN_X_MAX) s = NVT_PEN_X_MAX;
            ax_min = (NVT_PEN_X_MAX - s) / 2U;
            ax_span = s;
        }
    }
    if (area_pct >= NVT_PEN_AREA_PCT_MIN && area_pct < NVT_PEN_AREA_PCT_MAX) {
        uint32_t sx = (ax_span * (uint32_t)area_pct + 50U) / 100U;
        uint32_t sy = (ay_span * (uint32_t)area_pct + 50U) / 100U;
        if (sx < 1U) sx = 1U;
        if (sy < 1U) sy = 1U;
        ax_min += (ax_span - sx) / 2U;
        ay_min += (ay_span - sy) / 2U;
        ax_span = sx;
        ay_span = sy;
    }
    /* Because the cropped box is centered, the raw vertical plane (20319 - y_dig)
     * spans the exact same [ay_min .. ay_min + ay_span] interval. */
    int xl = (int)((uint64_t)ax_min * 60ULL / (NVT_PEN_X_MAX + 1ULL)) - margin;
    int xh = (int)((uint64_t)(ax_min + ax_span) * 60ULL / (NVT_PEN_X_MAX + 1ULL)) + margin;
    int yl = (int)((uint64_t)ay_min * 40ULL / (NVT_PEN_Y_MAX + 1ULL)) - margin;
    int yh = (int)((uint64_t)(ay_min + ay_span) * 40ULL / (NVT_PEN_Y_MAX + 1ULL)) + margin;
    if (xl < 0) xl = 0;
    if (xh > 59) xh = 59;
    if (yl < 0) yl = 0;
    if (yh > 39) yh = 39;
    if (x_lo) *x_lo = xl;
    if (x_hi) *x_hi = xh;
    if (y_lo) *y_lo = yl;
    if (y_hi) *y_hi = yh;
}
