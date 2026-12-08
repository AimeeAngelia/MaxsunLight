using System.Runtime.InteropServices;
using MaxsunLight.Models;
using Microsoft.Win32;

namespace MaxsunLight.Hardware;

/// <summary>
/// Direct userspace WinUSB controller for MAXSUN onboard ENE 6K7743 / 6K7750 (USB\VID_0CF2&amp;PID_7750&amp;MI_00).
/// Works without Administrator elevation and with HVCI enabled.
/// </summary>
public sealed class MotherboardWinUsbDriver : IDisposable
{
    private static readonly Guid KnownMsArgbGuid = new("6987B675-8CBC-4BD3-A557-C627CEA223DC");

    private readonly object _sync = new();
    private IntPtr _fileHandle = InvalidHandle;
    private IntPtr _usbHandle = IntPtr.Zero;
    private int _lastCh1Count = -1;
    private int _lastCh2Count = -1;

    public bool IsConnected { get; private set; }
    public string StatusText { get; private set; } = "未连接";
    public string ChipSummary { get; private set; } = "";

    private static readonly IntPtr InvalidHandle = new(-1);

    // ENE 6K7743 XRAM map verified on MAXSUN MS-Terminator B650M:
    // Group 0: 5V ARGB Channel 1 (max 128 LEDs) @ 0xE300, ctrl base 0xE020
    // Group 1: 5V ARGB Channel 2 (max 128 LEDs) @ 0xE480, ctrl base 0xE030
    // Group 2: 12V RGB 1         (1 LED)        @ 0xE600, ctrl base 0xE040
    // Group 3: 12V RGB 2         (1 LED)        @ 0xE603, ctrl base 0xE050
    // Group 4: Onboard Zone 5    (6 LEDs)       @ 0xE606, ctrl base 0xE060
    private static readonly ushort[] CtrlBases = [0xE020, 0xE030, 0xE040, 0xE050, 0xE060];

    public bool Connect()
    {
        lock (_sync)
        {
            DisconnectInternal();

            foreach (Guid guid in DiscoverCandidateInterfaceGuids())
            {
                string? devPath = FindDevicePathByGuid(guid);
                if (string.IsNullOrEmpty(devPath))
                    continue;

                if (!devPath.Contains("vid_0cf2", StringComparison.OrdinalIgnoreCase))
                    continue;

                IntPtr hFile = CreateFileW(
                    devPath,
                    0xC0000000u, // GENERIC_READ | GENERIC_WRITE
                    0u,          // Exclusive access prevents OEM services from hijacking the WinUSB handle
                    IntPtr.Zero,
                    3u,          // OPEN_EXISTING
                    0x40000000u, // FILE_FLAG_OVERLAPPED (mandatory for WinUSB)
                    IntPtr.Zero);

                if (hFile == IntPtr.Zero || hFile == InvalidHandle)
                {
                    int err = Marshal.GetLastWin32Error();
                    StatusText = err is 5 or 32 ? "USB 被其他灯控软件占用" : $"打开失败 ({err})";
                    continue;
                }

                if (!WinUsb_Initialize(hFile, out IntPtr hUsb) || hUsb == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    CloseHandle(hFile);
                    StatusText = $"WinUSB 初始化失败 ({err})";
                    continue;
                }

                _fileHandle = hFile;
                _usbHandle = hUsb;

                // Read Chip ID (0x4000, 2 bytes) & group info (0xE0A1)
                Span<byte> chipId = stackalloc byte[2];
                bool okRead = ReadReg(0x4000, chipId);
                ChipSummary = okRead ? $"ENE {chipId[0]:X2}{chipId[1]:X2}" : "ENE 6K7750";

                if (!InitializeDirectMode())
                {
                    DisconnectInternal();
                    StatusText = "切换直控模式失败";
                    continue;
                }

                _lastCh1Count = -1;
                _lastCh2Count = -1;
                IsConnected = true;
                StatusText = $"主板 B650M ({ChipSummary})";
                return true;
            }

            if (StatusText == "未连接")
                StatusText = "未检测到主板 MS-ARGB";
            return false;
        }
    }

