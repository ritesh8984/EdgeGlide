using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using EdgeGlide.Models;
using EdgeGlide.Native;
using EdgeGlide.Services;

namespace EdgeGlide.Core;

/// <summary>
/// Discovers Windows Precision Touchpad HID devices (UsagePage 0x0D, Usage 0x05),
/// registers for background Raw Input (RIDEV_INPUTSINK), and emits normalized TouchFrames.
/// </summary>
internal sealed class RawTouchpadListener : IDisposable
{
    private readonly NativeWindowHost _windowHost;
    private readonly AppLogger _logger;
    private readonly Dictionary<IntPtr, TouchpadParserState> _devices = new();
    private readonly object _devicesLock = new();

    private IntPtr _rawInputBuffer = IntPtr.Zero;
    private uint _rawInputBufferSize;
    private bool _registered;
    private volatile bool _disposed;

    public RawTouchpadListener(NativeWindowHost windowHost, AppLogger logger)
    {
        _windowHost = windowHost;
        _logger = logger;
        _windowHost.RegisterMessageHandler(HandleWindowMessage);
    }

    public event Action<TouchFrame>? TouchFrameReceived;
    public event Action<IReadOnlyList<TouchpadDeviceInfo>>? DevicesChanged;

    public IReadOnlyList<TouchpadDeviceInfo> GetDetectedDevices()
    {
        lock (_devicesLock)
        {
            return _devices.Values.Select(d => d.Info).ToList();
        }
    }

    public void Initialize()
    {
        RefreshDevices();
        RegisterRawInput(_windowHost.Hwnd);
    }

    public void RefreshDevices()
    {
        var discovered = new Dictionary<IntPtr, TouchpadParserState>();

        uint deviceCount = 0;
        uint listStructSize = (uint)Marshal.SizeOf<User32.RAWINPUTDEVICELIST>();
        if (User32.GetRawInputDeviceList(null, ref deviceCount, listStructSize) != 0)
        {
            _logger.Warn(nameof(RawTouchpadListener), $"GetRawInputDeviceList count query failed (Win32Error={Marshal.GetLastWin32Error()}).");
            return;
        }

        if (deviceCount > 0)
        {
            var deviceList = new User32.RAWINPUTDEVICELIST[deviceCount];
            uint fetched = User32.GetRawInputDeviceList(deviceList, ref deviceCount, listStructSize);
            if (fetched == uint.MaxValue)
            {
                _logger.Warn(nameof(RawTouchpadListener), $"GetRawInputDeviceList fetch failed (Win32Error={Marshal.GetLastWin32Error()}).");
                return;
            }

            for (int i = 0; i < fetched; i++)
            {
                if (deviceList[i].dwType != User32.RIM_TYPEHID)
                {
                    continue;
                }

                TouchpadParserState? state = TryBuildTouchpadState(deviceList[i].hDevice);
                if (state is not null)
                {
                    discovered[state.Info.DeviceHandle] = state;
                }
            }
        }

        List<TouchpadDeviceInfo> snapshot;
        bool changed;
        lock (_devicesLock)
        {
            var previousHandles = new HashSet<IntPtr>(_devices.Keys);
            changed = previousHandles.Count != discovered.Count || !previousHandles.SetEquals(discovered.Keys);

            foreach (TouchpadParserState old in _devices.Values)
            {
                old.Dispose();
            }

            _devices.Clear();
            foreach (KeyValuePair<IntPtr, TouchpadParserState> kv in discovered)
            {
                _devices[kv.Key] = kv.Value;
            }

            snapshot = _devices.Values.Select(d => d.Info).ToList();
        }

        if (changed || snapshot.Count == 0)
        {
            if (snapshot.Count == 0)
            {
                _logger.Warn(nameof(RawTouchpadListener), "No Windows Precision Touchpad (HID 0x0D/0x05) detected.");
            }
            else
            {
                foreach (TouchpadDeviceInfo info in snapshot)
                {
                    _logger.Info(nameof(RawTouchpadListener), $"Detected Precision Touchpad: {info.FormatSummary()}");
                }
            }

            DevicesChanged?.Invoke(snapshot);
        }
    }

    private void RegisterRawInput(IntPtr hwnd)
    {
        if (!TryRegisterRawInputCore(hwnd, out int win32Error))
        {
            throw new Win32Exception(win32Error, "RegisterRawInputDevices failed for Precision Touchpad.");
        }
    }

