/* SPDX-License-Identifier: Apache-2.0 */
#include "../src/PenAspect.h"
#include <math.h>
#include <stdio.h>
#include <stdlib.h>

static void check_circle(const char *label, uint32_t w, uint32_t h) {
    uint16_t q12 = nvt_pen_encode_ratio_q12(w, h);
    /* Start at panel center and move +4000 physical units in X and +4000 in Y. */
    uint16_t cx = NVT_PEN_X_MAX / 2U, cy = NVT_PEN_Y_MAX / 2U;
    uint16_t x0 = cx, y0 = cy;
    uint16_t x1 = (uint16_t)(cx + 4000U), y1 = (uint16_t)(cy + 4000U);

    nvt_pen_map_aspect(&x0, &y0, q12);
    nvt_pen_map_aspect(&x1, &y1, q12);

    double px_dx = (double)(x1 - x0) / (double)NVT_PEN_X_MAX * (double)w;
    double px_dy = (double)(y1 - y0) / (double)NVT_PEN_Y_MAX * (double)h;
    double err = fabs(px_dx - px_dy);
    if (err > 1.5) {
        fprintf(stderr, "FAIL %s (%ux%u q12=%u): px_dx=%.2f px_dy=%.2f err=%.2f\n",
                label, w, h, q12, px_dx, px_dy, err);
        exit(1);
    }
    /* Center must remain centered within 1 logical unit */
    if (abs((int)x0 - (int)(NVT_PEN_X_MAX / 2U)) > 2 ||
        abs((int)y0 - (int)(NVT_PEN_Y_MAX / 2U)) > 2) {
        fprintf(stderr, "FAIL %s center drift: (%u,%u)\n", label, x0, y0);
        exit(2);
    }
    /* Corners must clamp cleanly to [0..MAX] */
    uint16_t lx = 0, ly = 0, rx = NVT_PEN_X_MAX, ry = NVT_PEN_Y_MAX;
    nvt_pen_map_aspect(&lx, &ly, q12);
    nvt_pen_map_aspect(&rx, &ry, q12);
    if (lx != 0 || ly != 0 || rx != NVT_PEN_X_MAX || ry != NVT_PEN_Y_MAX) {
        fprintf(stderr, "FAIL %s corners: (%u,%u) (%u,%u)\n", label, lx, ly, rx, ry);
        exit(3);
    }
    printf("PASS %-16s %4ux%-4u q12=%-5u circle_px=(%.1f, %.1f) err=%.2fpx\n",
           label, w, h, q12, px_dx, px_dy, err);
}

int main(void) {
    /* Identity when ratio_q12 == 0 or 6144 (3:2) */
    uint16_t x = 12345, y = 6789;
    nvt_pen_map_aspect(&x, &y, 0);
    if (x != 12345 || y != 6789) { fprintf(stderr, "FAIL zero\n"); return 10; }
    nvt_pen_map_aspect(&x, &y, NVT_PEN_PANEL_RATIO_Q12);
    if (x != 12345 || y != 6789) { fprintf(stderr, "FAIL 3:2\n"); return 11; }

    check_circle("4K 16:9",        3840, 2160);
    check_circle("QHD 16:9",       2560, 1440);
    check_circle("FHD 16:9",       1920, 1080);
    check_circle("WQXGA 16:10",    2560, 1600);
    check_circle("UWQHD 21:9",     3440, 1440);
    check_circle("Native 3:2",     3048, 2032);
    check_circle("UXGA 4:3",       1600, 1200);
    check_circle("Portrait 9:16",  2160, 3840);
    check_circle("Portrait 10:16", 1600, 2560);
    /* Active area zoom: 50% centered area on FHD 16:9 keeps 1:1 circles and doubles sensitivity */
    {
        uint16_t q12 = nvt_pen_encode_ratio_q12(1920, 1080);
        uint16_t cx = NVT_PEN_X_MAX / 2U, cy = NVT_PEN_Y_MAX / 2U;
        uint16_t x0 = cx, y0 = cy, x1 = (uint16_t)(cx + 2000U), y1 = (uint16_t)(cy + 2000U);
        nvt_pen_map_area(&x0, &y0, q12, 50);
        nvt_pen_map_area(&x1, &y1, q12, 50);
        double px_dx = (double)(x1 - x0) / (double)NVT_PEN_X_MAX * 1920.0;
        double px_dy = (double)(y1 - y0) / (double)NVT_PEN_Y_MAX * 1080.0;
        if (fabs(px_dx - px_dy) > 1.5 || px_dx < 245.0 || px_dx > 260.0) {
            fprintf(stderr, "FAIL area 50%%: dx=%.2f dy=%.2f\n", px_dx, px_dy);
            return 12;
        }
        /* Clamps cleanly outside centered 50% box */
        uint16_t ex = 1000, ey = 1000;
        nvt_pen_map_area(&ex, &ey, q12, 50);
        if (ex != 0 || ey != 0) { fprintf(stderr, "FAIL area clamp\n"); return 13; }
    }
    printf("ALL PenAspect tests passed.\n");
    return 0;
}