    private bool InitializeDirectMode()
    {
        Span<byte> one = [0x01];
        Span<byte> zero = [0x00];

        foreach (ushort baseAddr in CtrlBases)
        {
            if (!WriteReg((ushort)(baseAddr + 0x01), one)) return false;  // mode = 1 (Direct)
            if (!WriteReg((ushort)(baseAddr + 0x02), zero)) return false; // speed = 0
            if (!WriteReg((ushort)(baseAddr + 0x03), zero)) return false; // direction = 0
            if (!WriteReg((ushort)(baseAddr + 0x09), zero)) return false; // brightness = 0
            if (!WriteReg((ushort)(baseAddr + 0x0F), one)) return false;  // commit = 1
        }

        // Clear entire 264-LED hardware buffer once on init so trailing unused LEDs don't stay stuck
        Span<byte> blank384 = stackalloc byte[384];
        blank384.Clear();
        WriteReg(0xE300, blank384);
        WriteReg(0xE02F, one);
        WriteReg(0xE480, blank384);
        WriteReg(0xE03F, one);

        Span<byte> blank24 = stackalloc byte[24];
        blank24.Clear();
        WriteReg(0xE600, blank24[..3]);
        WriteReg(0xE04F, one);
        WriteReg(0xE603, blank24[..3]);
        WriteReg(0xE05F, one);
        WriteReg(0xE606, blank24[..18]);
        WriteReg(0xE06F, one);
        return true;
    }

    public bool WriteFrame(ReadOnlySpan<RgbColor> ch1, ReadOnlySpan<RgbColor> ch2, RgbColor accent12V, ReadOnlySpan<RgbColor> zone5, ColorByteOrder byteOrder = ColorByteOrder.RBG)
    {
        lock (_sync)
        {
            if (!IsConnected || _usbHandle == IntPtr.Zero)
                return false;

            int n1 = Math.Clamp(ch1.Length, 1, 128);
            int n2 = Math.Clamp(ch2.Length, 1, 128);

            // If user reduced LED count in settings, send full 128-LED buffer once to clear trailing LEDs
            int send1 = (_lastCh1Count > n1) ? 128 : n1;
            int send2 = (_lastCh2Count > n2) ? 128 : n2;
            _lastCh1Count = n1;
            _lastCh2Count = n2;

            Span<byte> buf1 = stackalloc byte[send1 * 3];
            buf1.Clear();
            for (int i = 0; i < n1; i++)
                PackColor(buf1, i * 3, ch1[i], byteOrder);

            Span<byte> buf2 = stackalloc byte[send2 * 3];
            buf2.Clear();
            for (int i = 0; i < n2; i++)
                PackColor(buf2, i * 3, ch2[i], byteOrder);

            Span<byte> buf12v = stackalloc byte[3];
            PackColor(buf12v, 0, accent12V, byteOrder);

            Span<byte> bufZ5 = stackalloc byte[18];
            bufZ5.Clear();
            for (int i = 0; i < 6 && i < zone5.Length; i++)
                PackColor(bufZ5, i * 3, zone5[i], byteOrder);

            Span<byte> one = [0x01];

            bool ok =
                WriteReg(0xE300, buf1) &&
                WriteReg(0xE02F, one) &&
                WriteReg(0xE480, buf2) &&
                WriteReg(0xE03F, one) &&
                WriteReg(0xE600, buf12v) &&
                WriteReg(0xE04F, one) &&
                WriteReg(0xE603, buf12v) &&
                WriteReg(0xE05F, one) &&
                WriteReg(0xE606, bufZ5) &&
                WriteReg(0xE06F, one);

            if (!ok)
            {
                DisconnectInternal();
                StatusText = "主板 USB 连接中断，等待重连";
                return false;
            }

            return true;
        }
    }

    public void TurnOffAll()
    {
        Span<RgbColor> off128 = stackalloc RgbColor[128];
        off128.Clear();
        Span<RgbColor> off6 = stackalloc RgbColor[6];
        off6.Clear();
        WriteFrame(off128, off128, RgbColor.Black, off6);
    }

    private static void PackColor(Span<byte> dst, int offset, RgbColor c, ColorByteOrder order)
    {
        switch (order)
        {
            case ColorByteOrder.RGB:
                dst[offset]     = c.R;
                dst[offset + 1] = c.G;
                dst[offset + 2] = c.B;
                break;
            case ColorByteOrder.GRB:
                dst[offset]     = c.G;
                dst[offset + 1] = c.R;
                dst[offset + 2] = c.B;
                break;
            case ColorByteOrder.BGR:
                dst[offset]     = c.B;
                dst[offset + 1] = c.G;
                dst[offset + 2] = c.R;
                break;
            case ColorByteOrder.RBG:
            default:
                // Verified in MAXSUN SK_64.dll EneSDKSetColor: ENE 6K7743 hardware order is R, B, G
                dst[offset]     = c.R;
                dst[offset + 1] = c.B;
                dst[offset + 2] = c.G;
                break;
        }
    }

