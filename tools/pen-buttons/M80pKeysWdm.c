/*
 * M80pKeysWdm.c - Pure-WDM lower filter driver for the Xiaomi Focus Pen (M80p)
 * BLE HID keyboard collection (HID\...VID&010022_PID&4D80&Col02).
 *
 * Device-scoped side-button interception:
 *   When 2-byte HID report ID 2 arrives on the M80p keyboard collection:
 *     - 0x4B (middle button) -> suppressed (report[1] = 0x00), publishes state=1
 *     - 0x4E (lower button)  -> suppressed (report[1] = 0x00), publishes state=2
 *     - 0x00 (release)       -> publishes state=0 when a button was active
 *
 * All device instances share a single monotonically-sequenced 8-slot ring buffer
 * with QPC millisecond timestamps, driver-instance generation, and owner/cancel flags,
 * serialized through a single PASSIVE_LEVEL registry writer lock to volatile key:
 *   HKLM\SYSTEM\CurrentControlSet\Services\M80pKeys\State  (value: EventsV3, REG_BINARY)
 *
 * Built freestanding for Windows 11 ARM64 via SM8550Kit/tools/win_arm64_build.py
 * with --import-lib "ntoskrnl.exe:MmMapLockedPagesSpecifyCache,ZwCreateKey,ZwSetValueKey,KeInitializeTimer,KeSetTimerEx,KeCancelTimer,KeInitializeDpc".
 */
#include "win_nt_min.h"

#define SL_PENDING_RETURNED             0x01U
#define SL_INVOKE_ON_CANCEL             0x20U
#define SL_INVOKE_ON_SUCCESS            0x40U
#define SL_INVOKE_ON_ERROR              0x80U

#define MDL_MAPPED_TO_SYSTEM_VA         0x0001U
#define MDL_SOURCE_IS_NONPAGED_POOL     0x0004U
#define NORMAL_PAGE_PRIORITY            16U
#define MDL_MAPPING_NO_EXECUTE          0x40000000U

#define KEY_SET_VALUE                   0x0002UL
#define KEY_CREATE_SUB_KEY              0x0004UL
#define KEY_WRITE_LOCAL                 (KEY_SET_VALUE | KEY_CREATE_SUB_KEY)
#define REG_OPTION_VOLATILE             0x00000001UL
#define REG_BINARY                      3UL

#define DELAYED_WORK_QUEUE              1U /* Required by Microsoft WDK IoQueueWorkItem contract */

#define M80P_REMLOCK_TAG                0x7030384DUL /* 'M80p' */
#define M80P_REPORT_ID_KEYS             0x02U
#define M80P_USAGE_PAGE_UP              0x4BU
#define M80P_USAGE_PAGE_DOWN            0x4EU
#define M80P_RING_MAGIC                 0x4250384DU  /* 'M8PB' */
#define M80P_RING_VERSION               3U
#define M80P_RING_SLOTS                 8U
#define M80P_FLAG_CANCELED              0x0001U /* Forced reset due to device removal/error (NOT physical release) */
#define M80P_FLAG_OWNER_SWITCH          0x0002U /* Active pen device changed (must reset prior gesture timing) */
#define M80P_MAX_CONSEC_FAILS           10U     /* Covers full 6.5 s confirm window at <=1 s cap, then stops at 0 Hz */
#define IRP_MN_SET_POWER                0x02U
#define POWER_TYPE_SYSTEM               0U
#define POWER_TYPE_DEVICE               1U
#define POWER_STATE_WORKING_OR_D0       1U

typedef struct _MDL {
    struct _MDL *Next;
    int16_t      Size;
    int16_t      MdlFlags;
    ULONG        AllocationProcessorNumber;
    PVOID        Process;
    PVOID        MappedSystemVa;
    PVOID        StartVa;
    ULONG        ByteCount;
    ULONG        ByteOffset;
} MDL, *PMDL;

typedef struct _IO_REMOVE_LOCK {
    ULONG64 Opaque[4]; /* 32 bytes on Windows ARM64 (free build IO_REMOVE_LOCK) */
} IO_REMOVE_LOCK, *PIO_REMOVE_LOCK;

typedef struct _KDPC KDPC, *PKDPC;
typedef VOID (*PKDEFERRED_ROUTINE)(PKDPC Dpc, PVOID DeferredContext, PVOID SystemArgument1, PVOID SystemArgument2);

struct _KDPC {
    ULONG              TargetInfoAsUlong;
    ULONG              Pad0;
    PVOID              DpcListNext;
    ULONG_PTR          ProcessorHistory;
    PKDEFERRED_ROUTINE DeferredRoutine;
    PVOID              DeferredContext;
    PVOID              SystemArgument1;
    PVOID              SystemArgument2;
    PVOID              DpcData;
};

typedef struct _KTIMER {
    DISPATCHER_HEADER Header;
    uint64_t          DueTime;
    LIST_ENTRY        TimerListEntry;
    PKDPC             Dpc;
    ULONG             Processor;
    ULONG             Period;
} KTIMER, *PKTIMER;

typedef struct _M80P_BTN_ENTRY {
    uint32_t seq;
    uint16_t state;   /* 0 = none, 1 = middle (0x4B), 2 = lower (0x4E) */
    uint16_t flags;   /* M80P_FLAG_* */
    uint64_t time_ms; /* Monotonic QPC timestamp in ms (matches user-mode Stopwatch.GetTimestamp) */
} M80P_BTN_ENTRY;

typedef struct _M80P_BTN_RING_V3 {
    uint32_t       magic;
    uint32_t       version;
    uint64_t       driver_gen;  /* Unique DriverEntry QPC stamp distinguishing driver reloads */
    uint64_t       pub_time_ms; /* QPC ms when snapshot was published (liveness proof against deferred writes) */
    uint32_t       latest_seq;
    uint32_t       current;
    M80P_BTN_ENTRY history[M80P_RING_SLOTS];
} M80P_BTN_RING_V3;

_Static_assert(sizeof(IO_REMOVE_LOCK) == 32, "IO_REMOVE_LOCK must be 32 bytes on ARM64");
_Static_assert(sizeof(KDPC) == 64, "KDPC must be 64 bytes on ARM64");
_Static_assert(sizeof(KTIMER) == 64, "KTIMER must be 64 bytes on ARM64");
_Static_assert(offsetof(MDL, MdlFlags) == 0x0A, "MDL.MdlFlags offset mismatch");
_Static_assert(offsetof(MDL, MappedSystemVa) == 0x18, "MDL.MappedSystemVa offset mismatch");
_Static_assert(offsetof(MDL, ByteCount) == 0x28, "MDL.ByteCount offset mismatch");
_Static_assert(sizeof(IO_STACK_LOCATION) == 0x48, "IO_STACK_LOCATION size mismatch");
_Static_assert(sizeof(M80P_BTN_ENTRY) == 16, "M80P_BTN_ENTRY size mismatch");
_Static_assert(sizeof(M80P_BTN_RING_V3) == 160, "M80P_BTN_RING_V3 size mismatch");

