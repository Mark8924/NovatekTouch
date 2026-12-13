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
#include "M80pHover.h"
#include "PenAspect.h"

#ifndef NVT_VERBOSE_LOG
#define NVT_VERBOSE_LOG 0
#endif

#define NVT_DMA_BYTES           (64U * 1024U)
#define NVT_WRAPPER_SIZE        0x2000U
#define NVT_FIRMWARE_TAG        0x46544E57U

#define NVT_VENDOR_ID           0x0603U
#define NVT_PRODUCT_ID          0x3653U
#define NVT_REPORT_ID_TOUCH     0x01U
#define NVT_REPORT_ID_MAX_CNT   0x02U
#define NVT_REPORT_ID_THQA      0x03U
#define NVT_REPORT_ID_PTP       0x04U
#define NVT_REPORT_ID_PTP_CAPS  0x05U
#define NVT_REPORT_ID_PTP_SEL   0x06U
#define NVT_REPORT_ID_PTP_THQA  0x07U
#define NVT_REPORT_ID_PTP_MODE  0x08U
#define NVT_REPORT_ID_MOUSE     0x09U
#define NVT_REPORT_ID_PEN       0x0AU
#define NVT_REPORT_ID_PRESSURE  0x0BU
#define NVT_REPORT_ID_BARREL    0x0CU
#define NVT_REPORT_ID_EXT_MODE  0x0DU
#define NVT_REPORT_ID_PEN_ASPECT 0x0EU
#define NVT_REPORT_ID_PEN_AREA  0x0FU
#define NVT_REPORT_ID_HIGH_RESP 0x10U
#define IO_KEYBOARD_INCREMENT   6
#define NVT_MAX_REPORT_CONTACTS 10U
#define NVT_PTP_MAX_CONTACTS    5U
#define NVT_PTP_INPUT_MODE_MOUSE 0x00U
#define NVT_PTP_INPUT_MODE_PTP  0x03U
#define NVT_PANEL_STATE_MAGIC   0x50U
#define NVT_EXT_MODE_OFF        0L
#define NVT_EXT_MODE_TOUCHPAD   1L
#define NVT_EXT_MODE_PEN_TABLET 2L
#define NVT_EMIT_TOUCHSCREEN    0L
#define NVT_EMIT_PTP_TOUCHPAD   1L
#define NVT_EMIT_SUPPRESSED     2L
#define NVT_EMIT_PEN_TABLET     3L
#define SM8550_GSIV_QUP1_SE4    389U /* 0x185 = GIC_SPI 357 + 32 (spi4@0xa90000) */
#define NVT_LOW_REALTIME_PRIO   16L

DLLIMPORT PVOID NTAPI KeGetCurrentThread(VOID);
DLLIMPORT LONG  NTAPI KeSetPriorityThread(PVOID Thread, LONG Priority);

#pragma pack(push, 1)
typedef struct _NVT_HID_CONTACT {
    uint8_t  flags;         /* bit 0 = tip switch, bit 1 = in-range, bit 2 = confidence */
    uint8_t  contact_id;
    uint16_t x;             /* 0 .. 30479 */
    uint16_t y;             /* 0 .. 20319 */
} NVT_HID_CONTACT;

typedef struct _NVT_HID_TOUCH_REPORT {
    uint8_t         report_id;
    NVT_HID_CONTACT contacts[NVT_MAX_REPORT_CONTACTS];
    uint16_t        scan_time;      /* 100 us units (Usage 0x56) */
    uint8_t         contact_count;  /* 0 .. 10 (Usage 0x54) */
} NVT_HID_TOUCH_REPORT;

typedef struct _NVT_HID_PTP_CONTACT {
    uint8_t  flags;         /* bit 0 = confidence, bit 1 = tip switch */
    uint8_t  contact_id;
    uint16_t x;             /* 0 .. 30479 (1:1 true physical 10.374 in / 263.5 mm) */
    uint16_t y;             /* 0 .. 20319 (1:1 true physical  6.917 in / 175.7 mm) */
} NVT_HID_PTP_CONTACT;

typedef struct _NVT_HID_PTP_REPORT {
    uint8_t             report_id;
    NVT_HID_PTP_CONTACT contacts[NVT_PTP_MAX_CONTACTS];
    uint16_t            scan_time;      /* 100 us units (Usage 0x56) */
    uint8_t             contact_count;  /* 0 .. 5 (Usage 0x54) */
    uint8_t             buttons;        /* bit 0 = ClickPad button */
} NVT_HID_PTP_REPORT;
#pragma pack(pop)

_Static_assert(sizeof(NVT_HID_TOUCH_REPORT) == 64U, "NVT_HID_TOUCH_REPORT size mismatch");
_Static_assert(sizeof(NVT_HID_PTP_REPORT) == 35U, "NVT_HID_PTP_REPORT size mismatch");

static const uint8_t g_NvtThqaBlob[256] = {
    0xFC, 0x28, 0xFE, 0x84, 0x40, 0xCB, 0x9A, 0x87, 0x0D, 0xBE, 0x57, 0x3C, 0xB6, 0x70, 0x09, 0x88,
    0x07, 0x97, 0x2D, 0x2B, 0xE3, 0x38, 0x34, 0xB6, 0x6C, 0xED, 0xB0, 0xF7, 0xE5, 0x9C, 0xF6, 0xC2,
    0x2E, 0x84, 0x1B, 0xE8, 0xB4, 0x51, 0x78, 0x43, 0x1F, 0x28, 0x4B, 0x7C, 0x2D, 0x53, 0xAF, 0xFC,
    0x47, 0x70, 0x1B, 0x59, 0x6F, 0x74, 0x43, 0xC4, 0xF3, 0x47, 0x18, 0x53, 0x1A, 0xA2, 0xA1, 0x71,
    0xC7, 0x95, 0x0E, 0x31, 0x55, 0x21, 0xD3, 0xB5, 0x1E, 0xE9, 0x0C, 0xBA, 0xEC, 0xB8, 0x89, 0x19,
    0x3E, 0xB3, 0xAF, 0x75, 0x81, 0x9D, 0x53, 0xB9, 0x41, 0x57, 0xF4, 0x6D, 0x39, 0x25, 0x29, 0x7C,
    0x87, 0xD9, 0xB4, 0x98, 0x45, 0x7D, 0xA7, 0x26, 0x9C, 0x65, 0x3B, 0x85, 0x68, 0x89, 0xD7, 0x3B,
    0xBD, 0xFF, 0x14, 0x67, 0xF2, 0x2B, 0xF0, 0x2A, 0x41, 0x54, 0xF0, 0xFD, 0x2C, 0x66, 0x7C, 0xF8,
    0xC0, 0x8F, 0x33, 0x13, 0x03, 0xF1, 0xD3, 0xC1, 0x0B, 0x89, 0xD9, 0x1B, 0x62, 0xCD, 0x51, 0xB7,
    0x80, 0xB8, 0xAF, 0x3A, 0x10, 0xC1, 0x8A, 0x5B, 0xE8, 0x8A, 0x56, 0xF0, 0x8C, 0xAA, 0xFA, 0x35,
    0xE9, 0x42, 0xC4, 0xD8, 0x55, 0xC3, 0x38, 0xCC, 0x2B, 0x53, 0x5C, 0x69, 0x52, 0xD5, 0xC8, 0x73,
    0x02, 0x38, 0x7C, 0x73, 0xB6, 0x41, 0xE7, 0xFF, 0x05, 0xD8, 0x2B, 0x79, 0x9A, 0xE2, 0x34, 0x60,
    0x8F, 0xA3, 0x32, 0x1F, 0x09, 0x78, 0x62, 0xBC, 0x80, 0xE3, 0x0F, 0xBD, 0x65, 0x20, 0x08, 0x13,
    0xC1, 0xE2, 0xEE, 0x53, 0x2D, 0x86, 0x7E, 0xA7, 0x5A, 0xC5, 0xD3, 0x7D, 0x98, 0xBE, 0x31, 0x48,
    0x1F, 0xFB, 0xDA, 0xAF, 0xA2, 0xA8, 0x6A, 0x89, 0xD6, 0xBF, 0xF2, 0xD3, 0x32, 0x2A, 0x9A, 0xE4,
    0xCF, 0x17, 0xB7, 0xB8, 0xF4, 0xE1, 0x33, 0x08, 0x24, 0x8B, 0xC4, 0x43, 0xA5, 0xE5, 0x24, 0xC2
};

#define HID_FINGER_ITEM \
    0x05, 0x0D, 0x09, 0x22, 0xA1, 0x02, \
    0x09, 0x42, 0x15, 0x00, 0x25, 0x01, 0x35, 0x00, 0x45, 0x01, 0x75, 0x01, 0x95, 0x01, 0x81, 0x02, \
    0x09, 0x32, 0x81, 0x02, \
    0x09, 0x47, 0x81, 0x02, \
    0x75, 0x05, 0x95, 0x01, 0x81, 0x03, \
    0x09, 0x51, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x35, 0x00, 0x46, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x01, 0x81, 0x02, \
    0x05, 0x01, 0x55, 0x0E, 0x65, 0x11, /* Generic Desktop, UnitExp -2, SI Linear (0.1 mm) */ \
    0x09, 0x30, 0x15, 0x00, 0x26, 0x0F, 0x77, 0x35, 0x00, 0x46, 0x4B, 0x0A, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, /* X: 0..30479, 263.5 mm */ \
    0x09, 0x31, 0x15, 0x00, 0x26, 0x5F, 0x4F, 0x35, 0x00, 0x46, 0xDD, 0x06, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, /* Y: 0..20319, 175.7 mm */ \
    0x55, 0x00, 0x65, 0x00, \
    0xC0

/* Windows 11 WHLK Precision Touchpad Finger item:
 * Reports true 1:1 physical panel dimensions in English Linear (0.001 in):
 * 10.374 in x 6.917 in (263.5 mm x 175.7 mm, exact 3:2) so finger travel on the
 * 12.4 in glass matches standard laptop touchpads and NanosicKeyboard 1:1 at
 * Windows default CursorSpeed (5/10). */
#define HID_PTP_FINGER_ITEM \
    0x05, 0x0D, 0x09, 0x22, 0xA1, 0x02, /* Usage Page (Digitizer), Usage (Finger), Collection (Logical) */ \
    0x15, 0x00, 0x25, 0x01, 0x35, 0x00, 0x45, 0x01, 0x55, 0x00, 0x65, 0x00, \
    0x75, 0x01, 0x95, 0x01, \
    0x09, 0x47, 0x81, 0x02,             /*   Confidence (1 bit) */ \
    0x09, 0x42, 0x81, 0x02,             /*   Tip Switch (1 bit) */ \
    0x75, 0x06, 0x95, 0x01, 0x81, 0x03, /*   Padding (6 bits) */ \
    0x09, 0x51, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x35, 0x00, 0x46, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x01, 0x81, 0x02, /* Contact ID */ \
    0x05, 0x01, 0x55, 0x0D, 0x65, 0x13, /*   Generic Desktop, UnitExp -3, English Linear (0.001 in) */ \
    0x09, 0x30, 0x15, 0x00, 0x26, 0x0F, 0x77, 0x35, 0x00, 0x46, 0x86, 0x28, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, /* X: 0..30479, 10.374 in (263.5 mm) */ \
    0x09, 0x31, 0x15, 0x00, 0x26, 0x5F, 0x4F, 0x35, 0x00, 0x46, 0x05, 0x1B, 0x75, 0x10, 0x95, 0x01, 0x81, 0x02, /* Y: 0..20319,  6.917 in (175.7 mm) */ \
    0x55, 0x00, 0x65, 0x00, \
    0xC0

static const uint8_t g_NvtHidReportDesc[] = {
    0x05, 0x0D,             /* Usage Page (Digitizers) */
    0x09, 0x04,             /* Usage (Touch Screen) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_TOUCH,
    HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM,
    HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM, HID_FINGER_ITEM,
    0x05, 0x0D,             /*   Usage Page (Digitizers) */
    0x55, 0x0C,             /*   Unit Exponent (-4 => 100 us) */
    0x66, 0x01, 0x10,       /*   Unit (Seconds) */
    0x47, 0xFF, 0xFF, 0x00, 0x00, /* Physical Maximum (65535) */
    0x27, 0xFF, 0xFF, 0x00, 0x00, /* Logical Maximum (65535) */
    0x75, 0x10,             /*   Report Size (16) */
    0x95, 0x01,             /*   Report Count (1) */
    0x09, 0x56,             /*   Usage (Scan Time) */
    0x81, 0x02,             /*   Input (Data,Var,Abs) */
    0x55, 0x00,             /*   Unit Exponent (0) */
    0x65, 0x00,             /*   Unit (None) */
    0x09, 0x54,             /*   Usage (Contact Count) */
    0x15, 0x00, 0x25, NVT_MAX_REPORT_CONTACTS,
    0x35, 0x00, 0x45, NVT_MAX_REPORT_CONTACTS,
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,             /*   Input (Data,Var,Abs) */
    /* Feature Report 0x02: Contact Count Maximum */
    0x85, NVT_REPORT_ID_MAX_CNT,
    0x09, 0x55,             /*   Usage (Contact Count Maximum) */
    0x15, 0x00, 0x25, NVT_MAX_REPORT_CONTACTS,
    0x75, 0x08, 0x95, 0x01,
    0xB1, 0x02,             /*   Feature (Data,Var,Abs) */
    /* Feature Report 0x03: Windows Touchscreen THQA Certification Blob */
    0x85, NVT_REPORT_ID_THQA,
    0x06, 0x00, 0xFF,       /*   Usage Page (Vendor Defined 0xFF00) */
    0x09, 0xC5,             /*   Usage (0xC5) */
    0x15, 0x00, 0x26, 0xFF, 0x00,
    0x75, 0x08, 0x96, 0x00, 0x01, /* Report Count (256) */
    0xB1, 0x02,             /*   Feature (Data,Var,Abs) */
    0xC0,

    /* ---- Collection 2: Windows 11 Precision Touchpad (Report ID 0x04, STRICT Second-screen-only) ---- */
    0x05, 0x0D,             /* Usage Page (Digitizers) */
    0x09, 0x05,             /* Usage (Touch Pad) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_PTP,
    HID_PTP_FINGER_ITEM, HID_PTP_FINGER_ITEM, HID_PTP_FINGER_ITEM, HID_PTP_FINGER_ITEM, HID_PTP_FINGER_ITEM,
    0x05, 0x0D,
    0x55, 0x0C,             /*   Unit Exponent (-4 => 100 us) */
    0x66, 0x01, 0x10,       /*   Unit (Seconds) */
    0x15, 0x00, 0x27, 0xFF, 0xFF, 0x00, 0x00,
    0x35, 0x00, 0x47, 0xFF, 0xFF, 0x00, 0x00,
    0x75, 0x10, 0x95, 0x01,
    0x09, 0x56,             /*   Usage (Scan Time) */
    0x81, 0x02,
    0x55, 0x00, 0x65, 0x00,
    0x09, 0x54,             /*   Usage (Contact Count) */
    0x15, 0x00, 0x25, NVT_PTP_MAX_CONTACTS,
    0x35, 0x00, 0x45, NVT_PTP_MAX_CONTACTS,
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x02,
    /* ClickPad Button 1 (1 bit) + 7-bit pad */
    0x05, 0x09, 0x09, 0x01,
    0x15, 0x00, 0x25, 0x01, 0x35, 0x00, 0x45, 0x01,
    0x75, 0x01, 0x95, 0x01,
    0x81, 0x02,
    0x75, 0x07, 0x95, 0x01,
    0x81, 0x03,
    /* Feature Report 0x05: PTP Contact Count Maximum (4 bits) + Button Type (1 bit = ClickPad) + 3-bit pad */
    0x85, NVT_REPORT_ID_PTP_CAPS,
    0x05, 0x0D,
    0x09, 0x55,             /*   Contact Count Maximum */
    0x15, 0x00, 0x25, 0x0F, 0x35, 0x00, 0x45, 0x0F,
    0x75, 0x04, 0x95, 0x01,
    0xB1, 0x02,
    0x09, 0x59,             /*   Pad Type / Button Type (0 = ClickPad) */
    0x15, 0x00, 0x25, 0x01, 0x35, 0x00, 0x45, 0x01,
    0x75, 0x01, 0x95, 0x01,
    0xB1, 0x02,
    0x75, 0x03, 0x95, 0x01,
    0xB1, 0x03,
    /* Feature Report 0x06: PTP Selective Reporting (Surface Switch + Button Switch) */
    0x85, NVT_REPORT_ID_PTP_SEL,
    0x09, 0x57,             /*   Surface Switch */
    0x09, 0x58,             /*   Button Switch */
    0x15, 0x00, 0x25, 0x01,
    0x75, 0x01, 0x95, 0x02,
    0xB1, 0x02,
    0x75, 0x06, 0x95, 0x01,
    0xB1, 0x03,
    /* Feature Report 0x07: Windows PTP THQA Certification Blob (256 bytes) */
    0x85, NVT_REPORT_ID_PTP_THQA,
    0x06, 0x00, 0xFF,       /*   Usage Page (Vendor Defined 0xFF00) */
    0x09, 0xC5,             /*   Usage (0xC5) */
    0x15, 0x00, 0x26, 0xFF, 0x00,
    0x75, 0x08, 0x96, 0x00, 0x01,
    0xB1, 0x02,
    0xC0,

    /* ---- Collection 3: Precision Touchpad Configuration TLC (Report ID 0x08 Input Mode) ---- */
    0x05, 0x0D,             /* Usage Page (Digitizers) */
    0x09, 0x0E,             /* Usage (Configuration) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_PTP_MODE,
    0x09, 0x23,             /*   Usage (Device Settings) */
    0xA1, 0x02,             /*   Collection (Logical) */
    0x09, 0x52,             /*     Usage (Input Mode) */
    0x15, 0x00, 0x25, 0x0A,
    0x75, 0x08, 0x95, 0x01,
    0xB1, 0x02,             /*     Feature (Data,Var,Abs) */
    0xC0,
    0xC0,

    /* ---- Collection 4: Standard Relative Mouse Fallback TLC (Report ID 0x09, WHLK PTP requirement) ---- */
    0x05, 0x01,             /* Usage Page (Generic Desktop) */
    0x09, 0x02,             /* Usage (Mouse) */
    0xA1, 0x01,             /* Collection (Application) */
    0x85, NVT_REPORT_ID_MOUSE,
    0x09, 0x01,             /*   Usage (Pointer) */
    0xA1, 0x00,             /*   Collection (Physical) */
    0x05, 0x09, 0x19, 0x01, 0x29, 0x02,
    0x15, 0x00, 0x25, 0x01,
    0x75, 0x01, 0x95, 0x02,
    0x81, 0x02,             /*     Buttons 1..2 */
    0x75, 0x06, 0x95, 0x01,
    0x81, 0x03,             /*     Padding (6 bits) */
    0x05, 0x01,
    0x09, 0x30, 0x09, 0x31, /*     X, Y */
    0x16, 0x01, 0x80,       /*     Logical Min (-32767) */
    0x26, 0xFF, 0x7F,       /*     Logical Max (32767) */
    0x75, 0x10, 0x95, 0x02,
    0x81, 0x06,             /*     Input (Data,Var,Rel) */
    0x09, 0x38,             /*     Wheel */
    0x15, 0x81, 0x25, 0x7F,
    0x75, 0x08, 0x95, 0x01,
    0x81, 0x06,             /*     Input (Data,Var,Rel) */
    0xC0,
    0xC0,

    /* Collection 5: M80p pen (Tip, InRange, Barrel, Invert, Eraser) */
    0x05,0x0D, 0x09,0x02, 0xA1,0x01, 0x85,NVT_REPORT_ID_PEN,
    0x09,0x20, 0xA1,0x00, /* Physical Stylus */
    0x09,0x42, 0x09,0x32, 0x09,0x44, 0x09,0x3C, 0x09,0x45, /* Tip, InRange, Barrel, Invert, Eraser */
    0x15,0, 0x25,1, 0x35,0, 0x45,1, 0x75,1, 0x95,5, 0x81,2,
    0x75,3, 0x95,1, 0x81,3,
    0x05,1, 0x55,0x0E, 0x65,0x11, 0x75,16, 0x95,1,
    0x09,0x30, 0x26,0x0F,0x77, 0x46,0x4B,0x0A, 0x81,2,
    0x09,0x31, 0x26,0x5F,0x4F, 0x46,0xDD,0x06, 0x81,2,
    0x05,0x0D, 0x09,0x30, 0x55,0, 0x65,0, 0x26,0xFF,0x1F, 0x46,0xFF,0x1F, 0x81,2,
    0xC0,0xC0,
    /* Collection 6: private pressure, barrel, and Second-screen-only surface mode controls.
     * Keep every feature report at exactly 3 bytes (16-bit payload, Logical/Physical Max 0x7FFF)
     * so FeatureReportByteLength remains 3 and existing BLE bridges remain ABI-compatible. */
    0x06,0,0xFF, 0x09,1, 0xA1,1, 0x15,0, 0x26,0xFF,0x7F, 0x35,0, 0x46,0xFF,0x7F,
    0x85,NVT_REPORT_ID_PRESSURE, 0x09,2, 0x75,16, 0x95,1, 0xB1,2,
    0x85,NVT_REPORT_ID_BARREL, 0x09,3, 0x75,16, 0x95,1, 0xB1,2,
    0x85,NVT_REPORT_ID_EXT_MODE, 0x09,4, 0x75,16, 0x95,1, 0xB1,2,
    0x85,NVT_REPORT_ID_PEN_ASPECT, 0x09,5, 0x75,16, 0x95,1, 0xB1,2,
    0x85,NVT_REPORT_ID_PEN_AREA, 0x09,6, 0x75,16, 0x95,1, 0xB1,2,
    0x85,NVT_REPORT_ID_HIGH_RESP, 0x09,7, 0x75,16, 0x95,1, 0xB1,2, 0xC0
};

