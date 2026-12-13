// SPDX-License-Identifier: Apache-2.0
// Host unit tests verifying Xiaomi Pad 6S Pro (sheng / n81a) official touch alignment in NvtTouchCore.
#include "NvtTouchCore.h"
#include <assert.h>
#include <stdio.h>
#include <string.h>

static void init_core_baseline(struct nvt_touch_core *core, int16_t base_val) {
    int16_t mat[NVT_NODES];
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = base_val;
    nvt_touch_reset(core);
    struct nvt_contact out[NVT_SLOTS];
    int rc = nvt_touch_process(core, mat, 2, out, NVT_SLOTS);
    assert(rc == -1);
    assert(core->have_reference == 1);
}

static void add_blob(int16_t *mat, int cr, int cc, int peak, int radius) {
    for (int dr = -radius; dr <= radius; ++dr) {
        for (int dc = -radius; dc <= radius; ++dc) {
            int r = cr + dr, c = cc + dc;
            if (r < 0 || r >= NVT_ROWS || c < 0 || c >= NVT_COLUMNS) continue;
            int dist2 = dr * dr + dc * dc;
            int val = peak / (1 + dist2);
            if (val > 0) mat[r * NVT_COLUMNS + c] = (int16_t)(mat[r * NVT_COLUMNS + c] + val);
        }
    }
}

// Create an interior 4x4 finger (span 3x3, area 16, peak at (cr, cc)) matching official LGM geometry checks:
// 10 <= area <= 34, 4 <= col < 56, 2 <= row < 38, 2 <= span <= 6.
static void make_lgm_finger(int16_t *mat, int16_t base_val, int cr, int cc, int peak) {
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = base_val;
    for (int dr = -1; dr <= 2; ++dr) {
        for (int dc = -1; dc <= 2; ++dc) {
            int r = cr + dr, c = cc + dc;
            int v = (dr == 0 && dc == 0) ? peak : (peak * 3 / 5);
            if (v < NVT_NOISE_THRESHOLD + 20) v = NVT_NOISE_THRESHOLD + 20;
            mat[r * NVT_COLUMNS + c] = (int16_t)(base_val + v);
        }
    }
}

static void test_default_thresholds_reject_weak_graze(void) {
    struct nvt_touch_core core;
    init_core_baseline(&core, 1000);
    assert(core.lgm_level == 0);
    assert(core.cur_peak_thd == 220);
    assert(core.cur_down_thd == 300);
    assert(core.cur_up_thd == 220);

    // Weak graze (peak=210, which used to false-trigger under 4116e63's hardcoded down=190)
    int16_t mat[NVT_NODES];
    struct nvt_contact out[NVT_SLOTS];
    for (int f = 0; f < 5; ++f) {
        make_lgm_finger(mat, 1000, 20, 30, 210);
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        assert(n == 0);
    }

    // Normal grounded touch (peak=1100) registers cleanly on frame 2 and keeps lgm_level=0
    for (int f = 0; f < 8; ++f) {
        make_lgm_finger(mat, 1000, 20, 30, 1100);
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        if (f >= 1) assert(n == 1);
    }
    // Lift
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
    assert(nvt_touch_process(&core, mat, 4, out, NVT_SLOTS) == 0);
    assert(core.lgm_level == 0);
    assert(core.cur_down_thd == 300);
    printf("PASS: test_default_thresholds_reject_weak_graze\n");
}