typedef NTSTATUS (*PIO_COMPLETION_ROUTINE)(PDEVICE_OBJECT DeviceObject, PIRP Irp, PVOID Context);
typedef VOID (*PIO_WORKITEM_ROUTINE)(PDEVICE_OBJECT DeviceObject, PVOID Context);
typedef struct _IO_WORKITEM *PIO_WORKITEM;

DLLIMPORT VOID NTAPI IoInitializeRemoveLockEx(
    PIO_REMOVE_LOCK Lock,
    ULONG AllocateTag,
    ULONG MaxLockedMinutes,
    ULONG HighWatermark,
    ULONG RemlockSize
);
DLLIMPORT NTSTATUS NTAPI IoAcquireRemoveLockEx(
    PIO_REMOVE_LOCK RemoveLock,
    PVOID Tag,
    const char *File,
    ULONG Line,
    ULONG RemlockSize
);
DLLIMPORT VOID NTAPI IoReleaseRemoveLockEx(
    PIO_REMOVE_LOCK RemoveLock,
    PVOID Tag,
    ULONG RemlockSize
);
DLLIMPORT VOID NTAPI IoReleaseRemoveLockAndWaitEx(
    PIO_REMOVE_LOCK RemoveLock,
    PVOID Tag,
    ULONG RemlockSize
);
DLLIMPORT PVOID NTAPI MmMapLockedPagesSpecifyCache(
    PMDL MemoryDescriptorList,
    UCHAR AccessMode,
    ULONG CacheType,
    PVOID RequestedAddress,
    ULONG BugCheckOnFailure,
    ULONG Priority
);
DLLIMPORT PIO_WORKITEM NTAPI IoAllocateWorkItem(PDEVICE_OBJECT DeviceObject);
DLLIMPORT VOID NTAPI IoFreeWorkItem(PIO_WORKITEM IoWorkItem);
DLLIMPORT VOID NTAPI IoQueueWorkItem(
    PIO_WORKITEM IoWorkItem,
    PIO_WORKITEM_ROUTINE WorkerRoutine,
    ULONG QueueType,
    PVOID Context
);
DLLIMPORT NTSTATUS NTAPI ZwCreateKey(
    PHANDLE KeyHandle,
    ULONG DesiredAccess,
    POBJECT_ATTRIBUTES ObjectAttributes,
    ULONG TitleIndex,
    PUNICODE_STRING Class,
    ULONG CreateOptions,
    PULONG Disposition
);
DLLIMPORT NTSTATUS NTAPI ZwSetValueKey(
    HANDLE KeyHandle,
    PUNICODE_STRING ValueName,
    ULONG TitleIndex,
    ULONG Type,
    PVOID Data,
    ULONG DataSize
);
DLLIMPORT VOID NTAPI KeInitializeTimer(PKTIMER Timer);
DLLIMPORT BOOLEAN NTAPI KeSetTimerEx(
    PKTIMER Timer,
    LARGE_INTEGER DueTime,
    LONG Period,
    PKDPC Dpc
);
DLLIMPORT BOOLEAN NTAPI KeCancelTimer(PKTIMER Timer);
DLLIMPORT VOID NTAPI KeInitializeDpc(
    PKDPC Dpc,
    PKDEFERRED_ROUTINE DeferredRoutine,
    PVOID DeferredContext
);
DLLIMPORT VOID NTAPI KeFlushQueuedDpcs(VOID);

typedef struct _M80P_KEYS_EXT {
    struct _M80P_KEYS_EXT *NextDevice;
    PDEVICE_OBJECT SelfDevice;
    PDEVICE_OBJECT LowerDevice;
    IO_REMOVE_LOCK RemoveLock;
    PIO_WORKITEM   WorkItem;
    BOOLEAN        WorkItemQueued;
    BOOLEAN        Removed;
    BOOLEAN        Deleting;
    BOOLEAN        Preempted;
    BOOLEAN        SystemSuspended;
    BOOLEAN        DeviceSuspended;
    uint64_t       DeviceEpoch;
    uint32_t       DeviceState;
} M80P_KEYS_EXT, *PM80P_KEYS_EXT;

/* Driver-global coordinated ring, device ownership, single-writer publisher, and shared retry timer. */
static KSPIN_LOCK       g_RingLock;
static KEVENT           g_RegPublishMutex; /* SynchronizationEvent, initially signaled */
static M80P_BTN_RING_V3 g_Ring;
static uint32_t         g_PublishedSeq;
static BOOLEAN          g_HasPublished;
static PM80P_KEYS_EXT   g_DeviceListHead;
static PM80P_KEYS_EXT   g_ActiveOwner;
static uint64_t         g_NextDeviceEpoch;
static uint64_t         g_LastOwnerEpoch;
static uint64_t         g_IdleConfirmUntilMs;
static uint64_t         g_LastHeartbeatMs;
static uint32_t         g_ConsecutiveFailCount;
static uint64_t         g_NextRetryAllowedMs;
static KTIMER           g_RetryTimer;
static KDPC             g_RetryDpc;
static BOOLEAN          g_RetryTimerActive;
static BOOLEAN          g_RetryTimerPeriodic;
static uint64_t         g_RetryTimerTargetMs;

static const WCHAR g_StateKeyPath[] =
    L"\\Registry\\Machine\\SYSTEM\\CurrentControlSet\\Services\\M80pKeys\\State";
static const WCHAR g_EventsValueName[] = L"EventsV3";

static inline PIO_STACK_LOCATION IoGetNextIrpStackLocation(PIRP Irp) {
    return Irp->Tail.CurrentStackLocation - 1;
}

static inline VOID IoCopyCurrentIrpStackLocationToNext(PIRP Irp) {
    PIO_STACK_LOCATION cur = IoGetCurrentIrpStackLocation(Irp);
    PIO_STACK_LOCATION next = IoGetNextIrpStackLocation(Irp);
    next->MajorFunction = cur->MajorFunction;
    next->MinorFunction = cur->MinorFunction;
    next->Flags = cur->Flags;
    next->Control = 0;
    next->Parameters = cur->Parameters;
    next->FileObject = cur->FileObject;
}

static inline VOID IoSetCompletionRoutine(
    PIRP Irp,
    PIO_COMPLETION_ROUTINE Routine,
    PVOID Context,
    BOOLEAN InvokeOnSuccess,
    BOOLEAN InvokeOnError,
    BOOLEAN InvokeOnCancel
) {
    PIO_STACK_LOCATION next = IoGetNextIrpStackLocation(Irp);
    UCHAR ctrl = 0;
    if (InvokeOnSuccess) ctrl |= SL_INVOKE_ON_SUCCESS;
    if (InvokeOnError)   ctrl |= SL_INVOKE_ON_ERROR;
    if (InvokeOnCancel)  ctrl |= SL_INVOKE_ON_CANCEL;
    next->CompletionRoutine = (PVOID)Routine;
    next->Context = Context;
    next->Control = ctrl;
}

