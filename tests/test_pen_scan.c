#include <assert.h>
#include <stdio.h>
#include <string.h>
#include "../src/NvtProtocol.h"

struct trace {
    unsigned enable, select, disable, chg_on, chg_off;
    int fail_select, fail_disable;
};

static int transfer(void *ctx, const uint8_t *tx, uint8_t *rx, size_t len) {
    struct trace *t = ctx;
    if (rx) {
        memset(rx, 0, len); /* Cleared HOST_CMD acknowledges the write. */
        if (tx[0] == NVT_EVENT_FWINFO) rx[3] = 0xff;
    } else if (tx[0] == (0x80 | NVT_EVENT_HOST_CMD)) {
        if (len == 6 && tx[1] == 0xbf && tx[2] == 0x04) {
            if (tx[4]) ++t->enable;
            else { ++t->disable; return t->fail_disable; }
        } else if (len == 3 && tx[1] == 0x7b && tx[2] == 1) {
            ++t->select;
            return t->fail_select;
        } else if (len == 3 && tx[1] == 0x53 && tx[2] == 0) {
            ++t->chg_on;
        } else if (len == 3 && tx[1] == 0x51 && tx[2] == 0) {
            ++t->chg_off;
        }
    }
    return 0;
}

int main(void) {
    struct trace t = {0};
    struct nvt_map map = {.event_buf = 0x11c400};
    struct nvt_bus bus = {.ctx = &t, .xfer = transfer};
    uint8_t tx[128], rx[128];
    struct nvt_chip c = {.bus = &bus, .map = &map, .scratch = tx, .rxbuf = rx};
    struct nvt_fw_info info;
    assert(nvt_start_scanning(&c, &info) == 0);
    assert(nvt_sync_pen_scan(&c, 0) == 0);
    assert(t.enable == 0 && t.select == 0 && t.disable == 1);
    assert(nvt_sync_pen_scan(&c, 1) == 0 && c.pen_scan == NVT_PEN_ON);
    assert(nvt_sync_pen_scan(&c, 1) == 0 && t.enable == 1 && t.select == 1);
    assert(nvt_sync_pen_scan(&c, 0) == 0 && c.pen_scan == NVT_PEN_OFF);
    assert(t.disable == 2);
    t.fail_select = 1;
    assert(nvt_sync_pen_scan(&c, 1) != 0 && c.pen_scan == NVT_PEN_OFF);
    assert(t.disable == 3);
    t.fail_disable = 1;
    assert(nvt_sync_pen_scan(&c, 1) != 0 && c.pen_scan == NVT_PEN_UNKNOWN);
    t.fail_disable = 0;
    assert(nvt_sync_pen_scan(&c, 0) == 0 && c.pen_scan == NVT_PEN_OFF);
    t.fail_select = 0;
    assert(nvt_sync_pen_scan(&c, 1) == 0);
    unsigned enables = t.enable, selects = t.select;
    assert(nvt_start_scanning(&c, &info) == 0 && c.pen_scan == NVT_PEN_OFF);
    assert(t.enable == enables && t.select == selects);
    assert(nvt_set_charger_mode(&c, 1) == 0 && t.chg_on == 1 && t.chg_off == 0);
    assert(nvt_set_charger_mode(&c, 0) == 0 && t.chg_on == 1 && t.chg_off == 1);
    puts("Pen scan protocol tests passed.");
    return 0;
}
