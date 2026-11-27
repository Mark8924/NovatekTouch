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
#include "sm8550_geni.h"
#include "NvtProtocol.h"
#include "NvtTouchCore.h"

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
    0x09, 0x51, 0x75, 0x08, 0x95, 0x01, 0x81, 0x02, \
    0x05, 0x01, 0x09, 0x30, 0x26, 0x10, 0x77, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, \
    0x09, 0x31, 0x26, 0x60, 0x4F, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, \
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
    BOOLEAN        clocks_ok;
    PKINTERRUPT    irq_obj;
    KDPC           irq_dpc;
    PIO_WORKITEM   work_item;
    KSPIN_LOCK     queue_lock;
    PIRP           pending_read_irp;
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
    BOOLEAN        chip_ready;
} NVT_DEV_EXT;

static NVT_DEV_EXT *get_ext(PDEVICE_OBJECT Dev) {
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    return (NVT_DEV_EXT *)h->MiniDeviceExtension;
}

static int nvt_win_spi_xfer(void *ctx, const uint8_t *tx, uint8_t *rx, size_t len) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)ctx;
    if (!ext || !ext->spi_va) return NVT_ERR_BUS;
    return NT_SUCCESS(geni_spi_xfer(ext->spi_va, tx, rx, len)) ? 0 : NVT_ERR_BUS;
}

static void nvt_win_delay_ms(void *ctx, unsigned ms) {
    (void)ctx;
    LARGE_INTEGER interval;
    interval.QuadPart = -(LONGLONG)ms * 10000LL;
    KeDelayExecutionThread(KernelMode, FALSE, &interval);
}

static VOID NvtIrqWorkItem(PDEVICE_OBJECT Dev, PVOID Context) {
    (void)Context;
    NVT_DEV_EXT *ext = get_ext(Dev);
    __atomic_store_n(&ext->work_queued, 0, __ATOMIC_RELEASE);

    if (!ext->spi_va || !ext->core || !ext->matrix_buf || !ext->frame_buf) return;

    if (!ext->chip_ready) {
        if (nvt_identify(&ext->chip) == 0) {
            nvt_start_scanning(&ext->chip, &ext->fw_info);
            ext->chip_ready = TRUE;
        } else {
            return;
        }
    }

    /* Cheap 32-byte header peek first so we only DMA-read full 5.4 KB frame on new counter */
    uint8_t peek[NVT_THP_PEEK_LEN];
    if (nvt_peek_frame_header(&ext->chip, peek) != 0) return;
    if (!nvt_peek_valid(peek)) return;
    unsigned cnt = nvt_peek_counter(peek);
    if (cnt == ext->last_counter) return;
    ext->last_counter = cnt;

    if (nvt_read_frame(&ext->chip, ext->frame_buf) != 0) return;
    if (!nvt_frame_header_valid(ext->frame_buf)) return;
    nvt_frame_matrix(ext->frame_buf, ext->matrix_buf);

    struct nvt_contact contacts[NVT_SLOTS];
    int n = nvt_touch_process(ext->core, ext->matrix_buf, 4, contacts, NVT_SLOTS);
    if (n < 0) return;
    if (n > (int)NVT_MAX_REPORT_CONTACTS) n = (int)NVT_MAX_REPORT_CONTACTS;

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&ext->queue_lock);
    PIRP irp = ext->pending_read_irp;
    ext->pending_read_irp = NULL;
    KeReleaseSpinLock(&ext->queue_lock, irql);

    if (irp && irp->UserBuffer) {
        NVT_HID_TOUCH_REPORT *rep = (NVT_HID_TOUCH_REPORT *)irp->UserBuffer;
        for (size_t i = 0; i < sizeof(*rep); i++) ((uint8_t *)rep)[i] = 0;
        rep->report_id = NVT_REPORT_ID_TOUCH;
        rep->contact_count = (uint8_t)n;
        for (int i = 0; i < n; i++) {
            rep->contacts[i].flags = 0x03U; /* tip + in-range */
            rep->contacts[i].contact_id = (uint8_t)contacts[i].slot;
            rep->contacts[i].x = (uint16_t)contacts[i].x;
            rep->contacts[i].y = (uint16_t)contacts[i].y;
        }
        irp->IoStatus.Status = STATUS_SUCCESS;
        irp->IoStatus.Information = sizeof(NVT_HID_TOUCH_REPORT);
        IoCompleteRequest(irp, IO_NO_INCREMENT);
    }
}