static BOOLEAN WriteRingToRegistryOnce(const M80P_BTN_RING_V3 *ring) {
    UNICODE_STRING keyName;
    UNICODE_STRING valName;
    OBJECT_ATTRIBUTES oa;
    HANDLE hKey = NULL;
    ULONG disp = 0;

    RtlInitUnicodeString(&keyName, g_StateKeyPath);
    InitializeObjectAttributes(&oa, &keyName, OBJ_CASE_INSENSITIVE | OBJ_KERNEL_HANDLE, NULL, NULL);
    NTSTATUS st = ZwCreateKey(&hKey, KEY_WRITE_LOCAL, &oa, 0, NULL, REG_OPTION_VOLATILE, &disp);
    if (!NT_SUCCESS(st) || hKey == NULL) {
        return FALSE;
    }

    RtlInitUnicodeString(&valName, g_EventsValueName);
    st = ZwSetValueKey(hKey, &valName, 0, REG_BINARY, (PVOID)ring, sizeof(M80P_BTN_RING_V3));
    (void)ZwClose(hKey);
    return NT_SUCCESS(st) ? TRUE : FALSE;
}

static uint64_t QueryMonotonicMs(VOID) {
    LARGE_INTEGER freq;
    freq.QuadPart = 0;
    LARGE_INTEGER cnt = KeQueryPerformanceCounter(&freq);
    if (freq.QuadPart <= 0 || cnt.QuadPart < 0) {
        return 0ULL;
    }
    uint64_t f = (uint64_t)freq.QuadPart;
    uint64_t c = (uint64_t)cnt.QuadPart;
    return (c / f) * 1000ULL + ((c % f) * 1000ULL) / f;
}

/*
 * Single-writer PASSIVE_LEVEL publisher.
 * Serialized by g_RegPublishMutex so an earlier snapshot can NEVER overwrite a newer
 * release/transition in the registry, even across concurrent work items, AddDevice,
 * SURPRISE_REMOVAL, or REMOVE_DEVICE.
 *
 * When allowHeartbeat is TRUE, also refreshes pub_time_ms while a button is held
 * (g_Ring.current != 0) or during the post-release confirmation window (g_IdleConfirmTicks > 0)
 * so usermode can prove liveness before committing any wall-clock shortcut timeout.
 */
static uint64_t ComputeBackoffDelayMsLocked(uint32_t failCount, uint64_t nowMs) {
    uint32_t shift = failCount > 5U ? 5U : failCount;
    uint64_t delayMs = (100ULL << shift); /* 100 ms .. 3200 ms */
    BOOLEAN hbActive = (g_Ring.current != 0U ||
                        (g_IdleConfirmUntilMs != 0ULL && nowMs < g_IdleConfirmUntilMs)) ? TRUE : FALSE;
    if (hbActive && delayMs > 1000ULL) {
        delayMs = 1000ULL;
    }
    if (hbActive && g_Ring.current == 0U && g_IdleConfirmUntilMs != 0ULL) {
        if (nowMs + 200ULL < g_IdleConfirmUntilMs) {
            uint64_t remainMs = g_IdleConfirmUntilMs - nowMs - 200ULL;
            if (delayMs > remainMs && remainMs >= 100ULL) {
                delayMs = remainMs;
            }
        }
    }
    return delayMs;
}

static BOOLEAN FlushGlobalRingPassive(ULONG maxAttempts, BOOLEAN allowHeartbeat) {
    BOOLEAN ok = TRUE;
    BOOLEAN attemptedWrite = FALSE;
    if (maxAttempts == 0U) {
        maxAttempts = 4U;
    }
    (void)KeWaitForSingleObject(&g_RegPublishMutex, Executive, KernelMode, FALSE, NULL);

    /*
     * Serialize budget admission, shared backoff window, and last-device revalidation strictly
     * under g_RegPublishMutex + g_RingLock. Only an actually empty g_DeviceListHead at admission
     * time (when caller requested maxAttempts > 4U) qualifies for the final-device flush exception;
     * if a concurrent AddDevice linked a surviving device, fall back to normal 4-attempt admission.
     */
    BOOLEAN isLastDeviceFlush = FALSE;
    {
        KIRQL gateIrql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        isLastDeviceFlush = (maxAttempts > 4U && g_DeviceListHead == NULL) ? TRUE : FALSE;
        if (!isLastDeviceFlush) {
            if (maxAttempts > 4U) {
                maxAttempts = 4U;
            }
            uint64_t gateNow = QueryMonotonicMs();
            if (g_ConsecutiveFailCount >= M80P_MAX_CONSEC_FAILS ||
                (g_ConsecutiveFailCount > 0U && gateNow < g_NextRetryAllowedMs)) {
                KeReleaseSpinLock(&g_RingLock, gateIrql);
                (void)KeSetEvent(&g_RegPublishMutex, IO_NO_INCREMENT, FALSE);
                return FALSE;
            }
        }
        KeReleaseSpinLock(&g_RingLock, gateIrql);
    }

    ULONG writes = 0;
    BOOLEAN heartbeatConsumed = FALSE;
    uint32_t lastAttemptedSeq = 0U;
    for (ULONG attempt = 0; attempt < maxAttempts; ) {
        M80P_BTN_RING_V3 snapshot;
        BOOLEAN wasDirty = FALSE;
        BOOLEAN needWrite = FALSE;

        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        /* Capture pub_time_ms atomically under g_RingLock alongside g_Ring so a concurrent
         * release can NEVER be stamped with a post-release timestamp certifying stale held state. */
        uint64_t nowMs = QueryMonotonicMs();
        wasDirty = (!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq) ? TRUE : FALSE;
        BOOLEAN idleWindowActive = (g_Ring.current == 0U && g_IdleConfirmUntilMs != 0ULL && nowMs < g_IdleConfirmUntilMs) ? TRUE : FALSE;
        BOOLEAN hbDue = (g_LastHeartbeatMs == 0ULL || nowMs >= g_LastHeartbeatMs + 80ULL) ? TRUE : FALSE;
        if (wasDirty || (allowHeartbeat && !heartbeatConsumed && hbDue && (g_Ring.current != 0U || idleWindowActive))) {
            needWrite = TRUE;
            snapshot = g_Ring;
            snapshot.pub_time_ms = nowMs;
        }
        KeReleaseSpinLock(&g_RingLock, irql);

        if (!needWrite) {
            ok = TRUE;
            break;
        }

        attemptedWrite = TRUE;
        lastAttemptedSeq = snapshot.latest_seq;
        if (WriteRingToRegistryOnce(&snapshot)) {
            ok = TRUE;
            irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
            g_PublishedSeq = snapshot.latest_seq;
            g_HasPublished = TRUE;
            g_Ring.pub_time_ms = snapshot.pub_time_ms;
            g_LastHeartbeatMs = snapshot.pub_time_ms;
            g_ConsecutiveFailCount = 0U;
            g_NextRetryAllowedMs = 0ULL;
            if (!wasDirty) {
                heartbeatConsumed = TRUE;
            }
            BOOLEAN moreDirty = (g_PublishedSeq != g_Ring.latest_seq) ? TRUE : FALSE;
            KeReleaseSpinLock(&g_RingLock, irql);
            if (!moreDirty) {
                break;
            }
            /* Another transition arrived while writing; drain up to 64 consecutive writes per lock hold. */
            if (++writes >= 64U) {
                break;
            }
            attempt = 0;
        } else {
            ok = FALSE;
            ++attempt;
            if (attempt < maxAttempts) {
                LARGE_INTEGER delay;
                /* 5 ms retries for normal 4-attempt burst (15 ms total); 100 ms on last-device removal. */
                delay.QuadPart = (maxAttempts > 4U && attempt >= 4U) ? -1000000LL : -50000LL;
                (void)KeDelayExecutionThread(KernelMode, FALSE, &delay);
            }
        }
    }

    if (attemptedWrite && !ok && !isLastDeviceFlush) {
        KIRQL failIrql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        /* Only charge the failure budget if no superseding transition arrived after our failed snapshot. */
        if (lastAttemptedSeq == g_Ring.latest_seq) {
            if (g_ConsecutiveFailCount < M80P_MAX_CONSEC_FAILS) {
                g_ConsecutiveFailCount++;
            }
            uint64_t failNow = QueryMonotonicMs();
            uint64_t delayMs = ComputeBackoffDelayMsLocked(g_ConsecutiveFailCount, failNow);
            g_NextRetryAllowedMs = failNow + delayMs;
        }
        KeReleaseSpinLock(&g_RingLock, failIrql);
    }

    (void)KeSetEvent(&g_RegPublishMutex, IO_NO_INCREMENT, FALSE);
    return ok;
}

