/* SPDX-License-Identifier: Apache-2.0
 * M80p tip plane layout from ianchb/xiaomi-sheng-thp (nvt_stylus.cpp).
 * Integer-only hover estimator. Contact and pressure are separate BLE data.
 */
#pragma once
#include <stdint.h>
#include <stddef.h>

static int m80_sample(const uint8_t *p, int index) {
    return (int16_t)((unsigned)p[2*index] | ((unsigned)p[2*index+1] << 8));
}

/* sheng electrode centers and M80p tipCoordinate profile, from nvt_stylus.cpp. */
static const uint16_t m80_centers40[40] = {
    26,78,130,182,234,286,338,390,442,494,546,598,650,702,754,806,856,906,956,1006,
    1056,1106,1156,1206,1256,1306,1356,1406,1456,1506,1556,1606,1656,1706,1756,1806,1856,1906,1956,2006
};
static const uint16_t m80_centers60[60] = {
    25,75,125,175,225,275,325,375,425,476,528,580,632,684,736,788,840,892,944,996,
    1048,1099,1149,1199,1249,1299,1349,1399,1449,1499,1549,1599,1649,1699,1749,1799,1849,1899,1949,2000,
    2052,2104,2156,2208,2260,2312,2364,2416,2468,2520,2572,2623,2673,2723,2773,2823,2873,2923,2973,3023
};

static int m80_tip_position(const int *axis, int nodes, int peak, int floor) {
    const uint16_t *centers = nodes == 40 ? m80_centers40 : m80_centers60;
    int center = 10 * centers[peak];
    int height = axis[peak] - floor;
    if (peak == 0 || peak + 1 == nodes) {
        int neighbour = axis[peak == 0 ? 1 : nodes-2] - floor;
        int magnitude = neighbour < 0 ? -neighbour : neighbour;
        if (magnitude == 0) magnitude = 1;
        int correction = (int)(40LL * (height - magnitude) / magnitude);
        if (correction > 500) correction = 500;
        return peak == 0 ? center + 250 - correction : center - 250 + correction;
    }
    int left = axis[peak-1] - floor;
    int right = axis[peak+1] - floor;
    int strong = left > right ? left : right;
    int weak = left > right ? right : left;
    int far_index = peak + (left > right ? -2 : 2);
    int64_t far;
    if (far_index >= 0 && far_index < nodes) {
        far = axis[far_index] - floor;
    } else {
        far = (int64_t)right * left / height;
        if (strong < far && far != 0) far = (int64_t)strong * strong / far;
    }
    /* M80p slope 5 on both axes; use wide intermediates for signed samples. */
    int64_t denominator = (5LL*(weak-height) + 11LL*(far-strong)) / 8;
    int64_t displacement = denominator ? 500LL*(left-right) / denominator : 0;
    if (displacement < -250) displacement = -250;
    if (displacement > 250) displacement = 250;
    /* Scale the fractional pitch to the local gap so the two cells meet
     * at exactly the same midpoint even in the 52-unit parts of the map. */
    int gap = displacement >= 0 ? centers[peak+1] - centers[peak] : centers[peak] - centers[peak-1];
    return center + (int)(displacement * gap / 50);
}

/* Combine neighboring lines as in selectRows/selectColumns on sheng, then
 * remove their common-mode offset before interpolating near the peak. */
static int m80_axis(const uint8_t *plane, int nodes, int stride, int limit, int gate, int *signal) {
    int best = 0, best_index = 0;
    for (int i = 0; i < 480; ++i) {
        int value = m80_sample(plane, i);
        if (value > best) { best = value; best_index = i; }
    }
    int peak = stride == 1 ? best_index % nodes : best_index / stride;
    int base = best_index - peak * stride;
    int line_step = stride == 1 ? nodes : 1;
    int line = base / line_step;
    int lines = 480 / nodes;
    int interior = line > 0 && line + 1 < lines;
    int both = interior && (peak == 0 || peak + 1 == nodes);
    int adjacent = (line + 1 == lines || (interior &&
        m80_sample(plane, best_index - line_step) > m80_sample(plane, best_index + line_step)))
        ? -line_step : line_step;
    int combine = m80_sample(plane, best_index + adjacent) > best / 6;
    int axis[60];
    peak = 0;
    for (int n = 0; n < nodes; ++n) {
        int index = base + n * stride;
        int value = m80_sample(plane, index);
        if (both) value += m80_sample(plane, index - line_step) + m80_sample(plane, index + line_step);
        else if (combine) value += m80_sample(plane, index + adjacent) - value / 6;
        axis[n] = value;
        if (value > axis[peak]) peak = n;
    }
    best = axis[peak];
    int sum = 0, count = 0;
    for (int n = 0; n < nodes; ++n) {
        if (n < peak - 3 || n > peak + 3) {
            sum += axis[n];
            ++count;
        }
    }
    int floor = sum / count;
    int energy = 0;
    for (int k = -1; k <= 1; ++k) {
        if (peak + k < 0 || peak + k >= nodes) continue;
        int weight = axis[peak+k] - floor;
        if (weight > 0) energy += weight;
    }
    *signal = energy;
    if (best <= floor || energy < gate) return -1;
    int position = m80_tip_position(axis, nodes, peak, floor);
    return position < 0 ? 0 : position > limit ? limit : position;
}

