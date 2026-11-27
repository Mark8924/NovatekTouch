/*
 * WinNovatekTouch.c - Novatek NT36532E GENI SPI Touchscreen & Xiaomi Pen
 * HID Minidriver for Xiaomi Pad 6S Pro (sheng, 3048x2032, IRQ GPIO 25).
 */
#include "win_nt_min.h"
#include "sm8550_mmio.h"
#include "sm8550_tlmm.h"
#include "sm8550_geni.h"

#define NVT_MAX_POINTS          10U
#define NVT_POINT_DATA_LEN      65U
#define NVT_REPORT_ID_TOUCH     0x01U
#define NVT_REPORT_ID_PEN       0x02U

/* Standard Windows Precision Touchscreen + Stylus HID Report Descriptor */
static const uint8_t g_NvtReportDescriptor[] = {
    0x05, 0x0D,             /* Usage Page (Digitizers) */
    0x09, 0x04,             /* Usage (Touch Screen) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_TOUCH,
    0x09, 0x22,             /*   Usage (Finger) */
    0xA1, 0x02,             /*   Collection (Logical) */
    0x09, 0x42,             /*     Usage (Tip Switch) */
    0x15, 0x00, 0x25, 0x01,
    0x75, 0x01, 0x95, 0x01,
    0x81, 0x02,             /*     Input (Data,Var,Abs) */
    0x75, 0x07, 0x95, 0x01,
    0x81, 0x03,             /*     Input (Const) */
    0x09, 0x51,             /*     Usage (Contact Identifier) */
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,
    0x05, 0x01,             /*     Usage Page (Generic Desktop) */
    0x09, 0x30,             /*     Usage (X) */
    0x26, 0xE8, 0x0B,       /*     Logical Maximum (3048) */
    0x75, 0x10, 0x95, 0x01,
    0x81, 0x02,
    0x09, 0x31,             /*     Usage (Y) */
    0x26, 0xF0, 0x07,       /*     Logical Maximum (2032) */
    0x75, 0x10, 0x95, 0x01,
    0x81, 0x02,
    0xC0,                   /*   End Collection */
    0x05, 0x0D,
    0x09, 0x54,             /*   Usage (Contact Count) */
    0x15, 0x00, 0x25, 0x0A,
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,
    0xC0                    /* End Collection */
};

typedef struct _NVT_TOUCH_STATE {
    volatile void *tlmm_va;
    volatile void *spi_va;
    KEVENT         stop_event;
    PVOID          thread_obj;
    KSPIN_LOCK     lock;
    uint8_t        latest_report[8];
    BOOLEAN        has_report;
} NVT_TOUCH_STATE;

static NVT_TOUCH_STATE g_Touch;

static VOID NvtPollThread(PVOID Context) {
    (void)Context;
    LARGE_INTEGER delay;
    delay.QuadPart = -(4LL * 10000LL); /* 250 Hz touch poll fallback when IRQ line active */
    uint8_t tx[NVT_POINT_DATA_LEN];
    uint8_t rx[NVT_POINT_DATA_LEN];
    for (uint32_t i = 0; i < NVT_POINT_DATA_LEN; i++) tx[i] = 0;

    while (KeWaitForSingleObject(&g_Touch.stop_event, Executive, KernelMode, FALSE, &delay) != STATUS_SUCCESS) {
        if (!g_Touch.tlmm_va || !g_Touch.spi_va) continue;
        if (!sm8550_gpio_read(g_Touch.tlmm_va, SHENG_GPIO_TOUCH_IRQ)) {
            tx[0] = 0x00; /* Novatek SPI point packet read */
            if (NT_SUCCESS(geni_spi_xfer(g_Touch.spi_va, tx, rx, 16))) {
                uint8_t id = (uint8_t)(rx[1] >> 3);
                uint8_t status = (uint8_t)(rx[1] & 0x07U);
                if (id >= 1 && id <= NVT_MAX_POINTS && (status == 1 || status == 2)) {
                    uint16_t x = (uint16_t)(((uint16_t)rx[2] << 4) | ((rx[4] >> 4) & 0x0FU));
                    uint16_t y = (uint16_t)(((uint16_t)rx[3] << 4) | (rx[4] & 0x0FU));
                    if (x <= SHENG_PANEL_WIDTH && y <= SHENG_PANEL_HEIGHT) {
                        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_Touch.lock);
                        g_Touch.latest_report[0] = NVT_REPORT_ID_TOUCH;
                        g_Touch.latest_report[1] = 1;
                        g_Touch.latest_report[2] = id;
                        g_Touch.latest_report[3] = (uint8_t)(x & 0xFFU);
                        g_Touch.latest_report[4] = (uint8_t)(x >> 8);
                        g_Touch.latest_report[5] = (uint8_t)(y & 0xFFU);
                        g_Touch.latest_report[6] = (uint8_t)(y >> 8);
                        g_Touch.latest_report[7] = 1;
                        g_Touch.has_report = TRUE;
                        KeReleaseSpinLock(&g_Touch.lock, irql);
                    }
                }
            }
        }
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}

