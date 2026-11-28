/*
 * WinNovatekTouch.c - Mainline-grade Interrupt-Driven Novatek NT36532E GENI SPI
 * Multi-Touch THP HIDClass Minidriver for Xiaomi Pad 6S Pro (sheng, 30480x20320).
 *
 * Architecture (ZERO polling):
 *   - Registers as a real Windows HIDClass minidriver (DevicesArePolled = FALSE).
 *   - Connects hardware IRQ via IoConnectInterruptEx (GPIO 25 / QUP1 SPI).
 *   - Uses full NvtProtocol (nvt_identify, nvt_start_scanning, nvt_peek_frame_header,
 *     nvt_read_frame, nvt_frame_matrix) over QUP1 GENI SPI.
 *   - Processes 40x60 capacitance matrix via NvtTouchCore (adaptive low-pass,
 *     palm rejection, 12-slot tracking) and emits full 10-contact parallel
 *     Windows Precision Touchscreen HID reports on hardware IRQ.
 */
#include "win_hid_irq.h"
#include "sm8550_mmio.h"
#include "sm8550_tlmm.h"
#include "sm8550_qup_clocks.h"
#include "win_file_log.h"
#include "GeniSpi.h"
#include "SmmuBypass.h"
#include "TouchBoard.h"
#include "NvtProtocol.h"
#include "NvtTouchCore.h"

#define NVT_DMA_BYTES           (64U * 1024U)
#define NVT_WRAPPER_SIZE        0x2000U
#define NVT_FIRMWARE_TAG        0x46544E57U

#define NVT_VENDOR_ID           0x0603U
#define NVT_PRODUCT_ID          0x3653U
#define NVT_REPORT_ID_TOUCH     0x01U
#define NVT_MAX_REPORT_CONTACTS 10U

#pragma pack(push, 1)
typedef struct _NVT_HID_CONTACT {
    uint8_t  flags;         /* bit 0 = tip switch, bit 1 = in-range */
    uint8_t  contact_id;
    uint16_t x;             /* 0 .. 30480 */
    uint16_t y;             /* 0 .. 20320 */
} NVT_HID_CONTACT;

typedef struct _NVT_HID_TOUCH_REPORT {
    uint8_t         report_id;
    NVT_HID_CONTACT contacts[NVT_MAX_REPORT_CONTACTS];
    uint8_t         contact_count;
} NVT_HID_TOUCH_REPORT;
#pragma pack(pop)

#define HID_FINGER_ITEM \
    0x05, 0x0D, 0x09, 0x22, 0xA1, 0x02, \
    0x09, 0x42, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x01, 0x81, 0x02, \
    0x09, 0x32, 0x81, 0x02, \
    0x75, 0x06, 0x95, 0x01, 0x81, 0x03, \
    0x09, 0x51, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x01, 0x81, 0x02, \
    0x05, 0x01, 0x09, 0x30, 0x15, 0x00, 0x26, 0x0F, 0x77, 0x35, 0x00, 0x46, 0x0F, 0x77, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, \
    0x09, 0x31, 0x15, 0x00, 0x26, 0x5F, 0x4F, 0x35, 0x00, 0x46, 0x5F, 0x4F, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, \
    0xC0

static const uint8_t g_NvtHidReportDesc[] = {
    0x05, 0x0D,             /* Usage Page (Digitizers) */
    0x09, 0x04,             /* Usage (Touch Screen) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_TOUCH,
    HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM,
    HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM,
    0x05, 0x0D,
    0x09, 0x54,             /*   Usage (Contact Count) */
    0x15, 0x00, 0x25, NVT_MAX_REPORT_CONTACTS,
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,
    0x09, 0x55,             /*   Usage (Contact Count Maximum Feature) */
    0xB1, 0x02,
    0xC0
};

static const HID_DESCRIPTOR g_NvtHidDesc = {
    sizeof(HID_DESCRIPTOR), 0x21, 0x0100, 0x00, 0x01,
    { { 0x22, (USHORT)sizeof(g_NvtHidReportDesc) } }
};

