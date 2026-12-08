using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MaxsunLight.Models;

namespace MaxsunLight.Hardware;

/// <summary>
/// Direct non-admin SMBus controller for ENE Aura DRAM (verified against OpenRGB ENESMBusController
/// for AUDA0-E6K5-0101 DDR5 V2: ENE_REG_DIRECT=0x8020, ENE_REG_APPLY=0x80A0, ENE_REG_COLORS_DIRECT_V2=0x8100).
/// </summary>
public sealed unsafe class EneDramSmbusDriver : IDisposable
{
    private const ushort ENE_REG_DEVICE_NAME      = 0x1000;
    private const ushort ENE_REG_CONFIG_LED_COUNT = 0x1C02;
    private const ushort ENE_REG_COLORS_DIRECT_V1 = 0x8000;
    private const ushort ENE_REG_COLORS_DIRECT_V2 = 0x8100;
    private const ushort ENE_REG_DIRECT           = 0x8020;
    private const ushort ENE_REG_MODE             = 0x8021;
    private const ushort ENE_REG_APPLY            = 0x80A0;
    private const byte   ENE_APPLY_VAL            = 0x01;

    private readonly object _sync = new();
    private IntPtr _libHandle = IntPtr.Zero;
    private bool _smbOpened;
    private long _lastDirectAssertTick;

    private delegate* unmanaged[Stdcall]<byte> _fnInitSmb;
    private delegate* unmanaged[Stdcall]<void> _fnShutdownSmb;
    private delegate* unmanaged[Stdcall]<byte, byte, byte, ushort, byte> _fnWriteWord;
    private delegate* unmanaged[Stdcall]<byte, byte, byte, byte, byte> _fnWriteByte;
    private delegate* unmanaged[Stdcall]<byte, byte, byte, byte*, byte, byte> _fnWriteBlock;
    private delegate* unmanaged[Stdcall]<byte, byte, byte, byte*, byte> _fnReadByte;

    public sealed record RamModule(byte Bus, byte Address, int LedCount, ushort DirectColorReg, string Model);

    private readonly List<RamModule> _modules = [];

    public bool IsConnected => _modules.Count > 0;
    public int ModuleCount => _modules.Count;
    public string StatusText { get; private set; } = "未连接";

    private static readonly string[] CandidateDllPaths =
    [
        Path.Combine(AppContext.BaseDirectory, "MsIo64_ENE.dll"),
        @"C:\Program Files\ENE\Aac_ENE RGB HAL\x64\MsIo64_ENE.dll",
        @"C:\Program Files\ENE\Aac_ENE_DRAM_RGB_AIO\x64\MsIo64_ENE.dll"
    ];