static const HID_DESCRIPTOR g_NvtHidDesc = {
    sizeof(HID_DESCRIPTOR), 0x21, 0x0100, 0x00, 0x01,
    { { 0x22, (USHORT)sizeof(g_NvtHidReportDesc) } }
};

typedef struct _NVT_DEV_EXT {
    volatile void *gcc_va;
    volatile void *tlmm_va;
    volatile void *gicd_va;
    volatile void *spi_va;
    volatile void *wrapper_va;
    uint8_t       *dma_buffer;
    struct geni_spi spi;
    PKINTERRUPT    irq_obj;
    ULONG          irq_conn_ver;
    PKINTERRUPT    spi_irq_obj;
    KDPC           irq_dpc;
    KDPC           spi_dpc;
    KEVENT         input_ev;
    KEVENT         spi_done_ev;
    PVOID          input_thread;
    HID_READ_SLOT  read;
    volatile ULONG work_pending;
    volatile ULONG spi_irq_count;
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
    int            pen_in_range;
    int            pen_inverted;
    struct m80_axis_history pen_axes;
    struct m80_hover_filter hover_filter;
    uint64_t       pressure_sample;
    uint64_t       pen_report_deadline;
    uint64_t       pen_scan_deadline;
    uint64_t       last_pen_frame_time;
    volatile ULONG pen_hid_sent_count;
    uint64_t       pen_scan_retry_after;
    uint64_t       barrel_deadline;
    volatile LONG  barrel_mode; /* 0=none, 1=Barrel(0x44), 2=Invert+Eraser(0x3C/0x45) */
    int            pen_contact_seen;
    int            pen_frame_seen;
    unsigned       pen_diag_count, pen_diag_reasons;
    int            next_signal_level;
    int            pen_hover_seen;
    unsigned       finger_frames_after_pen;
    uint16_t       pen_x, pen_y;
    uint16_t       down_x, down_y;
    uint64_t       down_time;
    int            tip_state; /* 0 up, 1 pending tap/hold, 2 moving */
    int            prev_count;
    NVT_HID_CONTACT prev_contacts[NVT_MAX_REPORT_CONTACTS];
    PCALLBACK_OBJECT panel_cb_obj;
    PVOID          panel_cb_reg;
    PVOID          pwr_cb_handle;
    PVOID          lpe_cb_handle;
    volatile LONG  in_s0ix;
    volatile LONG  charger_online;
    LONG           applied_charger_mode;
    volatile LONG  high_response_mode;
    volatile LONG  applied_high_response;
    volatile LONG  panel_on;
    volatile LONG  dp_second_only;
    volatile LONG  ext_surface_mode;
    volatile uint16_t pen_aspect_q12;
    volatile uint16_t pen_area_pct;
    volatile LONG  desired_emit_mode;
    LONG           active_emit_mode;
    volatile uint8_t ptp_input_mode;
    volatile uint8_t ptp_selective;
    BOOLEAN        ptp_first_logged;
    volatile LONG  in_d3;
    volatile LONG  stopping;
    volatile LONG  release_pending;
    volatile LONG  resume_pending;
    volatile LONG  wd_pending;
    volatile ULONG irq_count;
    volatile ULONG frame_count;
    volatile ULONG spi_err_count;
    volatile ULONG stray_isr_count;
    volatile ULONG gic_heal_count;
    volatile ULONG spi_gic_heal_count;
    volatile uint32_t last_stray_pin;
    volatile uint32_t last_stray_cfg;
    uint32_t       saved_gic_prio;
    uint32_t       saved_spi_gic_prio;
    uint32_t       last_missed_spi_irqs;
    ULONG          wd_alive_logs;
    ULONG          consec_err;
    KEVENT         stop_ev;
    KEVENT         wd_wake_ev;
    PVOID          wd_thread;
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

static void nvt_spi_sleep_us(void *ctx, unsigned us) {
    (void)ctx;
    LARGE_INTEGER interval;
    interval.QuadPart = -(LONGLONG)us * 10LL;
    (void)KeDelayExecutionThread(KernelMode, FALSE, &interval);
}

static void nvt_spi_irq_arm(void *ctx) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)ctx;
    LARGE_INTEGER zero = { .QuadPart = 0 };
    (void)KeWaitForSingleObject(&ext->spi_done_ev, Executive, KernelMode, FALSE, &zero);
}

static int nvt_spi_irq_wait(void *ctx, unsigned timeout_ms) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)ctx;
    LARGE_INTEGER timeout;
    timeout.QuadPart = -(LONGLONG)timeout_ms * 10000LL;
    NTSTATUS st = KeWaitForSingleObject(&ext->spi_done_ev, Executive, KernelMode, FALSE, &timeout);
    return st == STATUS_SUCCESS ? 0 : GENI_ERR_TIMEOUT;
}

static VOID NvtSpiDpc(PKDPC Dpc, PVOID DeferredContext, PVOID Arg1, PVOID Arg2) {
    (void)Dpc; (void)Arg1; (void)Arg2;
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)DeferredContext;
    KeSetEvent(&ext->spi_done_ev, IO_KEYBOARD_INCREMENT, FALSE);
}

static BOOLEAN NvtSpiIsr(PKINTERRUPT Interrupt, PVOID ServiceContext) {
    (void)Interrupt;
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)ServiceContext;
    int rc = geni_spi_handle_irq(&ext->spi);
    if (rc > 0) {
        __atomic_fetch_add(&ext->spi_irq_count, 1U, __ATOMIC_RELAXED);
        if (rc == 2)
            KeInsertQueueDpc(&ext->spi_dpc, NULL, NULL);
    }
    /* Match Linux spi-geni-qcom.c (always IRQ_HANDLED on Exclusive SE IRQ):
     * GSIV 0x185 (GIC_SPI 357) is Exclusive to QUP1 SE4; returning FALSE on a
     * raced/spurious status==0 wake causes Windows ARM64 HAL to permanently
     * mask GIC_SPI 357 in GICD_ICENABLER, killing all future SPI DMA! */
    return TRUE;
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

static BOOLEAN nvt_vote_qup1_and_pins(NVT_DEV_EXT *ext) {
    static const uint32_t halts[] = {
        SM8550_GCC_QUP1_CORE2X_CBCR, SM8550_GCC_QUP1_CORE_CBCR,
        SM8550_GCC_QUP1_M_AHB_CBCR, SM8550_GCC_QUP1_S_AHB_CBCR, SM8550_GCC_QUP1_S4_CBCR
    };
    const uint32_t vote = SM8550_GCC_QUP1_CORE_2X_BIT | SM8550_GCC_QUP1_CORE_BIT |
                          SM8550_GCC_QUP1_M_AHB_BIT | SM8550_GCC_QUP1_S_AHB_BIT | SM8550_GCC_QUP1_S4_BIT;
    if (!ext->gcc_va || !ext->tlmm_va)
        return FALSE;
    if (!geni_vote_clocks(ext->gcc_va, SM8550_GCC_VOTE_1, vote, halts, 5))
        return FALSE;
    for (uint32_t pin = SHENG_GPIO_TOUCH_SPI_MISO; pin <= SHENG_GPIO_TOUCH_SPI_CS; ++pin)
        sm8550_gpio_cfg(ext->tlmm_va, pin, 1, 2, TLMM_PULL_NONE, FALSE);
    sm8550_gpio_cfg(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 0, 0, TLMM_PULL_NONE, FALSE);
    return TRUE;
}

