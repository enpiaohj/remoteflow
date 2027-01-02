using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace RemoteFlow.Infrastructure.Windows.WinStream;

/// <summary>
/// 纯零依赖 C# <c>FakerInput</c> 虚拟 HID 键鼠客户端：
/// 直接通过 Win32 SetupAPI + <c>hid.dll</c> 打开 <c>FakerInput</c> 驱动的控制集合
///（<c>VID=0xFE0F, PID=0x00FF, UsagePage=0xFF00, Usage=0x0001</c>），以标准 USB HID 报告驱动
/// Windows <c>hidclass.sys → kbdclass.sys / mouclass.sys</c> 内核输入栈，零 <c>LLKHF_INJECTED</c> 标志，
/// 彻底兼容《剑网3》等网游、反作弊与 DirectInput 独占程序。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FakerInputHidClient : IDisposable
{
    internal const ushort VendorId = 0xFE0F;
    internal const ushort ProductId = 0x00FF;
    internal const ushort ControlUsagePage = 0xFF00;
    internal const ushort ControlUsage = 0x0001;

    internal const byte ReportIdKeyboard = 0x01;
    internal const byte ReportIdRelativeMouse = 0x03;
    internal const byte ReportIdControl = 0x40;
    internal const int ControlReportSize = 65; // 1 byte ReportID (0x40) + 64 bytes payload

    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private readonly object _gate = new();
    private readonly List<byte> _pressedUsages = new(8);
    private SafeFileHandle? _handle;
    private byte _modifierMask;
    private byte _mouseButtons;
    private long _lastConnectAttemptTicks;
    private bool _disposed;

    public bool IsConnected => _handle is { IsInvalid: false, IsClosed: false };

    /// <summary>尝试连接本机已安装的 FakerInput 虚拟 HID 设备（每 5 秒限流重试一次，无设备时零开销返回 false）。</summary>
    public bool EnsureConnected()
    {
        if (_disposed) return false;
        lock (_gate)
        {
            if (IsConnected) return true;
            var now = Environment.TickCount64;
            if (_lastConnectAttemptTicks != 0 && now - _lastConnectAttemptTicks < 5000)
                return false;
            _lastConnectAttemptTicks = now;

            _handle = TryOpenControlCollectionHandle();
            return IsConnected;
        }
    }

    /// <summary>向内核 HID 键盘栈注入物理扫描码按键（自动处理 8 个修饰键位图与 6 键无冲槽位）。</summary>
    public bool InjectKeyboard(ushort scanCode, bool isExtended, bool isKeyUp)
    {
        if (!TryMapScanCodeToHid(scanCode, isExtended, out var modifierBit, out var usage))
            return false;
        if (!EnsureConnected())
            return false;

        lock (_gate)
        {
            if (!IsConnected) return false;

            if (modifierBit != 0)
            {
                if (isKeyUp) _modifierMask = (byte)(_modifierMask & ~modifierBit);
                else _modifierMask |= modifierBit;
            }
            else if (usage != 0)
            {
                if (isKeyUp)
                {
                    _pressedUsages.Remove(usage);
                }
                else if (!_pressedUsages.Contains(usage))
                {
                    if (_pressedUsages.Count >= 6) _pressedUsages.RemoveAt(0);
                    _pressedUsages.Add(usage);
                }
            }

            Span<byte> inner = stackalloc byte[9];
            BuildKeyboardReport(inner, _modifierMask, _pressedUsages);
            return SendInnerReportLocked(inner);
        }
    }

    /// <summary>向内核 HID 鼠标栈注入真实硬件相对位移、5 键状态与滚轮。</summary>
    public bool InjectRelativeMouse(short dx, short dy, byte buttonMask, byte buttonEdge, short wheelDelta, short hWheelDelta = 0)
    {
        if (!EnsureConnected())
            return false;

        lock (_gate)
        {
            if (!IsConnected) return false;
            if (buttonEdge != 0)
                _mouseButtons = (byte)((_mouseButtons & ~buttonEdge) | (buttonMask & buttonEdge));

            sbyte wheel = ConvertWheelDeltaToNotches(wheelDelta);
            sbyte hWheel = ConvertWheelDeltaToNotches(hWheelDelta);

            Span<byte> inner = stackalloc byte[8];
            BuildRelativeMouseReport(inner, _mouseButtons, dx, dy, wheel, hWheel);
            return SendInnerReportLocked(inner);
        }
    }

    /// <summary>向内核 HID 鼠标栈注入水平滚轮。</summary>
    public bool InjectHorizontalWheel(short wheelDelta)
        => wheelDelta == 0 || InjectRelativeMouse(0, 0, _mouseButtons, 0, 0, wheelDelta);

    /// <summary>清零所有已按下的虚拟 HID 键盘与鼠标按键，杜绝断线或失焦卡键。</summary>
    public void ReleaseAll()
    {
        lock (_gate)
        {
            var hadKeys = _modifierMask != 0 || _pressedUsages.Count > 0;
            var hadMouse = _mouseButtons != 0;
            _modifierMask = 0;
            _pressedUsages.Clear();
            _mouseButtons = 0;

            if (!IsConnected) return;
            if (hadKeys)
            {
                Span<byte> kbd = stackalloc byte[9];
                kbd[0] = ReportIdKeyboard;
                SendInnerReportLocked(kbd);
            }
            if (hadMouse)
            {
                Span<byte> mouse = stackalloc byte[8];
                mouse[0] = ReportIdRelativeMouse;
                SendInnerReportLocked(mouse);
            }
        }
    }

    internal static void BuildKeyboardReport(Span<byte> dst, byte modifierMask, IReadOnlyList<byte> pressedUsages)
    {
        dst.Clear();
        dst[0] = ReportIdKeyboard;
        dst[1] = modifierMask;
        dst[2] = 0; // Reserved
        int count = Math.Min(6, pressedUsages.Count);
        for (int i = 0; i < count; i++)
            dst[3 + i] = pressedUsages[i];
    }

    internal static void BuildRelativeMouseReport(Span<byte> dst, byte buttons, short dx, short dy, sbyte wheel, sbyte hWheel)
    {
        dst.Clear();
        dst[0] = ReportIdRelativeMouse;
        dst[1] = (byte)(buttons & 0x1F);
        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(2, 2), dx);
        BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(4, 2), dy);
        dst[6] = unchecked((byte)wheel);
        dst[7] = unchecked((byte)hWheel);
    }

    internal static byte[] BuildControlPacket(ReadOnlySpan<byte> innerReport)
    {
        var packet = new byte[ControlReportSize];
        packet[0] = ReportIdControl;
        packet[1] = (byte)Math.Min(innerReport.Length, ControlReportSize - 2);
        innerReport[..packet[1]].CopyTo(packet.AsSpan(2));
        return packet;
    }

    internal static sbyte ConvertWheelDeltaToNotches(short wheelDelta)
    {
        if (wheelDelta == 0) return 0;
        var notches = (int)Math.Round(wheelDelta / 120.0);
        if (notches == 0) notches = wheelDelta > 0 ? 1 : -1;
        return (sbyte)Math.Clamp(notches, -127, 127);
    }

    /// <summary>
    /// 完整的 PS/2 Set 1 扫描码（含 E0 扩展位）→ USB HID Keyboard Usage Page 0x07 映射表。
    /// 修饰键返回 <paramref name="modifierBit"/>（位 0..7 对应 LCtrl..RGui），普通键返回 <paramref name="hidUsage"/>。
    /// </summary>
    internal static bool TryMapScanCodeToHid(ushort scanCode, bool isExtended, out byte modifierBit, out byte hidUsage)
    {
        modifierBit = 0;
        hidUsage = 0;

        if (isExtended)
        {
            switch (scanCode)
            {
                case 0x1D: modifierBit = 0x10; return true; // Right Ctrl
                case 0x38: modifierBit = 0x40; return true; // Right Alt
                case 0x5B: modifierBit = 0x08; return true; // Left Win (GUI)
                case 0x5C: modifierBit = 0x80; return true; // Right Win (GUI)
                case 0x1C: hidUsage = 0x58; return true; // Numpad Enter
                case 0x35: hidUsage = 0x54; return true; // Numpad /
                case 0x37: hidUsage = 0x46; return true; // PrintScreen
                case 0x47: hidUsage = 0x4A; return true; // Home
                case 0x48: hidUsage = 0x52; return true; // Up Arrow
                case 0x49: hidUsage = 0x4B; return true; // Page Up
                case 0x4B: hidUsage = 0x50; return true; // Left Arrow
                case 0x4D: hidUsage = 0x4F; return true; // Right Arrow
                case 0x4F: hidUsage = 0x4D; return true; // End
                case 0x50: hidUsage = 0x51; return true; // Down Arrow
                case 0x51: hidUsage = 0x4E; return true; // Page Down
                case 0x52: hidUsage = 0x49; return true; // Insert
                case 0x53: hidUsage = 0x4C; return true; // Delete
                case 0x5D: hidUsage = 0x65; return true; // Application / Menu
                default: return false;
            }
        }

        switch (scanCode)
        {
            case 0x1D: modifierBit = 0x01; return true; // Left Ctrl
            case 0x2A: modifierBit = 0x02; return true; // Left Shift
            case 0x38: modifierBit = 0x04; return true; // Left Alt
            case 0x36: modifierBit = 0x20; return true; // Right Shift

            case 0x01: hidUsage = 0x29; return true; // Esc
            case 0x02: hidUsage = 0x1E; return true; // 1
            case 0x03: hidUsage = 0x1F; return true; // 2
            case 0x04: hidUsage = 0x20; return true; // 3
            case 0x05: hidUsage = 0x21; return true; // 4
            case 0x06: hidUsage = 0x22; return true; // 5
            case 0x07: hidUsage = 0x23; return true; // 6
            case 0x08: hidUsage = 0x24; return true; // 7
            case 0x09: hidUsage = 0x25; return true; // 8
            case 0x0A: hidUsage = 0x26; return true; // 9
            case 0x0B: hidUsage = 0x27; return true; // 0
            case 0x0C: hidUsage = 0x2D; return true; // -
            case 0x0D: hidUsage = 0x2E; return true; // =
            case 0x0E: hidUsage = 0x2A; return true; // Backspace
            case 0x0F: hidUsage = 0x2B; return true; // Tab
            case 0x10: hidUsage = 0x14; return true; // Q
            case 0x11: hidUsage = 0x1A; return true; // W
            case 0x12: hidUsage = 0x08; return true; // E
            case 0x13: hidUsage = 0x15; return true; // R
            case 0x14: hidUsage = 0x17; return true; // T
            case 0x15: hidUsage = 0x1C; return true; // Y
            case 0x16: hidUsage = 0x18; return true; // U
            case 0x17: hidUsage = 0x0C; return true; // I
            case 0x18: hidUsage = 0x12; return true; // O
            case 0x19: hidUsage = 0x13; return true; // P
            case 0x1A: hidUsage = 0x2F; return true; // [
            case 0x1B: hidUsage = 0x30; return true; // ]
            case 0x1C: hidUsage = 0x28; return true; // Enter
            case 0x1E: hidUsage = 0x04; return true; // A
            case 0x1F: hidUsage = 0x16; return true; // S
            case 0x20: hidUsage = 0x07; return true; // D
            case 0x21: hidUsage = 0x09; return true; // F
            case 0x22: hidUsage = 0x0A; return true; // G
            case 0x23: hidUsage = 0x0B; return true; // H
            case 0x24: hidUsage = 0x0D; return true; // J
            case 0x25: hidUsage = 0x0E; return true; // K
            case 0x26: hidUsage = 0x0F; return true; // L
            case 0x27: hidUsage = 0x33; return true; // ;
            case 0x28: hidUsage = 0x34; return true; // '
            case 0x29: hidUsage = 0x35; return true; // `
            case 0x2B: hidUsage = 0x31; return true; // \
            case 0x2C: hidUsage = 0x1D; return true; // Z
            case 0x2D: hidUsage = 0x1B; return true; // X
            case 0x2E: hidUsage = 0x06; return true; // C
            case 0x2F: hidUsage = 0x19; return true; // V
            case 0x30: hidUsage = 0x05; return true; // B
            case 0x31: hidUsage = 0x11; return true; // N
            case 0x32: hidUsage = 0x10; return true; // M
            case 0x33: hidUsage = 0x36; return true; // ,
            case 0x34: hidUsage = 0x37; return true; // .
            case 0x35: hidUsage = 0x38; return true; // /
            case 0x37: hidUsage = 0x55; return true; // Numpad *
            case 0x39: hidUsage = 0x2C; return true; // Space
            case 0x3A: hidUsage = 0x39; return true; // CapsLock
            case 0x3B: hidUsage = 0x3A; return true; // F1
            case 0x3C: hidUsage = 0x3B; return true; // F2
            case 0x3D: hidUsage = 0x3C; return true; // F3
            case 0x3E: hidUsage = 0x3D; return true; // F4
            case 0x3F: hidUsage = 0x3E; return true; // F5
            case 0x40: hidUsage = 0x3F; return true; // F6
            case 0x41: hidUsage = 0x40; return true; // F7
            case 0x42: hidUsage = 0x41; return true; // F8
            case 0x43: hidUsage = 0x42; return true; // F9
            case 0x44: hidUsage = 0x43; return true; // F10
            case 0x45: hidUsage = 0x53; return true; // NumLock
            case 0x46: hidUsage = 0x47; return true; // ScrollLock
            case 0x47: hidUsage = 0x5F; return true; // Numpad 7
            case 0x48: hidUsage = 0x60; return true; // Numpad 8
            case 0x49: hidUsage = 0x61; return true; // Numpad 9
            case 0x4A: hidUsage = 0x56; return true; // Numpad -
            case 0x4B: hidUsage = 0x5C; return true; // Numpad 4
            case 0x4C: hidUsage = 0x5D; return true; // Numpad 5
            case 0x4D: hidUsage = 0x5E; return true; // Numpad 6
            case 0x4E: hidUsage = 0x57; return true; // Numpad +
            case 0x4F: hidUsage = 0x59; return true; // Numpad 1
            case 0x50: hidUsage = 0x5A; return true; // Numpad 2
            case 0x51: hidUsage = 0x5B; return true; // Numpad 3
            case 0x52: hidUsage = 0x62; return true; // Numpad 0
            case 0x53: hidUsage = 0x63; return true; // Numpad .
            case 0x56: hidUsage = 0x64; return true; // Non-US \ |
            case 0x57: hidUsage = 0x44; return true; // F11
            case 0x58: hidUsage = 0x45; return true; // F12
            default: return false;
        }
    }

    private bool SendInnerReportLocked(ReadOnlySpan<byte> innerReport)
    {
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
            return false;

        var packet = BuildControlPacket(innerReport);
        if (HidD_SetOutputReport(_handle, packet, (uint)packet.Length))
            return true;

        if (WriteFile(_handle, packet, (uint)packet.Length, out _, IntPtr.Zero))
            return true;

        // 驱动被重启或卸载：释放句柄，后续自动退回 SendInput 并按冷却重连。
        try { _handle.Dispose(); } catch { }
        _handle = null;
        return false;
    }

    private static SafeFileHandle? TryOpenControlCollectionHandle()
    {
        HidD_GetHidGuid(out var hidGuid);
        var devInfoSet = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
            return null;

        try
        {
            uint index = 0;
            while (true)
            {
                var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(devInfoSet, IntPtr.Zero, ref hidGuid, index++, ref ifaceData))
                    break;

                SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, IntPtr.Zero, 0, out var requiredSize, IntPtr.Zero);
                if (requiredSize is < 8 or > 4096) continue;

                var detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    // x64 下 SP_DEVICE_INTERFACE_DETAIL_DATA_W 的 cbSize 固定为 8（4 字节 DWORD + 2 字节 WCHAR + 2 字节对齐）。
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfoSet, ref ifaceData, detailBuf, requiredSize, out _, IntPtr.Zero))
                        continue;

                    var devicePath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(devicePath)) continue;

                    var handle = CreateFileW(
                        devicePath,
                        GenericRead | GenericWrite,
                        FileShareRead | FileShareWrite,
                        IntPtr.Zero,
                        OpenExisting,
                        0,
                        IntPtr.Zero);
                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                        continue;
                    }

                    var matched = false;
                    try
                    {
                        var attrs = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (HidD_GetAttributes(handle, ref attrs)
                            && attrs.VendorID == VendorId
                            && attrs.ProductID == ProductId
                            && HidD_GetPreparsedData(handle, out var preparsed))
                        {
                            try
                            {
                                if (HidP_GetCaps(preparsed, out var caps) >= 0
                                    && caps.UsagePage == ControlUsagePage
                                    && caps.Usage == ControlUsage)
                                {
                                    matched = true;
                                }
                            }
                            finally
                            {
                                HidD_FreePreparsedData(preparsed);
                            }
                        }
                    }
                    finally
                    {
                        if (!matched) handle.Dispose();
                    }

                    if (matched)
                        return handle;
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        catch { }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAll();
        lock (_gate)
        {
            try { _handle?.Dispose(); } catch { }
            _handle = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_SetOutputReport(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize,
        out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);
}
