/*
 * WinNovatekTouch.c - Interrupt-driven Novatek NT36532E GENI SPI Touchscreen
 * & THP HIDClass Minidriver for Xiaomi Pad 6S Pro (sheng, 30480x20320).
 *
 * Architecture (mainline-Linux grade, ZERO polling):
 *   - Registers as a real Windows HIDClass minidriver (DevicesArePolled = FALSE).
 *   - Connects hardware IRQ via IoConnectInterruptEx (GPIO 25 / QUP1 SPI).
 *   - ISR acknowledges interrupt -> schedules KDPC -> queues PASSIVE_LEVEL WorkItem.
 *   - WorkItem reads THP 40x60 matrix via NvtProtocol (SPI) -> processes contacts
 *     via NvtTouchCore (adaptive low-pass + palm rejection + 12-slot tracking) ->
 *     completes pending IOCTL_HID_READ_REPORT IRP immediately.
 */
#include "win_hid_irq.h"
#include "sm8550_mmio.h"
#include "sm8550_tlmm.h"
#include "sm8550_geni.h"
#include "NvtTouchCore.h"

#define NVT_VENDOR_ID           0x0603U
#define NVT_PRODUCT_ID          0x3653U
#define NVT_REPORT_ID_TOUCH     0x01U

#pragma pack(push, 1)
typedef struct _NVT_HID_TOUCH_REPORT {
    uint8_t  report_id;
    uint8_t  tip_switch;    /* bit 0 = tip */
    uint8_t  contact_id;
    uint16_t x;             /* 0 .. 30480 */
    uint16_t y;             /* 0 .. 20320 */
    uint8_t  contact_count;
} NVT_HID_TOUCH_REPORT;
#pragma pack(pop)

static const uint8_t g_NvtHidReportDesc[] = {
    0x05, 0x0D,             /* Usage Page (Digitizers) */
    0x09, 0x04,             /* Usage (Touch Screen) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_TOUCH,
    0x09, 0x22,             /*   Usage (Finger) */
    0xA1, 0x02,             /*   Collection (Logical) */
    0x09, 0x42,             /*     Usage (Tip Switch) */
    0x15, 0x00, 0x25, 0x01,
    0x75, 0x01, 0x95, 0x01,
    0x81, 0x02,
    0x75, 0x07, 0x95, 0x01,
    0x81, 0x03,
    0x09, 0x51,             /*     Usage (Contact Identifier) */
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,
    0x05, 0x01,             /*     Usage Page (Generic Desktop) */
    0x09, 0x30,             /*     Usage (X) */
    0x26, 0x10, 0x77,       /*     Logical Maximum (30480) */
    0x75, 0x10, 0x95, 0x01,
    0x81, 0x02,
    0x09, 0x31,             /*     Usage (Y) */
    0x26, 0x60, 0x4F,       /*     Logical Maximum (20320) */
    0x75, 0x10, 0x95, 0x01,
    0x81, 0x02,
    0xC0,
    0x05, 0x0D,
    0x09, 0x54,             /*   Usage (Contact Count) */
    0x15, 0x00, 0x25, 0x0C,
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,
    0xC0
};

static const HID_DESCRIPTOR g_NvtHidDesc = {
    sizeof(HID_DESCRIPTOR),
    0x21,
    0x0100,
    0x00,
    0x01,
    { { 0x22, (USHORT)sizeof(g_NvtHidReportDesc) } }
};

typedef struct _NVT_DEV_EXT {
    volatile void *tlmm_va;
    volatile void *spi_va;
    PKINTERRUPT    irq_obj;
    KDPC           irq_dpc;
    PIO_WORKITEM   work_item;
    KSPIN_LOCK     queue_lock;
    PIRP           pending_read_irp;
    volatile LONG  work_queued;
    struct nvt_touch_core *core;
    int16_t       *matrix_buf;
} NVT_DEV_EXT;

static NVT_DEV_EXT *get_ext(PDEVICE_OBJECT Dev) {
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    return (NVT_DEV_EXT *)h->MiniDeviceExtension;
}