static BOOLEAN nvt_reinit_spi_hw(NVT_DEV_EXT *ext) {
    if (!ext->spi_va || !ext->wrapper_va || !ext->gcc_va)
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

static BOOLEAN nvt_prepare_spi(NVT_DEV_EXT *ext) {
    ext->spi_va = nvt_map(TB_SE_BASE, TB_SE_SIZE);
    ext->wrapper_va = nvt_map(TB_QUP_WRAPPER_BASE, NVT_WRAPPER_SIZE);
    if (!ext->spi_va || !ext->wrapper_va)
        return FALSE;

    for (size_t k = 0; k < sizeof(ext->spi); k++) ((volatile uint8_t *)&ext->spi)[k] = 0;
    ext->spi.se = (struct geni_io){ (void *)ext->spi_va, nvt_reg_read, nvt_reg_write, nvt_win_delay_us };
    ext->spi.wrapper = (struct geni_io){ (void *)ext->wrapper_va, nvt_reg_read, nvt_reg_write, nvt_win_delay_us };
    ext->spi.poll_limit = 100000;
    ext->spi.poll_only = 1;
    if (geni_spi_read_info(&ext->spi) || ext->spi.info.protocol != GENI_PROTO_SPI)
        return FALSE;
    if (ext->spi.info.fifo_disabled && !nvt_prepare_dma(ext))
        return FALSE;
    return nvt_reinit_spi_hw(ext);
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

static void nvt_append_hex32(char *dst, size_t *pos, size_t cap, uint32_t v) {
    static const char hx[] = "0123456789ABCDEF";
    nvt_append_str(dst, pos, cap, "0x");
    for (int sh = 28; sh >= 0; sh -= 4) {
        if (*pos + 1 < cap) dst[(*pos)++] = hx[(v >> sh) & 0xFU];
    }
}

static void nvt_append_hex8(char *dst, size_t *pos, size_t cap, uint8_t v) {
    static const char hx[] = "0123456789ABCDEF";
    if (*pos + 1 < cap) dst[(*pos)++] = hx[(v >> 4) & 0xFU];
    if (*pos + 1 < cap) dst[(*pos)++] = hx[v & 0xFU];
}

static void nvt_log_load_fw_fail(NVT_DEV_EXT *ext, const char *step, int rc, NTSTATUS status) {
    char buf[768];
    size_t pos = 0;
    const struct nvt_chip *c = &ext->chip;
    const struct geni_spi *s = &ext->spi;

    nvt_append_str(buf, &pos, sizeof(buf), "NvtLoadFw FAIL step=");
    nvt_append_str(buf, &pos, sizeof(buf), step);
    nvt_append_str(buf, &pos, sizeof(buf), " rc=");
    nvt_append_i32(buf, &pos, sizeof(buf), rc);
    nvt_append_str(buf, &pos, sizeof(buf), " st=");
    nvt_append_hex32(buf, &pos, sizeof(buf), (uint32_t)status);

    nvt_append_str(buf, &pos, sizeof(buf), " id=");
    for (unsigned i = 0; i < 6; ++i) nvt_append_hex8(buf, &pos, sizeof(buf), c->id[i]);
    nvt_append_str(buf, &pos, sizeof(buf), " casc=");
    nvt_append_i32(buf, &pos, sizeof(buf), c->cascade);

    nvt_append_str(buf, &pos, sizeof(buf), " dl=");
    nvt_append_i32(buf, &pos, sizeof(buf), (int)c->dl_attempt);
    nvt_append_str(buf, &pos, sizeof(buf), "/");
    nvt_append_i32(buf, &pos, sizeof(buf), (int)c->dl_stage);
    nvt_append_str(buf, &pos, sizeof(buf), "/");
    nvt_append_i32(buf, &pos, sizeof(buf), c->dl_rc);
    nvt_append_str(buf, &pos, sizeof(buf), "/p");
    nvt_append_i32(buf, &pos, sizeof(buf), (int)c->dl_polls);
    nvt_append_str(buf, &pos, sizeof(buf), "/w");
    nvt_append_hex8(buf, &pos, sizeof(buf), c->dl_wait_value);

    nvt_append_str(buf, &pos, sizeof(buf), " rst=");
    for (unsigned i = 0; i < 5; ++i) nvt_append_hex8(buf, &pos, sizeof(buf), c->dl_reset_state[i]);

    if (c->crc_valid) {
        nvt_append_str(buf, &pos, sizeof(buf), " crc=");
        nvt_append_hex8(buf, &pos, sizeof(buf), c->crc_flags);
        nvt_append_str(buf, &pos, sizeof(buf), ":");
        nvt_append_hex32(buf, &pos, sizeof(buf), c->crc_bin[0]);
        nvt_append_str(buf, &pos, sizeof(buf), "/");
        nvt_append_hex32(buf, &pos, sizeof(buf), c->crc_result[0]);
        nvt_append_str(buf, &pos, sizeof(buf), ",");
        nvt_append_hex32(buf, &pos, sizeof(buf), c->crc_bin[1]);
        nvt_append_str(buf, &pos, sizeof(buf), "/");
        nvt_append_hex32(buf, &pos, sizeof(buf), c->crc_result[1]);
    }
    if (c->sram_valid) {
        nvt_append_str(buf, &pos, sizeof(buf), " sram=");
        nvt_append_i32(buf, &pos, sizeof(buf), c->sram_ok[0]);
        nvt_append_i32(buf, &pos, sizeof(buf), c->sram_ok[1]);
        nvt_append_i32(buf, &pos, sizeof(buf), c->sram_ok[2]);
        nvt_append_str(buf, &pos, sizeof(buf), " bad=");
        nvt_append_i32(buf, &pos, sizeof(buf), (int)c->sram_bad[0]);
        nvt_append_str(buf, &pos, sizeof(buf), ",");
        nvt_append_i32(buf, &pos, sizeof(buf), (int)c->sram_bad[1]);
        nvt_append_str(buf, &pos, sizeof(buf), " first=");
        nvt_append_i32(buf, &pos, sizeof(buf), (int)c->sram_first_bad[0]);
        nvt_append_str(buf, &pos, sizeof(buf), ",");
        nvt_append_i32(buf, &pos, sizeof(buf), (int)c->sram_first_bad[1]);
    }

    nvt_append_str(buf, &pos, sizeof(buf), " spi=d");
    nvt_append_i32(buf, &pos, sizeof(buf), s->use_dma);
    nvt_append_str(buf, &pos, sizeof(buf), "/hz=");
    nvt_append_i32(buf, &pos, sizeof(buf), (int)s->cur_speed_hz);
    nvt_append_str(buf, &pos, sizeof(buf), "/ifd=");
    nvt_append_hex32(buf, &pos, sizeof(buf), s->info.if_disable);
    if (s->snap_valid) {
        nvt_append_str(buf, &pos, sizeof(buf), " snap=tx:");
        nvt_append_hex32(buf, &pos, sizeof(buf), s->snap_dma_tx);
        nvt_append_str(buf, &pos, sizeof(buf), ",rx:");
        nvt_append_hex32(buf, &pos, sizeof(buf), s->snap_dma_rx);
        nvt_append_str(buf, &pos, sizeof(buf), ",irq:");
        nvt_append_hex32(buf, &pos, sizeof(buf), s->snap_irq);
        nvt_append_str(buf, &pos, sizeof(buf), ",st:");
        nvt_append_hex32(buf, &pos, sizeof(buf), s->snap_status);
    }
    if (ext->gcc_va) {
        nvt_append_str(buf, &pos, sizeof(buf), " dfsr=");
        nvt_append_hex32(buf, &pos, sizeof(buf), mmio_read32(ext->gcc_va, TB_S4_RCG + TB_RCG_DFSR_CMD));
        nvt_append_str(buf, &pos, sizeof(buf), "/");
        nvt_append_hex32(buf, &pos, sizeof(buf), mmio_read32(ext->gcc_va, TB_S4_RCG + TB_RCG_CFG));
    }
    nvt_append_str(buf, &pos, sizeof(buf), " pen=");
    nvt_append_i32(buf, &pos, sizeof(buf), (int)c->pen_stage);
    nvt_append_str(buf, &pos, sizeof(buf), "/");
    nvt_append_i32(buf, &pos, sizeof(buf), c->pen_rc);
    nvt_append_str(buf, &pos, sizeof(buf), "\r\n");
    buf[pos] = 0;
    ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", buf);
}

static NTSTATUS nvt_load_firmware(NVT_DEV_EXT *ext) {
    static const WCHAR path[] = L"\\SystemRoot\\System32\\drivers\\novatek_nt36532_n81a_fw_csot.bin";
    uint8_t *image;
    size_t size;
    NTSTATUS status = ws_read_file_alloc(path, NVT_FIRMWARE_TAG, &image, &size);
    if (!NT_SUCCESS(status)) {
        nvt_log_load_fw_fail(ext, "read", 0, status);
        return status;
    }

    struct nvt_fw firmware;
    int result = nvt_fw_parse(&firmware, image, size);
    const char *fail_step = "parse";
    if (!result) {
        fail_step = "identify";
        result = nvt_identify(&ext->chip);
    }
    if (!result) {
        fail_step = "download";
        ext->chip.reset_retries = 60;
        result = nvt_download_firmware(&ext->chip, &firmware);
    }
    ExFreePoolWithTag(image, NVT_FIRMWARE_TAG);
    if (result) {
        nvt_log_load_fw_fail(ext, fail_step, result, STATUS_UNSUCCESSFUL);
        return STATUS_UNSUCCESSFUL;
    }

    result = nvt_start_scanning(&ext->chip, &ext->fw_info);
    if (result != 0 && result != NVT_ERR_FW) {
        nvt_log_load_fw_fail(ext, "scan", result, STATUS_UNSUCCESSFUL);
        return STATUS_UNSUCCESSFUL;
    }
    return STATUS_SUCCESS;
}

static VOID NvtReleaseAllContacts(NVT_DEV_EXT *ext);

/* Heal a disabled or wedged-pending GIC-600 SPI and always leave GICD_IROUTER[intid]
 * pinned on guaranteed-online CPU 0 (MPIDR=0x0, never parked on SM8550 Windows ARM64). */
static void nvt_heal_gic_pin_cpu0(volatile void *gicd_va, uint32_t intid, uint32_t saved_prio) {
    if (!gicd_va || intid < 32U || intid >= 1020U) return;
    sm8550_gic_spi_heal_stuck(gicd_va, intid, saved_prio);
    uint32_t roff = 0x6000U + intid * 8U;
    uint64_t cur_rt = ((uint64_t)mmio_read32(gicd_va, roff + 4U) << 32) |
                      (uint64_t)mmio_read32(gicd_va, roff);
    if (cur_rt != 0ULL) {
        uint32_t reg  = (intid >> 5) * 4U;
        uint32_t mask = 1U << (intid & 31U);
        mmio_write32(gicd_va, 0x0180U + reg, mask); /* GICD_ICENABLER */
        sm8550_gic_wait_rwp(gicd_va);
        mmio_write32(gicd_va, roff,      0U);
        mmio_write32(gicd_va, roff + 4U, 0U);
        sm8550_gic_wait_rwp(gicd_va);
        mmio_write32(gicd_va, 0x0100U + reg, mask); /* GICD_ISENABLER */
        (void)mmio_read32(gicd_va, 0x0100U + reg);
        __asm__ volatile("dsb sy" ::: "memory");
    }
}

/* Sub-100us inline QUP1 SE4 (GSIV 389) self-heal on missed SPI DMA IRQ.
 * Zero sleeps, zero NTFS I/O; heals BEFORE the next SPI transfer can time out. */
static void NvtFastHealSpiGic(NVT_DEV_EXT *ext) {
    uint32_t missed = __atomic_load_n(&ext->spi.missed_irq_count, __ATOMIC_RELAXED);
    if (missed == ext->last_missed_spi_irqs) return;
    ext->last_missed_spi_irqs = missed;
    if (!ext->gicd_va || !ext->spi_irq_obj || ext->spi.poll_only) return;
    SM8550_GIC_SPI_INFO sgi;
    if (!sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &sgi)) return;
    if (ext->saved_spi_gic_prio == 0U && sgi.en == 1U && sgi.prio > 0U && sgi.prio < 0xF0U)
        ext->saved_spi_gic_prio = sgi.prio;
    if (sgi.en == 0U || (sgi.en == 1U && sgi.pend == 1U && sgi.act == 0U) || sgi.irouter != 0ULL) {
        geni_spi_set_irq_mode(&ext->spi, 0);
        nvt_heal_gic_pin_cpu0(ext->gicd_va, SM8550_GSIV_QUP1_SE4, ext->saved_spi_gic_prio);
        __atomic_fetch_add(&ext->spi_gic_heal_count, 1U, __ATOMIC_RELAXED);
        geni_spi_set_irq_mode(&ext->spi, 1);
    }
}

static VOID NvtLogModeTransition(LONG mode) {
    const char *msg = "PanelState: mode -> Suppressed (display off)\r\n";
    if (mode == NVT_EMIT_TOUCHSCREEN)
        msg = "PanelState: mode -> Touchscreen\r\n";
    else if (mode == NVT_EMIT_PTP_TOUCHPAD)
        msg = "PanelState: mode -> Precision Touchpad (Second-screen-only)\r\n";
    else if (mode == NVT_EMIT_PEN_TABLET)
        msg = "PanelState: mode -> Pen Tablet (Second-screen-only, aspect-matched, palm-suppressed)\r\n";
    ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", msg);
}

static VOID NvtRecomputeEmitMode(NVT_DEV_EXT *ext) {
    LONG panel_on = __atomic_load_n(&ext->panel_on, __ATOMIC_ACQUIRE);
    LONG dp_second = __atomic_load_n(&ext->dp_second_only, __ATOMIC_ACQUIRE);
    LONG mode = NVT_EMIT_SUPPRESSED;
    if (panel_on != 0) {
        mode = NVT_EMIT_TOUCHSCREEN;
    } else if (dp_second != 0) {
        LONG ext_mode = __atomic_load_n(&ext->ext_surface_mode, __ATOMIC_ACQUIRE);
        if (ext_mode == NVT_EXT_MODE_OFF) mode = NVT_EMIT_SUPPRESSED;
        else if (ext_mode == NVT_EXT_MODE_PEN_TABLET) mode = NVT_EMIT_PEN_TABLET;
        else mode = NVT_EMIT_PTP_TOUCHPAD;
    }
    LONG prev = __atomic_exchange_n(&ext->desired_emit_mode, mode, __ATOMIC_ACQ_REL);
    if (prev != mode) {
        __atomic_store_n(&ext->release_pending, 1, __ATOMIC_RELEASE);
        if (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0) {
            KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
        }
    }
}

static VOID NvtSyncEmitMode(NVT_DEV_EXT *ext) {
    LONG desired_mode = __atomic_load_n(&ext->desired_emit_mode, __ATOMIC_ACQUIRE);
    if (desired_mode != ext->active_emit_mode) {
        NvtReleaseAllContacts(ext);
        ext->active_emit_mode = desired_mode;
        NvtLogModeTransition(desired_mode);
    }
}

static void NvtLogPenMode(const struct nvt_chip *chip) {
    char line[80];
    size_t pos = 0;
    nvt_append_str(line, &pos, sizeof(line), "M80p scan stage=");
    nvt_append_i32(line, &pos, sizeof(line), (int)chip->pen_stage);
    nvt_append_str(line, &pos, sizeof(line), " rc=");
    nvt_append_i32(line, &pos, sizeof(line), chip->pen_rc);
    nvt_append_str(line, &pos, sizeof(line), "\r\n");
    line[pos] = 0;
    ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
}

enum hover_result { HOVER_BELOW_GATE, HOVER_NO_READ, HOVER_SHORT_READ, HOVER_SENT };

static enum hover_result NvtReportHover(NVT_DEV_EXT *ext, int active, uint16_t x, uint16_t y) {
    if (!active && !ext->pen_in_range) return HOVER_BELOW_GATE;
    PIRP irp = hid_take_read(&ext->read, FALSE);
    if (!irp) return HOVER_NO_READ;
    uint64_t sample = __atomic_load_n(&ext->pressure_sample, __ATOMIC_ACQUIRE);
    uint16_t pressure = 0;
    uint64_t sample_time = 0, ticks_per_second = 0;
    if (active && sample) {
        LARGE_INTEGER frequency;
        uint64_t now = (uint64_t)KeQueryPerformanceCounter(&frequency).QuadPart;
        sample_time = now;
        ticks_per_second = (uint64_t)frequency.QuadPart;
        /* Store the low 48 counter bits; unsigned modular age handles wrap. */
        uint64_t age = (now - (sample >> 16)) & 0xffffffffffffULL;
        if (age < (uint64_t)frequency.QuadPart / 5U) pressure = (uint16_t)sample;
    }
    ULONG len = IoGetCurrentIrpStackLocation(irp)->Parameters.DeviceIoControl.OutputBufferLength;
    if (!irp->UserBuffer || len < 8U) {
        hid_complete_irp(irp, STATUS_BUFFER_TOO_SMALL, 0);
        return HOVER_SHORT_READ;
    }
    if (pressure && !ext->tip_state) {
        ext->tip_state = 1;
        ext->down_x = x;
        ext->down_y = y;
        ext->down_time = sample_time;
    }
    uint16_t out_x = x, out_y = y;
    if (ext->tip_state == 1) {
        int dx = (int)x - ext->down_x, dy = (int)y - ext->down_y;
        /* Keep a resting tip stable. A stroke started promptly gets a smaller
         * breakout distance. After breakout all samples pass through. */
        int radius = sample_time - ext->down_time < ticks_per_second / 10U ? 96 : 192;
        if (!pressure || (dx >= -radius && dx <= radius && dy >= -radius && dy <= radius)) {
            out_x = ext->down_x;
            out_y = ext->down_y;
        } else { ext->tip_state = 2; }
    }
    if (!pressure) ext->tip_state = 0;
    m80_smooth_hover(&ext->hover_filter, active, pressure, &out_x, &out_y);
    unsigned mod = M80_PEN_MOD_NONE;
    uint64_t deadline = __atomic_load_n(&ext->barrel_deadline, __ATOMIC_ACQUIRE);
    if (active && deadline && (uint64_t)KeQueryPerformanceCounter(NULL).QuadPart < deadline) {
        LONG bm = __atomic_load_n(&ext->barrel_mode, __ATOMIC_ACQUIRE);
        if (bm == (LONG)M80_PEN_MOD_BARREL || bm == (LONG)M80_PEN_MOD_ERASER) mod = (unsigned)bm;
    }
    uint8_t flags = m80_pen_compose_flags(active, &pressure, mod, &ext->pen_in_range, &ext->pen_inverted);
    if (!flags) ext->tip_state = 0;
    uint8_t report[] = {NVT_REPORT_ID_PEN, flags, (uint8_t)out_x, (uint8_t)(out_x >> 8), (uint8_t)out_y, (uint8_t)(out_y >> 8), (uint8_t)pressure, (uint8_t)(pressure >> 8)};
    for (size_t i = 0; i < sizeof(report); ++i) ((uint8_t *)irp->UserBuffer)[i] = report[i];
    ext->pen_x = x;
    ext->pen_y = y;
    hid_complete_irp(irp, STATUS_SUCCESS, sizeof(report));
    __atomic_fetch_add(&ext->pen_hid_sent_count, 1U, __ATOMIC_RELAXED);
    if (pressure && !ext->pen_contact_seen) {
        ext->pen_contact_seen = 1;
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "M80p: first HID tip down with pressure delivered\r\n");
    }
    return HOVER_SENT;
}