static VOID NvtIrqDpc(PKDPC Dpc, PVOID DeferredContext, PVOID Arg1, PVOID Arg2) {
    (void)Dpc; (void)Arg1; (void)Arg2;
    PDEVICE_OBJECT dev = (PDEVICE_OBJECT)DeferredContext;
    NVT_DEV_EXT *ext = get_ext(dev);
    if (ext->work_item && __atomic_exchange_n(&ext->work_queued, 1, __ATOMIC_ACQ_REL) == 0) {
        IoQueueWorkItem(ext->work_item, NvtIrqWorkItem, CriticalWorkQueue, NULL);
    }
}

static BOOLEAN NvtIsr(PKINTERRUPT Interrupt, PVOID ServiceContext) {
    (void)Interrupt;
    PDEVICE_OBJECT dev = (PDEVICE_OBJECT)ServiceContext;
    NVT_DEV_EXT *ext = get_ext(dev);
    if (ext->tlmm_va && sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ)) {
        sm8550_gpio_intr_clear(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ);
    }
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
    } else if (code == IOCTL_HID_GET_FEATURE && Irp->UserBuffer && out_len >= 2) {
        uint8_t *b = (uint8_t *)Irp->UserBuffer;
        b[0] = NVT_REPORT_ID_TOUCH;
        b[1] = NVT_MAX_REPORT_CONTACTS;
        st = STATUS_SUCCESS; info = 2;
    } else if (code == IOCTL_HID_READ_REPORT) {
        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&ext->queue_lock);
        IoMarkIrpPending(Irp);
        ext->pending_read_irp = Irp;
        KeReleaseSpinLock(&ext->queue_lock, irql);
        return STATUS_PENDING;
    }

    Irp->IoStatus.Status = st;
    Irp->IoStatus.Information = info;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return st;
}

