using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// Zero-polling, device-scoped bridge for Xiaomi Focus Pen (M80p) side buttons.
// Reads button transitions published directly by M80pKeys.sys (attached exclusively to
// HID\...VID&010022_PID&4D80&Col02) via volatile registry key:
//   HKLM\SYSTEM\CurrentControlSet\Services\M80pKeys\State (value: EventsV3, REG_BINARY)
// and drives NovatekTouch feature 0x0C (Barrel Switch / native HID Eraser) + Windows Ink shortcuts.
//
// No WH_KEYBOARD_LL global hook is installed: external keyboards (including F13/F14) are never
// intercepted, and M80pKeys.sys suppresses pen button usages at the Col02 HID level so zero
// keystrokes or typematic repeats leak to OneNote or other foreground apps.
//
// Button assignments are live-configurable via HKCU\Software\Sheng\SurfaceMode:
//   PenMiddleButton (state=1, default 1 = Barrel)
//   PenLowerButton  (state=2, default 3 = Shortcut)
// Action values: 0 = Disabled, 1 = Barrel (Right-click/Lasso), 2 = Eraser, 3 = Shortcut (Win+F20/F19/F18).
class M80pPenButtons {
    const string RegPath        = @"Software\Sheng\SurfaceMode";
    const string RegMiddle      = "PenMiddleButton";
    const string RegLower       = "PenLowerButton";
    const string StateSubKey    = @"SYSTEM\CurrentControlSet\Services\M80pKeys\State";
    const string ServiceSubKey  = @"SYSTEM\CurrentControlSet\Services\M80pKeys";
    const string ServicesRoot   = @"SYSTEM\CurrentControlSet\Services";
    const uint   RING_MAGIC     = 0x4250384DU; // 'M8PB'
    const uint   RING_VERSION   = 3U;
    const int    RING_SLOTS     = 8;
    const int    RING_BYTES     = 32 + (RING_SLOTS * 16); // 160 bytes
    const ushort FLAG_CANCELED     = 0x0001;
    const ushort FLAG_OWNER_SWITCH = 0x0002;
    const long   PUB_JITTER_MS  = 50; // Exceeds kernel 4-attempt 15ms retry burst + scheduling margin

    const int ActionDisabled = 0;
    const int ActionBarrel   = 1;
    const int ActionEraser   = 2;
    const int ActionShortcut = 3;

    const uint KEY_QUERY_VALUE          = 0x0001;
    const uint KEY_NOTIFY               = 0x0010;
    const uint REG_NOTIFY_CHANGE_NAME   = 0x00000001;
    const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;

    const uint DIGCF_PRESENT = 0x00000002;
    const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    const uint CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE = 0;
    const uint CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL = 0;
    const uint CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL = 1;