typedef struct _NVT_DEV_EXT {
    volatile void *gcc_va;
    volatile void *tlmm_va;
    volatile void *spi_va;
    volatile void *wrapper_va;
    uint8_t       *dma_buffer;
    struct geni_spi spi;
    PKINTERRUPT    irq_obj;
    KDPC           irq_dpc;
    PIO_WORKITEM   work_item;
    HID_READ_SLOT  read;
    EX_RUNDOWN_REF work_rundown;
    volatile LONG  work_queued;
    struct nvt_bus  bus;
    struct nvt_chip chip;
    struct nvt_fw_info fw_info;
    struct nvt_touch_core *core;
    uint8_t       *scratch_buf;
    uint8_t       *rx_buf;
    uint8_t       *frame_buf;
    int16_t       *matrix_buf;
    unsigned       last_counter;
    unsigned       diag_frames;
    int            prev_count;
    NVT_HID_CONTACT prev_contacts[NVT_MAX_REPORT_CONTACTS];
} NVT_DEV_EXT;

static NVT_DEV_EXT *get_ext(PDEVICE_OBJECT Dev) {
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    return (NVT_DEV_EXT *)h->MiniDeviceExtension;
}

static volatile void *nvt_map(uint64_t address, size_t size) {
    PHYSICAL_ADDRESS physical = { .QuadPart = (LONGLONG)address };
    return MmMapIoSpace(physical, size, MmNonCached);
}

static uint32_t nvt_reg_read(void *ctx, unsigned offset) {
    return mmio_read32(ctx, offset);
}

static void nvt_reg_write(void *ctx, unsigned offset, uint32_t value) {
    mmio_write32(ctx, offset, value);
}

static void nvt_win_delay_us(void *ctx, unsigned us) {
    (void)ctx;
    KeStallExecutionProcessor(us);
}

static int nvt_win_spi_xfer(void *ctx, const uint8_t *tx, uint8_t *rx, size_t len) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)ctx;
    return geni_spi_transfer(&ext->spi, tx, rx, len, 0) == 0 ? 0 : NVT_ERR_BUS;
}

static void nvt_win_delay_ms(void *ctx, unsigned ms) {
    (void)ctx;
    ws_sleep_ms(ms);
}

static void nvt_cache_range(void *p, size_t len, int op) {
    uint64_t ctr = 0;
    __asm__ volatile("mrs %0, ctr_el0" : "=r"(ctr));
    size_t line = (size_t)4U << ((ctr >> 16) & 15U);
    uintptr_t a = (uintptr_t)p & ~(line - 1U);
    uintptr_t end = (uintptr_t)p + len;
    for (; a < end; a += line) {
        if (op == 0)      __asm__ volatile("dc cvac, %0"  :: "r"(a) : "memory");
        else if (op == 1) __asm__ volatile("dc civac, %0" :: "r"(a) : "memory");
        else              __asm__ volatile("dc ivac, %0"  :: "r"(a) : "memory");
    }
    __asm__ volatile("dsb sy" ::: "memory");
}
static void nvt_dma_clean(void *ctx, void *p, size_t len)      { (void)ctx; nvt_cache_range(p, len, 0); }
static void nvt_dma_clean_inval(void *ctx, void *p, size_t len){ (void)ctx; nvt_cache_range(p, len, 1); }
static void nvt_dma_inval(void *ctx, void *p, size_t len)      { (void)ctx; nvt_cache_range(p, len, 2); }