static VOID NvtReadFrame(NVT_DEV_EXT *ext) {
    uint8_t peek[NVT_THP_PEEK_LEN];
    if (nvt_peek_frame_header(&ext->chip, peek) != 0) {
        __atomic_fetch_add(&ext->spi_err_count, 1U, __ATOMIC_RELAXED);
        if (++ext->consec_err == 5U) {
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtRecover: 5x spi_err -> full chip+SPI+GIC recover\r\n");
            __atomic_store_n(&ext->wd_pending, 1, __ATOMIC_RELEASE);
            ext->consec_err = 0U;
        }
        return;
    }
    /* If DMA completed on hardware while GIC_SPI 357 missed/masked, heal GSIV 389 inline (<0.1ms)
     * BEFORE the tip-plane / full-frame SPI read so we never stack back-to-back SPI timeouts. */
    NvtFastHealSpiGic(ext);
    if (!nvt_peek_valid(peek)) {
        if (++ext->consec_err == 20U) {
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtRecover: 20x bad_peek -> re-start scanning\r\n");
            (void)nvt_start_scanning(&ext->chip, &ext->fw_info);
            ext->last_counter = UINT32_MAX;
            ext->consec_err = 0U;
        }
        return;
    }
    unsigned cnt = nvt_peek_counter(peek);
    if (cnt == ext->last_counter) return;
    /* The two tip planes end at this byte. Skip unused ring and mutual data
     * on pen frames; when no BLE pen is active and we are not in range (or in
     * Pen Tablet recent-hover grace window), skip the tip-plane SPI DMA read
     * so finger-only scans have zero extra overhead. */
    size_t frame_len = NVT_THP_FRAME_LEN;
    int read_status;
    if (peek[0x38] == 0x1d) {
        if (ext->pen_frame_seen && !ext->pen_in_range) {
            LARGE_INTEGER pfreq;
            uint64_t pnow = (uint64_t)KeQueryPerformanceCounter(&pfreq).QuadPart;
            uint64_t deadline = __atomic_load_n(&ext->pen_report_deadline, __ATOMIC_ACQUIRE);
            LONG dm_peek = __atomic_load_n(&ext->desired_emit_mode, __ATOMIC_ACQUIRE);
            uint64_t eff_dl = m80_pen_effective_deadline(
                dm_peek == NVT_EMIT_PEN_TABLET, 0, deadline,
                ext->last_pen_frame_time, pnow, (uint64_t)pfreq.QuadPart);
            if (!eff_dl || pnow >= eff_dl) {
                ext->consec_err = 0U;
                ext->last_counter = cnt;
                __atomic_fetch_add(&ext->frame_count, 1U, __ATOMIC_RELAXED);
                return;
            }
        }
        frame_len = NVT_THP_HEADER_LEN + 0x40 + 36 + 1920;
        read_status = nvt_read(&ext->chip, ext->chip.map->event_buf + NVT_THP_HEADER_LEN - 1,
                               ext->frame_buf + NVT_THP_HEADER_LEN, frame_len - NVT_THP_HEADER_LEN);
    } else {
        read_status = nvt_read_frame(&ext->chip, ext->frame_buf);
    }
    NvtFastHealSpiGic(ext);
    if (read_status != 0) {
        __atomic_fetch_add(&ext->spi_err_count, 1U, __ATOMIC_RELAXED);
        return;
    }
    if (!nvt_frame_header_valid(ext->frame_buf)) return;
    /* The chip may have switched from a 0x1d pen frame to a finger frame during the
     * short read; immediately fetch the full matrix so the finger frame is never dropped. */
    if (frame_len < NVT_THP_FRAME_LEN && ext->frame_buf[NVT_THP_HEADER_LEN + 0x38] != 0x1d) {
        frame_len = NVT_THP_FRAME_LEN;
        if (nvt_read_frame(&ext->chip, ext->frame_buf) != 0) {
            __atomic_fetch_add(&ext->spi_err_count, 1U, __ATOMIC_RELAXED);
            return;
        }
        if (!nvt_frame_header_valid(ext->frame_buf)) return;
    }
    ext->consec_err = 0U;
    /* The producer can advance between the peek and the full SPI read. */
    unsigned frame_counter = nvt_frame_counter(ext->frame_buf);
    if (frame_counter == ext->last_counter) return;
    ext->last_counter = frame_counter;
    __atomic_fetch_add(&ext->frame_count, 1U, __ATOMIC_RELAXED);

    unsigned ftype = nvt_frame_type(ext->frame_buf);
    unsigned dtype = ext->frame_buf[NVT_THP_HEADER_LEN + 0x38U];
    NvtSyncEmitMode(ext);
    if (dtype == 0x1DU) {
        /* Pen input is active on the internal display and in Second-screen-only Pen Tablet mode. */
        if (ext->active_emit_mode != NVT_EMIT_TOUCHSCREEN &&
            ext->active_emit_mode != NVT_EMIT_PEN_TABLET) return;
        uint16_t x = ext->pen_x, y = ext->pen_y;
        int signal[2] = {0};
        LARGE_INTEGER freq;
        uint64_t deadline = __atomic_load_n(&ext->pen_report_deadline, __ATOMIC_ACQUIRE);
        uint64_t now = (uint64_t)KeQueryPerformanceCounter(&freq).QuadPart;
        int is_pen_tablet = (ext->active_emit_mode == NVT_EMIT_PEN_TABLET) ? 1 : 0;
        int pen_active_now = (ext->pen_in_range || ext->pen_inverted) ? 1 : 0;
        uint64_t eff_deadline = m80_pen_effective_deadline(
            is_pen_tablet, pen_active_now, deadline,
            ext->last_pen_frame_time, now, (uint64_t)freq.QuadPart);
        uint16_t ratio_q12 = is_pen_tablet ? __atomic_load_n(&ext->pen_aspect_q12, __ATOMIC_ACQUIRE) : 0U;
        uint16_t area_pct  = is_pen_tablet ? __atomic_load_n(&ext->pen_area_pct, __ATOMIC_ACQUIRE) : 100U;
        int roi_x_lo = 0, roi_x_hi = 59, roi_y_lo = 0, roi_y_hi = 39;
        if (is_pen_tablet) {
            nvt_pen_active_roi(ratio_q12, area_pct, 3, &roi_x_lo, &roi_x_hi, &roi_y_lo, &roi_y_hi);
        }
        int local_gate = m80_pen_signal_gate(is_pen_tablet, pen_active_now);
        int full_gate  = m80_pen_signal_gate(is_pen_tablet, 0);
        int active = m80_track_pen_roi(&ext->pen_axes, ext->frame_buf, frame_len,
                                       pen_active_now, local_gate, full_gate,
                                       roi_x_lo, roi_x_hi, roi_y_lo, roi_y_hi,
                                       eff_deadline, now, (uint64_t)freq.QuadPart, &x, &y, signal);
        if (active) {
            ext->last_pen_frame_time = now;
            if (!is_pen_tablet) {
                __atomic_store_n(&ext->pen_scan_deadline, now + (uint64_t)freq.QuadPart * 8ULL, __ATOMIC_RELEASE);
            }
        }
        if (active && is_pen_tablet) {
            nvt_pen_map_area(&x, &y, ratio_q12, area_pct);
        }
        if (!ext->pen_frame_seen) {
            ext->pen_frame_seen = 1;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "M80p: first stylus frame\r\n");
        }
        if (active) ext->finger_frames_after_pen = 0;
        enum hover_result result = NvtReportHover(ext, active, x, y);
#if NVT_VERBOSE_LOG
        int strength = signal[0] < signal[1] ? signal[0] : signal[1];
        unsigned count = ++ext->pen_diag_count;
        if (strength >= ext->next_signal_level || !(ext->pen_diag_reasons & (1U << result)) ||
            (count && !(count & (count - 1)))) {
            static const char *const reason[] = {"gate", "no-read", "short-read", "sent"};
            char line[128];
            size_t pos = 0;
            if (strength >= ext->next_signal_level) ext->next_signal_level = 2 * strength + 1;
            ext->pen_diag_reasons |= 1U << result;
            nvt_append_str(line, &pos, sizeof(line), "M80p diag frames=");
            nvt_append_i32(line, &pos, sizeof(line), (int)(count & 0x7fffffffU));
            nvt_append_str(line, &pos, sizeof(line), " tip40/60=");
            nvt_append_i32(line, &pos, sizeof(line), signal[0]);
            nvt_append_str(line, &pos, sizeof(line), "/");
            nvt_append_i32(line, &pos, sizeof(line), signal[1]);
            nvt_append_str(line, &pos, sizeof(line), active ? " active " : " idle ");
            nvt_append_str(line, &pos, sizeof(line), reason[result]);
            nvt_append_str(line, &pos, sizeof(line), "\r\n");
            line[pos] = 0;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
        }
#else
        (void)result;
#endif
        if (ext->pen_in_range && !ext->pen_hover_seen) {
            ext->pen_hover_seen = 1;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "M80p: first HID hover report delivered\r\n");
        }
        return;
    }
    if (ftype != 2U && ftype != 4U) return;
    unsigned fng_limit = (ext->active_emit_mode == NVT_EMIT_PEN_TABLET) ? 12U : 4U;
    if (ext->pen_in_range && ++ext->finger_frames_after_pen >= fng_limit) {
        ext->pen_axes.valid = 0;
        NvtReportHover(ext, 0, ext->pen_x, ext->pen_y);
    }
    if (ext->active_emit_mode == NVT_EMIT_SUPPRESSED ||
        ext->active_emit_mode == NVT_EMIT_PEN_TABLET) {
        return;
    }
    nvt_frame_matrix(ext->frame_buf, ext->matrix_buf);

    int mn = ext->matrix_buf[0], mx = ext->matrix_buf[0];
    for (int q = 1; q < NVT_NODES; q++) {
        if (ext->matrix_buf[q] < mn) mn = ext->matrix_buf[q];
        if (ext->matrix_buf[q] > mx) mx = ext->matrix_buf[q];
    }
    /* Real NT36532E capacitance matrix is centered near ~10000; reject non-matrix / corrupt frames */
    if (mn < 0 || mx > 25000) {
#if NVT_VERBOSE_LOG
        if (ext->diag_frames < 30U) {
            char line[128];
            size_t pos = 0;
            nvt_append_str(line, &pos, sizeof(line), "DROP bad_mat t=");
            nvt_append_i32(line, &pos, sizeof(line), (int)ftype);
            nvt_append_str(line, &pos, sizeof(line), " dt=");
            nvt_append_i32(line, &pos, sizeof(line), (int)dtype);
            nvt_append_str(line, &pos, sizeof(line), " mn=");
            nvt_append_i32(line, &pos, sizeof(line), mn);
            nvt_append_str(line, &pos, sizeof(line), " mx=");
            nvt_append_i32(line, &pos, sizeof(line), mx);
            nvt_append_str(line, &pos, sizeof(line), "\r\n");
            line[pos] = 0;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
            ext->diag_frames++;
        }
#endif
        return;
    }

    struct nvt_contact contacts[NVT_SLOTS];
    int n = nvt_touch_process(ext->core, ext->matrix_buf, ftype, contacts, NVT_SLOTS);
#if NVT_VERBOSE_LOG
    if (ext->diag_frames < 8U || (n > 0 && ext->diag_frames < 30U)) {
        char line[192];
        size_t pos = 0;
        nvt_append_str(line, &pos, sizeof(line), "F#");
        nvt_append_i32(line, &pos, sizeof(line), (int)ext->diag_frames);
        nvt_append_str(line, &pos, sizeof(line), " t=");
        nvt_append_i32(line, &pos, sizeof(line), (int)ftype);
        nvt_append_str(line, &pos, sizeof(line), " dt=");
        nvt_append_i32(line, &pos, sizeof(line), (int)dtype);
        nvt_append_str(line, &pos, sizeof(line), " ref=");
        nvt_append_i32(line, &pos, sizeof(line), ext->core->have_reference);
        nvt_append_str(line, &pos, sizeof(line), " mn=");
        nvt_append_i32(line, &pos, sizeof(line), mn);
        nvt_append_str(line, &pos, sizeof(line), " mx=");
        nvt_append_i32(line, &pos, sizeof(line), mx);
        nvt_append_str(line, &pos, sizeof(line), " n=");
        nvt_append_i32(line, &pos, sizeof(line), n);
        for (int k = 0; k < n && k < 3; k++) {
            nvt_append_str(line, &pos, sizeof(line), " [");
            nvt_append_i32(line, &pos, sizeof(line), contacts[k].tracking_id);
            nvt_append_str(line, &pos, sizeof(line), ":");
            nvt_append_i32(line, &pos, sizeof(line), contacts[k].x);
            nvt_append_str(line, &pos, sizeof(line), ",");
            nvt_append_i32(line, &pos, sizeof(line), contacts[k].y);
            nvt_append_str(line, &pos, sizeof(line), " p=");
            nvt_append_i32(line, &pos, sizeof(line), contacts[k].peak);
            nvt_append_str(line, &pos, sizeof(line), "]");
        }
        nvt_append_str(line, &pos, sizeof(line), "\r\n");
        line[pos] = 0;
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
        ext->diag_frames++;
    }
#endif
    if (n < 0) return;
    if (n > (int)NVT_MAX_REPORT_CONTACTS) n = (int)NVT_MAX_REPORT_CONTACTS;

    /* STRICT routing:
     *   - PC-only / Extend / Clone (internal panel ON) -> Touchscreen
     *   - Second-screen-only (internal panel OFF, DP/HDMI ON) -> 12.4" Precision Touchpad
     *   - Both OFF (sleep/blank) -> Suppressed */
    if (ext->active_emit_mode == NVT_EMIT_SUPPRESSED) {
        return;
    }
    if (ext->active_emit_mode == NVT_EMIT_PTP_TOUCHPAD) {
        uint8_t mode = __atomic_load_n(&ext->ptp_input_mode, __ATOMIC_ACQUIRE);
        uint8_t sel  = __atomic_load_n(&ext->ptp_selective, __ATOMIC_ACQUIRE);
        if (mode == NVT_PTP_INPUT_MODE_MOUSE || (sel & 0x01U) == 0U) {
            return;
        }
        int ptp_n = (n > (int)NVT_PTP_MAX_CONTACTS) ? (int)NVT_PTP_MAX_CONTACTS : n;
        NVT_HID_PTP_REPORT ptp;
        for (size_t i = 0; i < sizeof(ptp); i++) ((uint8_t *)&ptp)[i] = 0;
        ptp.report_id = NVT_REPORT_ID_PTP;
        ptp.scan_time = hid_scan_time_100us();
        int out_n = 0;

        for (int i = 0; i < ptp_n && out_n < (int)NVT_PTP_MAX_CONTACTS; i++) {
            int cx = contacts[i].x < 0 ? 0 : (contacts[i].x > 30479 ? 30479 : contacts[i].x);
            int cy = contacts[i].y < 0 ? 0 : (contacts[i].y > 20319 ? 20319 : contacts[i].y);
            ptp.contacts[out_n].flags = 0x03U; /* Confidence=1 (bit 0), Tip=1 (bit 1) */
            ptp.contacts[out_n].contact_id = (uint8_t)contacts[i].tracking_id;
            ptp.contacts[out_n].x = (uint16_t)cx;
            ptp.contacts[out_n].y = (uint16_t)(20319 - cy);
            out_n++;
        }
        for (int p = 0; p < ext->prev_count && out_n < (int)NVT_PTP_MAX_CONTACTS; p++) {
            uint8_t pid = ext->prev_contacts[p].contact_id;
            BOOLEAN still_down = FALSE;
            for (int i = 0; i < ptp_n; i++) {
                if ((uint8_t)contacts[i].tracking_id == pid) { still_down = TRUE; break; }
            }
            if (!still_down) {
                ptp.contacts[out_n].flags = 0x01U; /* Confidence=1, Tip=0 = clean PTP lift */
                ptp.contacts[out_n].contact_id = pid;
                ptp.contacts[out_n].x = ext->prev_contacts[p].x;
                ptp.contacts[out_n].y = ext->prev_contacts[p].y;
                out_n++;
            }
        }
        if (out_n == 0) return;
        ptp.contact_count = (uint8_t)out_n;
        ptp.buttons = 0U;

        PIRP irp = hid_take_read(&ext->read, FALSE);
        if (!irp)
            return;
        ext->prev_count = ptp_n;
        for (int i = 0; i < ptp_n; i++) {
            ext->prev_contacts[i].flags = 0x07U;
            ext->prev_contacts[i].contact_id = ptp.contacts[i].contact_id;
            ext->prev_contacts[i].x = ptp.contacts[i].x;
            ext->prev_contacts[i].y = ptp.contacts[i].y;
        }
        ULONG length = IoGetCurrentIrpStackLocation(irp)->Parameters.DeviceIoControl.OutputBufferLength;
        if (irp->UserBuffer && length >= sizeof(NVT_HID_PTP_REPORT)) {
            *(NVT_HID_PTP_REPORT *)irp->UserBuffer = ptp;
            irp->IoStatus.Status = STATUS_SUCCESS;
            irp->IoStatus.Information = sizeof(NVT_HID_PTP_REPORT);
            IoCompleteRequest(irp, IO_KEYBOARD_INCREMENT);
            if (!ext->ptp_first_logged) {
                ext->ptp_first_logged = TRUE;
                ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log",
                             "PTP: first 12.4in Precision Touchpad report delivered\r\n");
            }
        } else {
            hid_complete_irp(irp, STATUS_BUFFER_TOO_SMALL, 0);
        }
        return;
    }

    /* Build WHLK-compliant parallel report: active contacts (Tip=1) + lifted previous contacts (Tip=0) */
    NVT_HID_TOUCH_REPORT rep_local;
    for (size_t i = 0; i < sizeof(rep_local); i++) ((uint8_t *)&rep_local)[i] = 0;
    rep_local.report_id = NVT_REPORT_ID_TOUCH;
    rep_local.scan_time = hid_scan_time_100us();
    int out_n = 0;

    for (int i = 0; i < n && out_n < (int)NVT_MAX_REPORT_CONTACTS; i++) {
        int cx = contacts[i].x < 0 ? 0 : (contacts[i].x > 30479 ? 30479 : contacts[i].x);
        int cy = contacts[i].y < 0 ? 0 : (contacts[i].y > 20319 ? 20319 : contacts[i].y);
        rep_local.contacts[out_n].flags = 0x07U; /* Tip=1, InRange=1, Confidence=1 */
        rep_local.contacts[out_n].contact_id = (uint8_t)contacts[i].tracking_id;
        rep_local.contacts[out_n].x = (uint16_t)cx;
        rep_local.contacts[out_n].y = (uint16_t)(20319 - cy);
        out_n++;
    }
    /* Append explicit lift-off (Tip=0, InRange=0, Confidence=1) for any previously active contact now gone */
    for (int p = 0; p < ext->prev_count && out_n < (int)NVT_MAX_REPORT_CONTACTS; p++) {
        uint8_t pid = ext->prev_contacts[p].contact_id;
        BOOLEAN still_down = FALSE;
        for (int i = 0; i < n; i++) {
            if ((uint8_t)contacts[i].tracking_id == pid) { still_down = TRUE; break; }
        }
        if (!still_down) {
            rep_local.contacts[out_n] = ext->prev_contacts[p];
            rep_local.contacts[out_n].flags = 0x04U; /* Tip=0, InRange=0, Confidence=1 = clean lift */
            out_n++;
        }
    }

    /* Do not spam idle empty reports when no finger is down and none just lifted */
    if (out_n == 0) return;
    rep_local.contact_count = (uint8_t)out_n;

    PIRP irp = hid_take_read(&ext->read, FALSE);
    if (!irp)
        return;
    /* Update previous active set ONLY after confirming a HID READ IRP is completing */
    ext->prev_count = n;
    for (int i = 0; i < n; i++) {
        ext->prev_contacts[i] = rep_local.contacts[i];
    }
    ULONG length = IoGetCurrentIrpStackLocation(irp)->Parameters.DeviceIoControl.OutputBufferLength;
    if (irp->UserBuffer && length >= sizeof(NVT_HID_TOUCH_REPORT)) {
        *(NVT_HID_TOUCH_REPORT *)irp->UserBuffer = rep_local;
        irp->IoStatus.Status = STATUS_SUCCESS;
        irp->IoStatus.Information = sizeof(NVT_HID_TOUCH_REPORT);
        IoCompleteRequest(irp, IO_KEYBOARD_INCREMENT);
    } else {
        hid_complete_irp(irp, STATUS_BUFFER_TOO_SMALL, 0);
    }
}