    public bool RecoverAfterResume()
    {
        if (_disposed)
        {
            return false;
        }

        lock (_devicesLock)
        {
            foreach (TouchpadParserState state in _devices.Values)
            {
                state.ResetPending();
            }
        }

        RefreshDevices();
        bool ok = TryRegisterRawInputCore(_windowHost.Hwnd, out int win32Error);
        if (!ok)
        {
            _logger.Warn(nameof(RawTouchpadListener), $"Raw Input resume recovery registration failed (Win32Error={win32Error}); will retry.");
        }

        return ok;
    }

    private bool TryRegisterRawInputCore(IntPtr hwnd, out int win32Error)
    {
        win32Error = 0;
        if (hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException("Cannot register Raw Input before NativeWindowHost creates an HWND.");
        }

        var rid = new User32.RAWINPUTDEVICE[]
        {
            new()
            {
                usUsagePage = User32.HID_USAGE_PAGE_DIGITIZER,
                usUsage = User32.HID_USAGE_DIGITIZER_TOUCH_PAD,
                dwFlags = User32.RIDEV_INPUTSINK | User32.RIDEV_DEVNOTIFY,
                hwndTarget = hwnd
            }
        };

        if (!User32.RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>()))
        {
            win32Error = Marshal.GetLastWin32Error();
            _registered = false;
            return false;
        }