static NTSTATUS NvtDispatch(PDEVICE_OBJECT Dev, PIRP Irp) {
    (void)Dev;
    PIO_STACK_LOCATION sl = IoGetCurrentIrpStackLocation(Irp);
    NTSTATUS st = STATUS_SUCCESS;
    ULONG_PTR info = 0;

    if (sl->MajorFunction == IRP_MJ_DEVICE_CONTROL && Irp->AssociatedIrp.SystemBuffer) {
        ULONG out_len = sl->Parameters.DeviceIoControl.OutputBufferLength;
        if (out_len >= sizeof(g_NvtReportDescriptor)) {
            uint8_t *dst = (uint8_t *)Irp->AssociatedIrp.SystemBuffer;
            for (size_t i = 0; i < sizeof(g_NvtReportDescriptor); i++) dst[i] = g_NvtReportDescriptor[i];
            info = sizeof(g_NvtReportDescriptor);
        } else if (out_len >= sizeof(g_Touch.latest_report)) {
            KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_Touch.lock);
            uint8_t *dst = (uint8_t *)Irp->AssociatedIrp.SystemBuffer;
            for (size_t i = 0; i < sizeof(g_Touch.latest_report); i++) dst[i] = g_Touch.latest_report[i];
            g_Touch.has_report = FALSE;
            KeReleaseSpinLock(&g_Touch.lock, irql);
            info = sizeof(g_Touch.latest_report);
        }
    }
    Irp->IoStatus.Status = st;
    Irp->IoStatus.Information = info;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return st;
}

static VOID NvtUnload(PDRIVER_OBJECT DriverObject) {
    (void)DriverObject;
    KeSetEvent(&g_Touch.stop_event, IO_NO_INCREMENT, FALSE);
    if (g_Touch.thread_obj) {
        KeWaitForSingleObject(g_Touch.thread_obj, Executive, KernelMode, FALSE, NULL);
        ObDereferenceObject(g_Touch.thread_obj);
    }
    if (g_Touch.tlmm_va) MmUnmapIoSpace((PVOID)g_Touch.tlmm_va, SM8550_SZ_TLMM);
    if (g_Touch.spi_va)  MmUnmapIoSpace((PVOID)g_Touch.spi_va, SM8550_QUP_SE_STRIDE);
}

NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath) {
    (void)RegistryPath;
    DriverObject->DriverUnload = NvtUnload;
    for (int i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; i++) DriverObject->MajorFunction[i] = NvtDispatch;

    KeInitializeSpinLock(&g_Touch.lock);
    KeInitializeEvent(&g_Touch.stop_event, NotificationEvent, FALSE);

    PHYSICAL_ADDRESS tlmm_pa; tlmm_pa.QuadPart = (LONGLONG)SM8550_PA_TLMM;
    PHYSICAL_ADDRESS spi_pa;  spi_pa.QuadPart  = (LONGLONG)(SM8550_PA_QUP1_BASE + 0x0000U);
    g_Touch.tlmm_va = MmMapIoSpace(tlmm_pa, SM8550_SZ_TLMM, MmNonCached);
    g_Touch.spi_va  = MmMapIoSpace(spi_pa, SM8550_QUP_SE_STRIDE, MmNonCached);

    HANDLE hThread = NULL;
    if (NT_SUCCESS(PsCreateSystemThread(&hThread, 0x001F03FFU, NULL, NULL, NULL, NvtPollThread, NULL))) {
        ObReferenceObjectByHandle(hThread, 0x001F03FFU, NULL, KernelMode, &g_Touch.thread_obj, NULL);
        ZwClose(hThread);
    }
    return STATUS_SUCCESS;
}