static VOID NvtReleaseAllContacts(NVT_DEV_EXT *ext) {
    if (ext->prev_count <= 0) return;
    if (ext->active_emit_mode == NVT_EMIT_PTP_TOUCHPAD) {
        NVT_HID_PTP_REPORT ptp;
        for (size_t i = 0; i < sizeof(ptp); i++) ((uint8_t *)&ptp)[i] = 0;
        ptp.report_id = NVT_REPORT_ID_PTP;
        ptp.scan_time = hid_scan_time_100us();
        int out_n = ext->prev_count;
        if (out_n > (int)NVT_PTP_MAX_CONTACTS) out_n = (int)NVT_PTP_MAX_CONTACTS;
        for (int p = 0; p < out_n; p++) {
            ptp.contacts[p].flags = 0x01U; /* Confidence=1, Tip=0 = clean PTP lift */
            ptp.contacts[p].contact_id = ext->prev_contacts[p].contact_id;
            ptp.contacts[p].x = ext->prev_contacts[p].x;
            ptp.contacts[p].y = ext->prev_contacts[p].y;
        }
        ext->prev_count = 0;
        ptp.contact_count = (uint8_t)out_n;
        PIRP irp = hid_take_read(&ext->read, FALSE);
        if (!irp) return;
        ULONG length = IoGetCurrentIrpStackLocation(irp)->Parameters.DeviceIoControl.OutputBufferLength;
        if (irp->UserBuffer && length >= sizeof(NVT_HID_PTP_REPORT)) {
            *(NVT_HID_PTP_REPORT *)irp->UserBuffer = ptp;
            irp->IoStatus.Status = STATUS_SUCCESS;
            irp->IoStatus.Information = sizeof(NVT_HID_PTP_REPORT);
            IoCompleteRequest(irp, IO_KEYBOARD_INCREMENT);
        } else {
            hid_complete_irp(irp, STATUS_BUFFER_TOO_SMALL, 0);
        }
        return;
    }
    NVT_HID_TOUCH_REPORT rep_local;
    for (size_t i = 0; i < sizeof(rep_local); i++) ((uint8_t *)&rep_local)[i] = 0;
    rep_local.report_id = NVT_REPORT_ID_TOUCH;
    rep_local.scan_time = hid_scan_time_100us();
    int out_n = ext->prev_count;
    if (out_n > (int)NVT_MAX_REPORT_CONTACTS) out_n = (int)NVT_MAX_REPORT_CONTACTS;
    for (int p = 0; p < out_n; p++) {
        rep_local.contacts[p] = ext->prev_contacts[p];
        rep_local.contacts[p].flags = 0x04U; /* Tip=0, InRange=0, Confidence=1 = clean lift */
    }
    ext->prev_count = 0;
    rep_local.contact_count = (uint8_t)out_n;
    PIRP irp = hid_take_read(&ext->read, FALSE);
    if (!irp) return;
    ULONG length = IoGetCurrentIrpStackLocation(irp)->Parameters.DeviceIoControl.OutputBufferLength;
    if (irp->UserBuffer && length >= sizeof(NVT_HID_TOUCH_REPORT)) {
        *(NVT_HID_TOUCH_REPORT *)irp->UserBuffer = rep_local;
        irp->IoStatus.Status = STATUS_SUCCESS;
        irp->IoStatus.Information = sizeof(NVT_HID_TOUCH_REPORT);
        IoCompleteRequest(irp, IO_KEYBOARD_INCREMENT);
    } else {
        hid_complete_irp(irp, STATUS_BUFFER_TOO_SMALL, 0);
    }
}

static void nvt_recover_chip(NVT_DEV_EXT *ext, const char *tag) {
    const char *res = "alive";
    uint8_t peek[NVT_THP_PEEK_LEN];
    uint32_t stray_pin = 0xFFFFFFFFU, stray_cfg = 0U, stray_cnt = 0U;
    SM8550_GIC_SPI_INFO gi = { 1U, 0U, 0U, 1U, 0x80U, 0U, 0ULL };
    SM8550_GIC_SPI_INFO gi_pre = gi;
    SM8550_GIC_SPI_INFO sgi = { 1U, 0U, 0U, 1U, 0x80U, 0U, 0ULL };
    BOOLEAN healed_gic = FALSE;
    BOOLEAN healed_spi_gic = FALSE;
    BOOLEAN is_wd = (tag && tag[0] == 'N' && tag[1] == 'v' && tag[2] == 't' && tag[3] == 'W');

    (void)nvt_vote_qup1_and_pins(ext);
    if (ext->tlmm_va) {
        stray_cnt = sm8550_tlmm_mask_stray_irqs(ext->tlmm_va, &stray_pin, &stray_cfg);
        if (stray_cnt > 0U) {
            __atomic_store_n(&ext->last_stray_pin, stray_pin, __ATOMIC_RELAXED);
            __atomic_store_n(&ext->last_stray_cfg, stray_cfg, __ATOMIC_RELAXED);
        }
    }

    /* Heal QUP1 SE4 GIC_SPI 357 (GSIV 0x185) ONLY if truly disabled or if the SE hardware
     * actually has an asserted unserviced IRQ status bit with zero ISR progress (never on
     * idle GIC pending state, which otherwise stalls NvtInputThread and spams NTFS logs). */
    SM8550_GIC_SPI_INFO sgi_pre = sgi;
    if (ext->gicd_va && ext->spi_irq_obj &&
        sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &sgi)) {
        sgi_pre = sgi;
        if (ext->saved_spi_gic_prio == 0U && sgi.en == 1U && sgi.prio > 0U && sgi.prio < 0xF0U)
            ext->saved_spi_gic_prio = sgi.prio;
        BOOLEAN spi_need_heal = (sgi.en == 0U);
        if (!spi_need_heal && sgi.en == 1U && sgi.pend == 1U && sgi.act == 0U && ext->spi_va) {
            uint32_t se_stat = mmio_read32(ext->spi_va, SE_GENI_M_IRQ_STATUS) |
                               mmio_read32(ext->spi_va, SE_GENI_S_IRQ_STATUS) |
                               mmio_read32(ext->spi_va, SE_DMA_TX_IRQ_STAT) |
                               mmio_read32(ext->spi_va, SE_DMA_RX_IRQ_STAT);
            if (se_stat != 0U) {
                ULONG before_spi = __atomic_load_n(&ext->spi_irq_count, __ATOMIC_RELAXED);
                ws_sleep_ms(1);
                SM8550_GIC_SPI_INFO sgi2;
                uint32_t se_stat2 = mmio_read32(ext->spi_va, SE_GENI_M_IRQ_STATUS) |
                                    mmio_read32(ext->spi_va, SE_GENI_S_IRQ_STATUS) |
                                    mmio_read32(ext->spi_va, SE_DMA_TX_IRQ_STAT) |
                                    mmio_read32(ext->spi_va, SE_DMA_RX_IRQ_STAT);
                if (se_stat2 != 0U &&
                    sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &sgi2) &&
                    sgi2.en == 1U && sgi2.pend == 1U && sgi2.act == 0U &&
                    __atomic_load_n(&ext->spi_irq_count, __ATOMIC_RELAXED) == before_spi) {
                    sgi_pre = sgi2;
                    spi_need_heal = TRUE;
                }
            }
        }
        if (spi_need_heal) {
            geni_spi_set_irq_mode(&ext->spi, 0);
            nvt_heal_gic_pin_cpu0(ext->gicd_va, SM8550_GSIV_QUP1_SE4, ext->saved_spi_gic_prio);
            __atomic_fetch_add(&ext->spi_gic_heal_count, 1U, __ATOMIC_RELAXED);
            (void)sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &sgi);
            geni_spi_set_irq_mode(&ext->spi, 1);
            healed_spi_gic = TRUE;
        }
    }

    BOOLEAN ok = (nvt_peek_frame_header(&ext->chip, peek) == 0 && nvt_peek_valid(peek));
    if (!ok) {
        /* Perform SPI reinit + scan/FW reload in safe sleep+poll mode (immune to GIC_SPI 357 glitches) */
        BOOLEAN had_irq = (ext->spi_irq_obj != NULL);
        if (had_irq)
            geni_spi_set_irq_mode(&ext->spi, 0);
        (void)nvt_reinit_spi_hw(ext);
        if (nvt_start_scanning(&ext->chip, &ext->fw_info) == 0) {
            ext->applied_charger_mode = -1;
            __atomic_store_n(&ext->applied_high_response, -1L, __ATOMIC_RELEASE);
            ws_sleep_ms(15);
            ok = (nvt_peek_frame_header(&ext->chip, peek) == 0 && nvt_peek_valid(peek));
            if (ok) res = "scan_ok";
        }
        if (!ok) {
            /* Panel/D3 power collapse wipes NT36532E RAM firmware: reload firmware cleanly */
            nvt_touch_reset(ext->core);
            if (NT_SUCCESS(nvt_load_firmware(ext))) {
                ext->applied_charger_mode = -1;
                __atomic_store_n(&ext->applied_high_response, -1L, __ATOMIC_RELEASE);
                ok = TRUE;
                res = "fw_reload_ok";
            } else {
                res = "fw_reload_fail";
            }
        }
        if (had_irq && ok) {
            if (ext->gicd_va) {
                SM8550_GIC_SPI_INFO sgi2;
                if (sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &sgi2) && sgi2.en == 0U) {
                    nvt_heal_gic_pin_cpu0(ext->gicd_va, SM8550_GSIV_QUP1_SE4, ext->saved_spi_gic_prio);
                    __atomic_fetch_add(&ext->spi_gic_heal_count, 1U, __ATOMIC_RELAXED);
                    healed_spi_gic = TRUE;
                }
            }
            geni_spi_set_irq_mode(&ext->spi, 1);
            /* Verify IRQ-mode SPI works; if GIC_SPI 357 is broken, fall back to zero-spin sleep+poll so touch never dies */
            if (nvt_peek_frame_header(&ext->chip, peek) != 0) {
                geni_spi_set_irq_mode(&ext->spi, 0);
                res = "fw_ok_poll_fb";
            }
        }
    }
    ext->last_counter = UINT32_MAX;
    ext->consec_err = 0U;
    if (ext->tlmm_va && !__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE)) {
        uint32_t icfg = mmio_read32(ext->tlmm_va, TLMM_GPIO_INTR_CFG(SHENG_GPIO_TOUCH_IRQ));
        if ((icfg & 0xFFU) != 0x77U || !ok) {
            sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, TRUE);
        }
        if (ext->gicd_va && ext->irq_obj &&
            sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, &gi)) {
            gi_pre = gi;
            if (ext->saved_gic_prio == 0U && gi.en == 1U && gi.prio > 0U && gi.prio < 0xF0U)
                ext->saved_gic_prio = gi.prio;
            BOOLEAN need_heal = (gi.en == 0U);
            if (!need_heal && gi.en == 1U && gi.pend == 1U && gi.act == 0U &&
                sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ)) {
                ULONG before_irq = __atomic_load_n(&ext->irq_count, __ATOMIC_RELAXED);
                ws_sleep_ms(1);
                SM8550_GIC_SPI_INFO gi2;
                if (sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, &gi2) &&
                    gi2.en == 1U && gi2.pend == 1U && gi2.act == 0U &&
                    sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ) &&
                    __atomic_load_n(&ext->irq_count, __ATOMIC_RELAXED) == before_irq) {
                    gi_pre = gi2;
                    need_heal = TRUE;
                }
            }
            if (need_heal) {
                /* Heal disabled OR wedged-pending GSIV 240 AFTER sweeping stray TLMM pins */
                (void)sm8550_tlmm_mask_stray_irqs(ext->tlmm_va, NULL, NULL);
                sm8550_gpio_intr_clear(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ);
                nvt_heal_gic_pin_cpu0(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, ext->saved_gic_prio);
                __atomic_fetch_add(&ext->gic_heal_count, 1U, __ATOMIC_RELAXED);
                (void)sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, &gi);
                healed_gic = TRUE;
            }
        }
    }

    /* Avoid spamming NTFS (and stalling NvtInputThread) during healthy watchdog ticks;
     * also rate-limit repeated spi389-only heals so the 64 KB log cap never blinds diagnostics. */
    if (is_wd && !healed_gic && ok && stray_cnt == 0U && gi.en == 1U) {
        if (!healed_spi_gic) {
#if NVT_VERBOSE_LOG
            ULONG cnt = ++ext->wd_alive_logs;
            if (cnt > 2U && (cnt % 64U) != 0U)
                return;
#else
            return;
#endif
        } else {
            ULONG scnt = __atomic_load_n(&ext->spi_gic_heal_count, __ATOMIC_RELAXED);
            if (scnt > 8U && (scnt % 64U) != 0U)
                return;
        }
    }

    char line[288];
    size_t pos = 0;
    nvt_append_str(line, &pos, sizeof(line), tag);
    nvt_append_str(line, &pos, sizeof(line), ": res=");
    nvt_append_str(line, &pos, sizeof(line), res);
    nvt_append_str(line, &pos, sizeof(line), " irq=");
    nvt_append_i32(line, &pos, sizeof(line), (int)__atomic_load_n(&ext->irq_count, __ATOMIC_RELAXED));
    nvt_append_str(line, &pos, sizeof(line), " frm=");
    nvt_append_i32(line, &pos, sizeof(line), (int)__atomic_load_n(&ext->frame_count, __ATOMIC_RELAXED));
    nvt_append_str(line, &pos, sizeof(line), " err=");
    nvt_append_i32(line, &pos, sizeof(line), (int)__atomic_load_n(&ext->spi_err_count, __ATOMIC_RELAXED));
    nvt_append_str(line, &pos, sizeof(line), " g25=");
    nvt_append_i32(line, &pos, sizeof(line), sm8550_gpio_read(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ) ? 1 : 0);
    nvt_append_str(line, &pos, sizeof(line), " gic240=");
    nvt_append_i32(line, &pos, sizeof(line), (int)gi_pre.en);
    nvt_append_str(line, &pos, sizeof(line), "/");
    nvt_append_i32(line, &pos, sizeof(line), (int)gi_pre.pend);
    nvt_append_str(line, &pos, sizeof(line), "/");
    nvt_append_i32(line, &pos, sizeof(line), (int)gi_pre.act);
    nvt_append_str(line, &pos, sizeof(line), " pr=");
    nvt_append_hex32(line, &pos, sizeof(line), gi_pre.prio);
    nvt_append_str(line, &pos, sizeof(line), " gr=");
    nvt_append_i32(line, &pos, sizeof(line), (int)gi_pre.grp);
    nvt_append_str(line, &pos, sizeof(line), " cf=");
    nvt_append_i32(line, &pos, sizeof(line), (int)gi_pre.cfg);
    nvt_append_str(line, &pos, sizeof(line), " rt=");
    nvt_append_hex32(line, &pos, sizeof(line), (uint32_t)(gi_pre.irouter & 0xFFFFFFFFULL));
    if (healed_gic) {
        nvt_append_str(line, &pos, sizeof(line), "->HEALED(rt=");
        nvt_append_hex32(line, &pos, sizeof(line), (uint32_t)(gi.irouter & 0xFFFFFFFFULL));
        nvt_append_str(line, &pos, sizeof(line), ")");
    }
    if (healed_spi_gic) {
        nvt_append_str(line, &pos, sizeof(line), " spi389=");
        nvt_append_i32(line, &pos, sizeof(line), (int)sgi_pre.en);
        nvt_append_str(line, &pos, sizeof(line), "/");
        nvt_append_i32(line, &pos, sizeof(line), (int)sgi_pre.pend);
        nvt_append_str(line, &pos, sizeof(line), "/");
        nvt_append_i32(line, &pos, sizeof(line), (int)sgi_pre.act);
        nvt_append_str(line, &pos, sizeof(line), " spiq=");
        nvt_append_i32(line, &pos, sizeof(line), (int)__atomic_load_n(&ext->spi_irq_count, __ATOMIC_RELAXED));
        nvt_append_str(line, &pos, sizeof(line), " miss=");
        nvt_append_i32(line, &pos, sizeof(line), (int)__atomic_load_n(&ext->spi.missed_irq_count, __ATOMIC_RELAXED));
        nvt_append_str(line, &pos, sizeof(line), " srt=");
        nvt_append_hex32(line, &pos, sizeof(line), (uint32_t)(sgi_pre.irouter & 0xFFFFFFFFULL));
        nvt_append_str(line, &pos, sizeof(line), "->HEALED(rt=");
        nvt_append_hex32(line, &pos, sizeof(line), (uint32_t)(sgi.irouter & 0xFFFFFFFFULL));
        nvt_append_str(line, &pos, sizeof(line), ")");
    }
    nvt_append_str(line, &pos, sizeof(line), " stray=");
    nvt_append_i32(line, &pos, sizeof(line), (int)__atomic_load_n(&ext->stray_isr_count, __ATOMIC_RELAXED));
    uint32_t lpin = __atomic_load_n(&ext->last_stray_pin, __ATOMIC_RELAXED);
    if (lpin < 211U) {
        nvt_append_str(line, &pos, sizeof(line), " pin=");
        nvt_append_i32(line, &pos, sizeof(line), (int)lpin);
    }
    nvt_append_str(line, &pos, sizeof(line), "\r\n");
    line[pos] = 0;
    ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
}

