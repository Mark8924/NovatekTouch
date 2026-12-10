#include "../src/M80pHover.h"
#include "../src/PenAspect.h"

static int m80_hover(const uint8_t *frame, size_t len, int in_range,
                     uint16_t *x, uint16_t *y, int signal[2]) {
    return m80_axes(frame, len, in_range, x, y, signal) == 3;
}

/* Synthetic THP frames exercise the two different plane strides and axis flip. */
int main(void) {
    uint8_t frame[5417] = {0};
    uint16_t x = 0, y = 0;
    int signal[2] = {0};
    const size_t tip = 257 + 0x40 + 36;
    const size_t vertical = tip + 2*(12*10 + 7);
    const size_t horizontal = tip + 960 + 2*(60*4 + 48);
    frame[vertical + 1] = frame[horizontal + 1] = 2;
    if (m80_hover(frame, sizeof(frame), 0, &x, &y, signal)) return 1;
    frame[257 + 0x38] = 0x1d;
    if (m80_hover(frame, tip + 1919, 0, &x, &y, signal)) return 2;
    if (!m80_hover(frame, sizeof(frame), 0, &x, &y, signal)) return 3;
    if (signal[0] != 512 || signal[1] != 512) return 8;
    if (x != 24680 || y != 20319 - 5460) return 4;
    frame[vertical + 1] = 0;
    if (m80_hover(frame, sizeof(frame), 1, &x, &y, signal)) return 5;
    frame[vertical] = 235;
    if (!m80_hover(frame, sizeof(frame), 1, &x, &y, signal)) return 6;
    if (m80_hover(frame, sizeof(frame), 0, &x, &y, signal)) return 7;
    /* Both individual lines are too weak, but the adjacent lines carry
     * coherent pen signal in both the column and row layouts. */
    frame[vertical] = frame[horizontal] = 180;
    frame[horizontal + 1] = 0;
    frame[vertical + 2] = frame[horizontal - 2*60] = 150;
    if (!m80_hover(frame, sizeof(frame), 0, &x, &y, signal)) return 9;
    if (signal[0] != 300 || signal[1] != 300) return 10;
    struct m80_axis_history history = {0};
    x = 40; y = 20;
    if (m80_merge_axes(&history, 1, &x, &y, 100, 24)) return 11;
    x = 0;
    if (!m80_merge_axes(&history, 2, &x, &y, 108, 24) || x != 40 || y != 20) return 12;
    if (!m80_merge_axes(&history, 0, &x, &y, 116, 24)) return 13;
    if (m80_merge_axes(&history, 2, &x, &y, 125, 24)) return 14;
    /* A descending diagonal with alternating x/y measurements. Each output
     * must lie on the same line; holding one stale axis produces stairs. */
    history = (struct m80_axis_history){0};
    for (unsigned t = 0; t <= 64; t += 4) {
        x = (uint16_t)(1000 + 5*t);
        y = (uint16_t)(2000 - 5*t);
        unsigned mask = t == 0 ? 3 : ((t / 4) % 2 ? 1 : 2);
        if (!m80_merge_axes(&history, mask, &x, &y, t, 24)) return 15;
        if (x + y != 3000 || x != 1000 + 5*(t ? t-4 : 0)) return 16;
    }
    x = 1600; y = 1400;
    if (!m80_merge_axes(&history, 3, &x, &y, 68, 24) || x != 1600 || y != 1400) return 17;
    /* Move a broad peak across the boundary between horizontal nodes 20/21. */
    uint8_t plane[960] = {0};
    int previous = -1;
    for (int delta = -1; delta <= 1; ++delta) {
        int values[] = {100, 800-delta, 800+delta, 100};
        for (int i = 0; i < 4; ++i) {
            plane[2*(19+i)] = (uint8_t)values[i];
            plane[2*(19+i)+1] = (uint8_t)(values[i] >> 8);
        }
        int position = m80_axis(plane, 60, 1, 30479, 260, signal);
        if (position < 0 || (previous >= 0 && (position < previous || position-previous > 3))) return 18;
        previous = position;
    }
    /* Coupled finger peaks from the no-pen report. The decoder accepts
     * their shape, but only recent BLE input permits an in-range report. */
    uint8_t noise[5417] = {0};
    noise[257 + 0x38] = 0x1d;
    const int peaks[][2] = {{447,423}, {857,857}};
    history = (struct m80_axis_history){0};
    for (int i = 0; i < 2; ++i) {
        noise[vertical] = (uint8_t)peaks[i][0];
        noise[vertical + 1] = (uint8_t)(peaks[i][0] >> 8);
        noise[horizontal] = (uint8_t)peaks[i][1];
        noise[horizontal + 1] = (uint8_t)(peaks[i][1] >> 8);
        if (!m80_hover(noise, sizeof noise, 0, &x, &y, signal)) return 19;
        if (m80_track_pen(&history, noise, sizeof noise, 0, 0, 100, 1000, &x, &y, signal)) return 20;
    }
    if (!m80_track_pen(&history, noise, sizeof noise, 0, 350, 349, 1000, &x, &y, signal)) return 21;
    if (m80_track_pen(&history, noise, sizeof noise, 1, 350, 350, 1000, &x, &y, signal) || history.valid) return 22;
    /* A single axis after reconnection cannot reuse the pre-disconnect Y. */
    noise[vertical] = noise[vertical + 1] = 0;
    if (m80_track_pen(&history, noise, sizeof noise, 0, 601, 351, 1000, &x, &y, signal)) return 23;

    /* Velocity-adaptive hover filter: deadzone suppresses small mid-air jitter,
     * large jumps track rapidly, tip-down (pressure > 0) stays 100% raw, and
     * out-of-range resets cleanly. */
    struct m80_hover_filter hf = {0};
    x = 15000; y = 10000;
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x != 15000 || y != 10000 || !hf.valid) return 24;
    x = 15012; y = 9992; /* |dx|+|dy|=20 <= 24 deadzone -> stay rock-steady */
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x != 15000 || y != 10000) return 25;
    x = 16000; y = 10000; /* fast move -> rapid tracking (3/4 step = 15750) */
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x < 15700 || x > 15800) return 26;
    x = 15810; y = 10025; /* tip down -> raw passthrough untouched */
    m80_smooth_hover(&hf, 1, 500, &x, &y);
    if (x != 15810 || y != 10025) return 27;
    m80_smooth_hover(&hf, 0, 0, &x, &y); /* lift out of range -> reset */
    if (hf.valid) return 28;

    /* WHLK pen flags state machine: Barrel vs Invert/Eraser with 1-frame OOR pulse */
    int in_range = 0, inverted = 0;
    uint16_t pr = 0;
    /* 1. Normal hover -> Tip down -> Barrel hold */
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_NONE, &in_range, &inverted) != M80_FLAG_IN_RANGE) return 29;
    pr = 500;
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_BARREL, &in_range, &inverted) != (M80_FLAG_TIP | M80_FLAG_IN_RANGE | M80_FLAG_BARREL)) return 30;
    /* 2. Switch to Eraser while in range -> must emit 1-frame OOR break (flags=0, pr=0) */
    pr = 500;
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_ERASER, &in_range, &inverted) != 0U || pr != 0U || in_range != 0 || inverted != 1) return 31;
    /* 3. Next frame enters Inverted hover (InRange|Invert) */
    pr = 0;
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_ERASER, &in_range, &inverted) != (M80_FLAG_IN_RANGE | M80_FLAG_INVERT)) return 32;
    /* 4. Eraser contact emits InRange|Invert|Eraser (and Tip MUST be 0) */
    pr = 1200;
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_ERASER, &in_range, &inverted) != (M80_FLAG_IN_RANGE | M80_FLAG_INVERT | M80_FLAG_ERASER)) return 33;
    /* 5. Releasing Eraser while in range emits 1-frame OOR break back to normal pen */
    pr = 0;
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_NONE, &in_range, &inverted) != 0U || in_range != 0 || inverted != 0) return 34;
    if (m80_pen_compose_flags(1, &pr, M80_PEN_MOD_NONE, &in_range, &inverted) != M80_FLAG_IN_RANGE) return 35;

    /* 6. M80p scan holdoff & Pen Tablet continuous hover resilience */
    /* Dedicated Pen Tablet mode keeps M80p scan ON even when BLE deadline == 0 */
    if (!m80_pen_scan_wanted(1, 1, 0, 5000, 0)) return 36;
    /* Suppressed / Touchpad mode turns M80p scan OFF */
    if (m80_pen_scan_wanted(0, 0, 1, 5000, 9000)) return 37;
    /* Touchscreen mode holds M80p scan while in-range or before scan_deadline, then restores finger scan */
    if (!m80_pen_scan_wanted(1, 0, 0, 5000, 8000)) return 38;
    if (!m80_pen_scan_wanted(1, 0, 1, 9000, 8000)) return 39;
    if (m80_pen_scan_wanted(1, 0, 0, 9000, 8000)) return 40;
    /* Pen Tablet active hover survives BLE report 5 pause without dropping out */
    if (m80_pen_effective_deadline(1, 1, 100, 4950, 5000, 1000) <= 5000) return 41;
    /* Pen Tablet brief lift/dip (<2s after last valid pen frame) re-acquires seamlessly even if BLE paused */
    if (m80_pen_effective_deadline(1, 0, 100, 4000, 5000, 1000) <= 5000) return 42;
    /* Cold entry (>2s idle) and Touchscreen mode keep strict BLE gate for palm rejection */
    if (m80_pen_effective_deadline(1, 0, 100, 2000, 5000, 1000) != 100) return 43;
    if (m80_pen_effective_deadline(1, 0, 100, 0, 5000, 1000) != 100) return 44;
    if (m80_pen_effective_deadline(0, 0, 100, 4950, 5000, 1000) != 100) return 45;
    /* Timeout range-out suppressed while M80p frames are fresh (<100ms), fires when silent */
    if (m80_pen_should_timeout_range(1, 100, 4950, 5000, 1000)) return 46;
    if (!m80_pen_should_timeout_range(1, 100, 4800, 5000, 1000)) return 47;
    if (!m80_pen_should_timeout_range(0, 100, 4990, 5000, 1000)) return 48;
    /* In-range m80_track_pen bridges a 35ms single-axis dip without spurious lift (48ms in-range window) */
    history = (struct m80_axis_history){0};
    if (!m80_track_pen(&history, frame, sizeof(frame), 1, 10000, 1000, 1000, &x, &y, signal)) return 49;
    frame[vertical] = frame[vertical + 1] = 0; /* single-axis dip */
    if (!m80_track_pen(&history, frame, sizeof(frame), 1, 10000, 1035, 1000, &x, &y, signal)) return 50;
    if (m80_track_pen(&history, frame, sizeof(frame), 1, 10000, 1055, 1000, &x, &y, signal)) return 51;
    /* Pen Tablet split gate (85 local hold / 145 full-ROI acquire) tracks 88..170 high hover while rejecting 20..70 noise */
    if (m80_pen_signal_gate(0, 1) != 200 || m80_pen_signal_gate(0, 0) != 260) return 52;
    if (m80_pen_signal_gate(1, 1) != 85 || m80_pen_signal_gate(1, 0) != 145) return 53;
    uint8_t hi_hover[5417] = {0};
    hi_hover[257 + 0x38] = 0x1d;
    hi_hover[vertical] = 155; hi_hover[horizontal] = 175;
    history = (struct m80_axis_history){0};
    if (m80_track_pen(&history, hi_hover, sizeof(hi_hover), 0, 10000, 1000, 1000, &x, &y, signal)) return 54;
    if (!m80_track_pen_gated(&history, hi_hover, sizeof(hi_hover), 0, m80_pen_signal_gate(1, 0), 10000, 1000, 1000, &x, &y, signal)) return 55;
    hi_hover[vertical] = 88; hi_hover[horizontal] = 106;
    if (!m80_track_pen_gated(&history, hi_hover, sizeof(hi_hover), 1, m80_pen_signal_gate(1, 1), 10000, 1004, 1000, &x, &y, signal)) return 56;
    hi_hover[vertical] = 58; hi_hover[horizontal] = 70;
    if (m80_track_pen_gated(&history, hi_hover, sizeof(hi_hover), 0, m80_pen_signal_gate(1, 0), 10000, 1100, 1000, &x, &y, signal)) return 57;
    /* All-negative plane must NEVER default to peak=0 / (0, 0) corner! */
    uint8_t neg_plane[960];
    for (int i = 0; i < 480; ++i) { neg_plane[2*i] = 0xCE; neg_plane[2*i+1] = 0xFF; } /* -50 */
    if (m80_axis(neg_plane, 60, 1, 30479, 85, signal) >= 0) return 58;
    /* Single-frame corner teleport glitch rejected while consecutive real jump passes */
    hf = (struct m80_hover_filter){0};
    x = 15000; y = 10000;
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    x = 0; y = 0; /* single-frame corner noise spike -> held at (15000, 10000) */
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x != 15000 || y != 10000) return 59;
    x = 15050; y = 10020; /* back to real pen -> glitch completely ignored */
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x < 14900 || x > 15100) return 60;
    x = 22000; y = 15000; /* 2-frame real jump: frame 1 held, frame 2 accepted */
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x > 16000) return 61;
    x = 22100; y = 15050;
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x < 19000) return 62;
    /* Local-window pen lock: left hand touching top-left (stronger coupled peak=600)
     * MUST NOT hijack an actively tracked hovering pen at center/right (peak=200)! */
    uint8_t palm_frame[5417] = {0};
    palm_frame[257 + 0x38] = 0x1d;
    palm_frame[vertical] = 200; palm_frame[horizontal] = 220; /* real pen at (col=48, row=10) */
    history = (struct m80_axis_history){0};
    if (!m80_track_pen_gated(&history, palm_frame, sizeof(palm_frame), 0, 175, 10000, 1000, 1000, &x, &y, signal)) return 63;
    uint16_t pen_x0 = x, pen_y0 = y;
    /* Now inject a HUGE coupled left-hand finger spike at top-left (col=1, row=38, value=700) */
    const size_t tl_v = tip + 2*(12*38 + 7);
    const size_t tl_h = tip + 960 + 2*(60*4 + 1);
    palm_frame[tl_v] = (uint8_t)(700 & 0xFF); palm_frame[tl_v + 1] = (uint8_t)(700 >> 8);
    palm_frame[tl_h] = (uint8_t)(700 & 0xFF); palm_frame[tl_h + 1] = (uint8_t)(700 >> 8);
    if (!m80_track_pen_gated(&history, palm_frame, sizeof(palm_frame), 1, 125, 10000, 1004, 1000, &x, &y, signal)) return 64;
    if (x != pen_x0 || y != pen_y0) return 65; /* Pen stayed locked on real stylus, ignored left hand! */
    /* Single-frame 2400-unit vertical micro-teleport glitch rejected without twitching */
    hf = (struct m80_hover_filter){0};
    x = 15000; y = 10000;
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    x = 15000; y = 7600;
    m80_smooth_hover(&hf, 1, 0, &x, &y);
    if (x != 15000 || y != 10000) return 66;
    /* Active-area ROI exclusion: 50% 16:9 box excludes resting right palm at bottom-right
     * (col=55, row=2, strength=700) even during cold acquire or 1-frame pen dip! */
    int rx0 = 0, rx1 = 59, ry0 = 0, ry1 = 39;
    nvt_pen_active_roi(7282, 50, 3, &rx0, &rx1, &ry0, &ry1);
    if (rx0 < 10 || rx1 > 50 || ry0 < 6 || ry1 > 33) return 67;
    uint8_t br_palm[5417] = {0};
    br_palm[257 + 0x38] = 0x1d;
    const size_t br_v = tip + 2*(12*2 + 7);
    const size_t br_h = tip + 960 + 2*(60*4 + 55);
    br_palm[br_v] = (uint8_t)(700 & 0xFF); br_palm[br_v + 1] = (uint8_t)(700 >> 8);
    br_palm[br_h] = (uint8_t)(700 & 0xFF); br_palm[br_h + 1] = (uint8_t)(700 >> 8);
    history = (struct m80_axis_history){0};
    if (m80_track_pen_roi(&history, br_palm, sizeof(br_palm), 0, 85, 145,
                          rx0, rx1, ry0, ry1, 10000, 1000, 1000, &x, &y, signal)) return 68;
    /* Now place real pen at center (col=30, row=20) + resting bottom-right palm:
     * tracks pen cleanly, then on 1-frame pen dip + weak knuckle (110) inside ROI,
     * split local(85)/full(145) gate refuses to hijack onto knuckle or bottom-right palm! */
    const size_t ctr_v = tip + 2*(12*20 + 7);
    const size_t ctr_h = tip + 960 + 2*(60*4 + 30);
    br_palm[ctr_v] = 200; br_palm[ctr_h] = 220;
    if (!m80_track_pen_roi(&history, br_palm, sizeof(br_palm), 0, 85, 145,
                           rx0, rx1, ry0, ry1, 10000, 1004, 1000, &x, &y, signal)) return 69;
    uint16_t cx0 = x, cy0 = y;
    br_palm[ctr_v] = 0; br_palm[ctr_h] = 0; /* 1-frame pen dip */
    const size_t kn_v = tip + 2*(12*10 + 7);
    const size_t kn_h = tip + 960 + 2*(60*4 + 44);
    br_palm[kn_v] = 110; br_palm[kn_h] = 110; /* weak knuckle inside ROI (< 145 full_gate) */
    if (!m80_track_pen_roi(&history, br_palm, sizeof(br_palm), 1, 85, 145,
                           rx0, rx1, ry0, ry1, 10000, 1008, 1000, &x, &y, signal)) return 70;
    if (x != cx0 || y != cy0) return 71; /* Held steady at center, ZERO jump! */
    return 0;
}