static VOID RecordGlobalTransitionLocked(uint32_t newState, uint16_t flags, BOOLEAN forceRecord) {
    if (!forceRecord && g_Ring.current == newState) {
        return;
    }
    uint64_t nowMs = QueryMonotonicMs();
    g_Ring.latest_seq++;
    if (g_Ring.latest_seq == 0U) {
        g_Ring.latest_seq = 1U;
    }
    g_Ring.current = newState;
    g_ConsecutiveFailCount = 0U;
    g_NextRetryAllowedMs = 0ULL;
    /* Global monotonic 6.5s confirmation deadline after release (covers Windows max 5000ms DoubleClickTime
     * regardless of how many pen devices have active timers); 0 Hz once expired. */
    g_IdleConfirmUntilMs = (newState == 0U) ? (nowMs + 6500ULL) : 0ULL;
    for (uint32_t i = 0; i + 1U < M80P_RING_SLOTS; ++i) {
        g_Ring.history[i] = g_Ring.history[i + 1U];
    }
    g_Ring.history[M80P_RING_SLOTS - 1U].seq = g_Ring.latest_seq;
    g_Ring.history[M80P_RING_SLOTS - 1U].state = (uint16_t)newState;
    g_Ring.history[M80P_RING_SLOTS - 1U].flags = flags;
    g_Ring.history[M80P_RING_SLOTS - 1U].time_ms = nowMs;
}

/*
 * Recomputes aggregate global button state from per-device states while preserving
 * the current active owner so an unrelated idle/removed device can NEVER cancel
 * another pen's held button. If a second pen preempts a held pen, the preempted pen
 * is marked Preempted=TRUE so releasing the second pen never restores the preempted
 * hold as a duplicate press/long-press until the preempted pen physically releases
 * and represses.
 */
static VOID RecomputeGlobalStateLocked(PM80P_KEYS_EXT preferredOwner, BOOLEAN canceled) {
    PM80P_KEYS_EXT prevOwner = g_ActiveOwner;
    uint32_t prevGlobal = g_Ring.current;
    uint32_t newGlobal = 0U;

    if (preferredOwner != NULL && !preferredOwner->Removed && preferredOwner->DeviceState != 0U && !preferredOwner->Preempted) {
        g_ActiveOwner = preferredOwner;
        newGlobal = preferredOwner->DeviceState;
    } else if (g_ActiveOwner != NULL && !g_ActiveOwner->Removed && g_ActiveOwner->DeviceState != 0U && !g_ActiveOwner->Preempted) {
        newGlobal = g_ActiveOwner->DeviceState;
    } else {
        g_ActiveOwner = NULL;
        for (PM80P_KEYS_EXT d = g_DeviceListHead; d != NULL; d = d->NextDevice) {
            if (!d->Removed && d->DeviceState != 0U && !d->Preempted) {
                g_ActiveOwner = d;
                newGlobal = d->DeviceState;
                break;
            }
        }
    }

    /* Mark any preempted still-held previous owner so ownership cannot silently return to it later. */
    if (prevOwner != NULL && prevOwner != g_ActiveOwner && !prevOwner->Removed && prevOwner->DeviceState != 0U) {
        prevOwner->Preempted = TRUE;
    }

    BOOLEAN ownerChanged = (g_ActiveOwner != prevOwner) ? TRUE : FALSE;
    BOOLEAN epochSwitched = FALSE;
    if (g_ActiveOwner != NULL) {
        if (g_LastOwnerEpoch != 0ULL && g_LastOwnerEpoch != g_ActiveOwner->DeviceEpoch) {
            epochSwitched = TRUE;
        }
        g_LastOwnerEpoch = g_ActiveOwner->DeviceEpoch;
    }

    uint16_t flags = 0U;
    if (epochSwitched || (ownerChanged && prevOwner != NULL && g_ActiveOwner != NULL)) {
        flags |= M80P_FLAG_OWNER_SWITCH;
    }
    if (canceled && (ownerChanged || newGlobal != prevGlobal)) {
        flags |= M80P_FLAG_CANCELED;
    }
    BOOLEAN forceRecord = (epochSwitched || (ownerChanged && prevOwner != NULL && g_ActiveOwner != NULL)) ? TRUE : FALSE;
    RecordGlobalTransitionLocked(newGlobal, flags, forceRecord);
}

static VOID PublishStateWorkItem(PDEVICE_OBJECT DeviceObject, PVOID Context);

static VOID QueuePublishWorkItem(PDEVICE_OBJECT DeviceObject) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    NTSTATUS st = IoAcquireRemoveLockEx(
        &ext->RemoveLock, ext->WorkItem, "M80pKeysWdm.c", __LINE__, sizeof(IO_REMOVE_LOCK));
    if (NT_SUCCESS(st)) {
        IoQueueWorkItem(ext->WorkItem, PublishStateWorkItem, DELAYED_WORK_QUEUE, NULL);
    } else {
        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        ext->WorkItemQueued = FALSE;
        KeReleaseSpinLock(&g_RingLock, irql);
    }
}

