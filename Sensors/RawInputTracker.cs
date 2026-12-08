using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using MaxsunLight.Models;

namespace MaxsunLight.Sensors;

/// <summary>
/// Non-admin global Keyboard &amp; Mouse trigger tracker using Win32 Raw Input (RIDEV_INPUTSINK).
/// Generates ripples, full-flash pulses, and typing-heat intensity without needing low-level hooks.
/// </summary>
public sealed unsafe class RawInputTracker : IDisposable
{
    public readonly record struct InputPulse(double Origin01, double AgeSec, double RandomHue, bool IsMouse);

    private struct ActivePulse
    {
        public double Origin01;
        public long SpawnMs;
        public double RandomHue;
        public bool IsMouse;
    }

    private const int WM_INPUT = 0x00FF;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIM_TYPEKEYBOARD = 1;
    private const int MaxPulses = 16;

    private readonly object _lock = new();
    private readonly ActivePulse[] _pulses = new ActivePulse[MaxPulses];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _rng = new();

    private HwndSource? _hwndSource;
    private int _writeIndex;
    private ushort _lastVKey;
    private long _lastKeyTimeMs;
    private long _lastDecayMs;
    private double _typingHeat;

    public void AttachToHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hwndSource != null)
            return;

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);

        Span<RAWINPUTDEVICE> devices = stackalloc RAWINPUTDEVICE[2];
        devices[0] = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01,
            usUsage = 0x06, // Keyboard
            dwFlags = RIDEV_INPUTSINK,
            hwndTarget = hwnd
        };
        devices[1] = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01,
            usUsage = 0x02, // Mouse
            dwFlags = RIDEV_INPUTSINK,
            hwndTarget = hwnd
        };

        fixed (RAWINPUTDEVICE* pDev = devices)
        {
            RegisterRawInputDevices((IntPtr)pDev, 2, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUT)
        {
            ProcessWmInput(lParam);
        }
        return IntPtr.Zero;
    }

    private void ProcessWmInput(IntPtr hRawInput)
    {
        uint headerSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>(); // 24 bytes on x64
        uint dataSize = 0;
        if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref dataSize, headerSize) != 0 || dataSize == 0 || dataSize > 256)
            return;

        byte* buf = stackalloc byte[(int)dataSize];
        if (GetRawInputData(hRawInput, RID_INPUT, (IntPtr)buf, ref dataSize, headerSize) != dataSize)
            return;

        // x64 RAWINPUTHEADER: dwType at +0 (uint), dwSize at +4 (uint), hDevice at +8, wParam at +16
        uint dwType = *(uint*)buf;
        long nowMs = _clock.ElapsedMilliseconds;

        if (dwType == RIM_TYPEKEYBOARD && dataSize >= headerSize + 8)
        {
            // RAWKEYBOARD starts at +24: MakeCode (+24), Flags (+26), Reserved (+28), VKey (+30)
            ushort flags = *(ushort*)(buf + headerSize + 2);
            ushort vkey  = *(ushort*)(buf + headerSize + 6);

            // Bit 0 == 0 -> RI_KEY_MAKE (key down)
            if ((flags & 1) == 0)
            {
                if (vkey == _lastVKey && (nowMs - _lastKeyTimeMs) < 60)
                    return;

                _lastVKey = vkey;
                _lastKeyTimeMs = nowMs;

                // Map VKey roughly across 0.1..0.9 for spatial variety
                double origin = 0.10 + ((vkey * 37) % 81) / 100.0;
                RecordEvent(origin, isMouse: false, nowMs);
            }
        }
        else if (dwType == RIM_TYPEMOUSE && dataSize >= headerSize + 8)
        {
            // RAWMOUSE starts at +24: usFlags (+24, 2 bytes), ulButtons/usButtonFlags (+28, 2 bytes)
            ushort buttonFlags = *(ushort*)(buf + headerSize + 4);
            // Left down (0x0001) | Right down (0x0004) | Middle down (0x0010)
            if ((buttonFlags & 0x0015) != 0)
            {
                RecordEvent(0.5, isMouse: true, nowMs);
            }
        }
    }

    private void RecordEvent(double origin01, bool isMouse, long nowMs)
    {
        lock (_lock)
        {
            _pulses[_writeIndex] = new ActivePulse
            {
                Origin01 = origin01,
                SpawnMs = nowMs,
                RandomHue = _rng.NextDouble() * 360.0,
                IsMouse = isMouse
            };
            _writeIndex = (_writeIndex + 1) % MaxPulses;

            UpdateHeatLocked(nowMs);
            _typingHeat = Math.Min(1.0, _typingHeat + (isMouse ? 0.14 : 0.11));
        }
    }

    /// <summary>
    /// Manually injects a test pulse (useful for UI testing or self-test).
    /// </summary>
    public void InjectTestPulse(bool isMouse = false) => RecordEvent(0.5, isMouse, _clock.ElapsedMilliseconds);

    public int SampleActivePulses(InputTriggerSource source, Span<InputPulse> dest, out double typingHeat)
    {
        long nowMs = _clock.ElapsedMilliseconds;
        int count = 0;

        lock (_lock)
        {
            UpdateHeatLocked(nowMs);
            typingHeat = _typingHeat;

            for (int i = 0; i < MaxPulses && count < dest.Length; i++)
            {
                ref readonly var p = ref _pulses[i];
                if (p.SpawnMs <= 0) continue;

                double ageSec = (nowMs - p.SpawnMs) / 1000.0;
                if (ageSec < 0 || ageSec > 1.8) continue;

                if (source == InputTriggerSource.KeyboardOnly && p.IsMouse) continue;
                if (source == InputTriggerSource.MouseOnly && !p.IsMouse) continue;

                dest[count++] = new InputPulse(p.Origin01, ageSec, p.RandomHue, p.IsMouse);
            }
        }

        return count;
    }

    private void UpdateHeatLocked(long nowMs)
    {
        if (_lastDecayMs == 0)
        {
            _lastDecayMs = nowMs;
            return;
        }
        double dt = Math.Clamp((nowMs - _lastDecayMs) / 1000.0, 0.0, 2.0);
        _lastDecayMs = nowMs;
        _typingHeat = Math.Max(0.0, _typingHeat * Math.Exp(-dt * 1.4));
    }

    public void Dispose()
    {
        _hwndSource?.RemoveHook(WndProcHook);
        _hwndSource = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(IntPtr pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
}