static NTSTATUS NvtPnp(PDEVICE_OBJECT Dev, PIRP Irp) {
    NVT_DEV_EXT *ext = get_ext(Dev);
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    PIO_STACK_LOCATION sl = IoGetCurrentIrpStackLocation(Irp);

    if (sl->MinorFunction == IRP_MN_START_DEVICE) {
        static const uint32_t kQup1Halts[5] = {
            SM8550_GCC_QUP1_CORE2X_CBCR, SM8550_GCC_QUP1_CORE_CBCR,
            SM8550_GCC_QUP1_M_AHB_CBCR,  SM8550_GCC_QUP1_S_AHB_CBCR,
            SM8550_GCC_QUP1_S4_CBCR
        };
        const uint32_t kQup1Vote = SM8550_GCC_QUP1_CORE_2X_BIT | SM8550_GCC_QUP1_CORE_BIT |
                                   SM8550_GCC_QUP1_M_AHB_BIT | SM8550_GCC_QUP1_S_AHB_BIT |
                                   SM8550_GCC_QUP1_S4_BIT;
        PHYSICAL_ADDRESS gcc_pa;  gcc_pa.QuadPart  = (LONGLONG)SM8550_PA_GCC;
        PHYSICAL_ADDRESS tlmm_pa; tlmm_pa.QuadPart = (LONGLONG)SM8550_PA_TLMM;
        PHYSICAL_ADDRESS spi_pa;  spi_pa.QuadPart  = (LONGLONG)SM8550_PA_QUP1_SE4_SPI;
        ext->gcc_va      = MmMapIoSpace(gcc_pa, 0x60000U, MmNonCached);
        ext->tlmm_va     = MmMapIoSpace(tlmm_pa, SM8550_SZ_TLMM, MmNonCached);
        ext->clocks_ok   = geni_vote_clocks(ext->gcc_va, SM8550_GCC_VOTE_1, kQup1Vote, kQup1Halts, 5);
        if (ext->clocks_ok) {
            /* Configure TLMM GPIO 44..47 -> qup1_se4 (func 1, 6mA) & GPIO 25 -> input IRQ */
            if (ext->tlmm_va) {
                for (uint32_t g = SHENG_GPIO_TOUCH_SPI_MISO; g <= SHENG_GPIO_TOUCH_SPI_CS; g++) {
                    sm8550_gpio_cfg(ext->tlmm_va, g, 1U, 2U, TLMM_PULL_NONE, FALSE);
                }
                sm8550_gpio_cfg(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 0U, 0U, TLMM_PULL_UP, FALSE);
            }
            ext->spi_va = MmMapIoSpace(spi_pa, SM8550_QUP_SE_STRIDE, MmNonCached);
            if (ext->spi_va) {
                uint32_t proto = (mmio_read32(ext->spi_va, GENI_FW_REVISION) >> 8) & 0xFFU;
                if (proto == GENI_PROTO_SPI) {
                    geni_setup_fifo_packing(ext->spi_va);
                } else {
                    MmUnmapIoSpace((PVOID)ext->spi_va, SM8550_QUP_SE_STRIDE);
                    ext->spi_va = NULL;
                }
            }
        }
        ext->core        = (struct nvt_touch_core *)ExAllocatePool2(NonPagedPoolNx, sizeof(struct nvt_touch_core), 0x54564E57U);
        ext->scratch_buf = (uint8_t *)ExAllocatePool2(NonPagedPoolNx, NVT_TRANSFER_LEN + 16U, 0x53564E57U);
        ext->rx_buf      = (uint8_t *)ExAllocatePool2(NonPagedPoolNx, NVT_READ_MAX + 16U, 0x52564E57U);
        ext->frame_buf   = (uint8_t *)ExAllocatePool2(NonPagedPoolNx, NVT_THP_FRAME_LEN + 16U, 0x46564E57U);
        ext->matrix_buf  = (int16_t *)ExAllocatePool2(NonPagedPoolNx, NVT_NODES * sizeof(int16_t), 0x4D564E57U);

        ext->bus.ctx      = ext;
        ext->bus.xfer     = nvt_win_spi_xfer;
        ext->bus.delay_ms = nvt_win_delay_ms;
        ext->chip.bus     = &ext->bus;
        ext->chip.scratch = ext->scratch_buf;
        ext->chip.rxbuf   = ext->rx_buf;

        if (ext->core) nvt_touch_reset(ext->core);

        KeInitializeDpc(&ext->irq_dpc, NvtIrqDpc, Dev);
        ext->work_item = IoAllocateWorkItem(Dev);

        if (ext->spi_va) {
            IO_CONNECT_INTERRUPT_PARAMETERS p;
            for (size_t i = 0; i < sizeof(p); i++) ((uint8_t *)&p)[i] = 0;
            p.Version = CONNECT_LINE_BASED;
            p.LineBased.PhysicalDeviceObject = h->PhysicalDeviceObject;
            p.LineBased.InterruptObject = &ext->irq_obj;
            p.LineBased.ServiceRoutine = NvtIsr;
            p.LineBased.ServiceContext = Dev;
            IoConnectInterruptEx(&p);
        }
    } else if (sl->MinorFunction == IRP_MN_REMOVE_DEVICE) {
        if (ext->irq_obj) {
            IO_DISCONNECT_INTERRUPT_PARAMETERS d = { CONNECT_LINE_BASED, { ext->irq_obj } };
            IoDisconnectInterruptEx(&d);
            ext->irq_obj = NULL;
        }
        if (ext->work_item)   { IoFreeWorkItem(ext->work_item); ext->work_item = NULL; }
        if (ext->core)        { ExFreePoolWithTag(ext->core, 0x54564E57U); ext->core = NULL; }
        if (ext->scratch_buf) { ExFreePoolWithTag(ext->scratch_buf, 0x53564E57U); ext->scratch_buf = NULL; }
        if (ext->rx_buf)      { ExFreePoolWithTag(ext->rx_buf, 0x52564E57U); ext->rx_buf = NULL; }
        if (ext->frame_buf)   { ExFreePoolWithTag(ext->frame_buf, 0x46564E57U); ext->frame_buf = NULL; }
        if (ext->matrix_buf)  { ExFreePoolWithTag(ext->matrix_buf, 0x4D564E57U); ext->matrix_buf = NULL; }
        if (ext->tlmm_va)     { MmUnmapIoSpace((PVOID)ext->tlmm_va, SM8550_SZ_TLMM); ext->tlmm_va = NULL; }
        if (ext->spi_va)      { MmUnmapIoSpace((PVOID)ext->spi_va, SM8550_QUP_SE_STRIDE); ext->spi_va = NULL; }
        if (ext->gcc_va)      { MmUnmapIoSpace((PVOID)ext->gcc_va, 0x60000U); ext->gcc_va = NULL; }
    }

    IoSkipCurrentIrpStackLocation(Irp);
    return IoCallDriver(h->NextDeviceObject, Irp);
}

static NTSTATUS NvtAddDevice(PDRIVER_OBJECT DriverObject, PDEVICE_OBJECT FunctionalDeviceObject) {
    (void)DriverObject;
    NVT_DEV_EXT *ext = get_ext(FunctionalDeviceObject);
    for (size_t i = 0; i < sizeof(*ext); i++) ((uint8_t *)ext)[i] = 0;
    KeInitializeSpinLock(&ext->queue_lock);
    FunctionalDeviceObject->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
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
    DriverObject->MajorFunction[IRP_MJ_PNP] = NvtPnp;

    HID_MINIDRIVER_REGISTRATION reg = { 1, DriverObject, RegistryPath, sizeof(NVT_DEV_EXT), FALSE, {0} };
    return HidRegisterMinidriver(&reg);
}