static unsigned m80_axes(const uint8_t *frame, size_t len, int in_range,
                     uint16_t *x, uint16_t *y, int signal[2]) {
    const size_t first = 257 + 0x40 + 36;
    if (len < first + 1920 || frame[257 + 0x38] != 0x1d) return 0;
    int gate = in_range ? 200 : 260;
    int vertical = m80_axis(frame + first, 40, 12, 20319, gate, &signal[0]);
    int horizontal = m80_axis(frame + first + 960, 60, 1, 30479, gate, &signal[1]);
    if (horizontal >= 0) *x = (uint16_t)horizontal;
    if (vertical >= 0) *y = (uint16_t)(20319 - vertical);
    return (horizontal >= 0 ? 1U : 0U) | (vertical >= 0 ? 2U : 0U);
}

struct m80_axis_history {
    uint64_t x_time, y_time;
    uint64_t prev_x_time, prev_y_time;
    uint16_t x, y;
    uint16_t prev_x, prev_y;
    uint64_t output_time;
    uint16_t output_x, output_y;
    unsigned valid;
};

/* Align both axes to the most recent instant observed on both. Repeated
 * updates on the faster axis must not move the pen past that instant. */
static uint16_t m80_at_time(uint16_t previous, uint16_t latest, uint64_t start,
                            uint64_t end, uint64_t target) {
    if (target >= end) return latest;
    if (target <= start) return previous;
    int64_t movement = (int)latest - (int)previous;
    return (uint16_t)(previous + movement * (int64_t)(target-start) / (int64_t)(end-start));
}

/* Each axis expires independently, even if the other keeps arriving. */
static int m80_merge_axes(struct m80_axis_history *h, unsigned mask, uint16_t *x,
                          uint16_t *y, uint64_t now, uint64_t window) {
    int continuing = h->valid == 3U && now - h->x_time <= window && now - h->y_time <= window;
    if (mask & 1U) {
        int recent = (h->valid & 1U) && now - h->x_time <= window;
        h->prev_x = recent ? h->x : *x;
        h->prev_x_time = recent ? h->x_time : now;
        h->x = *x;
        h->x_time = now;
    }
    if (mask & 2U) {
        int recent = (h->valid & 2U) && now - h->y_time <= window;
        h->prev_y = recent ? h->y : *y;
        h->prev_y_time = recent ? h->y_time : now;
        h->y = *y;
        h->y_time = now;
    }
    h->valid |= mask;
    if (now - h->x_time > window) h->valid &= ~1U;
    if (now - h->y_time > window) h->valid &= ~2U;
    if (h->valid != 3U) return 0;
    uint64_t target = h->x_time < h->y_time ? h->x_time : h->y_time;
    if (!continuing || target != h->output_time) {
        h->output_x = m80_at_time(h->prev_x, h->x, h->prev_x_time, h->x_time, target);
        h->output_y = m80_at_time(h->prev_y, h->y, h->prev_y_time, h->y_time, target);
        h->output_time = target;
    }
    *x = h->output_x;
    *y = h->output_y;
    return 1;
}

/* Only a real BLE report 5 may renew this deadline. Finger coupling can
 * produce two convincing peaks even when there is no pen on the tablet. */
static int m80_track_pen(struct m80_axis_history *h, const uint8_t *frame,
                         size_t len, int in_range, uint64_t deadline, uint64_t now,
                         uint64_t hz, uint16_t *x, uint16_t *y, int signal[2]) {
    if (now >= deadline) {
        h->valid = 0;
        return 0;
    }
    unsigned axes = m80_axes(frame, len, in_range, x, y, signal);
    return m80_merge_axes(h, axes, x, y, now, hz * 24 / 1000);
}