static void test_lgm_adaptive_hysteresis_and_snapback(void) {
    struct nvt_touch_core core;
    init_core_baseline(&core, 1000);
    int16_t mat[NVT_NODES], quiet[NVT_NODES];
    struct nvt_contact out[NVT_SLOTS];
    for (int i = 0; i < NVT_NODES; ++i) quiet[i] = 1000;

    // 14 weak-grounded interior strokes (peak=450 < 502 -> target level 5): must NOT promote yet
    for (int stroke = 0; stroke < 14; ++stroke) {
        for (int f = 0; f < 10; ++f) {
            make_lgm_finger(mat, 1000, 20, 30, 450);
            nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        }
        nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS);
        assert(core.lgm_level == 0);
        assert(core.cur_down_thd == 300);
    }
    assert(core.lgm_degrade_score == 14);

    // 15th weak-grounded stroke reaches degrade_score == 15 -> promotes to level 5 (150/180/150)
    for (int f = 0; f < 10; ++f) {
        make_lgm_finger(mat, 1000, 20, 30, 450);
        nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
    }
    nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS);
    assert(core.lgm_level == 5);
    assert(core.cur_peak_thd == 150);
    assert(core.cur_down_thd == 180);
    assert(core.cur_up_thd == 150);

    // Now a light LGM touch (peak=200) registers cleanly in true weak-grounding mode
    int saw_light = 0;
    for (int f = 0; f < 4; ++f) {
        make_lgm_finger(mat, 1000, 20, 30, 200);
        if (nvt_touch_process(&core, mat, 4, out, NVT_SLOTS) == 1) saw_light = 1;
    }
    assert(saw_light == 1);
    nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS);

    // ONE strong grounded single-finger stroke (peak=1050 >= 950) immediately snaps back to level 0
    for (int f = 0; f < 10; ++f) {
        make_lgm_finger(mat, 1000, 20, 30, 1050);
        nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
    }
    nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS);
    assert(core.lgm_level == 0);
    assert(core.cur_down_thd == 300);

    // Re-promote to level 5, then test multi-finger immediate snap-back (max_peak - 100 >= 950)
    for (int stroke = 0; stroke < 15; ++stroke) {
        for (int f = 0; f < 10; ++f) {
            make_lgm_finger(mat, 1000, 20, 30, 450);
            nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        }
        nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS);
    }
    assert(core.lgm_level == 5);
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
    add_blob(mat, 15, 20, 1100, 2);
    add_blob(mat, 25, 40, 1100, 2);
    nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
    assert(core.lgm_level == 0);
    assert(core.cur_down_thd == 300);
    printf("PASS: test_lgm_adaptive_hysteresis_and_snapback\n");
}

static void test_edge_area_anti_mistouch(void) {
    struct nvt_touch_core core;
    init_core_baseline(&core, 1000);
    int16_t mat[NVT_NODES], quiet[NVT_NODES];
    struct nvt_contact out[NVT_SLOTS];
    for (int i = 0; i < NVT_NODES; ++i) quiet[i] = 1000;

    // 1) Normal fingertip tap right on the left bezel (col=0, spanning 3 border rows < 9): MUST report
    for (int f = 0; f < 4; ++f) {
        for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
        mat[19 * NVT_COLUMNS + 0] = 1200;
        mat[20 * NVT_COLUMNS + 0] = 1600;
        mat[21 * NVT_COLUMNS + 0] = 1200;
        mat[20 * NVT_COLUMNS + 1] = 1250;
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        if (f >= 1) assert(n == 1);
    }
    nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS);

    // 2) Bezel grip along left edge: 10 contiguous border nodes >= 100 (col=0, rows 15..24, peak at row 20)
    for (int f = 0; f < 4; ++f) {
        for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
        for (int r = 15; r <= 24; ++r) {
            int d = 220 + (5 - (r > 20 ? r - 20 : 20 - r)) * 60;
            mat[r * NVT_COLUMNS + 0] = (int16_t)(1000 + d);
        }
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        assert(n == 0);
    }
    assert(core.edge_suppressed_frames > 0);

    // 3) Sticky suppression while still resting in the edge zone even if border span briefly dips to 6
    for (int f = 0; f < 3; ++f) {
        for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
        for (int r = 18; r <= 23; ++r) {
            int d = 250 + (3 - (r > 20 ? r - 20 : 20 - r)) * 60;
            mat[r * NVT_COLUMNS + 0] = (int16_t)(1000 + d);
        }
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        assert(n == 0);
    }
    printf("PASS: test_edge_area_anti_mistouch\n");
}