static BOOLEAN nvt_prepare_dma(NVT_DEV_EXT *ext) {
    PHYSICAL_ADDRESS zero = { .QuadPart = 0 };
    PHYSICAL_ADDRESS highest = { .QuadPart = 0xFFFFFFFFLL };
    /* Match TouchProbe.cpp: Normal Cached RAM + explicit dc cvac/civac/ivac behind SMMU bypass bank */
    ext->dma_buffer = MmAllocateContiguousMemorySpecifyCache(2U * NVT_DMA_BYTES,
                                                             zero, highest, zero, MmCached);
    if (!ext->dma_buffer)
        return FALSE;

    uint64_t physical = (uint64_t)MmGetPhysicalAddress(ext->dma_buffer).QuadPart;
    volatile void *smmu = nvt_map(TB_APPS_SMMU_BASE, TB_APPS_SMMU_SIZE);
    if (!physical || !smmu) {
        if (smmu)
            MmUnmapIoSpace((PVOID)smmu, TB_APPS_SMMU_SIZE);
        return FALSE;
    }

    struct smmu_io io = { (void *)smmu, nvt_reg_read, nvt_reg_write };
    struct smmu_plan plan = smmu_plan_bypass(&io, TB_QUP_SMMU_SID, physical, 2U * NVT_DMA_BYTES);
    const char *error = smmu_configure_bypass(&io, &plan, TB_QUP_SMMU_SID);
    MmUnmapIoSpace((PVOID)smmu, TB_APPS_SMMU_SIZE);
    if (error)
        return FALSE;

    ext->spi.use_dma = 1;
    ext->spi.dma.ctx = ext;
    ext->spi.dma.tx_virt = ext->dma_buffer;
    ext->spi.dma.rx_virt = ext->dma_buffer + NVT_DMA_BYTES;
    ext->spi.dma.tx_phys = physical;
    ext->spi.dma.rx_phys = physical + NVT_DMA_BYTES;
    ext->spi.dma.size = NVT_DMA_BYTES;
    ext->spi.dma.clean = nvt_dma_clean;
    ext->spi.dma.clean_inval = nvt_dma_clean_inval;
    ext->spi.dma.inval = nvt_dma_inval;
    return TRUE;
}

static BOOLEAN nvt_prepare_spi(NVT_DEV_EXT *ext) {
    ext->spi_va = nvt_map(TB_SE_BASE, TB_SE_SIZE);
    ext->wrapper_va = nvt_map(TB_QUP_WRAPPER_BASE, NVT_WRAPPER_SIZE);
    if (!ext->spi_va || !ext->wrapper_va)
        return FALSE;

    ext->spi = (struct geni_spi){0};
    ext->spi.se = (struct geni_io){ (void *)ext->spi_va, nvt_reg_read, nvt_reg_write, nvt_win_delay_us };
    ext->spi.wrapper = (struct geni_io){ (void *)ext->wrapper_va, nvt_reg_read, nvt_reg_write, nvt_win_delay_us };
    ext->spi.poll_limit = 100000;
    ext->spi.poll_only = 2;
    if (geni_spi_read_info(&ext->spi) || ext->spi.info.protocol != GENI_PROTO_SPI)
        return FALSE;
    if (ext->spi.info.fifo_disabled && !nvt_prepare_dma(ext))
        return FALSE;
    if (geni_spi_init(&ext->spi))
        return FALSE;

    uint64_t rates[TB_DFS_LEVELS];
    for (unsigned level = 0; level < TB_DFS_LEVELS; ++level) {
        uint32_t cfg = mmio_read32(ext->gcc_va, TB_S4_RCG + TB_RCG_PERF_CFG(level));
        uint32_t m = mmio_read32(ext->gcc_va, TB_S4_RCG + TB_RCG_PERF_M(level));
        uint32_t n = mmio_read32(ext->gcc_va, TB_S4_RCG + TB_RCG_PERF_N(level));
        rates[level] = tb_dfs_level_hz(cfg, m, n);
    }
    struct tb_clock_choice choice = {0};
    return tb_choose_clock(rates, TB_DFS_LEVELS, ext->spi.oversampling, TB_SPI_DEFAULT_HZ, &choice) == 0
        && geni_spi_set_clock(&ext->spi, TB_SPI_DEFAULT_HZ, (unsigned)choice.sclk_hz, choice.level) == 0
        && geni_spi_setup(&ext->spi, TB_SPI_MODE, 0) == 0;
}

static NTSTATUS nvt_load_firmware(NVT_DEV_EXT *ext) {
    static const WCHAR path[] = L"\\SystemRoot\\System32\\drivers\\novatek_nt36532_n81a_fw_csot.bin";
    uint8_t *image;
    size_t size;
    NTSTATUS status = ws_read_file_alloc(path, NVT_FIRMWARE_TAG, &image, &size);
    if (!NT_SUCCESS(status))
        return status;

    struct nvt_fw firmware;
    int result = nvt_fw_parse(&firmware, image, size);
    if (!result)
        result = nvt_identify(&ext->chip);
    if (!result) {
        ext->chip.reset_retries = 60;
        result = nvt_download_firmware(&ext->chip, &firmware);
    }
    ExFreePoolWithTag(image, NVT_FIRMWARE_TAG);
    if (result)
        return STATUS_UNSUCCESSFUL;

    result = nvt_start_scanning(&ext->chip, &ext->fw_info);
    return result == 0 || result == NVT_ERR_FW ? STATUS_SUCCESS : STATUS_UNSUCCESSFUL;
}