static VOID NvtUpdatePenScan(NVT_DEV_EXT *ext) {
    if (__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE)) return;
    LONG dm = __atomic_load_n(&ext->desired_emit_mode, __ATOMIC_ACQUIRE);
    int pen_allowed = (dm == NVT_EMIT_TOUCHSCREEN || dm == NVT_EMIT_PEN_TABLET) ? 1 : 0;
    int is_pen_tablet = (dm == NVT_EMIT_PEN_TABLET) ? 1 : 0;
    uint64_t deadline = __atomic_load_n(&ext->pen_report_deadline, __ATOMIC_ACQUIRE);
    uint64_t scan_deadline = __atomic_load_n(&ext->pen_scan_deadline, __ATOMIC_ACQUIRE);
    if (is_pen_tablet || deadline || scan_deadline || ext->pen_in_range ||
        ext->chip.pen_scan != NVT_PEN_OFF) {
        LARGE_INTEGER freq;
        uint64_t now = (uint64_t)KeQueryPerformanceCounter(&freq).QuadPart;
        if (deadline && deadline <= now) {
            /* A concurrent BLE refresh must survive expiry of the previous sample. */
            if (__atomic_compare_exchange_n(&ext->pen_report_deadline, &deadline, 0,
                                            0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) deadline = 0;
        }
        if (scan_deadline && scan_deadline <= now) {
            if (__atomic_compare_exchange_n(&ext->pen_scan_deadline, &scan_deadline, 0,
                                            0, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) scan_deadline = 0;
        }
        int wanted = m80_pen_scan_wanted(pen_allowed, is_pen_tablet, ext->pen_in_range, now, scan_deadline);
        if (ext->chip.pen_scan != (wanted ? NVT_PEN_ON : NVT_PEN_OFF) &&
            now >= ext->pen_scan_retry_after) {
            if (nvt_sync_pen_scan(&ext->chip, wanted)) {
                ext->pen_scan_retry_after = now + (uint64_t)freq.QuadPart;
                ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "M80p scan mode switch failed\r\n");
            } else {
                ext->applied_charger_mode = -1; /* Re-assert charger noise mode after stylus switch */
                if (!wanted || __atomic_load_n(&ext->high_response_mode, __ATOMIC_ACQUIRE) != 0L)
                    __atomic_store_n(&ext->applied_high_response, -1L, __ATOMIC_RELEASE);
                if (wanted) NvtLogPenMode(&ext->chip);
                else ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "M80p: finger scan restored\r\n");
            }
        }
    }
    /* Sync stock NT36532E USB charger noise-immunity mode (0x53=AC/USB, 0x51=battery) */
    LONG want_chg = __atomic_load_n(&ext->charger_online, __ATOMIC_ACQUIRE);
    if (want_chg >= 0 && want_chg != ext->applied_charger_mode) {
        if (nvt_set_charger_mode(&ext->chip, want_chg != 0) == 0) {
            ext->applied_charger_mode = want_chg;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log",
                         want_chg ? "NT36532E: charger noise mode ON (0x53)\r\n"
                                  : "NT36532E: charger noise mode OFF (0x51)\r\n");
        }
    }
    /* Sync unified Touch High-Response mode:
     *   ON  (1): op_mode=1 (Active continuous scan, eliminates Doze wake latency) + game_mode=1
     *   OFF (0): op_mode=2 (Standard Doze power-save) + game_mode=0 (FINGER SCAN ONLY!)
     * CRITICAL: Never send Standard Doze (0x01=0x02) while M80p active stylus scan is ON
     * or in Pen Tablet mode — forcing Doze on top of M80p scan causes stylus dropouts. */
    LONG want_hr = __atomic_load_n(&ext->high_response_mode, __ATOMIC_ACQUIRE);
    LONG cur_hr = __atomic_load_n(&ext->applied_high_response, __ATOMIC_ACQUIRE);
    int in_pen_scan = (ext->chip.pen_scan == NVT_PEN_ON || dm == NVT_EMIT_PEN_TABLET) ? 1 : 0;
    if (want_hr == 0L && in_pen_scan) {
        if (cur_hr == 1L)
            (void)nvt_set_custom_cmd(&ext->chip, 0x0FU, 0x00U);
        if (cur_hr != -2L)
            __atomic_store_n(&ext->applied_high_response, -2L, __ATOMIC_RELEASE);
    } else if (want_hr != cur_hr) {
        int r1 = nvt_set_custom_cmd(&ext->chip, 0x01U, want_hr ? 0x01U : 0x02U);
        int r2 = (r1 == 0) ? nvt_set_custom_cmd(&ext->chip, 0x0FU, want_hr ? 0x01U : 0x00U) : r1;
        if (r1 == 0 && r2 == 0) {
            __atomic_store_n(&ext->applied_high_response, want_hr, __ATOMIC_RELEASE);
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log",
                         want_hr ? "NT36532E: touch high-response ON (Active + GameMode)\r\n"
                                 : "NT36532E: touch high-response OFF (Standard Doze)\r\n");
        }
    }
}

static VOID NvtProcessPending(NVT_DEV_EXT *ext) {
    if (__atomic_exchange_n(&ext->resume_pending, 0, __ATOMIC_ACQ_REL) != 0) {
        if (!__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE)) {
            ext->chip.pen_scan = NVT_PEN_UNKNOWN;
            ext->pen_scan_retry_after = 0;
            nvt_recover_chip(ext, "NvtResume");
        }
    }
    if (__atomic_exchange_n(&ext->wd_pending, 0, __ATOMIC_ACQ_REL) != 0) {
        if (!__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE))
            nvt_recover_chip(ext, "NvtWatchdog");
    }
    if (__atomic_exchange_n(&ext->release_pending, 0, __ATOMIC_ACQ_REL) != 0 ||
        __atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE)) {
        NvtReleaseAllContacts(ext);
        NvtSyncEmitMode(ext);
        ext->pen_axes.valid = 0;
        ext->last_pen_frame_time = 0;
        __atomic_store_n(&ext->pen_report_deadline, 0, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->pen_scan_deadline, 0, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->pressure_sample, 0, __ATOMIC_RELEASE);
        NvtReportHover(ext, 0, ext->pen_x, ext->pen_y);
        if (__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE)) {
            __atomic_store_n(&ext->work_pending, 0, __ATOMIC_RELEASE);
            return;
        }
    }
    for (unsigned loops = 0; loops < 4U; ++loops) {
        NvtUpdatePenScan(ext);
        if (__atomic_exchange_n(&ext->work_pending, 0, __ATOMIC_ACQ_REL) == 0 && loops > 0)
            break;
        NvtReadFrame(ext);
        if (__atomic_load_n(&ext->wd_pending, __ATOMIC_ACQUIRE) ||
            __atomic_load_n(&ext->release_pending, __ATOMIC_ACQUIRE) ||
            __atomic_load_n(&ext->resume_pending, __ATOMIC_ACQUIRE))
            break;
        if (__atomic_load_n(&ext->work_pending, __ATOMIC_ACQUIRE) == 0)
            break;
    }
}

static VOID NTAPI NvtInputThread(PVOID Context) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)Context;
    /* Run touch/stylus HID delivery at LOW_REALTIME_PRIORITY (16) so game/GPU load
     * never delays SPI DMA completion wakeups or drops 240Hz stylus frames. */
    (void)KeSetPriorityThread(KeGetCurrentThread(), NVT_LOW_REALTIME_PRIO);
    while (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0) {
        /* A disconnected pen can leave the chip completely silent. Retry
         * the range-out until HID supplies a read, even without another IRQ.
         * While pen_in_range is active, use a 10ms cap so a wedged shared TLMM
         * GSIV 240 is detected and healed in <=10ms before 24ms range-out drops the pen. */
        LARGE_INTEGER interval;
        interval.QuadPart = ext->pen_in_range ? -100000LL : -500000LL;
        LONG dm_wait = __atomic_load_n(&ext->desired_emit_mode, __ATOMIC_ACQUIRE);
        int need_timer = (!__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE) &&
                          (ext->pen_in_range ||
                           (ext->chip.pen_scan != NVT_PEN_OFF && dm_wait != NVT_EMIT_PEN_TABLET) ||
                           __atomic_load_n(&ext->pen_report_deadline, __ATOMIC_ACQUIRE) ||
                           __atomic_load_n(&ext->pen_scan_deadline, __ATOMIC_ACQUIRE))) ? 1 : 0;
        NTSTATUS wt = KeWaitForSingleObject(&ext->input_ev, Executive, KernelMode, FALSE,
                                            need_timer ? &interval : NULL);
        if (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) != 0)
            break;
        /* Fast-path GICv3 GSIV 240 wedge rescue on timeout: if GPIO 25 has an undelivered
         * pending touch/pen frame sitting in TLMM, heal GSIV 240 immediately (<0.1ms, zero
         * sleep, zero NTFS I/O) and read the frame BEFORE evaluating range-out timeout. */
        if (wt != STATUS_SUCCESS && !__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE) &&
            ext->tlmm_va && sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ)) {
            sm8550_gpio_intr_clear(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ);
            if (ext->gicd_va && ext->irq_obj) {
                SM8550_GIC_SPI_INFO gi;
                if (sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, &gi)) {
                    if (ext->saved_gic_prio == 0U && gi.en == 1U && gi.prio > 0U && gi.prio < 0xF0U)
                        ext->saved_gic_prio = gi.prio;
                    if (gi.en == 0U || (gi.en == 1U && gi.pend == 1U && gi.act == 0U)) {
                        (void)sm8550_tlmm_mask_stray_irqs(ext->tlmm_va, NULL, NULL);
                        nvt_heal_gic_pin_cpu0(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, ext->saved_gic_prio);
                        __atomic_fetch_add(&ext->gic_heal_count, 1U, __ATOMIC_RELAXED);
                    }
                }
            }
            __atomic_store_n(&ext->work_pending, 1, __ATOMIC_RELEASE);
        }
        if (!__atomic_load_n(&ext->resume_pending, __ATOMIC_ACQUIRE) &&
            !__atomic_load_n(&ext->release_pending, __ATOMIC_ACQUIRE)) NvtUpdatePenScan(ext);
        while (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0 &&
               (__atomic_load_n(&ext->work_pending, __ATOMIC_ACQUIRE) ||
                __atomic_load_n(&ext->release_pending, __ATOMIC_ACQUIRE) ||
                __atomic_load_n(&ext->resume_pending, __ATOMIC_ACQUIRE) ||
                __atomic_load_n(&ext->wd_pending, __ATOMIC_ACQUIRE))) {
            NvtProcessPending(ext);
        }
        if (ext->pen_in_range) {
            LARGE_INTEGER freq;
            uint64_t now = (uint64_t)KeQueryPerformanceCounter(&freq).QuadPart;
            uint64_t deadline = __atomic_load_n(&ext->pen_report_deadline, __ATOMIC_ACQUIRE);
            if (m80_pen_should_timeout_range(ext->active_emit_mode == NVT_EMIT_PEN_TABLET,
                                             deadline, ext->last_pen_frame_time,
                                             now, (uint64_t)freq.QuadPart)) {
                ext->pen_axes.valid = 0;
                NvtReportHover(ext, 0, ext->pen_x, ext->pen_y);
            }
        }
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}

static VOID NTAPI NvtWatchdogThread(PVOID Context) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)Context;
    LARGE_INTEGER interval;
    interval.QuadPart = -2000000LL; /* 200ms lightweight GIC/TLMM wedge check (idle recovery every 4s) */
    ULONG last_irq = __atomic_load_n(&ext->irq_count, __ATOMIC_RELAXED);
    ULONG last_spi_irq = __atomic_load_n(&ext->spi_irq_count, __ATOMIC_RELAXED);
    uint32_t last_missed = __atomic_load_n(&ext->spi.missed_irq_count, __ATOMIC_RELAXED);
    ULONG last_err = __atomic_load_n(&ext->spi_err_count, __ATOMIC_RELAXED);
    ULONG idle_ticks = 0U;
    while (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0) {
        BOOLEAN sleep_inf = (__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE) != 0) ||
                            (__atomic_load_n(&ext->in_s0ix, __ATOMIC_ACQUIRE) != 0) ||
                            (__atomic_load_n(&ext->panel_on, __ATOMIC_ACQUIRE) == 0 &&
                             __atomic_load_n(&ext->dp_second_only, __ATOMIC_ACQUIRE) == 0);
        NTSTATUS wt = KeWaitForSingleObject(&ext->wd_wake_ev, Executive, KernelMode, FALSE,
                                            sleep_inf ? NULL : &interval);
        (void)wt;
        if (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) != 0)
            break;
        if (__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE) ||
            __atomic_load_n(&ext->in_s0ix, __ATOMIC_ACQUIRE) ||
            (__atomic_load_n(&ext->panel_on, __ATOMIC_ACQUIRE) == 0 &&
             __atomic_load_n(&ext->dp_second_only, __ATOMIC_ACQUIRE) == 0) ||
            !ext->tlmm_va || !ext->irq_obj) {
            last_irq = __atomic_load_n(&ext->irq_count, __ATOMIC_RELAXED);
            last_spi_irq = __atomic_load_n(&ext->spi_irq_count, __ATOMIC_RELAXED);
            last_missed = __atomic_load_n(&ext->spi.missed_irq_count, __ATOMIC_RELAXED);
            last_err = __atomic_load_n(&ext->spi_err_count, __ATOMIC_RELAXED);
            idle_ticks = 0U;
            continue;
        }
        ULONG cur_irq = __atomic_load_n(&ext->irq_count, __ATOMIC_RELAXED);
        ULONG cur_spi_irq = __atomic_load_n(&ext->spi_irq_count, __ATOMIC_RELAXED);
        uint32_t cur_missed = __atomic_load_n(&ext->spi.missed_irq_count, __ATOMIC_RELAXED);
        ULONG cur_err = __atomic_load_n(&ext->spi_err_count, __ATOMIC_RELAXED);
        uint32_t icfg = mmio_read32(ext->tlmm_va, TLMM_GPIO_INTR_CFG(SHENG_GPIO_TOUCH_IRQ));
        BOOLEAN irq_disarmed = ((icfg & 0xFFU) != 0x77U);
        uint32_t gic_en = 1U, gic_pend = 0U, gic_act = 0U;
        if (ext->gicd_va)
            (void)sm8550_gic_spi_state(ext->gicd_va, SM8550_GSIV_TLMM_SUMMARY, &gic_en, &gic_pend, &gic_act);
        BOOLEAN gic_wedged = (gic_en == 0U) ||
            (gic_en == 1U && gic_pend == 1U && gic_act == 0U && cur_irq == last_irq &&
             sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ));
        if (!gic_wedged && ext->gicd_va && ext->spi_irq_obj && !ext->spi.poll_only) {
            uint32_t s_en = 1U, s_pend = 0U, s_act = 0U;
            if (sm8550_gic_spi_state(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &s_en, &s_pend, &s_act)) {
                BOOLEAN spi_in_trouble = (__atomic_load_n(&ext->spi.irq_active, __ATOMIC_ACQUIRE) != 0U) ||
                                         (cur_missed != last_missed) || (cur_err != last_err);
                if (s_en == 0U || (s_en == 1U && s_pend == 1U && s_act == 0U &&
                                   cur_spi_irq == last_spi_irq && spi_in_trouble))
                    gic_wedged = TRUE;
            }
        }
        if (cur_irq != last_irq) {
            idle_ticks = 0U;
        } else {
            idle_ticks++;
        }
        if (gic_wedged || irq_disarmed || idle_ticks >= 20U) {
            idle_ticks = 0U;
            __atomic_store_n(&ext->wd_pending, 1, __ATOMIC_RELEASE);
            KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
        }
        last_irq = cur_irq;
        last_spi_irq = cur_spi_irq;
        last_missed = cur_missed;
        last_err = cur_err;
    }
    PsTerminateSystemThread(STATUS_SUCCESS);
}

static VOID NvtIrqDpc(PKDPC Dpc, PVOID DeferredContext, PVOID Arg1, PVOID Arg2) {
    (void)Dpc; (void)Arg1; (void)Arg2;
    PDEVICE_OBJECT dev = (PDEVICE_OBJECT)DeferredContext;
    NVT_DEV_EXT *ext = get_ext(dev);
    if (__atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0)
        KeSetEvent(&ext->input_ev, IO_KEYBOARD_INCREMENT, FALSE);
}