static void test_big_area_palm_rejection(void) {
    struct nvt_touch_core core;
    init_core_baseline(&core, 1000);
    int16_t mat[NVT_NODES], quiet[NVT_NODES];
    struct nvt_contact out[NVT_SLOTS];
    for (int i = 0; i < NVT_NODES; ++i) quiet[i] = 1000;

    // 1) 5-finger pinch (~45 nodes >= 300): must NOT trigger frame palm rejection
    for (int f = 0; f < 4; ++f) {
        for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
        add_blob(mat, 10, 10, 900, 1);
        add_blob(mat, 10, 25, 900, 1);
        add_blob(mat, 10, 40, 900, 1);
        add_blob(mat, 25, 18, 900, 1);
        add_blob(mat, 25, 35, 900, 1);
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        if (f >= 1) assert(n == 5);
    }
    assert(core.palm_frames == 0);

    // 2) Level 1 palm: 115 nodes >= 300 -> suppressed + releases active slots
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
    for (int r = 10; r < 20; ++r)
        for (int c = 20; c < 32; ++c)
            mat[r * NVT_COLUMNS + c] = 1400; // 120 nodes >= 300
    assert(nvt_touch_process(&core, mat, 4, out, NVT_SLOTS) == 0);
    assert(core.palm_frames == 1);
    assert(core.palm_retain == NVT_PALM_RETAIN_FRAMES);

    // 3) Lifting palm cleanly (quiet frame) clears palm_retain immediately so next tap works with 0 lag
    assert(nvt_touch_process(&core, quiet, 4, out, NVT_SLOTS) == 0);
    assert(core.palm_retain == 0);
    for (int f = 0; f < 3; ++f) {
        make_lgm_finger(mat, 1000, 20, 30, 900);
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        if (f >= 1) assert(n == 1);
    }

    // 4) Level 2 palm (pos_300 >= 70 && neg_300 >= 30) -> suppressed
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1000;
    for (int r = 5; r < 12; ++r)
        for (int c = 10; c < 21; ++c)
            mat[r * NVT_COLUMNS + c] = 1350; // 77 pos_300
    for (int r = 20; r < 24; ++r)
        for (int c = 10; c < 19; ++c)
            mat[r * NVT_COLUMNS + c] = 650;  // 36 neg_300
    assert(nvt_touch_process(&core, mat, 4, out, NVT_SLOTS) == 0);
    assert(core.palm_frames == 2);
    printf("PASS: test_big_area_palm_rejection\n");
}

static void test_base_trace_recovers_thermal_drift(void) {
    struct nvt_touch_core core;
    init_core_baseline(&core, 1000);
    int16_t mat[NVT_NODES];
    struct nvt_contact out[NVT_SLOTS];

    // Uniform thermal drift of +85 (previously frozen forever by Mark's NVT_REFERENCE_GUARD=70!)
    for (int i = 0; i < NVT_NODES; ++i) mat[i] = 1085;
    for (int f = 0; f < 200; ++f) {
        int n = nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
        assert(n == 0);
    }
    // After 20 base_trace intervals (~1.67s), baseline has already absorbed most of +85 (residual <= 20)
    int residual = (int)mat[0] - (int)core.reference[0];
    assert(residual >= 0 && residual <= 20);
    assert(core.reference_frames == 20);
    // After 20 more intervals (~3.3s total), baseline fully converges to 1085 (residual == 0)
    for (int f = 0; f < 200; ++f) {
        assert(nvt_touch_process(&core, mat, 4, out, NVT_SLOTS) == 0);
    }
    assert((int)mat[0] - (int)core.reference[0] == 0);

    // Negative abnormal glitch (-800 < -700) must NOT pull reference down
    int16_t ref_before = core.reference[5];
    mat[5] = (int16_t)(ref_before - 800);
    for (int f = 0; f < NVT_REFERENCE_INTERVAL; ++f) {
        nvt_touch_process(&core, mat, 4, out, NVT_SLOTS);
    }
    assert(core.reference[5] == ref_before);
    printf("PASS: test_base_trace_recovers_thermal_drift\n");
}

int main(void) {
    test_default_thresholds_reject_weak_graze();
    test_lgm_adaptive_hysteresis_and_snapback();
    test_edge_area_anti_mistouch();
    test_big_area_palm_rejection();
    test_base_trace_recovers_thermal_drift();
    printf("ALL NOVATEK TOUCH CORE OFFICIAL ALIGNMENT TESTS PASSED!\n");
    return 0;
}