/*
 * Kick a specific device's publisher work item (safe while !ext->Deleting; caller must NOT hold g_RingLock).
 */
static VOID EnsureDevicePublisherQueued(PDEVICE_OBJECT DeviceObject) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    BOOLEAN needQueue = FALSE;

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
    if (!ext->Deleting && !ext->WorkItemQueued && ext->WorkItem != NULL &&
        g_ConsecutiveFailCount < M80P_MAX_CONSEC_FAILS &&
        (!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq)) {
        ext->WorkItemQueued = TRUE;
        needQueue = TRUE;
    }
    KeReleaseSpinLock(&g_RingLock, irql);

    if (needQueue) {
        QueuePublishWorkItem(DeviceObject);
    }
}

/*
 * Hand off recovery of unpublished global ring state to any surviving non-deleting device.
 * Acquires the target device's RemoveLock under g_RingLock BEFORE it can unlink in REMOVE_DEVICE,
 * guaranteeing the target DeviceObject and WorkItem stay alive across IoQueueWorkItem.
 */
static BOOLEAN IsHeartbeatWindowActiveLocked(VOID) {
    if (g_Ring.current != 0U) {
        return TRUE;
    }
    if (g_IdleConfirmUntilMs != 0ULL) {
        if (QueryMonotonicMs() < g_IdleConfirmUntilMs) {
            return TRUE;
        }
        g_IdleConfirmUntilMs = 0ULL;
    }
    return FALSE;
}

static BOOLEAN KickAnySurvivingDevicePublisher(VOID) {
    PM80P_KEYS_EXT target = NULL;

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
    if (g_ConsecutiveFailCount < M80P_MAX_CONSEC_FAILS &&
        (!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq || IsHeartbeatWindowActiveLocked())) {
        for (PM80P_KEYS_EXT d = g_DeviceListHead; d != NULL; d = d->NextDevice) {
            if (!d->Deleting && !d->WorkItemQueued && d->WorkItem != NULL && d->SelfDevice != NULL) {
                NTSTATUS st = IoAcquireRemoveLockEx(
                    &d->RemoveLock, d->WorkItem, "M80pKeysWdm.c", __LINE__, sizeof(IO_REMOVE_LOCK));
                if (NT_SUCCESS(st)) {
                    d->WorkItemQueued = TRUE;
                    target = d;
                    break;
                }
            }
        }
    }
    KeReleaseSpinLock(&g_RingLock, irql);

    if (target != NULL) {
        IoQueueWorkItem(target->WorkItem, PublishStateWorkItem, DELAYED_WORK_QUEUE, NULL);
        return TRUE;
    }
    return FALSE;
}

/*
 * Single driver-global liveness & bounded deferred recovery timer DPC:
 *   - 100 ms periodic ONLY while (a button is currently held || before g_IdleConfirmUntilMs) && healthy.
 *   - Single shared backoff deadline (g_NextRetryAllowedMs) across all attached pens.
 *   - Cancels itself automatically once clean and idle or retry budget exhausted (guaranteed 0 Hz idle).
 */
static VOID RetryTimerDpc(PKDPC Dpc, PVOID DeferredContext, PVOID SystemArgument1, PVOID SystemArgument2) {
    (void)Dpc;
    (void)DeferredContext;
    (void)SystemArgument1;
    (void)SystemArgument2;

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
    if (!g_RetryTimerPeriodic) {
        g_RetryTimerActive = FALSE;
        g_RetryTimerTargetMs = 0ULL;
    }
    BOOLEAN dirty = (!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq) ? TRUE : FALSE;
    BOOLEAN hbActive = IsHeartbeatWindowActiveLocked();
    if (g_ConsecutiveFailCount >= M80P_MAX_CONSEC_FAILS || g_DeviceListHead == NULL || (!dirty && !hbActive)) {
        if (g_RetryTimerActive) {
            (void)KeCancelTimer(&g_RetryTimer);
            g_RetryTimerActive = FALSE;
            g_RetryTimerPeriodic = FALSE;
            g_RetryTimerTargetMs = 0ULL;
        }
        KeReleaseSpinLock(&g_RingLock, irql);
        return;
    }
    KeReleaseSpinLock(&g_RingLock, irql);

    (void)KickAnySurvivingDevicePublisher();
}

static VOID PublishStateWorkItem(PDEVICE_OBJECT DeviceObject, PVOID Context) {
    (void)Context;
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;

    for (;;) {
        /* Check global retry budget BEFORE attempting another registry write burst. */
        KIRQL preIrql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        if (g_ConsecutiveFailCount >= M80P_MAX_CONSEC_FAILS) {
            if (g_RetryTimerActive) {
                (void)KeCancelTimer(&g_RetryTimer);
                g_RetryTimerActive = FALSE;
                g_RetryTimerPeriodic = FALSE;
                g_RetryTimerTargetMs = 0ULL;
            }
            ext->WorkItemQueued = FALSE;
            KeReleaseSpinLock(&g_RingLock, preIrql);
            break;
        }
        KeReleaseSpinLock(&g_RingLock, preIrql);

        (void)FlushGlobalRingPassive(4U, TRUE);

        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        BOOLEAN dirty = (!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq) ? TRUE : FALSE;
        if (dirty && g_ConsecutiveFailCount == 0U && g_NextRetryAllowedMs == 0ULL) {
            /* A new superseding transition (including removal cancellation) arrived while flushing;
             * drain it immediately with its own fresh budget while RemoveLock is still held. */
            KeReleaseSpinLock(&g_RingLock, irql);
            continue;
        }

        BOOLEAN hasSurvivingDev = FALSE;
        for (PM80P_KEYS_EXT d = g_DeviceListHead; d != NULL; d = d->NextDevice) {
            if (!d->Deleting && d->WorkItem != NULL) {
                hasSurvivingDev = TRUE;
                break;
            }
        }
        BOOLEAN hbActive = IsHeartbeatWindowActiveLocked();
        if (hasSurvivingDev && hbActive && g_ConsecutiveFailCount == 0U) {
            /* Crisp 100 ms periodic liveness strictly within active hold / 6.5s confirmation window. */
            if (!g_RetryTimerActive || !g_RetryTimerPeriodic) {
                LARGE_INTEGER due;
                due.QuadPart = -1000000LL; /* 100 ms relative */
                (void)KeSetTimerEx(&g_RetryTimer, due, 100L, &g_RetryDpc);
                g_RetryTimerActive = TRUE;
                g_RetryTimerPeriodic = TRUE;
                g_RetryTimerTargetMs = 0ULL;
            }
        } else if (hasSurvivingDev && (dirty || hbActive) && g_ConsecutiveFailCount < M80P_MAX_CONSEC_FAILS) {
            /* Single shared one-shot backoff timer aligned strictly to g_NextRetryAllowedMs. */
            uint64_t nowMs = QueryMonotonicMs();
            uint64_t desiredTarget = g_NextRetryAllowedMs;
            if (g_RetryTimerActive && (g_RetryTimerPeriodic || g_RetryTimerTargetMs != desiredTarget)) {
                (void)KeCancelTimer(&g_RetryTimer);
                g_RetryTimerActive = FALSE;
                g_RetryTimerPeriodic = FALSE;
                g_RetryTimerTargetMs = 0ULL;
            }
            if (!g_RetryTimerActive) {
                uint64_t delayMs = (desiredTarget > nowMs) ? (desiredTarget - nowMs) : 100ULL;
                if (delayMs < 100ULL) {
                    delayMs = 100ULL;
                }
                LARGE_INTEGER due;
                due.QuadPart = -((int64_t)delayMs * 10000LL);
                (void)KeSetTimerEx(&g_RetryTimer, due, 0L, &g_RetryDpc);
                g_RetryTimerActive = TRUE;
                g_RetryTimerPeriodic = FALSE;
                g_RetryTimerTargetMs = desiredTarget;
            }
        } else if (g_RetryTimerActive) {
            /* Clean & idle, no surviving device, or bounded retry budget exhausted: guaranteed 0 Hz idle. */
            (void)KeCancelTimer(&g_RetryTimer);
            g_RetryTimerActive = FALSE;
            g_RetryTimerPeriodic = FALSE;
            g_RetryTimerTargetMs = 0ULL;
        }

        ext->WorkItemQueued = FALSE;
        KeReleaseSpinLock(&g_RingLock, irql);
        break;
    }

    IoReleaseRemoveLockEx(&ext->RemoveLock, ext->WorkItem, sizeof(IO_REMOVE_LOCK));
}