        _registered = true;
        _logger.Info(nameof(RawTouchpadListener), "Registered Raw Input for HID UsagePage=0x0D, Usage=0x05 (RIDEV_INPUTSINK | RIDEV_DEVNOTIFY).");
        return true;
    }

    private TouchpadParserState? TryBuildTouchpadState(IntPtr hDevice)
    {
        var devInfo = new User32.RID_DEVICE_INFO
        {
            cbSize = (uint)Marshal.SizeOf<User32.RID_DEVICE_INFO>()
        };
        uint infoSize = devInfo.cbSize;
        if (User32.GetRawInputDeviceInfo(hDevice, User32.RIDI_DEVICEINFO, ref devInfo, ref infoSize) == uint.MaxValue)
        {
            return null;
        }

        if (devInfo.dwType != User32.RIM_TYPEHID ||
            devInfo.hid.usUsagePage != User32.HID_USAGE_PAGE_DIGITIZER ||
            devInfo.hid.usUsage != User32.HID_USAGE_DIGITIZER_TOUCH_PAD)
        {
            return null;
        }

        string deviceName = ReadDeviceName(hDevice);

        uint preparsedSize = 0;
        if (User32.GetRawInputDeviceInfo(hDevice, User32.RIDI_PREPARSEDDATA, IntPtr.Zero, ref preparsedSize) == uint.MaxValue ||
            preparsedSize == 0)
        {
            _logger.Warn(nameof(RawTouchpadListener), $"Failed to query RIDI_PREPARSEDDATA size for 0x{hDevice.ToInt64():X}.");
            return null;
        }

        IntPtr preparsedPtr = Marshal.AllocHGlobal((int)preparsedSize);
        bool ownershipTransferred = false;
        try
        {
            uint actualSize = preparsedSize;
            if (User32.GetRawInputDeviceInfo(hDevice, User32.RIDI_PREPARSEDDATA, preparsedPtr, ref actualSize) == uint.MaxValue)
            {
                _logger.Warn(nameof(RawTouchpadListener), $"Failed to fetch RIDI_PREPARSEDDATA for 0x{hDevice.ToInt64():X}.");
                return null;
            }

            if (Hid.HidP_GetCaps(preparsedPtr, out Hid.HIDP_CAPS caps) != Hid.HIDP_STATUS_SUCCESS)
            {
                _logger.Warn(nameof(RawTouchpadListener), $"HidP_GetCaps failed for 0x{hDevice.ToInt64():X}.");
                return null;
            }

            var valueCaps = new Hid.HIDP_VALUE_CAPS[caps.NumberInputValueCaps];
            ushort valueCapsLen = caps.NumberInputValueCaps;
            if (valueCapsLen > 0 &&
                Hid.HidP_GetValueCaps(Hid.HIDP_REPORT_TYPE.HidP_Input, valueCaps, ref valueCapsLen, preparsedPtr) != Hid.HIDP_STATUS_SUCCESS)
            {
                _logger.Warn(nameof(RawTouchpadListener), $"HidP_GetValueCaps failed for 0x{hDevice.ToInt64():X}.");
                return null;
            }

            var buttonCaps = new Hid.HIDP_BUTTON_CAPS[caps.NumberInputButtonCaps];
            ushort buttonCapsLen = caps.NumberInputButtonCaps;
            if (buttonCapsLen > 0 &&
                Hid.HidP_GetButtonCaps(Hid.HIDP_REPORT_TYPE.HidP_Input, buttonCaps, ref buttonCapsLen, preparsedPtr) != Hid.HIDP_STATUS_SUCCESS)
            {
                _logger.Warn(nameof(RawTouchpadListener), $"HidP_GetButtonCaps failed for 0x{hDevice.ToInt64():X}.");
                return null;
            }

            ContactCountDescriptor? contactCountDesc = FindContactCountDescriptor(valueCaps, valueCapsLen);
            List<ContactSlotDescriptor> slots = BuildContactSlots(valueCaps, valueCapsLen, buttonCaps, buttonCapsLen, contactCountDesc?.ReportId);
            if (slots.Count == 0)
            {
                _logger.Warn(nameof(RawTouchpadListener), $"Device 0x{hDevice.ToInt64():X} matched 0x0D/0x05 but exposed no valid X/Y contact slots.");
                return null;
            }

            ContactSlotDescriptor primary = slots[0];
            bool anyConfidence = slots.Any(s => s.HasConfidence);

            var info = new TouchpadDeviceInfo
            {
                DeviceHandle = hDevice,
                DeviceName = deviceName,
                VendorId = devInfo.hid.dwVendorId,
                ProductId = devInfo.hid.dwProductId,
                UsagePage = devInfo.hid.usUsagePage,
                Usage = devInfo.hid.usUsage,
                XMin = primary.XMin,
                XMax = primary.XMax,
                YMin = primary.YMin,
                YMax = primary.YMax,
                MaxContacts = slots.Count,
                SupportsConfidence = anyConfidence
            };

            var state = new TouchpadParserState(
                info,
                preparsedPtr,
                caps.NumberInputButtonCaps,
                contactCountDesc ?? new ContactCountDescriptor(primary.ReportId, 0, 8),
                slots);
            ownershipTransferred = true;
            return state;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                Marshal.FreeHGlobal(preparsedPtr);
            }
        }
    }

    private static string ReadDeviceName(IntPtr hDevice)
    {
        uint charCount = 0;
        if (User32.GetRawInputDeviceInfo(hDevice, User32.RIDI_DEVICENAME, IntPtr.Zero, ref charCount) == uint.MaxValue || charCount == 0)
        {
            return string.Empty;
        }

        var buffer = new char[charCount];
        uint actual = charCount;
        if (User32.GetRawInputDeviceInfo(hDevice, User32.RIDI_DEVICENAME, buffer, ref actual) == uint.MaxValue)
        {
            return string.Empty;
        }

        int len = Array.IndexOf(buffer, '\0');
        return len >= 0 ? new string(buffer, 0, len) : new string(buffer);
    }

    private static ContactCountDescriptor? FindContactCountDescriptor(Hid.HIDP_VALUE_CAPS[] valueCaps, ushort len)
    {
        for (int i = 0; i < len; i++)
        {
            Hid.HIDP_VALUE_CAPS cap = valueCaps[i];
            if (cap.UsagePage == User32.HID_USAGE_PAGE_DIGITIZER &&
                MatchesValueUsage(cap, User32.HID_USAGE_DIGITIZER_CONTACT_COUNT))
            {
                return new ContactCountDescriptor(cap.ReportID, cap.LinkCollection, cap.BitSize);
            }
        }

        return null;
    }

    private static List<ContactSlotDescriptor> BuildContactSlots(
        Hid.HIDP_VALUE_CAPS[] valueCaps,
        ushort valueLen,
        Hid.HIDP_BUTTON_CAPS[] buttonCaps,
        ushort buttonLen,
        byte? preferredReportId)
    {
        var linkCollections = new SortedSet<ushort>();
        for (int i = 0; i < valueLen; i++)
        {
            Hid.HIDP_VALUE_CAPS cap = valueCaps[i];
            if (cap.LinkCollection > 0 &&
                (preferredReportId is null || cap.ReportID == 0 || cap.ReportID == preferredReportId.Value))
            {
                linkCollections.Add(cap.LinkCollection);
            }
        }

        var slots = new List<ContactSlotDescriptor>();
        foreach (ushort lc in linkCollections)
        {
            Hid.HIDP_VALUE_CAPS? xCap = FindValueCap(valueCaps, valueLen, lc, User32.HID_USAGE_PAGE_GENERIC, User32.HID_USAGE_GENERIC_X, preferredReportId);
            Hid.HIDP_VALUE_CAPS? yCap = FindValueCap(valueCaps, valueLen, lc, User32.HID_USAGE_PAGE_GENERIC, User32.HID_USAGE_GENERIC_Y, preferredReportId);
            if (xCap is null || yCap is null || xCap.Value.LogicalMax <= xCap.Value.LogicalMin || yCap.Value.LogicalMax <= yCap.Value.LogicalMin)
            {
                continue;
            }

            Hid.HIDP_VALUE_CAPS? idCap = FindValueCap(valueCaps, valueLen, lc, User32.HID_USAGE_PAGE_DIGITIZER, User32.HID_USAGE_DIGITIZER_CONTACT_ID, preferredReportId);
            bool hasTipSwitch = HasButtonCap(buttonCaps, buttonLen, lc, User32.HID_USAGE_PAGE_DIGITIZER, User32.HID_USAGE_DIGITIZER_TIP_SWITCH, preferredReportId);
            bool hasConfidence = HasButtonCap(buttonCaps, buttonLen, lc, User32.HID_USAGE_PAGE_DIGITIZER, User32.HID_USAGE_DIGITIZER_CONFIDENCE, preferredReportId);

            slots.Add(new ContactSlotDescriptor(
                LinkCollection: lc,
                ReportId: xCap.Value.ReportID,
                XMin: xCap.Value.LogicalMin,
                XMax: xCap.Value.LogicalMax,
                XBitSize: xCap.Value.BitSize,
                YMin: yCap.Value.LogicalMin,
                YMax: yCap.Value.LogicalMax,
                YBitSize: yCap.Value.BitSize,
                HasContactId: idCap is not null,
                ContactIdBitSize: idCap?.BitSize ?? 0,
                HasTipSwitch: hasTipSwitch,
                HasConfidence: hasConfidence));
        }

        return slots;
    }

    private static Hid.HIDP_VALUE_CAPS? FindValueCap(
        Hid.HIDP_VALUE_CAPS[] caps,
        ushort len,
        ushort linkCollection,
        ushort usagePage,
        ushort usage,
        byte? preferredReportId)
    {
        for (int i = 0; i < len; i++)
        {
            Hid.HIDP_VALUE_CAPS cap = caps[i];
            if (cap.LinkCollection == linkCollection &&
                cap.UsagePage == usagePage &&
                MatchesValueUsage(cap, usage) &&
                (preferredReportId is null || cap.ReportID == 0 || cap.ReportID == preferredReportId.Value))
            {
                return cap;
            }
        }

        return null;
    }

    private static bool HasButtonCap(
        Hid.HIDP_BUTTON_CAPS[] caps,
        ushort len,
        ushort linkCollection,
        ushort usagePage,
        ushort usage,
        byte? preferredReportId)
    {
        for (int i = 0; i < len; i++)
        {
            Hid.HIDP_BUTTON_CAPS cap = caps[i];
            if (cap.LinkCollection == linkCollection &&
                cap.UsagePage == usagePage &&
                MatchesButtonUsage(cap, usage) &&
                (preferredReportId is null || cap.ReportID == 0 || cap.ReportID == preferredReportId.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesValueUsage(Hid.HIDP_VALUE_CAPS cap, ushort usage) =>
        cap.IsRange != 0 ? (usage >= cap.UsageMin && usage <= cap.UsageMax) : cap.Usage == usage;

    private static bool MatchesButtonUsage(Hid.HIDP_BUTTON_CAPS cap, ushort usage) =>
        cap.IsRange != 0 ? (usage >= cap.UsageMin && usage <= cap.UsageMax) : cap.Usage == usage;

    private bool HandleWindowMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case User32.WM_INPUT:
                ProcessRawInput(lParam);
                return true;

            case User32.WM_INPUT_DEVICE_CHANGE:
                int changeCode = unchecked((int)wParam.ToInt64());
                _logger.Info(nameof(RawTouchpadListener), $"WM_INPUT_DEVICE_CHANGE received (code={changeCode}). Refreshing PTP devices.");
                lock (_devicesLock)
                {
                    foreach (TouchpadParserState state in _devices.Values)
                    {
                        state.ResetPending();
                    }
                }

                RefreshDevices();
                return true;

            default:
                return false;
        }
    }

    private void ProcessRawInput(IntPtr hRawInput)
    {
        uint size = 0;
        uint headerSize = (uint)Marshal.SizeOf<User32.RAWINPUTHEADER>();
        if (User32.GetRawInputData(hRawInput, User32.RID_INPUT, IntPtr.Zero, ref size, headerSize) == uint.MaxValue ||
            size == 0)
        {
            return;
        }

        EnsureRawBufferSize(size);

        uint actualSize = size;
        if (User32.GetRawInputData(hRawInput, User32.RID_INPUT, _rawInputBuffer, ref actualSize, headerSize) != actualSize)
        {
            return;
        }

        User32.RAWINPUTHEADER header = Marshal.PtrToStructure<User32.RAWINPUTHEADER>(_rawInputBuffer);
        if (header.dwType != User32.RIM_TYPEHID)
        {
            return;
        }

        TouchpadParserState? state;
        lock (_devicesLock)
        {
            if (!_devices.TryGetValue(header.hDevice, out state))
            {
                return;
            }
        }

        // Offset 24 = RAWINPUTHEADER size on x64; RAWHID begins with dwSizeHid (offset 24), dwCount (offset 28), bRawData (offset 32).
        int rawHidOffset = Marshal.SizeOf<User32.RAWINPUTHEADER>();
        if (actualSize < rawHidOffset + 8)
        {
            return;
        }

        uint dwSizeHid = (uint)Marshal.ReadInt32(_rawInputBuffer, rawHidOffset);
        uint dwCount = (uint)Marshal.ReadInt32(_rawInputBuffer, rawHidOffset + 4);
        int dataStartOffset = rawHidOffset + 8;

        if (dwSizeHid == 0 || dwCount == 0 || actualSize < dataStartOffset + (dwSizeHid * dwCount))
        {
            return;
        }

        for (uint packetIndex = 0; packetIndex < dwCount; packetIndex++)
        {
            IntPtr reportPtr = IntPtr.Add(_rawInputBuffer, dataStartOffset + (int)(packetIndex * dwSizeHid));
            ParseSingleHidReport(state, reportPtr, dwSizeHid);
        }
    }

    private void ParseSingleHidReport(TouchpadParserState state, IntPtr reportPtr, uint reportLength)
    {
        int contactCountResult = Hid.HidP_GetUsageValue(
            Hid.HIDP_REPORT_TYPE.HidP_Input,
            User32.HID_USAGE_PAGE_DIGITIZER,
            state.ContactCount.LinkCollection,
            User32.HID_USAGE_DIGITIZER_CONTACT_COUNT,
            out uint rawContactCount,
            state.PreparsedDataPtr,
            reportPtr,
            reportLength);

        if (contactCountResult == Hid.HIDP_STATUS_INCOMPATIBLE_REPORT_ID)
        {
            return;
        }

        int reportedContactCount = contactCountResult == Hid.HIDP_STATUS_SUCCESS ? (int)rawContactCount : 0;
        List<TouchContact> parsedContacts = state.ScratchContacts;
        parsedContacts.Clear();

        for (int s = 0; s < state.Slots.Count; s++)
        {
            ContactSlotDescriptor slot = state.Slots[s];
            uint usageLen = (uint)state.UsageScratchBuffer.Length;
            int btnStatus = Hid.HidP_GetUsages(
                Hid.HIDP_REPORT_TYPE.HidP_Input,
                User32.HID_USAGE_PAGE_DIGITIZER,
                slot.LinkCollection,
                state.UsageScratchBuffer,
                ref usageLen,
                state.PreparsedDataPtr,
                reportPtr,
                reportLength);

            if (btnStatus == Hid.HIDP_STATUS_INCOMPATIBLE_REPORT_ID)
            {
                continue;
            }

            bool tipSwitch = !slot.HasTipSwitch;
            bool confidence = !slot.HasConfidence;

            if (btnStatus == Hid.HIDP_STATUS_SUCCESS)
            {
                bool foundTip = false;
                bool foundConfidence = false;
                for (int u = 0; u < usageLen; u++)
                {
                    ushort usage = state.UsageScratchBuffer[u];
                    if (usage == User32.HID_USAGE_DIGITIZER_TIP_SWITCH)
                    {
                        foundTip = true;
                    }
                    else if (usage == User32.HID_USAGE_DIGITIZER_CONFIDENCE)
                    {
                        foundConfidence = true;
                    }
                }

                if (slot.HasTipSwitch)
                {
                    tipSwitch = foundTip;
                }

                if (slot.HasConfidence)
                {
                    confidence = foundConfidence;
                }
            }

            if (!tipSwitch)
            {
                continue;
            }

            if (Hid.HidP_GetUsageValue(
                    Hid.HIDP_REPORT_TYPE.HidP_Input,
                    User32.HID_USAGE_PAGE_GENERIC,
                    slot.LinkCollection,
                    User32.HID_USAGE_GENERIC_X,
                    out uint rawXUnsigned,
                    state.PreparsedDataPtr,
                    reportPtr,
                    reportLength) != Hid.HIDP_STATUS_SUCCESS)
            {
                continue;
            }

            if (Hid.HidP_GetUsageValue(
                    Hid.HIDP_REPORT_TYPE.HidP_Input,
                    User32.HID_USAGE_PAGE_GENERIC,
                    slot.LinkCollection,
                    User32.HID_USAGE_GENERIC_Y,
                    out uint rawYUnsigned,
                    state.PreparsedDataPtr,
                    reportPtr,
                    reportLength) != Hid.HIDP_STATUS_SUCCESS)
            {
                continue;
            }

            int rawX = SignExtendIfNeeded(rawXUnsigned, slot.XMin, slot.XBitSize);
            int rawY = SignExtendIfNeeded(rawYUnsigned, slot.YMin, slot.YBitSize);

            double normX = Normalize(rawX, slot.XMin, slot.XMax);
            double normY = Normalize(rawY, slot.YMin, slot.YMax);

            int contactId = slot.LinkCollection;
            if (slot.HasContactId &&
                Hid.HidP_GetUsageValue(
                    Hid.HIDP_REPORT_TYPE.HidP_Input,
                    User32.HID_USAGE_PAGE_DIGITIZER,
                    slot.LinkCollection,
                    User32.HID_USAGE_DIGITIZER_CONTACT_ID,
                    out uint rawId,
                    state.PreparsedDataPtr,
                    reportPtr,
                    reportLength) == Hid.HIDP_STATUS_SUCCESS)
            {
                contactId = (int)rawId;
            }

            parsedContacts.Add(new TouchContact(contactId, rawX, rawY, normX, normY, tipSwitch, confidence));
        }

        EmitFrameWithHybridSupport(state, parsedContacts, reportedContactCount);
    }

    private void EmitFrameWithHybridSupport(
        TouchpadParserState state,
        List<TouchContact> parsedContacts,
        int reportedContactCount)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        int slotsPerPacket = state.Slots.Count;

        if (reportedContactCount > 0)
        {
            if (state.PendingExpectedSlots > 0)
            {
                // Flush any unfinished prior hybrid sequence before starting the new frame.
                TouchFrame flushed = CreateSnapshotFrame(state.Info.DeviceHandle, state.PendingContacts, nowTicks);
                state.ResetPending();
                TouchFrameReceived?.Invoke(flushed);
            }

            if (reportedContactCount <= slotsPerPacket)
            {
                // All contacts (including TipSwitch=0 lift reports) fit in this single HID packet.
                TouchFrame frame = CreateSnapshotFrame(state.Info.DeviceHandle, parsedContacts, nowTicks);
                TouchFrameReceived?.Invoke(frame);
            }
            else
            {
                // Hybrid multi-packet report (e.g., Slots=1 hardware reporting 2+ contacts).
                state.PendingExpectedSlots = reportedContactCount;
                state.PendingSlotsSeen = slotsPerPacket;
                state.PendingContacts.AddRange(parsedContacts);
            }

            return;
        }

        // reportedContactCount == 0: either continuation packet of a hybrid report or full lift.
        if (state.PendingExpectedSlots > 0)
        {
            state.PendingSlotsSeen += slotsPerPacket;
            state.PendingContacts.AddRange(parsedContacts);

            if (state.PendingSlotsSeen >= state.PendingExpectedSlots)
            {
                TouchFrame merged = CreateSnapshotFrame(state.Info.DeviceHandle, state.PendingContacts, nowTicks);
                state.ResetPending();
                TouchFrameReceived?.Invoke(merged);
            }

            return;
        }

        state.ResetPending();

        TouchFrame singleOrLiftFrame = CreateSnapshotFrame(state.Info.DeviceHandle, parsedContacts, nowTicks);
        TouchFrameReceived?.Invoke(singleOrLiftFrame);
    }

    private static TouchFrame CreateSnapshotFrame(
        IntPtr deviceHandle,
        List<TouchContact> contacts,
        long timestampTicks) =>
        contacts.Count switch
        {
            0 => TouchFrame.CreateEmpty(deviceHandle, timestampTicks),
            1 => TouchFrame.CreateSingle(deviceHandle, contacts[0], timestampTicks),
            _ => new TouchFrame(deviceHandle, contacts.ToArray(), contacts.Count, timestampTicks)
        };

    private static int SignExtendIfNeeded(uint rawValue, int logicalMin, ushort bitSize)
    {
        if (logicalMin >= 0 || bitSize == 0 || bitSize >= 32)
        {
            return unchecked((int)rawValue);
        }

        int shift = 32 - bitSize;
        return unchecked((int)(rawValue << shift)) >> shift;
    }

    private static double Normalize(int rawValue, int min, int max)
    {
        double ratio = (rawValue - min) / (double)(max - min);
        return Math.Clamp(ratio, 0.0, 1.0);
    }

    private void EnsureRawBufferSize(uint requiredSize)
    {
        if (_rawInputBuffer != IntPtr.Zero && _rawInputBufferSize >= requiredSize)
        {
            return;
        }

        if (_rawInputBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_rawInputBuffer);
            _rawInputBuffer = IntPtr.Zero;
            _rawInputBufferSize = 0;
        }

        _rawInputBuffer = Marshal.AllocHGlobal((int)requiredSize);
        _rawInputBufferSize = requiredSize;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_registered)
        {
            var rid = new User32.RAWINPUTDEVICE[]
            {
                new()
                {
                    usUsagePage = User32.HID_USAGE_PAGE_DIGITIZER,
                    usUsage = User32.HID_USAGE_DIGITIZER_TOUCH_PAD,
                    dwFlags = User32.RIDEV_REMOVE,
                    hwndTarget = IntPtr.Zero
                }
            };
            User32.RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<User32.RAWINPUTDEVICE>());
            _registered = false;
        }

        lock (_devicesLock)
        {
            foreach (TouchpadParserState state in _devices.Values)
            {
                state.Dispose();
            }

            _devices.Clear();
        }

        if (_rawInputBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_rawInputBuffer);
            _rawInputBuffer = IntPtr.Zero;
            _rawInputBufferSize = 0;
        }
    }

    private sealed record ContactCountDescriptor(byte ReportId, ushort LinkCollection, ushort BitSize);

    private sealed record ContactSlotDescriptor(
        ushort LinkCollection,
        byte ReportId,
        int XMin,
        int XMax,
        ushort XBitSize,
        int YMin,
        int YMax,
        ushort YBitSize,
        bool HasContactId,
        ushort ContactIdBitSize,
        bool HasTipSwitch,
        bool HasConfidence);

    private sealed class TouchpadParserState : IDisposable
    {
        public TouchpadParserState(
            TouchpadDeviceInfo info,
            IntPtr preparsedDataPtr,
            int maxButtonCaps,
            ContactCountDescriptor contactCount,
            List<ContactSlotDescriptor> slots)
        {
            Info = info;
            PreparsedDataPtr = preparsedDataPtr;
            UsageScratchBuffer = new ushort[Math.Max(16, maxButtonCaps)];
            ContactCount = contactCount;
            Slots = slots;
            ScratchContacts = new List<TouchContact>(Math.Max(2, slots.Count));
        }

        public TouchpadDeviceInfo Info { get; }
        public IntPtr PreparsedDataPtr { get; private set; }
        public ushort[] UsageScratchBuffer { get; }
        public ContactCountDescriptor ContactCount { get; }
        public List<ContactSlotDescriptor> Slots { get; }
        public List<TouchContact> ScratchContacts { get; }
        public List<TouchContact> PendingContacts { get; } = new();
        public int PendingExpectedSlots { get; set; }
        public int PendingSlotsSeen { get; set; }

        public void ResetPending()
        {
            PendingContacts.Clear();
            PendingExpectedSlots = 0;
            PendingSlotsSeen = 0;
        }

        public void Dispose()
        {
            if (PreparsedDataPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(PreparsedDataPtr);
                PreparsedDataPtr = IntPtr.Zero;
            }
        }
    }
}