    private unsafe bool ReadReg(ushort address, Span<byte> buffer)
    {
        var pkt = new WINUSB_SETUP_PACKET
        {
            RequestType = 0xC0,
            Request = 0x81,
            Value = 0,
            Index = address,
            Length = (ushort)buffer.Length
        };
        fixed (byte* p = buffer)
        {
            return WinUsb_ControlTransfer(_usbHandle, pkt, (IntPtr)p, (uint)buffer.Length, out _, IntPtr.Zero);
        }
    }

    private unsafe bool WriteReg(ushort address, ReadOnlySpan<byte> data)
    {
        var pkt = new WINUSB_SETUP_PACKET
        {
            RequestType = 0x40,
            Request = 0x80,
            Value = 0,
            Index = address,
            Length = (ushort)data.Length
        };
        fixed (byte* p = data)
        {
            return WinUsb_ControlTransfer(_usbHandle, pkt, (IntPtr)p, (uint)data.Length, out _, IntPtr.Zero);
        }
    }

    private static List<Guid> DiscoverCandidateInterfaceGuids()
    {
        var list = new List<Guid> { KnownMsArgbGuid };
        try
        {
            foreach (string pid in new[] { "VID_0CF2&PID_7750&MI_00", "VID_0CF2&PID_7758&MI_00" })
            {
                using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\USB\{pid}");
                if (enumKey == null) continue;
                foreach (string sub in enumKey.GetSubKeyNames())
                {
                    using var devParam = enumKey.OpenSubKey($@"{sub}\Device Parameters");
                    if (devParam == null) continue;

                    if (devParam.GetValue("DeviceInterfaceGUID") is string s && Guid.TryParse(s, out Guid g) && !list.Contains(g))
                        list.Add(g);

                    if (devParam.GetValue("DeviceInterfaceGUIDs") is string[] arr)
                    {
                        foreach (string item in arr)
                        {
                            if (Guid.TryParse(item, out Guid g2) && !list.Contains(g2))
                                list.Add(g2);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore registry scan error, KnownMsArgbGuid is already in list
        }
        return list;
    }

    private static string? FindDevicePathByGuid(Guid interfaceGuid)
    {
        IntPtr hDevInfo = SetupDiGetClassDevsW(ref interfaceGuid, null, IntPtr.Zero, 0x02u | 0x10u); // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE
        if (hDevInfo == IntPtr.Zero || hDevInfo == InvalidHandle)
            return null;

        try
        {
            var did = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            if (!SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref interfaceGuid, 0, ref did))
                return null;

            SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref did, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
            if (reqSize == 0 || reqSize > 4096)
                return null;

            IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
            try
            {
                Marshal.WriteInt32(detailBuf, 8); // cbSize on x64 Windows
                if (!SetupDiGetDeviceInterfaceDetailW(hDevInfo, ref did, detailBuf, reqSize, out _, IntPtr.Zero))
                    return null;

                return Marshal.PtrToStringUni(detailBuf + 4);
            }
            finally
            {
                Marshal.FreeHGlobal(detailBuf);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }
    }

    private void DisconnectInternal()
    {
        IsConnected = false;
        if (_usbHandle != IntPtr.Zero)
        {
            WinUsb_Free(_usbHandle);
            _usbHandle = IntPtr.Zero;
        }
        if (_fileHandle != IntPtr.Zero && _fileHandle != InvalidHandle)
        {
            CloseHandle(_fileHandle);
            _fileHandle = InvalidHandle;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisconnectInternal();
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WINUSB_SETUP_PACKET
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public UIntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid ClassGuid, string? Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, out uint RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Initialize(IntPtr DeviceHandle, out IntPtr InterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_Free(IntPtr InterfaceHandle);

    [DllImport("winusb.dll", SetLastError = true)]
    private static extern bool WinUsb_ControlTransfer(IntPtr InterfaceHandle, WINUSB_SETUP_PACKET SetupPacket, IntPtr Buffer, uint BufferLength, out uint LengthTransferred, IntPtr Overlapped);
}