static VOID PushButtonState(PDEVICE_OBJECT DeviceObject, uint32_t newState, BOOLEAN canceled) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    BOOLEAN needQueue = FALSE;

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
    if (!ext->Removed) {
        /* Ignore stale nonzero completions arriving while system or device is powered down. */
        if (newState != 0U && (ext->SystemSuspended || ext->DeviceSuspended)) {
            KeReleaseSpinLock(&g_RingLock, irql);
            return;
        }
        /* Clear Preempted ONLY on a confirmed physical release (never on transport-error cancellation). */
        if (newState == 0U && !canceled) {
            ext->Preempted = FALSE;
        }
        uint32_t prevGlobalSeq = g_Ring.latest_seq;
        if (ext->DeviceState != newState) {
            ext->DeviceState = newState;
            RecomputeGlobalStateLocked(newState != 0U ? ext : NULL, canceled);
        }
        BOOLEAN globalChanged = (g_Ring.latest_seq != prevGlobalSeq) ? TRUE : FALSE;
        /* Queue immediately ONLY on a genuine global ring transition (which resets g_ConsecutiveFailCount),
         * or when healthy and no backoff timer is pending. Never let preempted devices or duplicate reports
         * bypass global backoff or the bounded failure budget. */
        if ((!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq) &&
            !ext->WorkItemQueued && ext->WorkItem != NULL &&
            g_ConsecutiveFailCount < M80P_MAX_CONSEC_FAILS &&
            (globalChanged || (g_ConsecutiveFailCount == 0U && !g_RetryTimerActive))) {
            ext->WorkItemQueued = TRUE;
            needQueue = TRUE;
        }
    }
    KeReleaseSpinLock(&g_RingLock, irql);

    if (needQueue) {
        QueuePublishWorkItem(DeviceObject);
    }
}

static inline PUCHAR MapReadReportBuffer(PIRP Irp) {
    if (Irp->MdlAddress != NULL) {
        PMDL mdl = (PMDL)Irp->MdlAddress;
        if (mdl->ByteCount < 2) {
            return NULL;
        }
        if ((mdl->MdlFlags & (MDL_MAPPED_TO_SYSTEM_VA | MDL_SOURCE_IS_NONPAGED_POOL)) != 0) {
            return (PUCHAR)mdl->MappedSystemVa;
        }
        return (PUCHAR)MmMapLockedPagesSpecifyCache(
            mdl,
            KernelMode,
            MmCached,
            NULL,
            FALSE,
            NORMAL_PAGE_PRIORITY | MDL_MAPPING_NO_EXECUTE
        );
    }
    return (PUCHAR)Irp->AssociatedIrp.SystemBuffer;
}

static NTSTATUS ReadCompletion(PDEVICE_OBJECT DeviceObject, PIRP Irp, PVOID Context) {
    PDEVICE_OBJECT dev = DeviceObject != NULL ? DeviceObject : (PDEVICE_OBJECT)Context;
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)dev->DeviceExtension;

    if (Irp->PendingReturned) {
        IoGetCurrentIrpStackLocation(Irp)->Control |= SL_PENDING_RETURNED;
    }

    if (!NT_SUCCESS(Irp->IoStatus.Status)) {
        /* Transport error or cancellation may have lost a release report; fail closed and cancel held state. */
        PushButtonState(dev, 0U, TRUE);
    } else if (Irp->IoStatus.Information == 2) {
        PUCHAR report = MapReadReportBuffer(Irp);
        if (report == NULL) {
            /*
             * Fail closed so an unmapped pen report can never leak raw 0x4B/0x4E upstream,
             * and clear this device's button state so an unmappable release never leaves a
             * modifier stuck indefinitely.
             */
            Irp->IoStatus.Status = STATUS_INSUFFICIENT_RESOURCES;
            Irp->IoStatus.Information = 0;
            PushButtonState(dev, 0U, TRUE);
        } else if (report[0] == M80P_REPORT_ID_KEYS) {
            const UCHAR usage = report[1];
            if (usage == M80P_USAGE_PAGE_UP) {
                report[1] = 0x00U;
                PushButtonState(dev, 1U, FALSE);
            } else if (usage == M80P_USAGE_PAGE_DOWN) {
                report[1] = 0x00U;
                PushButtonState(dev, 2U, FALSE);
            } else if (usage == 0x00U) {
                PushButtonState(dev, 0U, FALSE);
            }
        }
    }

    IoReleaseRemoveLockEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));
    return STATUS_SUCCESS;
}

static NTSTATUS DispatchPassThrough(PDEVICE_OBJECT DeviceObject, PIRP Irp) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    NTSTATUS status = IoAcquireRemoveLockEx(&ext->RemoveLock, Irp, "M80pKeysWdm.c", __LINE__, sizeof(IO_REMOVE_LOCK));
    if (!NT_SUCCESS(status)) {
        Irp->IoStatus.Status = status;
        Irp->IoStatus.Information = 0;
        IoCompleteRequest(Irp, IO_NO_INCREMENT);
        return status;
    }

    IoSkipCurrentIrpStackLocation(Irp);
    status = IoCallDriver(ext->LowerDevice, Irp);
    IoReleaseRemoveLockEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));
    return status;
}

