#include <ntddk.h>
#include <wdf.h>
#include <evntprov.h>

/* This device filter attaches only to the M80p keyboard collection. */
static const GUID provider = {0x93b48444,0x11ef,0x4e8e,{0xa6,0x0b,0xb9,0x20,0x48,0x79,0x81,0x84}};
static REGHANDLE registration;
DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD AddKeyboard;
EVT_WDF_DRIVER_UNLOAD Unload;
EVT_WDF_IO_QUEUE_IO_READ ReadReport;
EVT_WDF_REQUEST_COMPLETION_ROUTINE FinishReport;

VOID FinishReport(WDFREQUEST request, WDFIOTARGET target,
                  PWDF_REQUEST_COMPLETION_PARAMS result, WDFCONTEXT context)
{
    UNREFERENCED_PARAMETER(target);
    UNREFERENCED_PARAMETER(context);
    if (NT_SUCCESS(result->IoStatus.Status) && result->IoStatus.Information == 2) {
        UCHAR *report;
        size_t length;
        if (NT_SUCCESS(WdfRequestRetrieveOutputBuffer(request, 2, (PVOID *)&report, &length)) && report[0] == 2) {
            const UCHAR value = report[1];
            if (registration && EtwProviderEnabled(registration, 4, 1)) {
                EVENT_DESCRIPTOR event = {1,0,0,4,0,0,1};
                EVENT_DATA_DESCRIPTOR data;
                EventDataDescCreate(&data, &value, sizeof(value));
                EtwWrite(registration, &event, NULL, 1, &data);
            }
            /* HidP on this device interprets the array as a one-based index. */
            /* Use F13/F14 within this descriptor's range, so side buttons do not scroll documents. */
            if (value == 0x4b) report[1] = 0x68 - 0x4b + 1;
            if (value == 0x4e) report[1] = 0x69 - 0x4b + 1;
        }
    }
    WdfRequestCompleteWithInformation(request, result->IoStatus.Status, result->IoStatus.Information);
}

VOID ReadReport(WDFQUEUE queue, WDFREQUEST request, size_t length)
{
    UNREFERENCED_PARAMETER(length);
    WdfRequestFormatRequestUsingCurrentType(request);
    WdfRequestSetCompletionRoutine(request, FinishReport, NULL);
    if (!WdfRequestSend(request, WdfDeviceGetIoTarget(WdfIoQueueGetDevice(queue)), NULL))
        WdfRequestComplete(request, WdfRequestGetStatus(request));
}

NTSTATUS AddKeyboard(WDFDRIVER driver, PWDFDEVICE_INIT init)
{
    UNREFERENCED_PARAMETER(driver);
    WDFDEVICE device;
    WDF_IO_QUEUE_CONFIG config;
    WdfFdoInitSetFilter(init);
    NTSTATUS status = WdfDeviceCreate(&init, WDF_NO_OBJECT_ATTRIBUTES, &device);
    if (!NT_SUCCESS(status)) return status;
    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&config, WdfIoQueueDispatchParallel);
    config.EvtIoRead = ReadReport;
    return WdfIoQueueCreate(device, &config, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
}

VOID Unload(WDFDRIVER driver)
{
    UNREFERENCED_PARAMETER(driver);
    if (registration) EtwUnregister(registration);
}

NTSTATUS DriverEntry(PDRIVER_OBJECT object, PUNICODE_STRING path)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, AddKeyboard);
    config.EvtDriverUnload = Unload;
    NTSTATUS status = WdfDriverCreate(object, path, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
    if (NT_SUCCESS(status)) EtwRegister(&provider, NULL, NULL, &registration);
    return status;
}