static void nvt_append_i32(char *dst, size_t *pos, size_t cap, int v) {
    char tmp[16];
    size_t n = 0;
    if (v < 0) {
        if (*pos + 1 < cap) dst[(*pos)++] = '-';
        v = -v;
    }
    if (v == 0) tmp[n++] = '0';
    else while (v > 0 && n < sizeof(tmp)) { tmp[n++] = (char)('0' + (v % 10)); v /= 10; }
    while (n > 0 && *pos + 1 < cap) dst[(*pos)++] = tmp[--n];
}

static void nvt_append_str(char *dst, size_t *pos, size_t cap, const char *s) {
    while (*s && *pos + 1 < cap) dst[(*pos)++] = *s++;
}

static VOID NvtReadFrame(NVT_DEV_EXT *ext) {
    uint8_t peek[NVT_THP_PEEK_LEN];
    if (nvt_peek_frame_header(&ext->chip, peek) != 0) return;
    if (!nvt_peek_valid(peek)) return;
    unsigned cnt = nvt_peek_counter(peek);
    if (cnt == ext->last_counter) return;
    if (nvt_read_frame(&ext->chip, ext->frame_buf) != 0) return;
    if (!nvt_frame_header_valid(ext->frame_buf)) return;
    ext->last_counter = cnt;

    /* Match TouchProbe.cpp: pass actual frame type and drop non-2/4 frames */
    unsigned ftype = nvt_frame_type(ext->frame_buf);
    if (ftype != 2U && ftype != 4U) return;
    nvt_frame_matrix(ext->frame_buf, ext->matrix_buf);

    struct nvt_contact contacts[NVT_SLOTS];
    int n = nvt_touch_process(ext->core, ext->matrix_buf, ftype, contacts, NVT_SLOTS);
    if (ext->diag_frames < 8U || (n > 0 && ext->diag_frames < 20U)) {
        int mn = ext->matrix_buf[0], mx = ext->matrix_buf[0];
        for (int q = 1; q < NVT_NODES; q++) {
            if (ext->matrix_buf[q] < mn) mn = ext->matrix_buf[q];
            if (ext->matrix_buf[q] > mx) mx = ext->matrix_buf[q];
        }
        char line[128];
        size_t pos = 0;
        nvt_append_str(line, &pos, sizeof(line), "F#");
        nvt_append_i32(line, &pos, sizeof(line), (int)ext->diag_frames);
        nvt_append_str(line, &pos, sizeof(line), " t=");
        nvt_append_i32(line, &pos, sizeof(line), (int)ftype);
        nvt_append_str(line, &pos, sizeof(line), " ref=");
        nvt_append_i32(line, &pos, sizeof(line), ext->core->have_reference);
        nvt_append_str(line, &pos, sizeof(line), " mn=");
        nvt_append_i32(line, &pos, sizeof(line), mn);
        nvt_append_str(line, &pos, sizeof(line), " mx=");
        nvt_append_i32(line, &pos, sizeof(line), mx);
        nvt_append_str(line, &pos, sizeof(line), " n=");
        nvt_append_i32(line, &pos, sizeof(line), n);
        if (n > 0) {
            nvt_append_str(line, &pos, sizeof(line), " xy=");
            nvt_append_i32(line, &pos, sizeof(line), contacts[0].x);
            nvt_append_str(line, &pos, sizeof(line), ",");
            nvt_append_i32(line, &pos, sizeof(line), contacts[0].y);
        }
        nvt_append_str(line, &pos, sizeof(line), "\r\n");
        line[pos] = 0;
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
        ext->diag_frames++;
    }
    if (n < 0) return;
    if (n > (int)NVT_MAX_REPORT_CONTACTS) n = (int)NVT_MAX_REPORT_CONTACTS;

    /* Build WHLK-compliant parallel report: active contacts (Tip=1) + lifted previous contacts (Tip=0) */
    NVT_HID_TOUCH_REPORT rep_local;
    for (size_t i = 0; i < sizeof(rep_local); i++) ((uint8_t *)&rep_local)[i] = 0;
    rep_local.report_id = NVT_REPORT_ID_TOUCH;
    int out_n = 0;

    for (int i = 0; i < n && out_n < (int)NVT_MAX_REPORT_CONTACTS; i++) {
        int cx = contacts[i].x < 0 ? 0 : (contacts[i].x > 30479 ? 30479 : contacts[i].x);
        int cy = contacts[i].y < 0 ? 0 : (contacts[i].y > 20319 ? 20319 : contacts[i].y);
        rep_local.contacts[out_n].flags = 0x03U; /* Tip=1, InRange=1 */
        rep_local.contacts[out_n].contact_id = (uint8_t)contacts[i].tracking_id;
        rep_local.contacts[out_n].x = (uint16_t)cx;
        rep_local.contacts[out_n].y = (uint16_t)(20319 - cy);
        out_n++;
    }
    /* Append explicit lift-off (Tip=0, InRange=0) for any previously active contact now gone */
    for (int p = 0; p < ext->prev_count && out_n < (int)NVT_MAX_REPORT_CONTACTS; p++) {
        uint8_t pid = ext->prev_contacts[p].contact_id;
        BOOLEAN still_down = FALSE;
        for (int i = 0; i < n; i++) {
            if ((uint8_t)contacts[i].tracking_id == pid) { still_down = TRUE; break; }
        }
        if (!still_down) {
            rep_local.contacts[out_n] = ext->prev_contacts[p];
            rep_local.contacts[out_n].flags = 0x00U; /* Tip=0, InRange=0 = clean lift */
            out_n++;
        }
    }

    /* Update previous active set */
    ext->prev_count = n;
    for (int i = 0; i < n; i++) {
        ext->prev_contacts[i] = rep_local.contacts[i];
    }

    /* Do not spam idle empty reports when no finger is down and none just lifted */
    if (out_n == 0) return;
    rep_local.contact_count = (uint8_t)out_n;

    PIRP irp = hid_take_read(&ext->read, FALSE);
    if (!irp)
        return;
    ULONG length = IoGetCurrentIrpStackLocation(irp)->Parameters.DeviceIoControl.OutputBufferLength;
    if (irp->UserBuffer && length >= sizeof(NVT_HID_TOUCH_REPORT)) {
        *(NVT_HID_TOUCH_REPORT *)irp->UserBuffer = rep_local;
        hid_complete_irp(irp, STATUS_SUCCESS, sizeof(NVT_HID_TOUCH_REPORT));
    } else {
        hid_complete_irp(irp, STATUS_BUFFER_TOO_SMALL, 0);
    }
}