static BOOLEAN NvtIsr(PKINTERRUPT Interrupt, PVOID ServiceContext) {
    (void)Interrupt;
    PDEVICE_OBJECT dev = (PDEVICE_OBJECT)ServiceContext;
    NVT_DEV_EXT *ext = get_ext(dev);
    if (!sm8550_gpio_intr_pending(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ)) {
        uint32_t pin = 0xFFFFFFFFU, cfg = 0U, cnt = 0U;
        if (sm8550_tlmm_isr_defend_stray(ext->tlmm_va, &pin, &cfg, &cnt)) {
            if (cnt > 0U) {
                __atomic_fetch_add(&ext->stray_isr_count, cnt, __ATOMIC_RELAXED);
                __atomic_store_n(&ext->last_stray_pin, pin, __ATOMIC_RELAXED);
                __atomic_store_n(&ext->last_stray_cfg, cfg, __ATOMIC_RELAXED);
            }
            return TRUE;
        }
        return FALSE;
    }
    sm8550_gpio_intr_clear(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ);
    __atomic_fetch_add(&ext->irq_count, 1U, __ATOMIC_RELAXED);
    if (__atomic_load_n(&ext->in_d3, __ATOMIC_ACQUIRE)) return TRUE;
    __atomic_store_n(&ext->work_pending, 1, __ATOMIC_RELEASE);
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
        a->VendorID = NVT_VENDOR_ID; a->ProductID = NVT_PRODUCT_ID; a->VersionNumber = 0x0108;
        st = STATUS_SUCCESS; info = sizeof(HID_DEVICE_ATTRIBUTES);
    } else if (code == IOCTL_HID_SET_FEATURE && Irp->UserBuffer) {
        HID_XFER_PACKET *packet = (HID_XFER_PACKET *)Irp->UserBuffer;
        if (packet->reportId == NVT_REPORT_ID_PTP_MODE &&
            packet->reportBuffer && packet->reportBufferLen >= 2U) {
            uint8_t val = packet->reportBuffer[1];
            __atomic_store_n(&ext->ptp_input_mode, val, __ATOMIC_RELEASE);
#if NVT_VERBOSE_LOG
            char line[96];
            size_t pos = 0;
            nvt_append_str(line, &pos, sizeof(line), "PTP: SET_FEATURE InputMode=");
            nvt_append_i32(line, &pos, sizeof(line), (int)val);
            nvt_append_str(line, &pos, sizeof(line),
                           val == NVT_PTP_INPUT_MODE_PTP ? " (Precision Touchpad)\r\n"
                           : (val == NVT_PTP_INPUT_MODE_MOUSE ? " (Mouse)\r\n" : " (Other)\r\n"));
            line[pos] = 0;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
#endif
            st = STATUS_SUCCESS; info = 2U;
        } else if (packet->reportId == NVT_REPORT_ID_PTP_SEL &&
                   packet->reportBuffer && packet->reportBufferLen >= 2U) {
            uint8_t sel = (uint8_t)(packet->reportBuffer[1] & 0x03U);
            __atomic_store_n(&ext->ptp_selective, sel, __ATOMIC_RELEASE);
#if NVT_VERBOSE_LOG
            char line[80];
            size_t pos = 0;
            nvt_append_str(line, &pos, sizeof(line), "PTP: SET_FEATURE Selective=");
            nvt_append_i32(line, &pos, sizeof(line), (int)sel);
            nvt_append_str(line, &pos, sizeof(line), "\r\n");
            line[pos] = 0;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
#endif
            st = STATUS_SUCCESS; info = 2U;
        } else if (packet->reportId == NVT_REPORT_ID_PRESSURE && packet->reportBuffer && packet->reportBufferLen == 3) {
            unsigned p = packet->reportBuffer[1] | ((unsigned)packet->reportBuffer[2] << 8);
            /* 0 clears the bridge on startup/exit. 0x2000 denotes a real
             * zero-pressure BLE sample, which also permits tip-up hover. */
            if (p <= 0x2000U) {
                LARGE_INTEGER freq;
                uint64_t now = (uint64_t)KeQueryPerformanceCounter(&freq).QuadPart;
                uint64_t deadline = p ? now + (uint64_t)freq.QuadPart * 2ULL : 0; /* 2000ms BLE jitter tolerance */
                uint64_t scan_dl  = p ? now + (uint64_t)freq.QuadPart * 8ULL : 0; /* 8s M80p scan holdoff */
                if (p == 0x2000U) p = 0;
                __atomic_store_n(&ext->pressure_sample, p ? (now << 16) | p : 0, __ATOMIC_RELEASE);
                __atomic_store_n(&ext->pen_scan_deadline, scan_dl, __ATOMIC_RELEASE);
                uint64_t previous = __atomic_exchange_n(&ext->pen_report_deadline, deadline, __ATOMIC_ACQ_REL);
                if (ext->irq_obj && ((deadline && previous <= now) || (!deadline && previous)))
                    KeSetEvent(&ext->input_ev, 0, FALSE);
                st = STATUS_SUCCESS; info = 3;
            }
        } else if (packet->reportId == NVT_REPORT_ID_BARREL && packet->reportBuffer && packet->reportBufferLen == 3 &&
                   packet->reportBuffer[1] <= M80_PEN_MOD_ERASER && packet->reportBuffer[2] == 0) {
            LARGE_INTEGER hz;
            uint64_t now = (uint64_t)KeQueryPerformanceCounter(&hz).QuadPart;
            uint8_t mode = packet->reportBuffer[1];
            uint64_t deadline = mode ? now + (uint64_t)hz.QuadPart / 2U : 0;
            __atomic_store_n(&ext->barrel_mode, (LONG)mode, __ATOMIC_RELEASE);
            __atomic_store_n(&ext->barrel_deadline, deadline, __ATOMIC_RELEASE);
            st = STATUS_SUCCESS; info = 3;
        } else if (packet->reportId == NVT_REPORT_ID_EXT_MODE && packet->reportBuffer && packet->reportBufferLen == 3 &&
                   packet->reportBuffer[1] <= NVT_EXT_MODE_PEN_TABLET) {
            __atomic_store_n(&ext->ext_surface_mode, (LONG)packet->reportBuffer[1], __ATOMIC_RELEASE);
            NvtRecomputeEmitMode(ext);
            st = STATUS_SUCCESS; info = 3;
        } else if (packet->reportId == NVT_REPORT_ID_PEN_ASPECT && packet->reportBuffer && packet->reportBufferLen == 3) {
            uint16_t q12 = (uint16_t)(packet->reportBuffer[1] | ((unsigned)packet->reportBuffer[2] << 8));
            if (q12 == 0U || (q12 >= NVT_PEN_RATIO_Q12_MIN && q12 <= NVT_PEN_RATIO_Q12_MAX)) {
                __atomic_store_n(&ext->pen_aspect_q12, q12, __ATOMIC_RELEASE);
                st = STATUS_SUCCESS; info = 3;
            }
        } else if (packet->reportId == NVT_REPORT_ID_PEN_AREA && packet->reportBuffer && packet->reportBufferLen == 3) {
            uint16_t pct = (uint16_t)(packet->reportBuffer[1] | ((unsigned)packet->reportBuffer[2] << 8));
            if (pct == 0U || (pct >= NVT_PEN_AREA_PCT_MIN && pct <= NVT_PEN_AREA_PCT_MAX)) {
                __atomic_store_n(&ext->pen_area_pct, pct == 0U ? NVT_PEN_AREA_PCT_MAX : pct, __ATOMIC_RELEASE);
                st = STATUS_SUCCESS; info = 3;
            }
        } else if (packet->reportId == NVT_REPORT_ID_HIGH_RESP && packet->reportBuffer && packet->reportBufferLen == 3 &&
                   packet->reportBuffer[1] <= 1U && packet->reportBuffer[2] == 0U) {
            LONG want_hr = (LONG)packet->reportBuffer[1];
            LONG prev_hr = __atomic_exchange_n(&ext->high_response_mode, want_hr, __ATOMIC_ACQ_REL);
            if (prev_hr != want_hr && __atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0 && ext->irq_obj) {
                KeSetEvent(&ext->input_ev, 0, FALSE);
            }
            st = STATUS_SUCCESS; info = 3;
        }
    } else if (code == IOCTL_HID_GET_FEATURE && Irp->UserBuffer) {
        HID_XFER_PACKET *packet = (HID_XFER_PACKET *)Irp->UserBuffer;
        if ((packet->reportId == NVT_REPORT_ID_MAX_CNT || packet->reportId == NVT_REPORT_ID_TOUCH) &&
            packet->reportBuffer && packet->reportBufferLen >= 2U) {
            packet->reportBuffer[0] = packet->reportId;
            packet->reportBuffer[1] = NVT_MAX_REPORT_CONTACTS;
            st = STATUS_SUCCESS; info = 2;
        } else if (packet->reportId == NVT_REPORT_ID_THQA &&
                   packet->reportBuffer && packet->reportBufferLen >= (1U + sizeof(g_NvtThqaBlob))) {
            packet->reportBuffer[0] = NVT_REPORT_ID_THQA;
            for (size_t i = 0; i < sizeof(g_NvtThqaBlob); i++)
                packet->reportBuffer[1U + i] = g_NvtThqaBlob[i];
            st = STATUS_SUCCESS; info = 1U + sizeof(g_NvtThqaBlob);
        } else if ((packet->reportId == NVT_REPORT_ID_PTP_CAPS || packet->reportId == NVT_REPORT_ID_PTP) &&
                   packet->reportBuffer && packet->reportBufferLen >= 2U) {
            packet->reportBuffer[0] = packet->reportId;
            packet->reportBuffer[1] = (uint8_t)NVT_PTP_MAX_CONTACTS; /* MaxContacts=5, ButtonType=0 (ClickPad) */
            st = STATUS_SUCCESS; info = 2U;
        } else if (packet->reportId == NVT_REPORT_ID_PTP_SEL &&
                   packet->reportBuffer && packet->reportBufferLen >= 2U) {
            packet->reportBuffer[0] = NVT_REPORT_ID_PTP_SEL;
            packet->reportBuffer[1] = __atomic_load_n(&ext->ptp_selective, __ATOMIC_ACQUIRE);
            st = STATUS_SUCCESS; info = 2U;
        } else if (packet->reportId == NVT_REPORT_ID_PTP_MODE &&
                   packet->reportBuffer && packet->reportBufferLen >= 2U) {
            packet->reportBuffer[0] = NVT_REPORT_ID_PTP_MODE;
            packet->reportBuffer[1] = __atomic_load_n(&ext->ptp_input_mode, __ATOMIC_ACQUIRE);
            st = STATUS_SUCCESS; info = 2U;
        } else if (packet->reportId == NVT_REPORT_ID_PTP_THQA &&
                   packet->reportBuffer && packet->reportBufferLen >= (1U + sizeof(g_NvtThqaBlob))) {
            packet->reportBuffer[0] = NVT_REPORT_ID_PTP_THQA;
            for (size_t i = 0; i < sizeof(g_NvtThqaBlob); i++)
                packet->reportBuffer[1U + i] = g_NvtThqaBlob[i];
            st = STATUS_SUCCESS; info = 1U + sizeof(g_NvtThqaBlob);
        } else if (packet->reportId == NVT_REPORT_ID_EXT_MODE &&
                   packet->reportBuffer && packet->reportBufferLen >= 3U) {
            LONG ext_mode = __atomic_load_n(&ext->ext_surface_mode, __ATOMIC_ACQUIRE);
            LONG panel_on = __atomic_load_n(&ext->panel_on, __ATOMIC_ACQUIRE);
            LONG dp_second = __atomic_load_n(&ext->dp_second_only, __ATOMIC_ACQUIRE);
            LONG active_mode = __atomic_load_n(&ext->desired_emit_mode, __ATOMIC_ACQUIRE);
            packet->reportBuffer[0] = NVT_REPORT_ID_EXT_MODE;
            packet->reportBuffer[1] = (uint8_t)ext_mode;
            packet->reportBuffer[2] = (uint8_t)((active_mode & 0x0FU) |
                                                ((panel_on ? 1U : 0U) << 4) |
                                                ((dp_second ? 1U : 0U) << 5));
            st = STATUS_SUCCESS; info = 3U;
        } else if (packet->reportId == NVT_REPORT_ID_PEN_ASPECT &&
                   packet->reportBuffer && packet->reportBufferLen >= 3U) {
            uint16_t q12 = __atomic_load_n(&ext->pen_aspect_q12, __ATOMIC_ACQUIRE);
            packet->reportBuffer[0] = NVT_REPORT_ID_PEN_ASPECT;
            packet->reportBuffer[1] = (uint8_t)(q12 & 0xFFU);
            packet->reportBuffer[2] = (uint8_t)(q12 >> 8);
            st = STATUS_SUCCESS; info = 3U;
        } else if (packet->reportId == NVT_REPORT_ID_PEN_AREA &&
                   packet->reportBuffer && packet->reportBufferLen >= 3U) {
            uint16_t pct = __atomic_load_n(&ext->pen_area_pct, __ATOMIC_ACQUIRE);
            packet->reportBuffer[0] = NVT_REPORT_ID_PEN_AREA;
            packet->reportBuffer[1] = (uint8_t)(pct & 0xFFU);
            packet->reportBuffer[2] = (uint8_t)(pct >> 8);
            st = STATUS_SUCCESS; info = 3U;
        } else if (packet->reportId == NVT_REPORT_ID_HIGH_RESP &&
                   packet->reportBuffer && packet->reportBufferLen >= 3U) {
            LONG want_hr = __atomic_load_n(&ext->high_response_mode, __ATOMIC_ACQUIRE);
            LONG app_hr = __atomic_load_n(&ext->applied_high_response, __ATOMIC_ACQUIRE);
            packet->reportBuffer[0] = NVT_REPORT_ID_HIGH_RESP;
            packet->reportBuffer[1] = (uint8_t)(want_hr ? 1U : 0U);
            packet->reportBuffer[2] = (uint8_t)(app_hr == 1L ? 1U : 0U);
            st = STATUS_SUCCESS; info = 3U;
        }
    } else if (code == IOCTL_HID_READ_REPORT) {
        return hid_queue_read(&ext->read, Irp);
    }

    Irp->IoStatus.Status = st;
    Irp->IoStatus.Information = info;
    IoCompleteRequest(Irp, IO_NO_INCREMENT);
    return st;
}

static const uint8_t g_GuidAcDcPowerSource[16] = {
    0x59, 0x9A, 0x3E, 0x5D, 0xD5, 0xE9, 0x00, 0x4B,
    0xA6, 0xBD, 0xFF, 0x34, 0xFF, 0x51, 0x65, 0x48
};

static NTSTATUS NTAPI NvtPowerSourceCallback(const void *SettingGuid, PVOID Value, ULONG ValueLength, PVOID Context) {
    (void)SettingGuid;
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)Context;
    if (!ext || !Value || ValueLength < sizeof(ULONG)) return STATUS_SUCCESS;
    ULONG src = *(const ULONG *)Value; /* 0 = PoAc (plugged in), 1/2 = PoDc/PoHot (battery) */
    LONG want = (src == 0U) ? 1L : 0L;
    LONG prev = __atomic_exchange_n(&ext->charger_online, want, __ATOMIC_ACQ_REL);
    if (prev != want && __atomic_load_n(&ext->stopping, __ATOMIC_ACQUIRE) == 0 && ext->irq_obj) {
        KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
    }
    return STATUS_SUCCESS;
}

/* GUID_CONSOLE_DISPLAY_STATE = {6fe69556-704a-47a0-8f24-c28d936fda47} (0=all displays off / Modern Standby, 1=on, 2=dim) */
static const uint8_t g_GuidConsoleDisplayState[16] = {
    0x56, 0x95, 0xE6, 0x6F, 0x4A, 0x70, 0xA0, 0x47,
    0x8F, 0x24, 0xC2, 0x8D, 0x93, 0x6F, 0xDA, 0x47
};

static NTSTATUS NTAPI NvtDisplayStateCallback(const void *SettingGuid, PVOID Value, ULONG ValueLength, PVOID Context) {
    (void)SettingGuid;
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)Context;
    if (!ext || !Value || ValueLength < sizeof(ULONG)) return STATUS_SUCCESS;
    LONG entering = (*(const ULONG *)Value == 0U) ? 1L : 0L;
    LONG prev = __atomic_exchange_n(&ext->in_s0ix, entering, __ATOMIC_ACQ_REL);
    if (prev != entering && entering == 0L) {
        KeSetEvent(&ext->wd_wake_ev, IO_NO_INCREMENT, FALSE);
    }
    return STATUS_SUCCESS;
}

static VOID NTAPI NvtPanelStateCallback(PVOID Context, PVOID Arg1, PVOID Arg2) {
    NVT_DEV_EXT *ext = (NVT_DEV_EXT *)Context;
    ULONG packed = (ULONG)(ULONG_PTR)Arg1;
    (void)Arg2;
    if (!ext || ((packed >> 24) & 0xFFU) != NVT_PANEL_STATE_MAGIC) return;
    __atomic_store_n(&ext->panel_on, (packed & 1U) ? 1L : 0L, __ATOMIC_RELEASE);
    __atomic_store_n(&ext->dp_second_only, (packed & 2U) ? 1L : 0L, __ATOMIC_RELEASE);
    NvtRecomputeEmitMode(ext);
    if ((packed & 3U) != 0U) {
        KeSetEvent(&ext->wd_wake_ev, IO_NO_INCREMENT, FALSE);
    }
}

typedef struct __attribute__((packed)) _NVT_CM_PARTIAL_DESC {
    uint8_t  Type;
    uint8_t  ShareDisposition;
    uint16_t Flags;
    union {
        struct { uint32_t Level; uint32_t Vector; uint64_t Affinity; } Interrupt;
        uint8_t Raw[16];
    } u;
} NVT_CM_PARTIAL_DESC;

typedef struct __attribute__((packed)) _NVT_CM_FULL_DESC {
    uint32_t InterfaceType;
    uint32_t BusNumber;
    uint16_t Version;
    uint16_t Revision;
    uint32_t Count;
    NVT_CM_PARTIAL_DESC Descs[1];
} NVT_CM_FULL_DESC;

typedef struct __attribute__((packed)) _NVT_CM_RES_LIST {
    uint32_t Count;
    NVT_CM_FULL_DESC List[1];
} NVT_CM_RES_LIST;