    public bool Connect()
    {
        lock (_sync)
        {
            DisconnectInternal();

            if (!EnsureDllLoaded())
            {
                StatusText = "未找到 ENE 内存驱动组件";
                return false;
            }

            if (_fnInitSmb() == 0)
            {
                StatusText = "SMBus 总线初始化失败";
                return false;
            }
            _smbOpened = true;

            for (byte addr = 0x70; addr <= 0x77; addr++)
            {
                string? model = ReadDeviceName(0, addr);
                if (string.IsNullOrEmpty(model))
                    continue;

                if (!model.Contains("AUDA", StringComparison.OrdinalIgnoreCase) &&
                    !model.Contains("DIMM_LED", StringComparison.OrdinalIgnoreCase) &&
                    !model.Contains("E6K", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int ledCount = ReadByteReg(0, addr, ENE_REG_CONFIG_LED_COUNT) ?? 8;
                if (ledCount <= 0 || ledCount > 16)
                    ledCount = 8;

                // AUDA0-E6K5-0101 (V2) uses 0x8100 for Direct RGB buffer; V1 uses 0x8000
                bool isV2 = model.Contains("E6K5", StringComparison.OrdinalIgnoreCase) ||
                            model.Contains("AUDA", StringComparison.OrdinalIgnoreCase);
                ushort directReg = isV2 ? ENE_REG_COLORS_DIRECT_V2 : ENE_REG_COLORS_DIRECT_V1;

                // Enable Direct Access mode: ENE_REG_DIRECT (0x8020) = 0x01, ENE_REG_APPLY (0x80A0) = 0x01
                EnableDirectOnModule(0, addr);

                _modules.Add(new RamModule(0, addr, ledCount, directReg, model));
            }

            if (_modules.Count == 0)
            {
                StatusText = "未检测到 RGB 内存";
                return false;
            }

            _lastDirectAssertTick = Environment.TickCount64;
            StatusText = $"内存 ×{_modules.Count}";
            return true;
        }
    }

    private void EnableDirectOnModule(byte bus, byte addr)
    {
        WriteByteReg(bus, addr, ENE_REG_DIRECT, 0x01);
        WriteByteReg(bus, addr, ENE_REG_APPLY, ENE_APPLY_VAL);
    }

    public void ReinitializeDirectMode()
    {
        lock (_sync)
        {
            if (!_smbOpened) return;
            foreach (var m in _modules)
            {
                EnableDirectOnModule(m.Bus, m.Address);
            }
        }
    }

    /// <summary>
    /// Writes per-LED colors to each detected RAM stick (8 LEDs per stick, ENE R-B-G byte order @ 0x8100).
    /// </summary>
    public bool WriteFrame(ReadOnlySpan<RgbColor> stick0Leds, ReadOnlySpan<RgbColor> stick1Leds)
    {
        lock (_sync)
        {
            if (!_smbOpened || _modules.Count == 0)
                return false;

            // Re-assert Direct Mode periodically by wall-clock (every 4s) even in low-FPS Static mode
            long nowTick = Environment.TickCount64;
            bool reassertDirect = (nowTick - _lastDirectAssertTick) >= 4000;
            if (reassertDirect)
                _lastDirectAssertTick = nowTick;

            Span<byte> rbgMax = stackalloc byte[48];
            bool allOk = true;

            for (int mIdx = 0; mIdx < _modules.Count; mIdx++)
            {
                var mod = _modules[mIdx];
                if (reassertDirect)
                {
                    EnableDirectOnModule(mod.Bus, mod.Address);
                }

                ReadOnlySpan<RgbColor> src = (mIdx == 0) ? stick0Leds : stick1Leds;
                int count = mod.LedCount;
                int byteLen = count * 3; // 24 bytes

                Span<byte> rbg = rbgMax[..byteLen];
                rbg.Clear();
                for (int i = 0; i < count; i++)
                {
                    RgbColor c = i < src.Length ? src[i] : (src.Length > 0 ? src[^1] : RgbColor.Black);
                    // ENE Aura DRAM hardware color order is R, B, G
                    rbg[i * 3]     = c.R;
                    rbg[i * 3 + 1] = c.B;
                    rbg[i * 3 + 2] = c.G;
                }

                int offset = 0;
                while (offset < byteLen)
                {
                    int chunk = Math.Min(30, byteLen - offset);
                    if (!WriteBlockReg(mod.Bus, mod.Address, (ushort)(mod.DirectColorReg + offset), rbg.Slice(offset, chunk)))
                        allOk = false;
                    offset += chunk;
                }
            }

            return allOk;
        }
    }

    public void TurnOffAll()
    {
        Span<RgbColor> off8 = stackalloc RgbColor[8];
        off8.Clear();
        WriteFrame(off8, off8);
    }

    private string? ReadDeviceName(byte bus, byte addr)
    {
        byte? first = ReadByteReg(bus, addr, ENE_REG_DEVICE_NAME);
        if (first is null or 0 or 0xFF)
            return null;

        Span<byte> buf = stackalloc byte[16];
        buf[0] = first.Value;
        for (int i = 1; i < 16; i++)
        {
            byte? b = ReadByteReg(bus, addr, (ushort)(ENE_REG_DEVICE_NAME + i));
            if (b is null or 0)
                break;
            buf[i] = b.Value;
        }

        int len = buf.IndexOf((byte)0);
        if (len < 0) len = 16;
        return Encoding.ASCII.GetString(buf[..len]).Trim();
    }

    private byte? ReadByteReg(byte bus, byte addr, ushort reg)
    {
        if (_fnWriteWord(bus, addr, 0x00, reg) == 0)
            return null;

        byte val = 0;
        if (_fnReadByte(bus, addr, 0x81, &val) == 0)
            return null;

        return val;
    }

    private bool WriteByteReg(byte bus, byte addr, ushort reg, byte value)
    {
        if (_fnWriteWord(bus, addr, 0x00, reg) == 0)
            return false;
        return _fnWriteByte(bus, addr, 0x01, value) != 0;
    }

    private bool WriteBlockReg(byte bus, byte addr, ushort reg, ReadOnlySpan<byte> data)
    {
        if (_fnWriteWord(bus, addr, 0x00, reg) == 0)
            return false;
        fixed (byte* p = data)
        {
            return _fnWriteBlock(bus, addr, 0x03, p, (byte)data.Length) != 0;
        }
    }

    private bool EnsureDllLoaded()
    {
        if (_libHandle != IntPtr.Zero)
            return true;

        foreach (string path in CandidateDllPaths)
        {
            if (!File.Exists(path)) continue;
            if (NativeLibrary.TryLoad(path, out IntPtr h))
            {
                _libHandle = h;
                _fnInitSmb     = (delegate* unmanaged[Stdcall]<byte>)NativeLibrary.GetExport(h, "InitializeSMB");
                _fnShutdownSmb = (delegate* unmanaged[Stdcall]<void>)NativeLibrary.GetExport(h, "ShutdownSMB");
                _fnWriteWord   = (delegate* unmanaged[Stdcall]<byte, byte, byte, ushort, byte>)NativeLibrary.GetExport(h, "Write_SMB_Word");
                _fnWriteByte   = (delegate* unmanaged[Stdcall]<byte, byte, byte, byte, byte>)NativeLibrary.GetExport(h, "Write_SMB_Byte");
                _fnWriteBlock  = (delegate* unmanaged[Stdcall]<byte, byte, byte, byte*, byte, byte>)NativeLibrary.GetExport(h, "Write_SMB_Block");
                _fnReadByte    = (delegate* unmanaged[Stdcall]<byte, byte, byte, byte*, byte>)NativeLibrary.GetExport(h, "Read_SMB_Byte");
                return true;
            }
        }
        return false;
    }

    private void DisconnectInternal()
    {
        _modules.Clear();
        if (_smbOpened && _libHandle != IntPtr.Zero && _fnShutdownSmb != null)
        {
            try { _fnShutdownSmb(); } catch { }
            _smbOpened = false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisconnectInternal();
        }
    }
}