static VOID NvtIrqWorkItem(PDEVICE_OBJECT Dev, PVOID Context) {
    (void)Dev;
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)Context;
    NvtReadFrame(ext);
    __atomic_store_n(&ext->work_queued, 0, __ATOMIC_RELEASE);
    ExReleaseRundownProtection(&ext->work_rundown);
}

static VOID NvtIrqDpc(PKDPC Dpc, PVOID DeferredContext, PVOID Arg1, PVOID Arg2) {
    (void)Dpc; (void)Arg1; (void)Arg2;
    PDEVICE_OBJECT dev = (PDEVICE_OBJECT)DeferredContext;
    NVT_DEV_EXT *ext = get_ext(dev);
    if (!ExAcquireRundownProtection(&ext->work_rundown))
        return;
    if (__atomic_exchange_n(&ext->work_queued, 1, __ATOMIC_ACQ_REL) == 0)
        IoQueueWorkItem(ext->work_item, NvtIrqWorkItem, CriticalWorkQueue, ext);
    else
        ExReleaseRundownProtection(&ext->work_rundown);
}

static BOOLEAN NvtIsr(PKINTERRUPT Interrupt, PVOID ServiceContext) {
    (void)Interrupt;
    PDEVICE_OBJECT dev = (PDEVICE_OBJECT)ServiceContext;
    NVT_DEV_EXT *ext = get_ext(dev);
    if (!sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ))
        return FALSE;
    sm8550_gpio_intr_clear(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ);
    KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
    return TRUE;
}