static NTSTATUS DispatchRead(PDEVICE_OBJECT DeviceObject, PIRP Irp) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    NTSTATUS status = IoAcquireRemoveLockEx(&ext->RemoveLock, Irp, "M80pKeysWdm.c", __LINE__, sizeof(IO_REMOVE_LOCK));
    if (!NT_SUCCESS(status)) {
        Irp->IoStatus.Status = status;
        Irp->IoStatus.Information = 0;
        IoCompleteRequest(Irp, IO_NO_INCREMENT);
        return status;
    }

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
    BOOLEAN removed = ext->Removed;
    KeReleaseSpinLock(&g_RingLock, irql);
    if (removed) {
        /* Fail closed after SURPRISE_REMOVAL per WDM contract; never pass unfiltered reads. */
        Irp->IoStatus.Status = STATUS_NO_SUCH_DEVICE;
        Irp->IoStatus.Information = 0;
        IoCompleteRequest(Irp, IO_NO_INCREMENT);
        IoReleaseRemoveLockEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));
        return STATUS_NO_SUCH_DEVICE;
    }

    IoCopyCurrentIrpStackLocationToNext(Irp);
    IoSetCompletionRoutine(Irp, ReadCompletion, DeviceObject, TRUE, TRUE, TRUE);
    return IoCallDriver(ext->LowerDevice, Irp);
}

static NTSTATUS DispatchPnp(PDEVICE_OBJECT DeviceObject, PIRP Irp) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    UCHAR minor = IoGetCurrentIrpStackLocation(Irp)->MinorFunction;
    NTSTATUS status = IoAcquireRemoveLockEx(&ext->RemoveLock, Irp, "M80pKeysWdm.c", __LINE__, sizeof(IO_REMOVE_LOCK));
    if (!NT_SUCCESS(status)) {
        Irp->IoStatus.Status = status;
        Irp->IoStatus.Information = 0;
        IoCompleteRequest(Irp, IO_NO_INCREMENT);
        return status;
    }

    if (minor == IRP_MN_SURPRISE_REMOVAL) {
        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        ext->Removed = TRUE;
        ext->DeviceState = 0U;
        BOOLEAN wasOwner = (g_ActiveOwner == ext) ? TRUE : FALSE;
        RecomputeGlobalStateLocked(NULL, wasOwner);
        KeReleaseSpinLock(&g_RingLock, irql);

        /* Serialized through g_RegPublishMutex; if registry retries exhaust, arm timer recovery. */
        if (!FlushGlobalRingPassive(4U, FALSE)) {
            EnsureDevicePublisherQueued(DeviceObject);
        }

        Irp->IoStatus.Status = STATUS_SUCCESS;
        IoSkipCurrentIrpStackLocation(Irp);
        status = IoCallDriver(ext->LowerDevice, Irp);
        IoReleaseRemoveLockEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));
        return status;
    }

    if (minor == IRP_MN_REMOVE_DEVICE) {
        /*
         * Record cancellation immediately under g_RingLock BEFORE forwarding REMOVE_DEVICE
         * and draining RemoveLock so another pen's release during orderly removal cannot
         * mask this device's cancellation semantics (M80P_FLAG_CANCELED).
         */
        KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        ext->Removed = TRUE;
        ext->Deleting = TRUE;
        BOOLEAN wasOwnerEarly = (g_ActiveOwner == ext) ? TRUE : FALSE;
        ext->DeviceState = 0U;
        RecomputeGlobalStateLocked(NULL, wasOwnerEarly);
        KeReleaseSpinLock(&g_RingLock, irql);

        Irp->IoStatus.Status = STATUS_SUCCESS;
        IoSkipCurrentIrpStackLocation(Irp);
        status = IoCallDriver(ext->LowerDevice, Irp);

        /* Waits for all ReadCompletion callbacks AND PublishStateWorkItem on this device to finish. */
        IoReleaseRemoveLockAndWaitEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));

        irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
        ext->DeviceState = 0U;
        BOOLEAN wasOwner = (g_ActiveOwner == ext) ? TRUE : FALSE;
        PM80P_KEYS_EXT *link = &g_DeviceListHead;
        while (*link != NULL) {
            if (*link == ext) {
                *link = ext->NextDevice;
                ext->NextDevice = NULL;
                break;
            }
            link = &(*link)->NextDevice;
        }
        RecomputeGlobalStateLocked(NULL, wasOwner);
        BOOLEAN isLastDevice = (g_DeviceListHead == NULL) ? TRUE : FALSE;
        if (isLastDevice && g_RetryTimerActive) {
            (void)KeCancelTimer(&g_RetryTimer);
            g_RetryTimerActive = FALSE;
            g_RetryTimerPeriodic = FALSE;
            g_RetryTimerTargetMs = 0ULL;
        }
        KeReleaseSpinLock(&g_RingLock, irql);
        if (isLastDevice) {
            KeFlushQueuedDpcs();
        }

        /*
         * Flush release state synchronously; on failure (or if liveness ticks remain for a
         * surviving pen), hand off recovery/heartbeat to any surviving device or perform
         * extended bounded retries (~1.5s) on last-device removal.
         */
        (void)FlushGlobalRingPassive(isLastDevice ? 16U : 4U, FALSE);
        /* Always re-evaluate surviving-device recovery & confirmation heartbeat regardless of
         * the earlier isLastDevice snapshot (handles concurrent AddDevice cleanly). */
        (void)KickAnySurvivingDevicePublisher();

        if (ext->WorkItem != NULL) {
            IoFreeWorkItem(ext->WorkItem);
            ext->WorkItem = NULL;
        }
        IoDetachDevice(ext->LowerDevice);
        IoDeleteDevice(DeviceObject);
        return status;
    }

    IoSkipCurrentIrpStackLocation(Irp);
    status = IoCallDriver(ext->LowerDevice, Irp);
    IoReleaseRemoveLockEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));
    return status;
}