    static readonly IntPtr HKEY_LOCAL_MACHINE = new IntPtr(unchecked((int)0x80000002));
    static readonly Guid GUID_DEVINTERFACE_HID = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030");
    static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 416)]
    struct CM_NOTIFY_FILTER {
        [FieldOffset(0)] public uint cbSize;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public uint FilterType;
        [FieldOffset(12)] public uint Reserved;
        [FieldOffset(16)] public Guid ClassGuid;
    }

    delegate uint CmNotifyCallback(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr phkResult);
    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(IntPtr hKey);
    [DllImport("advapi32.dll")]
    static extern int RegNotifyChangeKeyValue(IntPtr hKey, [MarshalAs(UnmanagedType.Bool)] bool watchSubtree, uint notifyFilter, IntPtr hEvent, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr sec, uint open, uint flags, IntPtr tmpl);
    [DllImport("hid.dll", SetLastError = true)]
    static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int size);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Register_Notification(ref CM_NOTIFY_FILTER filter, IntPtr context, CmNotifyCallback callback, out IntPtr notifyContext);
    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Unregister_Notification(IntPtr notifyContext);

    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly AutoResetEvent regEvent = new AutoResetEvent(false);
    readonly AutoResetEvent hidEvent = new AutoResetEvent(false);
    readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
    readonly CmNotifyCallback notifyDelegate;
    readonly PowerModeChangedEventHandler powerHandler;
    readonly EventHandler exitHandler;
    readonly SessionEndedEventHandler sessionHandler;

    SafeFileHandle sink;
    string sinkPath;
    IntPtr notifyHid;
    volatile bool stopping;
    volatile bool resumeRequested;
    int sinkRefreshPending = 1;
    int penRemovalPending;
    bool removalCheckActive;
    int removalRetryCount;
    const int MAX_SINK_RETRIES = 6;
    long nextSinkRetryAt = -1;
    int sinkRetryDelayMs = 500;
    int sinkRetryCount;
    bool sinkRetryExhausted;
    bool sinkConfirmedAbsent;

    int cfgMiddle = ActionBarrel;
    int cfgLower  = ActionShortcut;
    bool middleDown, lowerDown;
    int middleActiveAction = ActionDisabled;
    int lowerActiveAction  = ActionDisabled;
    byte currentPenMod;
    bool shortcutDown, longSent;
    long pressedAt, nextRefresh, clickDeadline = -1, clickEventTimeMs;
    bool seededSeq;
    bool suppressModSend;
    ulong lastDriverGen;
    uint lastSeenSeq;

    M80pPenButtons() {
        notifyDelegate = OnDeviceNotify;
        powerHandler = OnPowerModeChanged;
        exitHandler = (s, e) => RequestStop();
        sessionHandler = (s, e) => RequestStop();
        ReloadConfig();
    }

    void RequestStop() {
        stopping = true;
        stopEvent.Set();
    }

    enum PenPresence { Present, Absent, Unknown }

    static List<string> EnumerateHidPaths(out bool enumOk) {
        var result = new List<string>();
        enumOk = false;
        Guid hidGuid = GUID_DEVINTERFACE_HID;
        IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == INVALID_HANDLE_VALUE) return result;
        try {
            bool anyDetailFail = false;
            var ifData = new SP_DEVICE_INTERFACE_DATA();
            ifData.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA));
            for (uint i = 0; ; ++i) {
                if (!SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, i, ref ifData)) {
                    int err = Marshal.GetLastWin32Error();
                    if (err == 259 && !anyDetailFail) enumOk = true; // ERROR_NO_MORE_ITEMS
                    break;
                }
                uint requiredSize = 0;
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, IntPtr.Zero, 0, out requiredSize, IntPtr.Zero);
                if (requiredSize <= 4) { anyDetailFail = true; continue; }
                IntPtr detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    uint ignored;
                    if (SetupDiGetDeviceInterfaceDetail(devInfo, ref ifData, detailBuf, requiredSize, out ignored, IntPtr.Zero)) {
                        string path = Marshal.PtrToStringUni(new IntPtr(detailBuf.ToInt64() + 4));
                        if (!string.IsNullOrEmpty(path)) result.Add(path);
                    } else {
                        anyDetailFail = true;
                    }
                } finally {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        } finally {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
        return result;
    }

    static List<string> EnumerateHidPaths() {
        bool ignored;
        return EnumerateHidPaths(out ignored);
    }

    static string FindPath(List<string> paths, string tokenA, string tokenB) {
        for (int i = 0; i < paths.Count; ++i) {
            string p = paths[i];
            if (p.IndexOf(tokenA, StringComparison.OrdinalIgnoreCase) >= 0 &&
                p.IndexOf(tokenB, StringComparison.OrdinalIgnoreCase) >= 0) {
                return p;
            }
        }
        return null;
    }

    static string ReadCmSymbolicLink(IntPtr eventData, uint eventDataSize) {
        if (eventData == IntPtr.Zero || eventDataSize <= 24) return null;
        try {
            int maxChars = (int)((eventDataSize - 24) / 2);
            if (maxChars <= 0) return null;
            string raw = Marshal.PtrToStringUni(new IntPtr(eventData.ToInt64() + 24), maxChars);
            if (raw == null) return null;
            int nul = raw.IndexOf('\0');
            return nul >= 0 ? raw.Substring(0, nul) : raw;
        } catch {
            return null;
        }
    }

    uint OnDeviceNotify(IntPtr hNotify, IntPtr context, uint action, IntPtr eventData, uint eventDataSize) {
        if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEARRIVAL ||
            action == CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL) {
            string sym = ReadCmSymbolicLink(eventData, eventDataSize);
            bool notifyMain = false;
            if (sym == null || sym.IndexOf("nvtk3653", StringComparison.OrdinalIgnoreCase) >= 0) {
                Interlocked.Exchange(ref sinkRefreshPending, 1);
                notifyMain = true;
            }
            if (action == CM_NOTIFY_ACTION_DEVICEINTERFACEREMOVAL &&
                (sym == null ||
                 (sym.IndexOf("vid&010022_pid&4d80", StringComparison.OrdinalIgnoreCase) >= 0 &&
                  sym.IndexOf("col02", StringComparison.OrdinalIgnoreCase) >= 0))) {
                Interlocked.Exchange(ref penRemovalPending, 1);
                notifyMain = true;
            }
            if (notifyMain) {
                hidEvent.Set();
            }
        }
        return 0;
    }

    void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e) {
        if (e.Mode == PowerModes.Resume) {
            AdvanceEventCutoffMonotonic(NowQpcMs());
            resumeRequested = true;
            Interlocked.Exchange(ref sinkRefreshPending, 1);
            hidEvent.Set();
        }
    }

    IntPtr RegisterHidNotification() {
        var filter = new CM_NOTIFY_FILTER {
            cbSize = 416,
            Flags = 0,
            FilterType = CM_NOTIFY_FILTER_TYPE_DEVICEINTERFACE,
            Reserved = 0,
            ClassGuid = GUID_DEVINTERFACE_HID
        };
        IntPtr h;
        uint cr = CM_Register_Notification(ref filter, IntPtr.Zero, notifyDelegate, out h);
        return cr == 0 ? h : IntPtr.Zero;
    }

    void CloseSink() {
        if (sink != null) {
            if (!sink.IsInvalid && !sink.IsClosed) {
                try { HidD_SetFeature(sink, new byte[] { 0x0C, 0, 0 }, 3); } catch { }
            }
            sink.Dispose();
            sink = null;
            sinkPath = null;
        }
    }

    void AdvanceEventCutoffMonotonic(long ts) {
        for (;;) {
            long cur = Interlocked.Read(ref eventCutoffQpcMs);
            if (ts <= cur) return;
            if (Interlocked.CompareExchange(ref eventCutoffQpcMs, ts, cur) == cur) return;
        }
    }

    void MarkCurrentSeqDiscarded() {
        // Advance monotonic cutoff strictly past the current millisecond (+1 ms) on confirmed
        // Col02 absence so ANY press recorded prior to or within the same millisecond as confirmed
        // absence (including unread snapshots deferred by an earlier Unknown) can never replay.
        AdvanceEventCutoffMonotonic(NowQpcMs() + 1L);
        if (seededSeq) {
            hasDiscardedSeq = true;
            discardedGen = lastDriverGen;
            discardedSeq = lastSeenSeq;
        }
        lastAcceptedDriverState = 0U;
    }

    void ResetButtonState() {
        if (currentPenMod != 0) {
            currentPenMod = 0;
            SendPenMod(0);
        }
        middleDown = lowerDown = shortcutDown = false;
        middleActiveAction = lowerActiveAction = ActionDisabled;
        clickDeadline = -1;
        ClearPresenceRetry();
    }

    const int MAX_PRESENCE_RETRIES = 30; // Bounded 3s retry window before returning to 0 Hz event-driven idle
    int presenceRetryCount;

    void SchedulePresenceRetry() {
        if (presenceRetryCount < MAX_PRESENCE_RETRIES) {
            presenceRetryCount++;
            pendingPresenceRetry = true;
        } else {
            pendingPresenceRetry = false;
        }
    }

    void ClearPresenceRetry() {
        pendingPresenceRetry = false;
        presenceRetryCount = 0;
    }

    // Drop hardware modifier output without discarding logical held-button state so a transient
    // PenPresence.Unknown or snapshot-read race can recover automatically on the next poll.
    void SuspendModifierOutput() {
        if (currentPenMod != 0) {
            currentPenMod = 0;
            SendPenMod(0);
        }
    }

    void ClearModifierOnly() {
        SuspendModifierOutput();
        if (middleDown && (middleActiveAction == ActionBarrel || middleActiveAction == ActionEraser)) {
            middleDown = false;
            middleActiveAction = ActionDisabled;
        }
        if (lowerDown && (lowerActiveAction == ActionBarrel || lowerActiveAction == ActionEraser)) {
            lowerDown = false;
            lowerActiveAction = ActionDisabled;
        }
    }

    void ResetSinkRetryBudget() {
        nextSinkRetryAt = -1;
        sinkRetryDelayMs = 500;
        sinkRetryCount = 0;
        sinkRetryExhausted = false;
        sinkConfirmedAbsent = false;
    }

    void RefreshSink(bool forceReopen, bool restoreMod = true) {
        if (forceReopen) {
            // Reopen the touchscreen HID sink without wiping logical button/shortcut state
            // (so already-dispatched long-press shortcuts are never duplicated on resume).
            CloseSink();
        }
        bool enumOk;
        string hid = FindPath(EnumerateHidPaths(out enumOk), "nvtk3653", "col06");
        if (hid == null) {
            CloseSink();
            if (enumOk && notifyHid != IntPtr.Zero) {
                // Confirmed touchscreen absence with live HID arrival notification: stay 0 Hz idle until arrival.
                sinkConfirmedAbsent = true;
                nextSinkRetryAt = -1;
            } else {
                ScheduleSinkRetry();
            }
            return;
        }
        if (sink != null && !sink.IsInvalid && !sink.IsClosed &&
            string.Equals(sinkPath, hid, StringComparison.OrdinalIgnoreCase)) {
            return;
        }
        CloseSink();
        var opened = CreateFile(hid, 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (opened.IsInvalid) {
            opened.Dispose();
            ScheduleSinkRetry();
            return;
        }
        if (!HidD_SetFeature(opened, new byte[] { 0x0C, 0, 0 }, 3)) {
            opened.Dispose();
            ScheduleSinkRetry();
            return;
        }
        sink = opened;
        sinkPath = hid;
        // Consume the deadline, but a neutral probe cannot confirm a pending modifier.
        nextSinkRetryAt = -1;
        if (!restoreMod) return; // Lazy open: SendPenMod owns the pending write.
        if (currentPenMod == 0) {
            if (DesiredPenMod() == 0) ResetSinkRetryBudget();
        } else {
            PenPresence pres = CheckPenCol02Presence();
            long now = NowQpcMs();
            if (resumeRequested || pres == PenPresence.Absent) {
                if (pres == PenPresence.Absent) MarkCurrentSeqDiscarded();
                ResetButtonState();
            } else if (pres == PenPresence.Present && IsModifierLive(now) && IsDriverSnapshotCurrent()) {
                SendPenMod(currentPenMod);
            } else if (!IsModifierLive(now)) {
                ClearModifierOnly();
            } else {
                // Transient Unknown or snapshot change: drop hardware modifier immediately without
                // destroying logical held-button state, and retry presence/poll cleanly.
                SuspendModifierOutput();
                SchedulePresenceRetry();
            }
        }
    }

    static long NowQpcMs() {
        long f = Stopwatch.Frequency;
        if (f <= 0) return Environment.TickCount;
        long c = Stopwatch.GetTimestamp();
        return (c / f) * 1000L + ((c % f) * 1000L) / f;
    }

    void ScheduleSinkRetry() {
        if (notifyHid != IntPtr.Zero && sinkRetryCount >= MAX_SINK_RETRIES) {
            // Bounded retry budget exhausted while live HID arrival notifications are registered:
            // return to true 0 Hz event-driven idle until the next HID arrival or power resume.
            sinkRetryExhausted = true;
            nextSinkRetryAt = -1;
            return;
        }
        sinkRetryExhausted = false;
        sinkRetryCount++;
        nextSinkRetryAt = NowQpcMs() + sinkRetryDelayMs;
        sinkRetryDelayMs = Math.Min(sinkRetryDelayMs * 2, 5000);
    }

    static int ReadRegAction(RegistryKey k, string name, int fallback) {
        try {
            object v = k.GetValue(name);
            if (v is int && (int)v >= ActionDisabled && (int)v <= ActionShortcut) return (int)v;
        } catch { }
        return fallback;
    }

    void ReloadConfig() {
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(RegPath)) {
                if (k != null) {
                    cfgMiddle = ReadRegAction(k, RegMiddle, ActionBarrel);
                    cfgLower  = ReadRegAction(k, RegLower, ActionShortcut);
                    return;
                }
            }
        } catch { }
        cfgMiddle = ActionBarrel;
        cfgLower  = ActionShortcut;
    }

    void SendPenMod(byte mode) {
        long now = NowQpcMs();
        nextRefresh = now + 150;
        if (sink == null || sink.IsInvalid || sink.IsClosed) {
            if (mode != 0 && !sinkConfirmedAbsent && !sinkRetryExhausted &&
                (nextSinkRetryAt < 0 || now >= nextSinkRetryAt)) {
                RefreshSink(false, restoreMod: false);
                PenPresence postSinkPres = CheckPenCol02Presence();
                if (resumeRequested || postSinkPres == PenPresence.Absent) {
                    if (postSinkPres == PenPresence.Absent) MarkCurrentSeqDiscarded();
                    ResetButtonState();
                    return;
                }
                if (postSinkPres != PenPresence.Present || !IsDriverSnapshotCurrent()) {
                    if (!IsModifierLive(NowQpcMs())) ClearModifierOnly();
                    else { SuspendModifierOutput(); SchedulePresenceRetry(); }
                    return;
                }
            }
            if (sink == null || sink.IsInvalid || sink.IsClosed) return;
        }
        if (mode != 0) {
            if (resumeRequested) {
                ResetButtonState();
                return;
            }
            if (!IsDriverSnapshotCurrent()) {
                if (!IsModifierLive(NowQpcMs())) ClearModifierOnly();
                else { SuspendModifierOutput(); SchedulePresenceRetry(); }
                return;
            }
        }
        var feature = new byte[] { 0x0C, mode, 0 };
        if (!HidD_SetFeature(sink, feature, 3)) {
            CloseSink();
            ScheduleSinkRetry();
            if (mode != 0) {
                Console.Error.WriteLine("Pen modifier feature unavailable: " + Marshal.GetLastWin32Error());
            }
        } else if (mode != 0 || DesiredPenMod() == 0) {
            // A temporary neutral write during a suspended hold is not recovery.
            ResetSinkRetryBudget();
        }
    }

    byte DesiredPenMod() {
        if ((middleDown && middleActiveAction == ActionEraser) || (lowerDown && lowerActiveAction == ActionEraser))
            return 2;
        if ((middleDown && middleActiveAction == ActionBarrel) || (lowerDown && lowerActiveAction == ActionBarrel))
            return 1;
        return 0;
    }

    void UpdatePenMod() {
        byte desired = DesiredPenMod();
        if (suppressModSend && desired != 0) {
            return;
        }
        if (desired != 0 && (!IsModifierLive(NowQpcMs()) || !IsDriverSnapshotCurrent())) {
            desired = 0;
        }
        if (desired != currentPenMod) {
            currentPenMod = desired;
            SendPenMod(desired);
        }
    }

    void Shortcut(byte vk, long gestureTimeMs) {
        if (resumeRequested || gestureTimeMs < Interlocked.Read(ref eventCutoffQpcMs)) return;
        bool ownWin = (GetAsyncKeyState(0x5B) & 0x8000) == 0 && (GetAsyncKeyState(0x5C) & 0x8000) == 0;
        if (resumeRequested || gestureTimeMs < Interlocked.Read(ref eventCutoffQpcMs)) return;
        if (ownWin) keybd_event(0x5B, 0, 1, UIntPtr.Zero);
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, 2, UIntPtr.Zero);
        if (ownWin) keybd_event(0x5B, 0, 3, UIntPtr.Zero);
    }

    bool ModifierRefreshDue(long now) {
        // A closed sink is driven by retry deadlines or notifications, never by the 150 ms timer.
        return sink != null && currentPenMod != 0 && now >= nextRefresh;
    }

    void TickAt(long now, long confirmedPubMs, bool refreshPenMod, long graceMs) {
        if (resumeRequested) {
            ResetButtonState();
            return;
        }
        long cutoff = Interlocked.Read(ref eventCutoffQpcMs);
        if (refreshPenMod && ModifierRefreshDue(now)) {
            SendPenMod(currentPenMod);
        }
        if (shortcutDown && !longSent && now - pressedAt >= 700 + graceMs && confirmedPubMs >= pressedAt + 700) {
            if (resumeRequested || pressedAt < cutoff) {
                ResetButtonState();
                return;
            }
            longSent = true;
            clickDeadline = -1;
            Shortcut(0x81, pressedAt); // Win+F18 (long press)
        }
        if (!shortcutDown && clickDeadline >= 0 && now >= clickDeadline + graceMs && confirmedPubMs >= clickDeadline) {
            if (resumeRequested || clickEventTimeMs < cutoff) {
                ResetButtonState();
                return;
            }
            clickDeadline = -1;
            Shortcut(0x83, clickEventTimeMs); // Win+F20 (single click)
        }
    }

    void HandleShortcut(bool down, long eventTimeMs) {
        if (resumeRequested || eventTimeMs < Interlocked.Read(ref eventCutoffQpcMs)) {
            ResetButtonState();
            return;
        }
        if (shortcutDown == down) return;
        // eventTimeMs is a kernel-stamped transition timestamp from EventsV3 itself, so it proves liveness up to eventTimeMs.
        TickAt(eventTimeMs, eventTimeMs, refreshPenMod: false, graceMs: 0);
        if (resumeRequested || eventTimeMs < Interlocked.Read(ref eventCutoffQpcMs)) {
            ResetButtonState();
            return;
        }
        shortcutDown = down;
        if (down) {
            pressedAt = eventTimeMs;
            longSent = false;
        } else if (!longSent) {
            if (clickDeadline >= 0) {
                clickDeadline = -1;
                Shortcut(0x82, eventTimeMs); // Win+F19 (double click)
            } else {
                int dcMs = Math.Max(150, Math.Min(SystemInformation.DoubleClickTime, 5000));
                clickEventTimeMs = eventTimeMs;
                clickDeadline = eventTimeMs + dcMs;
            }
        }
    }

    void SetMiddle(bool down, long eventTimeMs) {
        if (middleDown == down) return;
        middleDown = down;
        if (down) {
            middleActiveAction = cfgMiddle;
            if (middleActiveAction == ActionShortcut) HandleShortcut(true, eventTimeMs);
            else UpdatePenMod();
        } else {
            int act = middleActiveAction;
            middleActiveAction = ActionDisabled;
            if (act == ActionShortcut) HandleShortcut(false, eventTimeMs);
            else UpdatePenMod();
        }
    }

    void SetLower(bool down, long eventTimeMs) {
        if (lowerDown == down) return;
        lowerDown = down;
        if (down) {
            lowerActiveAction = cfgLower;
            if (lowerActiveAction == ActionShortcut) HandleShortcut(true, eventTimeMs);
            else UpdatePenMod();
        } else {
            int act = lowerActiveAction;
            lowerActiveAction = ActionDisabled;
            if (act == ActionShortcut) HandleShortcut(false, eventTimeMs);
            else UpdatePenMod();
        }
    }

    void ApplyDriverState(uint state, long eventTimeMs) {
        if (state != 0 && !middleDown && !lowerDown) ReloadConfig();
        if (resumeRequested || eventTimeMs < Interlocked.Read(ref eventCutoffQpcMs)) {
            ResetButtonState();
            return;
        }
        if (state == 1) {
            SetLower(false, eventTimeMs);
            SetMiddle(true, eventTimeMs);
        } else if (state == 2) {
            SetMiddle(false, eventTimeMs);
            SetLower(true, eventTimeMs);
        } else {
            SetMiddle(false, eventTimeMs);
            SetLower(false, eventTimeMs);
        }
    }

    const long MOD_LIVENESS_MAX_AGE_MS = 2500; // Must see a kernel 1 Hz heartbeat within 2.5s to keep refreshing modifiers
    const long SHORTCUT_CONFIRM_MAX_AGE_MS = 7500; // Strictly exceeds kernel 6.5s confirmation window

    bool IsModifierLive(long now) {
        return !resumeRequested &&
               lastAcceptedDriverState != 0 &&
               lastPubTimeMs > 0 &&
               now - lastPubTimeMs <= MOD_LIVENESS_MAX_AGE_MS;
    }

    void ExpireStaleGestures(long now) {
        bool hasActiveModButton =
            (middleDown && (middleActiveAction == ActionBarrel || middleActiveAction == ActionEraser)) ||
            (lowerDown && (lowerActiveAction == ActionBarrel || lowerActiveAction == ActionEraser));
        if ((currentPenMod != 0 || hasActiveModButton) && !IsModifierLive(now)) {
            if (resumeRequested) ResetButtonState();
            else ClearModifierOnly();
        }
        if (!shortcutDown && clickDeadline >= 0 && now >= clickDeadline + SHORTCUT_CONFIRM_MAX_AGE_MS) {
            clickDeadline = -1;
        }
        if (shortcutDown && !longSent &&
            (lastPubTimeMs <= 0 || now - lastPubTimeMs > SHORTCUT_CONFIRM_MAX_AGE_MS || now - pressedAt > SHORTCUT_CONFIRM_MAX_AGE_MS)) {
            ResetButtonState();
        }
    }

    void Tick() {
        if (resumeRequested) {
            ResetButtonState();
            return;
        }
        long now = NowQpcMs();
        // Always enforce modifier and unconfirmed-shortcut expiration BEFORE any early return
        // (including PenPresence.Unknown or failed registry reads).
        ExpireStaleGestures(now);

        bool deadlineDue = (shortcutDown && !longSent && now - pressedAt >= 700 + PUB_JITTER_MS) ||
                           (!shortcutDown && clickDeadline >= 0 && now >= clickDeadline + PUB_JITTER_MS);
        if (deadlineDue || ModifierRefreshDue(now)) {
            if (seededSeq) {
                // Re-poll EventsV3 right before committing a shortcut OR renewing a held modifier;
                // if registry read fails, fail closed (re-check expiration before returning).
                if (!PollDriverEvents()) {
                    ExpireStaleGestures(NowQpcMs());
                    return;
                }
            }
            now = NowQpcMs();
            ExpireStaleGestures(now);
            PenPresence pres = CheckPenCol02Presence();
            if (pres == PenPresence.Absent) {
                MarkCurrentSeqDiscarded();
                ResetButtonState();
                return;
            }
            if (pres == PenPresence.Unknown) {
                SuspendModifierOutput();
                SchedulePresenceRetry();
                return;
            }
            now = NowQpcMs();
        }
        ExpireStaleGestures(now);
        if (currentPenMod == 0 && !shortcutDown && clickDeadline < 0) return;
        if (resumeRequested) {
            ResetButtonState();
            return;
        }
        TickAt(now, lastPubTimeMs, refreshPenMod: true, graceMs: PUB_JITTER_MS);
    }

    void RetrySinkIfDue() {
        if (nextSinkRetryAt >= 0 && NowQpcMs() >= nextSinkRetryAt) {
            RefreshSink(false);
        }
    }

    static PenPresence CheckPenCol02Presence() {
        bool enumOk;
        var paths = EnumerateHidPaths(out enumOk);
        if (FindPath(paths, "vid&010022_pid&4d80", "col02") != null) return PenPresence.Present;
        return enumOk ? PenPresence.Absent : PenPresence.Unknown;
    }

    static bool TryReadEventsV3(out ulong driverGen, out long pubTimeMs, out uint latestSeq, out uint current, uint[] histSeq, ushort[] histState, ushort[] histFlags, ulong[] histTimeMs) {
        driverGen = 0;
        pubTimeMs = 0;
        latestSeq = 0;
        current = 0;
        try {
            object raw = Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + StateSubKey, "EventsV3", null);
            byte[] buf = raw as byte[];
            if (buf == null || buf.Length != RING_BYTES) return false;
            uint magic = BitConverter.ToUInt32(buf, 0);
            uint ver   = BitConverter.ToUInt32(buf, 4);
            if (magic != RING_MAGIC || ver != RING_VERSION) return false;
            driverGen = BitConverter.ToUInt64(buf, 8);
            pubTimeMs = (long)BitConverter.ToUInt64(buf, 16);
            latestSeq = BitConverter.ToUInt32(buf, 24);
            current   = BitConverter.ToUInt32(buf, 28);
            for (int i = 0; i < RING_SLOTS; ++i) {
                int off = 32 + i * 16;
                histSeq[i]    = BitConverter.ToUInt32(buf, off);
                histState[i]  = BitConverter.ToUInt16(buf, off + 4);
                histFlags[i]  = BitConverter.ToUInt16(buf, off + 6);
                histTimeMs[i] = BitConverter.ToUInt64(buf, off + 8);
            }
            return true;
        } catch {
            return false;
        }
    }

    long eventCutoffQpcMs = NowQpcMs();
    long lastPubTimeMs;
    uint lastAcceptedDriverState;
    bool pendingPresenceRetry;
    bool hasDiscardedSeq;
    ulong discardedGen;
    uint discardedSeq;
    readonly uint[]   histSeqBuf    = new uint[RING_SLOTS];
    readonly ushort[] histStateBuf  = new ushort[RING_SLOTS];
    readonly ushort[] histFlagsBuf  = new ushort[RING_SLOTS];
    readonly ulong[]  histTimeMsBuf = new ulong[RING_SLOTS];
    readonly uint[]   scratchSeqBuf    = new uint[RING_SLOTS];
    readonly ushort[] scratchStateBuf  = new ushort[RING_SLOTS];
    readonly ushort[] scratchFlagsBuf  = new ushort[RING_SLOTS];
    readonly ulong[]  scratchTimeMsBuf = new ulong[RING_SLOTS];

    // Non-blocking revalidation against the live EventsV3 snapshot so a release published while
    // HID enumeration or sink reopening blocked can never be overwritten by a stale modifier.
    // Re-samples QPC timestamp and resumeRequested AFTER Registry.GetValue returns.
    bool IsDriverSnapshotCurrent() {
        if (resumeRequested || !seededSeq || lastAcceptedDriverState == 0) return false;
        ulong g;
        long pubMs;
        uint seq, cur;
        if (!TryReadEventsV3(out g, out pubMs, out seq, out cur, scratchSeqBuf, scratchStateBuf, scratchFlagsBuf, scratchTimeMsBuf)) {
            return false;
        }
        long nowAfter = NowQpcMs();
        if (resumeRequested || g != lastDriverGen || seq != lastSeenSeq || cur == 0 || cur != lastAcceptedDriverState) {
            return false;
        }
        if (pubMs <= 0 || nowAfter - pubMs > MOD_LIVENESS_MAX_AGE_MS) {
            return false;
        }
        lastPubTimeMs = pubMs;
        return true;
    }

    void ApplyRingTransition(uint state, ushort flags, long ts) {
        if (resumeRequested || ts < Interlocked.Read(ref eventCutoffQpcMs)) {
            ResetButtonState();
            return;
        }
        if ((flags & (FLAG_CANCELED | FLAG_OWNER_SWITCH)) != 0) {
            // Forced removal/error reset or multi-pen owner handoff: cancel prior gesture without
            // synthesizing a click or merging two pens' holds/clicks into a phantom gesture.
            ResetButtonState();
            if (state != 0) {
                ApplyDriverState(state, ts);
            }
            return;
        }
        ApplyDriverState(state, ts);
    }

    bool PollDriverEvents() {
        if (resumeRequested) {
            lastAcceptedDriverState = 0U;
            ResetButtonState();
            return false;
        }
        ulong driverGen;
        long pubTimeMs;
        uint latestSeq, current;
        if (!TryReadEventsV3(out driverGen, out pubTimeMs, out latestSeq, out current, histSeqBuf, histStateBuf, histFlagsBuf, histTimeMsBuf)) {
            SuspendModifierOutput();
            ExpireStaleGestures(NowQpcMs());
            ClearPresenceRetry();
            return false;
        }
        long now = NowQpcMs();
        // Expire any stale gestures BEFORE replaying buffered transitions.
        ExpireStaleGestures(now);

        // Unified startup / reload / steady-state path:
        // When !seededSeq (including initial startup AND late driver arrival), we filter all pre-cutoff
        // transitions (ts < eventCutoffQpcMs) while still replaying any valid post-cutoff click/gesture
        // that completed during initial sink enumeration or transient Col02 Unknown retries.
        bool filterPreStartup = !seededSeq;
        bool isReload = seededSeq && (driverGen != lastDriverGen);
        uint effectiveLastSeq = (filterPreStartup || isReload) ? 0U : lastSeenSeq;

        if (latestSeq == effectiveLastSeq) {
            bool activeGesture = (current != 0 || currentPenMod != 0 || shortcutDown || clickDeadline >= 0);
            PenPresence eqPres = PenPresence.Absent;
            if (activeGesture) {
                eqPres = CheckPenCol02Presence();
                now = NowQpcMs();
                ExpireStaleGestures(now);
                // Process confirmed Absent BEFORE checking resumeRequested so absence cutoff
                // (+1 ms exclusive) and discarded-sequence marking are never bypassed by resume.
                if (eqPres == PenPresence.Absent) {
                    if (filterPreStartup || isReload) {
                        seededSeq = true;
                        lastDriverGen = driverGen;
                        lastSeenSeq = latestSeq;
                    }
                    AdvanceEventCutoffMonotonic(now + 1L);
                    hasDiscardedSeq = true;
                    discardedGen = driverGen;
                    discardedSeq = latestSeq;
                    ClearPresenceRetry();
                    lastAcceptedDriverState = 0U;
                    lastPubTimeMs = pubTimeMs;
                    ResetButtonState();
                    return !resumeRequested;
                }
                if (resumeRequested) {
                    lastAcceptedDriverState = 0U;
                    ResetButtonState();
                    return false;
                }
                if (eqPres == PenPresence.Unknown) {
                    SuspendModifierOutput();
                    SchedulePresenceRetry();
                    return false;
                }
            }
            if (filterPreStartup || isReload) {
                if (isReload) ResetButtonState();
                seededSeq = true;
                lastDriverGen = driverGen;
                lastSeenSeq = latestSeq;
            }
            ClearPresenceRetry();
            lastPubTimeMs = pubTimeMs;
            bool isDiscarded = hasDiscardedSeq && discardedGen == driverGen && discardedSeq == latestSeq;
            lastAcceptedDriverState = isDiscarded ? 0U : current;
            ExpireStaleGestures(NowQpcMs());
            // If a modifier press was previously deferred on post-replay Unknown presence OR its
            // logical modifier state was cleared during a prolonged transient Unknown while the
            // button remained physically held with fresh heartbeats, restore the modifier cleanly
            // (never re-triggering Shortcut actions and NEVER resurrecting a confirmed-Absent seq).
            if (!resumeRequested && !isDiscarded && eqPres == PenPresence.Present && current != 0) {
                long restoreNow = NowQpcMs();
                if (!middleDown && !lowerDown && IsModifierLive(restoreNow)) {
                    long holdTs = (histSeqBuf[RING_SLOTS - 1] == latestSeq && histTimeMsBuf[RING_SLOTS - 1] > 0)
                        ? (long)histTimeMsBuf[RING_SLOTS - 1]
                        : restoreNow;
                    if (holdTs >= Interlocked.Read(ref eventCutoffQpcMs)) {
                        ReloadConfig();
                        int act = (current == 1) ? cfgMiddle : (current == 2 ? cfgLower : ActionDisabled);
                        if (act == ActionBarrel || act == ActionEraser) {
                            if (current == 1) { middleDown = true; middleActiveAction = act; }
                            else if (current == 2) { lowerDown = true; lowerActiveAction = act; }
                        }
                    }
                }
                UpdatePenMod();
            }
            return true;
        }

        // Distinguish transient HID enumeration failure (Unknown -> retry without consuming seq or updating liveness)
        // from confirmed pen absence (Absent -> discard buffered transitions & reset state).
        PenPresence pres = CheckPenCol02Presence();
        // Refresh timestamp and enforce expiration AFTER potentially blocking HID enumeration.
        now = NowQpcMs();
        ExpireStaleGestures(now);
        // Process confirmed Absent BEFORE checking resumeRequested so a press recorded between
        // resume cutoff and confirmed absence can never survive for later replay.
        if (pres == PenPresence.Absent) {
            AdvanceEventCutoffMonotonic(now + 1L);
            if (filterPreStartup) {
                seededSeq = true;
                lastDriverGen = driverGen;
            } else if (isReload) {
                lastDriverGen = driverGen;
            }
            lastSeenSeq = latestSeq;
            hasDiscardedSeq = true;
            discardedGen = driverGen;
            discardedSeq = latestSeq;
            ClearPresenceRetry();
            lastPubTimeMs = pubTimeMs;
            lastAcceptedDriverState = 0U;
            ResetButtonState();
            return !resumeRequested;
        }
        if (resumeRequested) {
            lastAcceptedDriverState = 0U;
            ResetButtonState();
            return false;
        }
        if (pres == PenPresence.Unknown) {
            SuspendModifierOutput();
            SchedulePresenceRetry();
            return false;
        }
        ClearPresenceRetry();
        lastPubTimeMs = pubTimeMs;
        if (filterPreStartup) {
            seededSeq = true;
            lastDriverGen = driverGen;
            lastSeenSeq = 0;
        } else if (isReload) {
            ResetButtonState();
            lastDriverGen = driverGen;
            lastSeenSeq = 0;
        }
        if (hasDiscardedSeq && (discardedGen != driverGen || discardedSeq != latestSeq)) {
            hasDiscardedSeq = false;
        }
        lastAcceptedDriverState = current;

        // Defer sending nonzero modifier reports until AFTER historical replay finishes and final
        // presence/liveness checks pass so an already-released buffered modifier (e.g. 1 -> 0 -> 2)
        // never briefly activates on the touchscreen sink.
        bool abortedByResume = false;
        suppressModSend = true;
        try {
            // Sequence wrapped: resynchronize cleanly.
            if (latestSeq < lastSeenSeq) {
                ResetButtonState();
                lastSeenSeq = latestSeq;
                if (current != 0) {
                    long ts = (histSeqBuf[RING_SLOTS - 1] == latestSeq && histTimeMsBuf[RING_SLOTS - 1] > 0)
                        ? (long)histTimeMsBuf[RING_SLOTS - 1]
                        : now;
                    long wrapCutoff = Interlocked.Read(ref eventCutoffQpcMs);
                    if (!resumeRequested && ts >= wrapCutoff && now - ts <= SHORTCUT_CONFIRM_MAX_AGE_MS) {
                        ApplyDriverState(current, ts);
                    }
                }
            } else {
                // Detect ring overflow (missed sequence numbers): reset prior button/shortcut state so
                // presses separated by an evicted release can never combine into a false long press.
                if (latestSeq - lastSeenSeq > (uint)RING_SLOTS) {
                    ResetButtonState();
                }

                bool replayedAny = false;
                for (int i = 0; i < RING_SLOTS; ++i) {
                    if (resumeRequested) {
                        abortedByResume = true;
                        break;
                    }
                    if (histSeqBuf[i] > lastSeenSeq && histSeqBuf[i] <= latestSeq) {
                        long ts = histTimeMsBuf[i] > 0 ? (long)histTimeMsBuf[i] : now;
                        long cutoff = Interlocked.Read(ref eventCutoffQpcMs);
                        // Exclude transitions recorded before startup/resume cutoff OR already expired past max gesture lifetime.
                        if (ts < cutoff || (now - ts > SHORTCUT_CONFIRM_MAX_AGE_MS)) {
                            ResetButtonState();
                            lastSeenSeq = histSeqBuf[i];
                            continue;
                        }
                        if (histSeqBuf[i] > lastSeenSeq + 1U) {
                            ResetButtonState();
                        }
                        ApplyRingTransition(histStateBuf[i], histFlagsBuf[i], ts);
                        lastSeenSeq = histSeqBuf[i];
                        replayedAny = true;
                    }
                }
                if (resumeRequested) {
                    abortedByResume = true;
                }
                if (!abortedByResume && ((!replayedAny && !filterPreStartup) || lastSeenSeq < latestSeq)) {
                    if (latestSeq > lastSeenSeq + 1U) {
                        ResetButtonState();
                    }
                    long ts = (histSeqBuf[RING_SLOTS - 1] == latestSeq && histTimeMsBuf[RING_SLOTS - 1] > 0)
                        ? (long)histTimeMsBuf[RING_SLOTS - 1]
                        : now;
                    long cutoff = Interlocked.Read(ref eventCutoffQpcMs);
                    if (!resumeRequested && ts >= cutoff && (now - ts <= SHORTCUT_CONFIRM_MAX_AGE_MS)) {
                        ushort tailFlags = (histSeqBuf[RING_SLOTS - 1] == latestSeq) ? histFlagsBuf[RING_SLOTS - 1] : (ushort)0;
                        ApplyRingTransition(current, tailFlags, ts);
                    }
                    lastSeenSeq = latestSeq;
                }
            }
        } finally {
            suppressModSend = false;
        }
        // Re-check resume, Col02 presence, and liveness after replay BEFORE activating any final modifier.
        if (abortedByResume || resumeRequested) {
            lastAcceptedDriverState = 0U;
            ResetButtonState();
            return false;
        }
        PenPresence postPres = PenPresence.Absent;
        if (currentPenMod != 0 || middleDown || lowerDown || shortcutDown || clickDeadline >= 0) {
            postPres = CheckPenCol02Presence();
            if (postPres == PenPresence.Absent) {
                AdvanceEventCutoffMonotonic(NowQpcMs() + 1L);
                hasDiscardedSeq = true;
                discardedGen = driverGen;
                discardedSeq = latestSeq;
                lastAcceptedDriverState = 0U;
                ResetButtonState();
            } else if (postPres == PenPresence.Unknown) {
                SuspendModifierOutput();
                SchedulePresenceRetry();
            }
        }
        ExpireStaleGestures(NowQpcMs());
        if (!resumeRequested && postPres == PenPresence.Present) {
            UpdatePenMod();
        }
        return true;
    }

    int ComputeTimeoutMs() {
        long now = NowQpcMs();
        int minWait = Timeout.Infinite;
        Action<long> consider = delegate(long ms) {
            int clamped = ms <= 0 ? 250 : (ms > int.MaxValue ? int.MaxValue : (int)ms);
            if (minWait == Timeout.Infinite || clamped < minWait) minWait = clamped;
        };
        if (pendingPresenceRetry || removalCheckActive) {
            consider(100);
        }
        if (sink != null && currentPenMod != 0) {
            consider(nextRefresh - now);
        }
        if (shortcutDown && !longSent) {
            consider((700 + PUB_JITTER_MS) - (now - pressedAt));
        }
        if (!shortcutDown && clickDeadline >= 0) {
            consider((clickDeadline + PUB_JITTER_MS) - now);
        }
        if (nextSinkRetryAt >= 0) {
            consider(nextSinkRetryAt - now);
        }
        return minWait;
    }

    void RunEventLoop() {
        SystemEvents.PowerModeChanged += powerHandler;
        SystemEvents.SessionEnded += sessionHandler;
        AppDomain.CurrentDomain.ProcessExit += exitHandler;
        notifyHid = RegisterHidNotification();

        IntPtr hKey = IntPtr.Zero;
        int watchLevel = 0; // 0 = StateSubKey, 1 = ServiceSubKey, 2 = ServicesRoot
        bool regArmed = false;
        WaitHandle[] waitHandles = { stopEvent, regEvent, hidEvent };

        try {
            Interlocked.Exchange(ref sinkRefreshPending, 0);
            ResetSinkRetryBudget();
            RefreshSink(false);
            PollDriverEvents();

            while (!stopping) {
                if (resumeRequested) {
                    resumeRequested = false;
                    Interlocked.Exchange(ref sinkRefreshPending, 0);
                    // eventCutoffQpcMs was already established at the exact PowerModes.Resume callback;
                    // do NOT overwrite it again here so valid post-wake clicks are preserved.
                    lastAcceptedDriverState = 0U;
                    ResetButtonState();
                    ResetSinkRetryBudget();
                    RefreshSink(true);
                } else if (Interlocked.Exchange(ref sinkRefreshPending, 0) != 0) {
                    ResetSinkRetryBudget();
                    RefreshSink(false);
                }

                if (hKey == IntPtr.Zero) {
                    regArmed = false;
                    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, StateSubKey, 0, KEY_QUERY_VALUE | KEY_NOTIFY, out hKey) == 0) {
                        watchLevel = 0;
                    } else if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, ServiceSubKey, 0, KEY_NOTIFY, out hKey) == 0) {
                        watchLevel = 1;
                    } else if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, ServicesRoot, 0, KEY_NOTIFY, out hKey) == 0) {
                        watchLevel = 2;
                    }
                }

                if (hKey != IntPtr.Zero && !regArmed) {
                    uint filter = (watchLevel == 0) ? REG_NOTIFY_CHANGE_LAST_SET : REG_NOTIFY_CHANGE_NAME;
                    int rc = RegNotifyChangeKeyValue(hKey, false, filter, regEvent.SafeWaitHandle.DangerousGetHandle(), true);
                    if (rc == 0) {
                        regArmed = true;
                    } else {
                        RegCloseKey(hKey);
                        hKey = IntPtr.Zero;
                        regArmed = false;
                    }
                }

                if (watchLevel == 0) {
                    PollDriverEvents();
                } else {
                    // State key does not exist; clear any stale presence retry so parent watch stays 0 Hz idle.
                    ClearPresenceRetry();
                    IntPtr sub;
                    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, StateSubKey, 0, KEY_QUERY_VALUE | KEY_NOTIFY, out sub) == 0) {
                        if (hKey != IntPtr.Zero) RegCloseKey(hKey);
                        hKey = sub;
                        watchLevel = 0;
                        regArmed = false;
                        regEvent.Reset();
                        PollDriverEvents();
                        continue;
                    }
                    if (watchLevel == 2 && RegOpenKeyExW(HKEY_LOCAL_MACHINE, ServiceSubKey, 0, KEY_NOTIFY, out sub) == 0) {
                        if (hKey != IntPtr.Zero) RegCloseKey(hKey);
                        hKey = sub;
                        watchLevel = 1;
                        regArmed = false;
                        regEvent.Reset();
                        continue;
                    }
                }

                // Always verify Col02 presence on every removal notification regardless of logical
                // gesture state so unread/buffered presses cannot survive into a future reconnect.
                // Track removal retries independently from PollDriverEvents()'s presenceRetryCount
                // so idle polls never reset the retry bound.
                if (Interlocked.Exchange(ref penRemovalPending, 0) != 0) {
                    removalCheckActive = true;
                    removalRetryCount = 0;
                }
                if (removalCheckActive) {
                    PenPresence remPres = CheckPenCol02Presence();
                    if (remPres == PenPresence.Absent) {
                        removalCheckActive = false;
                        removalRetryCount = 0;
                        MarkCurrentSeqDiscarded();
                        ResetButtonState();
                    } else if (remPres == PenPresence.Present) {
                        removalCheckActive = false;
                        removalRetryCount = 0;
                    } else {
                        SuspendModifierOutput();
                        if (removalRetryCount < MAX_PRESENCE_RETRIES) {
                            removalRetryCount++;
                        } else {
                            removalCheckActive = false;
                            removalRetryCount = 0;
                        }
                    }
                }

                Tick();
                RetrySinkIfDue();

                int waitMs = ComputeTimeoutMs();
                int signaled;
                if (!regArmed) {
                    int cap = waitMs == Timeout.Infinite ? 2000 : Math.Min(waitMs, 2000);
                    signaled = WaitHandle.WaitAny(waitHandles, cap);
                } else {
                    signaled = WaitHandle.WaitAny(waitHandles, waitMs);
                }
                if (signaled == 0) break;
                if (signaled == 1) regArmed = false;
            }
        } finally {
            AppDomain.CurrentDomain.ProcessExit -= exitHandler;
            SystemEvents.SessionEnded -= sessionHandler;
            SystemEvents.PowerModeChanged -= powerHandler;
            if (notifyHid != IntPtr.Zero) { CM_Unregister_Notification(notifyHid); notifyHid = IntPtr.Zero; }
            if (hKey != IntPtr.Zero) { RegCloseKey(hKey); hKey = IntPtr.Zero; }
            ResetButtonState();
            CloseSink();
        }
    }

    int RunDiag() {
        RefreshSink(false);
        ulong dgen;
        long pubMs;
        uint seq, cur;
        bool hasState = TryReadEventsV3(out dgen, out pubMs, out seq, out cur, histSeqBuf, histStateBuf, histFlagsBuf, histTimeMsBuf);
        IntPtr nh = RegisterHidNotification();
        if (nh != IntPtr.Zero) CM_Unregister_Notification(nh);
        PenPresence penPres = CheckPenCol02Presence();
        Console.WriteLine("driverState=" + (hasState ? ("OK gen=" + dgen + " pubMs=" + pubMs + " seq=" + seq + " cur=" + cur) : "MISSING"));
        Console.WriteLine("penCol02=" + penPres);
        Console.WriteLine("sinkPath=" + (sinkPath ?? "NULL"));
        Console.WriteLine("notifyHid=" + (nh != IntPtr.Zero));
        Console.WriteLine("cfgMiddle=" + cfgMiddle + " cfgLower=" + cfgLower);
        bool ok = hasState && penPres == PenPresence.Present && sink != null && !sink.IsInvalid && nh != IntPtr.Zero;
        CloseSink();
        return ok ? 0 : 1;
    }

    // MTA ensures .NET Framework SystemEvents runs its own background message-pump thread
    // so PowerModeChanged / SessionEnded fire reliably while Main blocks on WaitHandle.WaitAny.
    [MTAThread]
    static int Main(string[] args) {
        if (args.Length == 1 && args[0] == "--diag") {
            return new M80pPenButtons().RunDiag();
        }
        if (args.Length == 0 || (args.Length == 1 && args[0] == "--watch")) {
            bool created;
            using (var mutex = new Mutex(true, @"Local\Sheng.M80p.PenButtons", out created)) {
                if (!created) return 0;
                new M80pPenButtons().RunEventLoop();
            }
            return 0;
        }
        return 2;
    }
}