static NTSTATUS NvtInternalIoctl(PDEVICE_OBJECT Dev, PIRP Irp) {
    NVT_DEV_EXT *ext = get_ext(Dev);
    PIO_STACK_LOCATION sl = IoGetCurrentIrpStackLocation(Irp);
    ULONG code = sl->Parameters.DeviceIoControl.IoControlCode;
    ULONG out_len = sl->Parameters.DeviceIoControl.OutputBufferLength;
    NTSTATUS st = STATUS_NOT_SUPPORTED;
    ULONG_PTR info = 0;

    if (code == IOCTL_HID_GET_DEVICE_DESCRIPTOR && Irp->UserBuffer && out_len >= sizeof(g_NvtHidDesc)) {
        *(HID_DESCRIPTOR *)Irp->UserBuffer = g_NvtHidDesc;
        st = STATUS_SUCCESS; info = sizeof(g_NvtHidDesc);
    } else if (code == IOCTL_HID_GET_REPORT_DESCRIPTOR && Irp->UserBuffer && out_len >= sizeof(g_NvtHidReportDesc)) {
        uint8_t *dst = (uint8_t *)Irp->UserBuffer;
        for (size_t i = 0; i < sizeof(g_NvtHidReportDesc); i++) dst[i] = g_NvtHidReportDesc[i];
        st = STATUS_SUCCESS; info = sizeof(g_NvtHidReportDesc);
    } else if (code == IOCTL_HID_GET_DEVICE_ATTRIBUTES && Irp->UserBuffer && out_len >= sizeof(HID_DEVICE_ATTRIBUTES)) {
        HID_DEVICE_ATTRIBUTES *a = (HID_DEVICE_ATTRIBUTES *)Irp->UserBuffer;
        a->Size = sizeof(HID_DEVICE_ATTRIBUTES);
        a->VendorID = NVT_VENDOR_ID; a->ProductID = NVT_PRODUCT_ID; a->VersionNumber = 0x0100;
        st = STATUS_SUCCESS; info = sizeof(HID_DEVICE_ATTRIBUTES);
    } else if (code == IOCTL_HID_GET_FEATURE && Irp->UserBuffer && out_len >= sizeof(HID_XFER_PACKET)) {
        HID_XFER_PACKET *packet = (HID_XFER_PACKET *)Irp->UserBuffer;
        if (packet->reportId == NVT_REPORT_ID_TOUCH && packet->reportBuffer && packet->reportBufferLen >= 2) {
            packet->reportBuffer[0] = NVT_REPORT_ID_TOUCH;
            packet->reportBuffer[1] = NVT_MAX_REPORT_CONTACTS;
            st = STATUS_SUCCESS; info = 2;
        }
    } else if (code == IOCTL_HID_READ_REPORT) {
        return hid_queue_read(&ext->read, Irp);
    }

    Irp->IoStatus.Status = st;
    Irp->IoStatus.Information = info;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return st;
}