static NTSTATUS NvtStart(PDEVICE_OBJECT Dev, PDEVICE_OBJECT Pdo, NVT_DEV_EXT *ext, const NVT_CM_RES_LIST *trans) {
    static const uint32_t halts[] = {
        SM8550_GCC_QUP1_CORE2X_CBCR, SM8550_GCC_QUP1_CORE_CBCR,
        SM8550_GCC_QUP1_M_AHB_CBCR, SM8550_GCC_QUP1_S_AHB_CBCR, SM8550_GCC_QUP1_S4_CBCR
    };
    const uint32_t vote = SM8550_GCC_QUP1_CORE_2X_BIT | SM8550_GCC_QUP1_CORE_BIT |
                          SM8550_GCC_QUP1_M_AHB_BIT | SM8550_GCC_QUP1_S_AHB_BIT | SM8550_GCC_QUP1_S4_BIT;
    ext->gcc_va = nvt_map(SM8550_PA_GCC, 0x60000U);
    ext->tlmm_va = nvt_map(SM8550_PA_TLMM, SM8550_SZ_TLMM);
    ext->gicd_va = nvt_map(SM8550_PA_GICD, SM8550_SZ_GICD);
    ext->last_stray_pin = 0xFFFFFFFFU;
    if (!ext->tlmm_va || !geni_vote_clocks(ext->gcc_va, SM8550_GCC_VOTE_1, vote, halts, 5)) {
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtStart: FAIL clocks/tlmm\r\n");
        return STATUS_DEVICE_NOT_READY;
    }

    sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, FALSE);
    for (uint32_t pin = SHENG_GPIO_TOUCH_SPI_MISO; pin <= SHENG_GPIO_TOUCH_SPI_CS; ++pin)
        sm8550_gpio_cfg(ext->tlmm_va, pin, 1, 2, TLMM_PULL_NONE, FALSE);
    /* Match mainline sm8550-xiaomi-sheng.dts: GPIO 25 rising-edge push-pull IRQ (bias-disable) */
    sm8550_gpio_cfg(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 0, 0, TLMM_PULL_NONE, FALSE);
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
    ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", "NvtStart v2.4.5.1: finger scan; M80p on BLE activity\r\n");

    KeInitializeDpc(&ext->irq_dpc, NvtIrqDpc, Dev);
    KeInitializeDpc(&ext->spi_dpc, NvtSpiDpc, ext);
    KeInitializeEvent(&ext->input_ev, SynchronizationEvent, FALSE);
    KeInitializeEvent(&ext->spi_done_ev, SynchronizationEvent, FALSE);
    __atomic_store_n(&ext->stopping, 0, __ATOMIC_RELEASE);

    /* Connect hardware interrupts from ACPI Translated resources:
     *   IRQ #0 = TLMM summary (GSIV 0xF0, Shared) -> GPIO 25 touch frame IRQ (NvtIsr)
     *   IRQ #1 = QUP1 SE4 spi4@0xa90000 (GSIV 0x185, Exclusive) -> Linux spi-geni-qcom.c SE_DMA IRQ (NvtSpiIsr) */
    status = STATUS_UNSUCCESSFUL;
    ULONG irq_found = 0U;
    if (trans && trans->Count >= 1U) {
        ULONG cnt = trans->List[0].Count;
        if (cnt > 16U) cnt = 16U;
        for (ULONG i = 0; i < cnt && irq_found < 2U; i++) {
            if (trans->List[0].Descs[i].Type != 2U /* CmResourceTypeInterrupt */)
                continue;
            const NVT_CM_PARTIAL_DESC *d = &trans->List[0].Descs[i];
            IO_CONNECT_INTERRUPT_PARAMETERS p;
            for (size_t k = 0; k < sizeof(p); k++) ((volatile uint8_t *)&p)[k] = 0;
            p.Version = CONNECT_FULLY_SPECIFIED;
            p.FullySpecified.PhysicalDeviceObject = Pdo;
            p.FullySpecified.SynchronizeIrql = (KIRQL)d->u.Interrupt.Level;
            p.FullySpecified.ShareVector = (d->ShareDisposition == 3U) ? TRUE : FALSE;
            p.FullySpecified.Vector = d->u.Interrupt.Vector;
            p.FullySpecified.Irql = (KIRQL)d->u.Interrupt.Level;
            p.FullySpecified.InterruptMode = (d->Flags & 1U) ? 1U : 0U;
            p.FullySpecified.ProcessorEnableMask = (KAFFINITY)d->u.Interrupt.Affinity;
            if (irq_found == 0U) {
                p.FullySpecified.InterruptObject = &ext->irq_obj;
                p.FullySpecified.ServiceRoutine = NvtIsr;
                p.FullySpecified.ServiceContext = Dev;
                status = IoConnectInterruptEx(&p);
                if (NT_SUCCESS(status)) ext->irq_conn_ver = CONNECT_FULLY_SPECIFIED;
            } else {
                p.FullySpecified.InterruptObject = &ext->spi_irq_obj;
                p.FullySpecified.ServiceRoutine = NvtSpiIsr;
                p.FullySpecified.ServiceContext = ext;
                if (!NT_SUCCESS(IoConnectInterruptEx(&p)))
                    ext->spi_irq_obj = NULL;
            }
            irq_found++;
        }
    }
    if (!ext->irq_obj) {
        IO_CONNECT_INTERRUPT_PARAMETERS connection;
        for (size_t k = 0; k < sizeof(connection); k++) ((volatile uint8_t *)&connection)[k] = 0;
        connection.Version = CONNECT_LINE_BASED;
        connection.LineBased.PhysicalDeviceObject = Pdo;
        connection.LineBased.InterruptObject = &ext->irq_obj;
        connection.LineBased.ServiceRoutine = NvtIsr;
        connection.LineBased.ServiceContext = Dev;
        status = IoConnectInterruptEx(&connection);
        if (NT_SUCCESS(status)) ext->irq_conn_ver = CONNECT_LINE_BASED;
    }

    ext->spi.irq_ctx = ext;
    ext->spi.sleep_us = nvt_spi_sleep_us;
    if (ext->spi_irq_obj) {
        if (ext->gicd_va) {
            SM8550_GIC_SPI_INFO sgi;
            if (sm8550_gic_spi_info(ext->gicd_va, SM8550_GSIV_QUP1_SE4, &sgi)) {
                if (sgi.en == 1U && sgi.prio > 0U && sgi.prio < 0xF0U)
                    ext->saved_spi_gic_prio = sgi.prio;
                /* Pin QUP1 SE4 SPI DMA IRQ to guaranteed-online CPU 0 (never parked on SM8550) */
                if (sgi.irouter != 0ULL)
                    nvt_heal_gic_pin_cpu0(ext->gicd_va, SM8550_GSIV_QUP1_SE4, ext->saved_spi_gic_prio);
            }
        }
        ext->spi.irq_arm = nvt_spi_irq_arm;
        ext->spi.irq_wait = nvt_spi_irq_wait;
        geni_spi_set_irq_mode(&ext->spi, 1);
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log",
            "NvtStart v2.4.6.0: QUP1 SE4 GIC_SPI 357 CONNECTED (CPU0-pinned SE_DMA IRQ + wire-tight timeout + <0.1ms inline self-heal)\r\n");
    } else {
        geni_spi_set_irq_mode(&ext->spi, 0);
        ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log",
            "NvtStart v2.4.5.0: QUP1 SE4 IRQ absent in ACPI -> sleep+poll fallback (update UEFI for 100% IRQ SE_DMA)\r\n");
    }

    if (NT_SUCCESS(status)) {
        HANDLE ith = NULL;
        NTSTATUS ist = PsCreateSystemThread(&ith, 0x001FFFFFUL, NULL, NULL, NULL, NvtInputThread, ext);
        if (!NT_SUCCESS(ist) || !ith)
            return STATUS_INSUFFICIENT_RESOURCES;
        (void)ObReferenceObjectByHandle(ith, 0x001FFFFFUL, NULL, KernelMode, &ext->input_thread, NULL);
        ZwClose(ith);

        uint32_t stray_pin = 0xFFFFFFFFU, stray_cfg = 0U;
        uint32_t stray_cnt = sm8550_tlmm_mask_stray_irqs(ext->tlmm_va, &stray_pin, &stray_cfg);
        if (stray_cnt > 0U) {
            char line[96];
            size_t pos = 0;
            nvt_append_str(line, &pos, sizeof(line), "TLMM: masked stray=");
            nvt_append_i32(line, &pos, sizeof(line), (int)stray_cnt);
            nvt_append_str(line, &pos, sizeof(line), " first_pin=");
            nvt_append_i32(line, &pos, sizeof(line), (int)stray_pin);
            nvt_append_str(line, &pos, sizeof(line), "\r\n");
            line[pos] = 0;
            ws_log_write(L"\\??\\C:\\Users\\Public\\winsheng_touch.log", line);
        }
        __atomic_store_n(&ext->ptp_input_mode, NVT_PTP_INPUT_MODE_PTP, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->ptp_selective, 0x03U, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->panel_on, 1L, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->dp_second_only, 0L, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->ext_surface_mode, NVT_EXT_MODE_TOUCHPAD, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->pen_aspect_q12, 0U, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->pen_area_pct, NVT_PEN_AREA_PCT_MAX, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->charger_online, -1L, __ATOMIC_RELEASE);
        ext->applied_charger_mode = -1L;
        __atomic_store_n(&ext->high_response_mode, 1L, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->applied_high_response, -1L, __ATOMIC_RELEASE);
        __atomic_store_n(&ext->desired_emit_mode, NVT_EMIT_TOUCHSCREEN, __ATOMIC_RELEASE);
        ext->active_emit_mode = NVT_EMIT_TOUCHSCREEN;
        KeInitializeEvent(&ext->stop_ev, NotificationEvent, FALSE);
        KeInitializeEvent(&ext->wd_wake_ev, SynchronizationEvent, FALSE);
        __atomic_store_n(&ext->in_s0ix, 0L, __ATOMIC_RELEASE);
        (void)PoRegisterPowerSettingCallback(Dev, g_GuidAcDcPowerSource, NvtPowerSourceCallback, ext, &ext->pwr_cb_handle);
        (void)PoRegisterPowerSettingCallback(Dev, g_GuidConsoleDisplayState, NvtDisplayStateCallback, ext, &ext->lpe_cb_handle);
        {
            UNICODE_STRING cbName, reqName;
            OBJECT_ATTRIBUTES oa;
            PCALLBACK_OBJECT reqObj = NULL;
            RtlInitUnicodeString(&cbName, L"\\Callback\\WinShengPanelState");
            InitializeObjectAttributes(&oa, &cbName, OBJ_CASE_INSENSITIVE | OBJ_PERMANENT, NULL, NULL);
            if (NT_SUCCESS(ExCreateCallback(&ext->panel_cb_obj, &oa, TRUE, TRUE)) && ext->panel_cb_obj) {
                ext->panel_cb_reg = ExRegisterCallback(ext->panel_cb_obj, NvtPanelStateCallback, ext);
            }
            RtlInitUnicodeString(&reqName, L"\\Callback\\WinShengPanelStateReq");
            InitializeObjectAttributes(&oa, &reqName, OBJ_CASE_INSENSITIVE | OBJ_PERMANENT, NULL, NULL);
            if (NT_SUCCESS(ExCreateCallback(&reqObj, &oa, TRUE, TRUE)) && reqObj) {
                ExNotifyCallback(reqObj, NULL, NULL);
                ObDereferenceObject(reqObj);
            }
        }
        hid_enable_read(&ext->read);
        sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, TRUE);
        /* Kick NvtInputThread once so default Touch High-Response & charger mode apply immediately */
        __atomic_store_n(&ext->work_pending, 1, __ATOMIC_RELEASE);
        KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
        HANDLE th = NULL;
        if (NT_SUCCESS(PsCreateSystemThread(&th, 0x001FFFFFUL, NULL, NULL, NULL, NvtWatchdogThread, ext)) && th) {
            (void)ObReferenceObjectByHandle(th, 0x001FFFFFUL, NULL, KernelMode, &ext->wd_thread, NULL);
            ZwClose(th);
        }
    }
    return status;
}

static VOID NvtStop(NVT_DEV_EXT *ext) {
    __atomic_store_n(&ext->stopping, 1, __ATOMIC_RELEASE);
    if (ext->lpe_cb_handle) {
        PoUnregisterPowerSettingCallback(ext->lpe_cb_handle);
        ext->lpe_cb_handle = NULL;
    }
    if (ext->pwr_cb_handle) {
        PoUnregisterPowerSettingCallback(ext->pwr_cb_handle);
        ext->pwr_cb_handle = NULL;
    }
    if (ext->panel_cb_reg) {
        ExUnregisterCallback(ext->panel_cb_reg);
        ext->panel_cb_reg = NULL;
    }
    if (ext->panel_cb_obj) {
        ObDereferenceObject(ext->panel_cb_obj);
        ext->panel_cb_obj = NULL;
    }
    if (ext->wd_thread) {
        KeSetEvent(&ext->stop_ev, 0, FALSE);
        KeSetEvent(&ext->wd_wake_ev, 0, FALSE);
        (void)KeWaitForSingleObject(ext->wd_thread, Executive, KernelMode, FALSE, NULL);
        ObDereferenceObject(ext->wd_thread);
        ext->wd_thread = NULL;
    }
    hid_stop_reads(&ext->read, STATUS_DEVICE_NOT_READY);
    if (ext->irq_obj) {
        sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, FALSE);
        IO_DISCONNECT_INTERRUPT_PARAMETERS connection = { ext->irq_conn_ver ? ext->irq_conn_ver : CONNECT_LINE_BASED, { ext->irq_obj } };
        IoDisconnectInterruptEx(&connection);
        ext->irq_obj = NULL;
    }
    KeRemoveQueueDpc(&ext->irq_dpc);
    KeFlushQueuedDpcs();
    if (ext->input_thread) {
        KeSetEvent(&ext->input_ev, 0, FALSE);
        (void)KeWaitForSingleObject(ext->input_thread, Executive, KernelMode, FALSE, NULL);
        ObDereferenceObject(ext->input_thread);
        ext->input_thread = NULL;
    }
    if (ext->spi_irq_obj) {
        geni_spi_set_irq_mode(&ext->spi, 0);
        IO_DISCONNECT_INTERRUPT_PARAMETERS sconn = { CONNECT_FULLY_SPECIFIED, { ext->spi_irq_obj } };
        IoDisconnectInterruptEx(&sconn);
        ext->spi_irq_obj = NULL;
    }
    KeRemoveQueueDpc(&ext->spi_dpc);
    KeFlushQueuedDpcs();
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
    if (ext->gicd_va) { MmUnmapIoSpace((PVOID)ext->gicd_va, SM8550_SZ_GICD); ext->gicd_va = NULL; }
    if (ext->tlmm_va) { MmUnmapIoSpace((PVOID)ext->tlmm_va, SM8550_SZ_TLMM); ext->tlmm_va = NULL; }
    if (ext->gcc_va) { MmUnmapIoSpace((PVOID)ext->gcc_va, 0x60000U); ext->gcc_va = NULL; }
}

static NTSTATUS NvtPnp(PDEVICE_OBJECT Dev, PIRP Irp) {
    NVT_DEV_EXT *ext = get_ext(Dev);
    HID_DEVICE_EXTENSION *h = (HID_DEVICE_EXTENSION *)Dev->DeviceExtension;
    UCHAR minor = IoGetCurrentIrpStackLocation(Irp)->MinorFunction;

    if (minor == IRP_MN_START_DEVICE) {
        const NVT_CM_RES_LIST *trans = (const NVT_CM_RES_LIST *)IoGetCurrentIrpStackLocation(Irp)->Parameters.Others.Argument2;
        NTSTATUS status = Irp->IoStatus.Status;
        if (IoForwardIrpSynchronously(h->NextDeviceObject, Irp)) {
            status = Irp->IoStatus.Status;
            if (NT_SUCCESS(status))
                status = NvtStart(Dev, h->PhysicalDeviceObject, ext, trans);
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
    NVT_DEV_EXT *ext = get_ext(Dev);
    PIO_STACK_LOCATION sl = IoGetCurrentIrpStackLocation(Irp);
    if (sl->MinorFunction == IRP_MN_SET_POWER && sl->Parameters.Power.Type == DevicePowerState) {
        if (sl->Parameters.Power.State != PowerDeviceD0) {
            __atomic_store_n(&ext->in_d3, 1, __ATOMIC_RELEASE);
            __atomic_store_n(&ext->release_pending, 1, __ATOMIC_RELEASE);
            if (ext->tlmm_va) sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, FALSE);
            if (ext->irq_obj) KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
        } else {
            __atomic_store_n(&ext->in_d3, 0, __ATOMIC_RELEASE);
            KeSetEvent(&ext->wd_wake_ev, IO_NO_INCREMENT, FALSE);
            ext->last_counter = UINT32_MAX;
            ext->consec_err = 0U;
            if (ext->tlmm_va && ext->irq_obj) {
                (void)sm8550_tlmm_mask_stray_irqs(ext->tlmm_va, NULL, NULL);
                sm8550_gpio_intr_arm(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ, 1, TRUE);
                __atomic_store_n(&ext->resume_pending, 1, __ATOMIC_RELEASE);
                if (sm8550_gpio_read(ext->tlmm_va, SHENG_GPIO_TOUCH_IRQ))
                    __atomic_store_n(&ext->work_pending, 1, __ATOMIC_RELEASE);
                KeInsertQueueDpc(&ext->irq_dpc, NULL, NULL);
            }
        }
    }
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