static NTSTATUS DispatchPower(PDEVICE_OBJECT DeviceObject, PIRP Irp) {
    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)DeviceObject->DeviceExtension;
    NTSTATUS status = IoAcquireRemoveLockEx(&ext->RemoveLock, Irp, "M80pKeysWdm.c", __LINE__, sizeof(IO_REMOVE_LOCK));
    PoStartNextPowerIrp(Irp);
    if (!NT_SUCCESS(status)) {
        Irp->IoStatus.Status = status;
        Irp->IoStatus.Information = 0;
        IoCompleteRequest(Irp, IO_NO_INCREMENT);
        return status;
    }

    PIO_STACK_LOCATION sp = IoGetCurrentIrpStackLocation(Irp);
    if (sp->MinorFunction == IRP_MN_SET_POWER) {
        ULONG pType = sp->Parameters.Power.Type;
        ULONG pState = sp->Parameters.Power.State;
        BOOLEAN poweringDown = ((pType == POWER_TYPE_SYSTEM || pType == POWER_TYPE_DEVICE) &&
                                pState > POWER_STATE_WORKING_OR_D0) ? TRUE : FALSE;
        BOOLEAN poweringUp   = ((pType == POWER_TYPE_SYSTEM || pType == POWER_TYPE_DEVICE) &&
                                pState == POWER_STATE_WORKING_OR_D0) ? TRUE : FALSE;
        if (poweringDown) {
            BOOLEAN needQueue = FALSE;
            KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
            if (pType == POWER_TYPE_SYSTEM) {
                ext->SystemSuspended = TRUE;
            } else {
                ext->DeviceSuspended = TRUE;
            }
            if (ext->DeviceState != 0U) {
                BOOLEAN wasOwner = (g_ActiveOwner == ext) ? TRUE : FALSE;
                ext->DeviceState = 0U;
                /* Preserve ext->Preempted across power-down so only a confirmed physical release clears it. */
                RecomputeGlobalStateLocked(NULL, wasOwner);
            }
            if ((!g_HasPublished || g_PublishedSeq != g_Ring.latest_seq) &&
                !ext->Deleting && !ext->WorkItemQueued && ext->WorkItem != NULL &&
                g_ConsecutiveFailCount < M80P_MAX_CONSEC_FAILS) {
                ext->WorkItemQueued = TRUE;
                needQueue = TRUE;
            }
            KeReleaseSpinLock(&g_RingLock, irql);
            if (needQueue) {
                QueuePublishWorkItem(DeviceObject);
            }
        } else if (poweringUp) {
            KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
            if (pType == POWER_TYPE_SYSTEM) {
                ext->SystemSuspended = FALSE;
            } else {
                ext->DeviceSuspended = FALSE;
            }
            KeReleaseSpinLock(&g_RingLock, irql);
        }
    }

    IoSkipCurrentIrpStackLocation(Irp);
    status = PoCallDriver(ext->LowerDevice, Irp);
    IoReleaseRemoveLockEx(&ext->RemoveLock, Irp, sizeof(IO_REMOVE_LOCK));
    return status;
}

static NTSTATUS AddDevice(PDRIVER_OBJECT DriverObject, PDEVICE_OBJECT PhysicalDeviceObject) {
    PDEVICE_OBJECT filterDev = NULL;
    NTSTATUS status = IoCreateDevice(
        DriverObject,
        sizeof(M80P_KEYS_EXT),
        NULL,
        FILE_DEVICE_KEYBOARD,
        FILE_DEVICE_SECURE_OPEN,
        FALSE,
        &filterDev
    );
    if (!NT_SUCCESS(status)) {
        return status;
    }

    PM80P_KEYS_EXT ext = (PM80P_KEYS_EXT)filterDev->DeviceExtension;
    PUCHAR rawExt = (PUCHAR)ext;
    for (size_t i = 0; i < sizeof(M80P_KEYS_EXT); ++i) {
        rawExt[i] = 0;
    }
    ext->SelfDevice = filterDev;
    IoInitializeRemoveLockEx(&ext->RemoveLock, M80P_REMLOCK_TAG, 0, 0, sizeof(IO_REMOVE_LOCK));

    ext->WorkItem = IoAllocateWorkItem(filterDev);
    if (ext->WorkItem == NULL) {
        IoDeleteDevice(filterDev);
        return STATUS_INSUFFICIENT_RESOURCES;
    }

    ext->LowerDevice = IoAttachDeviceToDeviceStack(filterDev, PhysicalDeviceObject);
    if (ext->LowerDevice == NULL) {
        IoFreeWorkItem(ext->WorkItem);
        ext->WorkItem = NULL;
        IoDeleteDevice(filterDev);
        return STATUS_NO_SUCH_DEVICE;
    }

    KIRQL irql = KeAcquireSpinLockRaiseToDpc(&g_RingLock);
    ext->DeviceEpoch = g_NextDeviceEpoch++;
    ext->NextDevice = g_DeviceListHead;
    g_DeviceListHead = ext;
    KeReleaseSpinLock(&g_RingLock, irql);

    /* Seed initial volatile State key at PASSIVE_LEVEL, then re-evaluate surviving-device recovery
     * or active confirmation heartbeat (e.g. if a concurrent removal canceled the global timer). */
    (void)FlushGlobalRingPassive(4U, FALSE);
    (void)KickAnySurvivingDevicePublisher();

    filterDev->DeviceType = ext->LowerDevice->DeviceType;
    filterDev->Characteristics = ext->LowerDevice->Characteristics;
    filterDev->Flags |= ext->LowerDevice->Flags & (DO_BUFFERED_IO | DO_DIRECT_IO | DO_POWER_PAGABLE);
    filterDev->Flags &= ~DO_DEVICE_INITIALIZING;
    return STATUS_SUCCESS;
}

static VOID DriverUnload(PDRIVER_OBJECT DriverObject) {
    (void)DriverObject;
    (void)KeCancelTimer(&g_RetryTimer);
    KeFlushQueuedDpcs();
}

NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath) {
    (void)RegistryPath;

    PUCHAR rawRing = (PUCHAR)&g_Ring;
    for (size_t i = 0; i < sizeof(g_Ring); ++i) {
        rawRing[i] = 0;
    }
    g_Ring.magic = M80P_RING_MAGIC;
    g_Ring.version = M80P_RING_VERSION;
    LARGE_INTEGER genCnt = KeQueryPerformanceCounter(NULL);
    g_Ring.driver_gen = (genCnt.QuadPart > 0) ? (uint64_t)genCnt.QuadPart : 1ULL;
    g_PublishedSeq = 0U;
    g_HasPublished = FALSE;
    g_DeviceListHead = NULL;
    g_ActiveOwner = NULL;
    g_NextDeviceEpoch = 1ULL;
    g_LastOwnerEpoch = 0ULL;
    g_IdleConfirmUntilMs = 0ULL;
    g_LastHeartbeatMs = 0ULL;
    g_ConsecutiveFailCount = 0U;
    g_NextRetryAllowedMs = 0ULL;
    g_RetryTimerActive = FALSE;
    g_RetryTimerPeriodic = FALSE;
    g_RetryTimerTargetMs = 0ULL;
    KeInitializeSpinLock(&g_RingLock);
    KeInitializeEvent(&g_RegPublishMutex, SynchronizationEvent, TRUE);
    KeInitializeTimer(&g_RetryTimer);
    KeInitializeDpc(&g_RetryDpc, RetryTimerDpc, NULL);

    for (ULONG i = 0; i <= IRP_MJ_MAXIMUM_FUNCTION; ++i) {
        DriverObject->MajorFunction[i] = DispatchPassThrough;
    }
    DriverObject->MajorFunction[IRP_MJ_READ]  = DispatchRead;
    DriverObject->MajorFunction[IRP_MJ_PNP]   = DispatchPnp;
    DriverObject->MajorFunction[IRP_MJ_POWER] = DispatchPower;
    DriverObject->DriverExtension->AddDevice  = AddDevice;
    DriverObject->DriverUnload                = DriverUnload;
    return STATUS_SUCCESS;
}