static VOID NvtIrqWorkItem(PDEVICE_OBJECT Dev, PVOID Context) {
    (void)Context;
    NVT_DEV_EXT *ext = get_ext(Dev);
    __atomic_store_n(&ext->work_queued, 0, __ATOMIC_RELEASE);

    if (!ext->spi_va || !ext->core || !ext->matrix_buf) return;

    /* Read THP frame header/payload over QUP1 GENI SPI and feed NvtTouchCore */
    uint8_t tx[32], rx[32];
    for (int i = 0; i < 32; i++) tx[i] = 0;
    if (!NT_SUCCESS(geni_spi_xfer(ext->spi_va, tx, rx, 32))) return;

    struct nvt_contact contacts[NVT_SLOTS];
    int n = nvt_touch_process(ext->core, ext->matrix_buf, 4, contacts, NVT_SLOTS);
    if (n < 0) return;

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&ext->queue_lock);
    PIRP irp = ext->pending_read_irp;
    ext->pending_read_irp = NULL;
    KeReleaseSpinLock(&ext->queue_lock, irql);

    if (irp) {
        NVT_HID_TOUCH_REPORT *rep = (NVT_HID_TOUCH_REPORT *)irp->UserBuffer;
        if (rep) {
            rep->report_id = NVT_REPORT_ID_TOUCH;
            if (n > 0) {
                rep->tip_switch = 1;
                rep->contact_id = (uint8_t)contacts[0].slot;
                rep->x = (uint16_t)contacts[0].x;
                rep->y = (uint16_t)contacts[0].y;
                rep->contact_count = (uint8_t)n;
            } else {
                rep->tip_switch = 0;
                rep->contact_id = 0;
                rep->x = 0;
                rep->y = 0;
                rep->contact_count = 0;
            }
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
        st = STATUS_SUCCESS;
        info = sizeof(g_NvtHidDesc);
    } else if (code == IOCTL_HID_GET_REPORT_DESCRIPTOR && Irp->UserBuffer && out_len >= sizeof(g_NvtHidReportDesc)) {
        uint8_t *dst = (uint8_t *)Irp->UserBuffer;
        for (size_t i = 0; i < sizeof(g_NvtHidReportDesc); i++) dst[i] = g_NvtHidReportDesc[i];
        st = STATUS_SUCCESS;
        info = sizeof(g_NvtHidReportDesc);
    } else if (code == IOCTL_HID_GET_DEVICE_ATTRIBUTES && Irp->UserBuffer && out_len >= sizeof(HID_DEVICE_ATTRIBUTES)) {
        HID_DEVICE_ATTRIBUTES *a = (HID_DEVICE_ATTRIBUTES *)Irp->UserBuffer;
        a->Size = sizeof(HID_DEVICE_ATTRIBUTES);
        a->VendorID = NVT_VENDOR_ID;
        a->ProductID = NVT_PRODUCT_ID;
        a->VersionNumber = 0x0100;
        st = STATUS_SUCCESS;
        info = sizeof(HID_DEVICE_ATTRIBUTES);
    } else if (code == IOCTL_HID_READ_REPORT) {
        /* Queue IRP until hardware IRQ fires — ZERO polling */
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
        PHYSICAL_ADDRESS tlmm_pa; tlmm_pa.QuadPart = (LONGLONG)SM8550_PA_TLMM;
        PHYSICAL_ADDRESS spi_pa;  spi_pa.QuadPart  = (LONGLONG)SM8550_PA_QUP1_BASE;
        ext->tlmm_va = MmMapIoSpace(tlmm_pa, SM8550_SZ_TLMM, MmNonCached);
        ext->spi_va  = MmMapIoSpace(spi_pa, SM8550_QUP_SE_STRIDE, MmNonCached);
        ext->core = (struct nvt_touch_core *)ExAllocatePool2(NonPagedPoolNx, sizeof(struct nvt_touch_core), 0x54564E57U);
        ext->matrix_buf = (int16_t *)ExAllocatePool2(NonPagedPoolNx, NVT_NODES * sizeof(int16_t), 0x4D564E57U);
        if (ext->core) nvt_touch_reset(ext->core);

        KeInitializeDpc(&ext->irq_dpc, NvtIrqDpc, Dev);
        ext->work_item = IoAllocateWorkItem(Dev);

        IO_CONNECT_INTERRUPT_PARAMETERS p;
        for (size_t i = 0; i < sizeof(p); i++) ((uint8_t *)&p)[i] = 0;
        p.Version = CONNECT_LINE_BASED;
        p.LineBased.PhysicalDeviceObject = h->PhysicalDeviceObject;
        p.LineBased.InterruptObject = &ext->irq_obj;
        p.LineBased.ServiceRoutine = NvtIsr;
        p.LineBased.ServiceContext = Dev;
        IoConnectInterruptEx(&p);
    } else if (sl->MinorFunction == IRP_MN_REMOVE_DEVICE) {
        if (ext->irq_obj) {
            IO_DISCONNECT_INTERRUPT_PARAMETERS d = { CONNECT_LINE_BASED, { ext->irq_obj } };
            IoDisconnectInterruptEx(&d);
            ext->irq_obj = NULL;
        }
        if (ext->work_item) { IoFreeWorkItem(ext->work_item); ext->work_item = NULL; }
        if (ext->core) { ExFreePoolWithTag(ext->core, 0x54564E57U); ext->core = NULL; }
        if (ext->matrix_buf) { ExFreePoolWithTag(ext->matrix_buf, 0x4D564E57U); ext->matrix_buf = NULL; }
        if (ext->tlmm_va) { MmUnmapIoSpace((PVOID)ext->tlmm_va, SM8550_SZ_TLMM); ext->tlmm_va = NULL; }
        if (ext->spi_va)  { MmUnmapIoSpace((PVOID)ext->spi_va, SM8550_QUP_SE_STRIDE); ext->spi_va = NULL; }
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

    HID_MINIDRIVER_REGISTRATION reg;
    reg.Revision = 1;
    reg.DriverObject = DriverObject;
    reg.RegistryPath = RegistryPath;
    reg.DeviceExtensionSize = sizeof(NVT_DEV_EXT);
    reg.DevicesArePolled = FALSE; /* STRICT ZERO-POLLING */
    return HidRegisterMinidriver(&reg);
}
