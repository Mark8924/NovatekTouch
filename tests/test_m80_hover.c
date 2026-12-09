#include "../src/M80pHover.h"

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
    return 0;
}