static NTSTATUS NvtStart(PDEVICE_OBJECT Dev, PDEVICE_OBJECT Pdo, NVT_DEV_EXT *ext) {
    static const uint32_t halts[] = {
        SM8550_GCC_QUP1_CORE2X_CBCR, SM8550_GCC_QUP1_CORE_CBCR,
        SM8550_GCC_QUP1_M_AHB_CBCR, SM8550_GCC_QUP1_S_AHB_CBCR, SM8550_GCC_QUP1_S4_CBCR
    };
    const uint32_t vote = SM8550_GCC_QUP1_CORE_2X_BIT | SM8550_GCC_QUP1_CORE_BIT |
                          SM8550_GCC_QUP1_M_AHB_BIT | SM8550_GCC_QUP1_S_AHB_BIT | SM8550_GCC_QUP1_S4_BIT;
    ext->gcc_va = nvt_map(SM8550_PA_GCC, 0x60000U);
    ext->tlmm_va = nvt_map(SM8550_PA_TLMM, SM8550_SZ_TLMM);
    if (!ext->tlmm_va || !geni_vote_clocks(ext->gcc_va, SM8550_GCC_VOTE_1, vote, halts, 5)) {
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtStart: FAIL clocks/tlmm\r\n");
        return STATUS_DEVICE_NOT_READY;
    }

    sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, FALSE);
    for (uint32_t pin = SHENG_GPIO_TOUCH_SPI_MISO; pin <= SHENG_GPIO_TOUCH_SPI_CS; ++pin)
        sm8550_gpio_cfg(ext->tlmm_va, pin, 1, 2, TLMM_PULL_NONE, FALSE);
    sm8550_gpio_cfg(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 0, 0, TLMM_PULL_UP, FALSE);
    if (!nvt_prepare_spi(ext)) {
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtStart: FAIL spi/dma\r\n");
        return STATUS_DEVICE_NOT_READY;
    }

    ext->core        = (struct nvt_touch_core *)ExAllocatePool2(POOL_FLAG_NON_PAGED, sizeof(struct nvt_touch_core), 0x54564E57U);
    ext->scratch_buf = (uint8_t *)ExAllocatePool2(POOL_FLAG_NON_PAGED, NVT_TRANSFER_LEN + 16U, 0x53564E57U);
    ext->rx_buf      = (uint8_t *)ExAllocatePool2(POOL_FLAG_NON_PAGED, NVT_READ_MAX + 16U, 0x52564E57U);
    ext->frame_buf   = (uint8_t *)ExAllocatePool2(POOL_FLAG_NON_PAGED, NVT_THP_FRAME_LEN + 16U, 0x46564E57U);
    ext->matrix_buf  = (int16_t *)ExAllocatePool2(POOL_FLAG_NON_PAGED, NVT_NODES * sizeof(int16_t), 0x4D564E57U);

    if (!ext->core || !ext->scratch_buf || !ext->rx_buf || !ext->frame_buf || !ext->matrix_buf)
        return STATUS_INSUFFICIENT_RESOURCES;
    ext->bus.ctx      = ext;
    ext->bus.xfer     = nvt_win_spi_xfer;
    ext->bus.delay_ms = nvt_win_delay_ms;
    ext->chip = (struct nvt_chip){0};
    ext->chip.bus     = &ext->bus;
    ext->chip.scratch = ext->scratch_buf;
    ext->chip.rxbuf   = ext->rx_buf;
    nvt_touch_reset(ext->core);
    ext->last_counter = UINT32_MAX;

    NTSTATUS status = nvt_load_firmware(ext);
    if (!NT_SUCCESS(status)) {
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtStart: FAIL load_firmware\r\n");
        return status;
    }
    ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtStart: OK fw_loaded+scanning\r\n");

    ExInitializeRundownProtection(&ext->work_rundown);
    KeInitializeDpc(&ext->irq_dpc, NvtIrqDpc, Dev);
    ext->work_item = IoAllocateWorkItem(Dev);
    if (!ext->work_item)
        return STATUS_INSUFFICIENT_RESOURCES;

    IO_CONNECT_INTERRUPT_PARAMETERS connection = {0};
    connection.Version = CONNECT_LINE_BASED;
    connection.LineBased.PhysicalDeviceObject = Pdo;
    connection.LineBased.InterruptObject = &ext->irq_obj;
    connection.LineBased.ServiceRoutine = NvtIsr;
    connection.LineBased.ServiceContext = Dev;
    status = IoConnectInterruptEx(&connection);
    if (NT_SUCCESS(status)) {
        hid_enable_read(&ext->read);
        sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, TRUE);
    }
    return status;
}

static VOID NvtStop(NVT_DEV_EXT *ext) {
    PIRP read = hid_take_read(&ext->read, TRUE);
    if (read)
        hid_complete_irp(read, STATUS_DEVICE_NOT_READY, 0);
    if (ext->irq_obj) {
        sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, FALSE);
        IO_DISCONNECT_INTERRUPT_PARAMETERS connection = { CONNECT_LINE_BASED, { ext->irq_obj } };
        IoDisconnectInterruptEx(&connection);
        ext->irq_obj = NULL;
        KeRemoveQueueDpc(&ext->irq_dpc);
        KeFlushQueuedDpcs();
    }
    if (ext->work_item) {
        ExWaitForRundownProtectionRelease(&ext->work_rundown);
        IoFreeWorkItem(ext->work_item);
        ext->work_item = NULL;
    }
    if (ext->core) { ExFreePoolWithTag(ext->core, 0x54564E57U); ext->core = NULL; }
    if (ext->scratch_buf) { ExFreePoolWithTag(ext->scratch_buf, 0x53564E57U); ext->scratch_buf = NULL; }
    if (ext->rx_buf) { ExFreePoolWithTag(ext->rx_buf, 0x52564E57U); ext->rx_buf = NULL; }
    if (ext->frame_buf) { ExFreePoolWithTag(ext->frame_buf, 0x46564E57U); ext->frame_buf = NULL; }
    if (ext->matrix_buf) { ExFreePoolWithTag(ext->matrix_buf, 0x4D564E57U); ext->matrix_buf = NULL; }
    if (ext->dma_buffer) {
        MmFreeContiguousMemorySpecifyCache(ext->dma_buffer, 2U * NVT_DMA_BYTES, MmCached);
        ext->dma_buffer = NULL;
    }
    if (ext->spi_va) { MmUnmapIoSpace((PVOID)ext->spi_va, TB_SE_SIZE); ext->spi_va = NULL; }
    if (ext->wrapper_va) { MmUnmapIoSpace((PVOID)ext->wrapper_va, NVT_WRAPPER_SIZE); ext->wrapper_va = NULL; }
    if (ext->tlmm_va) { MmUnmapIoSpace((PVOID)ext->tlmm_va, SM8550_SZ_TLMM); ext->tlmm_va = NULL; }
    if (ext->gcc_va) { MmUnmapIoSpace((PVOID)ext->gcc_va, 0x60000U); ext->gcc_va = NULL; }
}

static NTSTATUS NvtPnp(PDEVICE_OBJECT Dev, PIRP Irp) {
    NVT_DEV_EXT *ext = get_ext(Dev);
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    UCHAR minor = IoGetCurrentIrpStackLocation(Irp)->MinorFunction;

    if (minor == IRP_MN_START_DEVICE) {
        NTSTATUS status = Irp->IoStatus.Status;
        if (IoForwardIrpSynchronously(h->NextDeviceObject, Irp)) {
            status = Irp->IoStatus.Status;
            if (NT_SUCCESS(status))
                status = NvtStart(Dev, h->PhysicalDeviceObject, ext);
        } else {
            status = STATUS_INSUFFICIENT_RESOURCES;
        }
        if (!NT_SUCCESS(status))
            NvtStop(ext);
        hid_complete_irp(Irp, status, 0);
        return status;
    }
    if (minor == IRP_MN_STOP_DEVICE || minor == IRP_MN_SURPRISE_REMOVAL || minor == IRP_MN_REMOVE_DEVICE)
        NvtStop(ext);

    IoSkipCurrentIrpStackLocation(Irp);
    return IoCallDriver(h->NextDeviceObject, Irp);
}

static NTSTATUS NvtAddDevice(PDRIVER_OBJECT DriverObject, PDEVICE_OBJECT FunctionalDeviceObject) {
    (void)DriverObject;
    NVT_DEV_EXT *ext = get_ext(FunctionalDeviceObject);
    for (size_t i = 0; i < sizeof(*ext); i++) ((uint8_t *)ext)[i] = 0;
    FunctionalDeviceObject->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}

static NTSTATUS NvtPower(PDEVICE_OBJECT Dev, PIRP Irp) {
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    PoStartNextPowerIrp(Irp);
    IoSkipCurrentIrpStackLocation(Irp);
    return PoCallDriver(h->NextDeviceObject, Irp);
}

static NTSTATUS NvtPassThrough(PDEVICE_OBJECT Dev, PIRP Irp) {
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    IoSkipCurrentIrpStackLocation(Irp);
    return IoCallDriver(h->NextDeviceObject, Irp);
}

static VOID NvtUnload(PDRIVER_OBJECT DriverObject) { (void)DriverObject; }

NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath) {
    DriverObject->DriverUnload = NvtUnload;
    DriverObject->DriverExtension->AddDevice = NvtAddDevice;
    for (int i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; i++) DriverObject->MajorFunction[i] = NvtPassThrough;
    DriverObject->MajorFunction[IRP_MJ_INTERNAL_DEVICE_CONTROL] = NvtInternalIoctl;
    DriverObject->MajorFunction[IRP_MJ_POWER] = NvtPower;
    DriverObject->MajorFunction[IRP_MJ_PNP] = NvtPnp;

    HID_MINIDRIVER_REGISTRATION reg = { 1, DriverObject, RegistryPath, sizeof(NVT_DEV_EXT), FALSE, {0} };
    return HidRegisterMinidriver(&reg);
}
