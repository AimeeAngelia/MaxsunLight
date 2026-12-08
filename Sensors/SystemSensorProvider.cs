using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using MaxsunLight.Models;

namespace MaxsunLight.Sensors;

public readonly record struct AudioSpectrumData(
    double Left,
    double Right,
    double Bass,
    double Mid,
    double Treble,
    double Beat);

/// <summary>
/// Lightweight sensor &amp; multimedia provider:
/// - NVIDIA GPU Temp / Load / VRAM (NVML, zero admin)
/// - CPU Load &amp; System RAM Usage (Win32, zero admin)
/// - AMD Ryzen 7800X3D CPU Temp (optional PawnIO SMN 0x00059800 when elevated)
/// - True WASAPI Loopback PCM 512-pt FFT (Bass / Mid / Treble) + stereo peak meter
/// - Multi-region Screen Ambilight sampler
/// </summary>
public sealed unsafe class SystemSensorProvider : IDisposable
{
    // --- Telemetry ---
    private bool _nvmlInitialized;
    private IntPtr _nvmlDevice = IntPtr.Zero;
    private ulong _prevIdle, _prevKernel, _prevUser;
    private DateTime _lastTelemetryTime = DateTime.MinValue;

    // --- Optional PawnIO CPU Temperature ---
    private IntPtr _pawnLib = IntPtr.Zero;
    private IntPtr _pawnHandle = IntPtr.Zero;
    private delegate* unmanaged[Stdcall]<IntPtr*, int> _fnPawnOpen;
    private delegate* unmanaged[Stdcall]<IntPtr, byte*, nuint, int> _fnPawnLoad;
    private delegate* unmanaged[Stdcall]<IntPtr, byte*, ulong*, nuint, ulong*, nuint, nuint*, int> _fnPawnExecute;
    private delegate* unmanaged[Stdcall]<IntPtr, int> _fnPawnClose;

    public bool IsProcessElevated { get; }
    public bool IsCpuTempAvailable { get; private set; }

    public string GpuName { get; private set; } = "GPU";
    public int GpuTempC { get; private set; } = 42;
    public int GpuLoadPercent { get; private set; }
    public int GpuVramPercent { get; private set; }
    public int CpuLoadPercent { get; private set; }
    public int SystemRamPercent { get; private set; }
    public int CpuTempC { get; private set; } = 48;

    // --- WASAPI Audio Meter + Loopback FFT ---
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIMMDeviceEnumerator  = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidIAudioMeterInfo      = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid IidIAudioClient         = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient  = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    private IntPtr _pAudioMeter = IntPtr.Zero;
    private DateTime _lastAudioRebind = DateTime.MinValue;

    private IntPtr _pAudioClient = IntPtr.Zero;
    private IntPtr _pCaptureClient = IntPtr.Zero;
    private int _loopbackSampleRate = 48000;
    private int _loopbackChannels = 2;
    private int _loopbackBits = 32;
    private bool _loopbackIsFloat = true;
    private DateTime _lastFftAccess = DateTime.MinValue;
    private DateTime _lastLoopbackRetry = DateTime.MinValue;

    private const int FftSize = 512;
    private readonly float[] _ringBuffer = new float[FftSize];
    private int _ringWritePos;
    private readonly double[] _fftRe = new double[FftSize];
    private readonly double[] _fftIm = new double[FftSize];
    private readonly double[] _hannWindow = new double[FftSize];

    private double _smoothLeft;
    private double _smoothRight;
    private double _smoothBass;
    private double _smoothMid;
    private double _smoothTreble;
    private double _rollingPeak = 0.25;
    private double _rollingBassPeak = 0.20;
    private double _rollingMidPeak = 0.15;
    private double _rollingTreblePeak = 0.10;
    private double _beatPulse;

    // --- Screen Ambilight ---
    private const int GridCols = 16;
    private const int GridRows = 6;
    private const int PatchSize = 4;
    private const int BufW = GridCols * PatchSize; // 64
    private const int BufH = GridRows * PatchSize; // 24

    private readonly RgbColor[] _smoothedZones = new RgbColor[GridCols];
    private readonly byte[] _dibBytes = new byte[BufW * BufH * 4];

    public SystemSensorProvider()
    {
        for (int i = 0; i < GridCols; i++)
            _smoothedZones[i] = new RgbColor(0, 140, 220);

        for (int i = 0; i < FftSize; i++)
            _hannWindow[i] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));

        IsProcessElevated = CheckIsElevated();

        TryInitNvml();
        if (IsProcessElevated)
            TryInitPawnIoCpuTemp();

        UpdateTelemetryIfDue(force: true);
    }

    public double GetMetricValue(MonitorSourceKind source) => source switch
    {
        MonitorSourceKind.GpuTemp   => GpuTempC,
        MonitorSourceKind.GpuLoad   => GpuLoadPercent,
        MonitorSourceKind.GpuVram   => GpuVramPercent,
        MonitorSourceKind.CpuLoad   => CpuLoadPercent,
        MonitorSourceKind.SystemRam => SystemRamPercent,
        MonitorSourceKind.CpuTemp   => IsCpuTempAvailable ? CpuTempC : GpuTempC,
        _ => GpuTempC
    };

    public string FormatMetric(MonitorSourceKind source) => source switch
    {
        MonitorSourceKind.GpuTemp   => $"GPU 温度 {GpuTempC}°C",
        MonitorSourceKind.GpuLoad   => $"GPU 占用 {GpuLoadPercent}%",
        MonitorSourceKind.GpuVram   => $"显存占用 {GpuVramPercent}%",
        MonitorSourceKind.CpuLoad   => $"CPU 占用 {CpuLoadPercent}%",
        MonitorSourceKind.SystemRam => $"内存占用 {SystemRamPercent}%",
        MonitorSourceKind.CpuTemp   => IsCpuTempAvailable ? $"CPU 温度 {CpuTempC}°C" : "CPU 温度 (需管理员权限)",
        _ => $"{GpuTempC}°C"
    };

    public void UpdateTelemetryIfDue(bool force = false)
    {
        var now = DateTime.UtcNow;

        // Release WASAPI loopback stream if idle for > 3s so idle audio resource usage is zero
        if (_pAudioClient != IntPtr.Zero && (now - _lastFftAccess).TotalSeconds > 3.0)
        {
            ReleaseLoopback();
        }

        if (!force && (now - _lastTelemetryTime).TotalMilliseconds < 1500)
            return;
        _lastTelemetryTime = now;

        // 1. NVIDIA GPU Temp, Load & VRAM via NVML
        if (_nvmlInitialized && _nvmlDevice != IntPtr.Zero)
        {
            try
            {
                if (nvmlDeviceGetTemperature(_nvmlDevice, 0, out uint temp) == 0 && temp is > 0 and < 130)
                    GpuTempC = (int)temp;

                if (nvmlDeviceGetUtilizationRates(_nvmlDevice, out NvmlUtilization util) == 0)
                    GpuLoadPercent = (int)Math.Clamp(util.gpu, 0u, 100u);

                if (nvmlDeviceGetMemoryInfo(_nvmlDevice, out NvmlMemory mem) == 0 && mem.total > 0)
                    GpuVramPercent = (int)Math.Clamp(Math.Round(mem.used * 100.0 / mem.total), 0, 100);
            }
            catch { }
        }

        // 2. CPU Load via GetSystemTimes
        if (GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
        {
            ulong idle = idleFt.ToUInt64();
            ulong kernel = kernelFt.ToUInt64();
            ulong user = userFt.ToUInt64();

            ulong dIdle = idle - _prevIdle;
            ulong dTotal = (kernel - _prevKernel) + (user - _prevUser);
            if (_prevKernel != 0 && dTotal > 0)
            {
                double busy = 1.0 - (double)dIdle / dTotal;
                CpuLoadPercent = (int)Math.Clamp(Math.Round(busy * 100.0), 0, 100);
            }

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
        }

        // 3. System RAM Usage via GlobalMemoryStatusEx
        var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref memStatus))
            SystemRamPercent = (int)Math.Clamp(memStatus.dwMemoryLoad, 0u, 100u);

        // 4. Optional AMD Ryzen CPU Tctl/Tdie via PawnIO SMN 0x00059800
        if (IsCpuTempAvailable && _pawnHandle != IntPtr.Zero)
        {
            try
            {
                ulong smnAddr = 0x00059800UL;
                ulong outVal = 0;
                nuint retSize = 0;
                byte* fnName = stackalloc byte[14]; // "ioctl_read_smn\0" is 15 bytes -> use 16
                Span<byte> nameBuf = stackalloc byte[16];
                "ioctl_read_smn\0"u8.CopyTo(nameBuf);
                fixed (byte* pName = nameBuf)
                {
                    int hr = _fnPawnExecute(_pawnHandle, pName, &smnAddr, 1, &outVal, 1, &retSize);
                    if (hr == 0 && retSize >= 1)
                    {
                        float t = ((outVal >> 21) & 0x7FF) * 0.125f;
                        if ((outVal & 0x80000) != 0)
                            t -= 49.0f;
                        if (t is >= 0f and <= 125f)
                            CpuTempC = (int)Math.Round(t);
                    }
                }
            }
            catch
            {
                IsCpuTempAvailable = false;
            }
        }
    }

    /// <summary>
    /// Samples live stereo audio level AND 512-pt WASAPI Loopback FFT tri-band spectrum (Bass/Mid/Treble).
    /// </summary>
    public AudioSpectrumData SampleAudioSpectrum(double sensitivity01)
    {
        var now = DateTime.UtcNow;
        _lastFftAccess = now;

        if (_pAudioMeter == IntPtr.Zero || (now - _lastAudioRebind).TotalSeconds > 4.0)
        {
            RebindAudioMeter();
            _lastAudioRebind = now;
        }

        if (_pAudioClient == IntPtr.Zero && (now - _lastLoopbackRetry).TotalSeconds > 2.5)
        {
            TryInitLoopback();
            _lastLoopbackRetry = now;
        }

        // 1. Stereo peak meter
        float rawL = 0f, rawR = 0f;
        if (_pAudioMeter != IntPtr.Zero)
        {
            try
            {
                IntPtr* vtbl = *(IntPtr**)_pAudioMeter;
                var getCount = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)vtbl[4];
                var getChannels = (delegate* unmanaged[Stdcall]<IntPtr, uint, float*, int>)vtbl[5];
                var getPeak = (delegate* unmanaged[Stdcall]<IntPtr, float*, int>)vtbl[3];

                uint chCount = 0;
                if (getCount(_pAudioMeter, &chCount) == 0 && chCount >= 2 && chCount <= 16)
                {
                    float* peaks = stackalloc float[(int)chCount];
                    if (getChannels(_pAudioMeter, chCount, peaks) == 0)
                    {
                        rawL = peaks[0];
                        rawR = peaks[1];
                    }
                }
                else
                {
                    float p = 0f;
                    if (getPeak(_pAudioMeter, &p) == 0)
                        rawL = rawR = p;
                    else
                        ReleaseCom(ref _pAudioMeter);
                }
            }
            catch
            {
                ReleaseCom(ref _pAudioMeter);
            }
        }

        // 2. Drain WASAPI Loopback frames into 512-sample mono ring buffer
        bool gotAudioSamples = DrainLoopbackFrames();

        // 3. Auto-gain normalization for stereo peaks
        double maxRaw = Math.Max(rawL, rawR);
        _rollingPeak = Math.Max(0.06, Math.Max(maxRaw, _rollingPeak * 0.992));
        double gain = (0.75 + sensitivity01 * 1.15) / _rollingPeak;
        double normL = Math.Clamp(Math.Pow(rawL * gain, 0.85), 0.0, 1.0);
        double normR = Math.Clamp(Math.Pow(rawR * gain, 0.85), 0.0, 1.0);

        _smoothLeft  = normL > _smoothLeft  ? (_smoothLeft * 0.25 + normL * 0.75)  : (_smoothLeft * 0.82 + normL * 0.18);
        _smoothRight = normR > _smoothRight ? (_smoothRight * 0.25 + normR * 0.75) : (_smoothRight * 0.82 + normR * 0.18);

        // 4. Compute 512-pt Hann-windowed FFT for Bass / Mid / Treble
        double rawBass = _smoothLeft * 0.8;
        double rawMid = (_smoothLeft + _smoothRight) * 0.45;
        double rawTreble = _smoothRight * 0.7;

        if (_pCaptureClient != IntPtr.Zero && gotAudioSamples)
        {
            ComputeBandsFromRing(out rawBass, out rawMid, out rawTreble);
        }

        _rollingBassPeak   = Math.Max(0.04, Math.Max(rawBass,   _rollingBassPeak   * 0.990));
        _rollingMidPeak    = Math.Max(0.03, Math.Max(rawMid,    _rollingMidPeak    * 0.990));
        _rollingTreblePeak = Math.Max(0.02, Math.Max(rawTreble, _rollingTreblePeak * 0.990));

        double bandGain = 0.75 + sensitivity01 * 1.25;
        double nBass   = Math.Clamp(Math.Pow((rawBass / _rollingBassPeak) * bandGain * 0.7, 0.85), 0.0, 1.0);
        double nMid    = Math.Clamp(Math.Pow((rawMid / _rollingMidPeak) * bandGain * 0.7, 0.85), 0.0, 1.0);
        double nTreble = Math.Clamp(Math.Pow((rawTreble / _rollingTreblePeak) * bandGain * 0.7, 0.85), 0.0, 1.0);

        _smoothBass   = nBass   > _smoothBass   ? (_smoothBass * 0.25 + nBass * 0.75)     : (_smoothBass * 0.80 + nBass * 0.20);
        _smoothMid    = nMid    > _smoothMid    ? (_smoothMid * 0.25 + nMid * 0.75)       : (_smoothMid * 0.80 + nMid * 0.20);
        _smoothTreble = nTreble > _smoothTreble ? (_smoothTreble * 0.25 + nTreble * 0.75) : (_smoothTreble * 0.80 + nTreble * 0.20);

        double energy = Math.Max((_smoothLeft + _smoothRight) * 0.5, _smoothBass);
        if (energy > _beatPulse + 0.12)
            _beatPulse = Math.Min(1.0, energy * 1.15);
        else
            _beatPulse *= 0.87;

        return new AudioSpectrumData(_smoothLeft, _smoothRight, _smoothBass, _smoothMid, _smoothTreble, _beatPulse);
    }

    private bool DrainLoopbackFrames()
    {
        if (_pCaptureClient == IntPtr.Zero) return false;

        bool anyRead = false;
        try
        {
            IntPtr* capVtbl = *(IntPtr**)_pCaptureClient;
            var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, ulong*, ulong*, int>)capVtbl[3];
            var releaseBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, int>)capVtbl[4];
            var getNextPacketSize = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)capVtbl[5];

            int guard = 0;
            while (guard++ < 16)
            {
                uint nextFrames = 0;
                int hrSize = getNextPacketSize(_pCaptureClient, &nextFrames);
                if (hrSize != 0)
                {
                    if (hrSize == unchecked((int)0x88890004)) // AUDCLNT_E_DEVICE_INVALIDATED
                        ReleaseLoopback();
                    break;
                }
                if (nextFrames == 0) break;

                byte* pData = null;
                uint numFrames = 0;
                uint flags = 0;
                ulong devPos = 0, qpcPos = 0;
                int hrBuf = getBuffer(_pCaptureClient, &pData, &numFrames, &flags, &devPos, &qpcPos);
                if (hrBuf != 0)
                {
                    if (hrBuf == unchecked((int)0x88890004))
                        ReleaseLoopback();
                    break;
                }

                try
                {
                    bool silent = (flags & 2) != 0 || pData == null;
                    int ch = Math.Max(1, _loopbackChannels);

                    if (silent)
                    {
                        uint step = Math.Min(numFrames, (uint)FftSize);
                        for (uint i = 0; i < step; i++)
                        {
                            _ringBuffer[_ringWritePos] = 0f;
                            _ringWritePos = (_ringWritePos + 1) & (FftSize - 1);
                        }
                    }
                    else if (_loopbackIsFloat && _loopbackBits == 32)
                    {
                        float* fPtr = (float*)pData;
                        for (uint i = 0; i < numFrames; i++)
                        {
                            float sum = 0f;
                            for (int c = 0; c < ch; c++)
                                sum += fPtr[i * ch + c];
                            _ringBuffer[_ringWritePos] = sum / ch;
                            _ringWritePos = (_ringWritePos + 1) & (FftSize - 1);
                        }
                        anyRead = true;
                    }
                    else if (_loopbackBits == 16)
                    {
                        short* sPtr = (short*)pData;
                        for (uint i = 0; i < numFrames; i++)
                        {
                            float sum = 0f;
                            for (int c = 0; c < ch; c++)
                                sum += sPtr[i * ch + c] / 32768f;
                            _ringBuffer[_ringWritePos] = sum / ch;
                            _ringWritePos = (_ringWritePos + 1) & (FftSize - 1);
                        }
                        anyRead = true;
                    }
                }
                finally
                {
                    releaseBuffer(_pCaptureClient, numFrames);
                }
            }
        }
        catch
        {
            ReleaseLoopback();
        }
        return anyRead;
    }

    private void ComputeBandsFromRing(out double bass, out double mid, out double treble)
    {
        for (int i = 0; i < FftSize; i++)
        {
            int srcIdx = (_ringWritePos + i) & (FftSize - 1);
            _fftRe[i] = _ringBuffer[srcIdx] * _hannWindow[i];
            _fftIm[i] = 0.0;
        }

        // Bit-reversal permutation
        int j = 0;
        for (int i = 0; i < FftSize; i++)
        {
            if (i < j)
            {
                (_fftRe[i], _fftRe[j]) = (_fftRe[j], _fftRe[i]);
                (_fftIm[i], _fftIm[j]) = (_fftIm[j], _fftIm[i]);
            }
            int m = FftSize >> 1;
            while (m >= 1 && j >= m)
            {
                j -= m;
                m >>= 1;
            }
            j += m;
        }

        // Iterative Radix-2 Cooley-Tukey FFT
        for (int len = 2; len <= FftSize; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < FftSize; i += len)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int idx0 = i + k;
                    int idx1 = idx0 + half;
                    double uRe = _fftRe[idx0];
                    double uIm = _fftIm[idx0];
                    double vRe = _fftRe[idx1] * wRe - _fftIm[idx1] * wIm;
                    double vIm = _fftRe[idx1] * wIm + _fftIm[idx1] * wRe;

                    _fftRe[idx0] = uRe + vRe;
                    _fftIm[idx0] = uIm + vIm;
                    _fftRe[idx1] = uRe - vRe;
                    _fftIm[idx1] = uIm - vIm;

                    double nextRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextRe;
                }
            }
        }

        double binHz = _loopbackSampleRate / (double)FftSize;
        int bStart = Math.Max(1, (int)Math.Floor(45.0 / binHz));
        int bEnd   = Math.Max(bStart + 1, (int)Math.Ceiling(280.0 / binHz));
        int mStart = bEnd;
        int mEnd   = Math.Max(mStart + 1, (int)Math.Ceiling(2000.0 / binHz));
        int tStart = mEnd;
        int tEnd   = Math.Min((FftSize / 2) - 1, (int)Math.Ceiling(10000.0 / binHz));

        bass   = BandEnergy(bStart, bEnd);
        mid    = BandEnergy(mStart, mEnd);
        treble = BandEnergy(tStart, tEnd);
    }

    private double BandEnergy(int startBin, int endBin)
    {
        if (endBin <= startBin) return 0.0;
        double sum = 0.0;
        for (int k = startBin; k < endBin; k++)
        {
            double mag = Math.Sqrt(_fftRe[k] * _fftRe[k] + _fftIm[k] * _fftIm[k]) / (FftSize * 0.5);
            sum += mag;
        }
        return sum / (endBin - startBin);
    }

    /// <summary>
    /// Samples 16 horizontal screen zones according to ScreenSampleRegion with saturation boost &amp; min floor.
    /// Gracefully preserves previous colors when screen is locked or sleeping.
    /// </summary>
    public RgbColor[] SampleScreenZones(
        ScreenSampleRegion region,
        double saturation01,
        double minFloor01,
        double smoothing01)
    {
        IntPtr hdcScr = GetDC(IntPtr.Zero);
        if (hdcScr == IntPtr.Zero)
            return _smoothedZones;

        IntPtr hdcMem = IntPtr.Zero;
        IntPtr hBmp = IntPtr.Zero;
        IntPtr hOld = IntPtr.Zero;

        try
        {
            int scrW = GetSystemMetrics(0);
            int scrH = GetSystemMetrics(1);
            if (scrW <= 0 || scrH <= 0)
                return _smoothedZones;

            hdcMem = CreateCompatibleDC(hdcScr);
            if (hdcMem == IntPtr.Zero)
                return _smoothedZones;

            hBmp = CreateCompatibleBitmap(hdcScr, BufW, BufH);
            if (hBmp == IntPtr.Zero)
                return _smoothedZones;

            hOld = SelectObject(hdcMem, hBmp);

            bool anyOk = false;
            for (int gy = 0; gy < GridRows; gy++)
            {
                double ry = gy / (GridRows - 1.0);
                double syRatio = region switch
                {
                    ScreenSampleRegion.CinemaTopBottom => gy < GridRows / 2 ? (0.04 + 0.14 * (gy / 2.0)) : (0.82 + 0.14 * ((gy - 3) / 2.0)),
                    ScreenSampleRegion.CenterFocus     => 0.28 + 0.44 * ry,
                    ScreenSampleRegion.Edges           => (gy == 0) ? 0.06 : (gy == GridRows - 1 ? 0.94 : (0.15 + 0.70 * ry)),
                    _                                  => 0.10 + 0.80 * ry
                };
                int sy = Math.Clamp((int)(syRatio * scrH), 0, scrH - PatchSize);

                for (int gx = 0; gx < GridCols; gx++)
                {
                    double rx = (gx + 0.5) / GridCols;
                    double sxRatio = region switch
                    {
                        ScreenSampleRegion.CenterFocus => 0.22 + 0.56 * rx,
                        ScreenSampleRegion.Edges when gy > 0 && gy < GridRows - 1 =>
                            gx < GridCols / 2 ? (0.03 + 0.14 * (gx / 7.5)) : (0.83 + 0.14 * ((gx - 8) / 7.5)),
                        _ => rx
                    };
                    int sx = Math.Clamp((int)(sxRatio * scrW), 0, scrW - PatchSize);
                    if (BitBlt(hdcMem, gx * PatchSize, gy * PatchSize, PatchSize, PatchSize, hdcScr, sx, sy, 0x00CC0020))
                        anyOk = true;
                }
            }

            if (!anyOk)
                return _smoothedZones;

            var bmi = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = BufW,
                biHeight = -BufH,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };

            fixed (byte* pBuf = _dibBytes)
            {
                if (GetDIBits(hdcMem, hBmp, 0, BufH, (IntPtr)pBuf, ref bmi, 0) == 0)
                    return _smoothedZones;
            }

            long totalLuma = 0;
            for (int i = 0; i < _dibBytes.Length; i += 16)
                totalLuma += _dibBytes[i] + _dibBytes[i + 1] + _dibBytes[i + 2];

            double alpha = Math.Clamp(0.18 + smoothing01 * 0.42, 0.12, 0.70);
            double satScale = 1.0 + saturation01 * 1.1;

            for (int gx = 0; gx < GridCols; gx++)
            {
                int rSum = 0, gSum = 0, bSum = 0, weightSum = 0;

                for (int py = 0; py < BufH; py++)
                {
                    for (int px = gx * PatchSize; px < (gx + 1) * PatchSize; px++)
                    {
                        int idx = (py * BufW + px) * 4;
                        byte b = _dibBytes[idx];
                        byte g = _dibBytes[idx + 1];
                        byte r = _dibBytes[idx + 2];

                        int maxC = Math.Max(r, Math.Max(g, b));
                        int minC = Math.Min(r, Math.Min(g, b));
                        int chroma = maxC - minC;
                        int w = 1 + (chroma >> 4);

                        rSum += r * w;
                        gSum += g * w;
                        bSum += b * w;
                        weightSum += w;
                    }
                }

                RgbColor target;
                if (totalLuma == 0 || weightSum == 0)
                {
                    byte floorByte = (byte)Math.Round(minFloor01 * 255.0);
                    target = new RgbColor((byte)(floorByte / 2), (byte)(floorByte * 3 / 4), floorByte);
                }
                else
                {
                    var rawColor = new RgbColor(
                        (byte)(rSum / weightSum),
                        (byte)(gSum / weightSum),
                        (byte)(bSum / weightSum));

                    var (h, s, v) = rawColor.ToHsv();
                    s = Math.Clamp(s * satScale, 0.0, 1.0);
                    v = Math.Clamp(Math.Max(v, minFloor01), 0.0, 1.0);
                    target = RgbColor.FromHsv(h, s, v);
                }

                _smoothedZones[gx] = RgbColor.Lerp(_smoothedZones[gx], target, alpha);
            }
        }
        catch
        {
            // Keep previous smoothed colors across lock screen / secure desktop
        }
        finally
        {
            if (hOld != IntPtr.Zero && hdcMem != IntPtr.Zero) SelectObject(hdcMem, hOld);
            if (hBmp != IntPtr.Zero) DeleteObject(hBmp);
            if (hdcMem != IntPtr.Zero) DeleteDC(hdcMem);
            ReleaseDC(IntPtr.Zero, hdcScr);
        }

        return _smoothedZones;
    }

    private static bool CheckIsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private void TryInitPawnIoCpuTemp()
    {
        const string pawnDll = @"C:\Program Files\PawnIO\PawnIOLib.dll";
        if (!File.Exists(pawnDll)) return;

        try
        {
            if (!NativeLibrary.TryLoad(pawnDll, out _pawnLib))
                return;

            _fnPawnOpen    = (delegate* unmanaged[Stdcall]<IntPtr*, int>)NativeLibrary.GetExport(_pawnLib, "pawnio_open");
            _fnPawnLoad    = (delegate* unmanaged[Stdcall]<IntPtr, byte*, nuint, int>)NativeLibrary.GetExport(_pawnLib, "pawnio_load");
            _fnPawnExecute = (delegate* unmanaged[Stdcall]<IntPtr, byte*, ulong*, nuint, ulong*, nuint, nuint*, int>)NativeLibrary.GetExport(_pawnLib, "pawnio_execute");
            _fnPawnClose   = (delegate* unmanaged[Stdcall]<IntPtr, int>)NativeLibrary.GetExport(_pawnLib, "pawnio_close");

            IntPtr h = IntPtr.Zero;
            if (_fnPawnOpen(&h) != 0 || h == IntPtr.Zero)
                return;

            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MaxsunLight.Resources.AMDFamily17.bin");
            if (stream == null)
            {
                _fnPawnClose(h);
                return;
            }

            byte[] blob = new byte[stream.Length];
            stream.ReadExactly(blob);
            fixed (byte* pBlob = blob)
            {
                if (_fnPawnLoad(h, pBlob, (nuint)blob.Length) != 0)
                {
                    _fnPawnClose(h);
                    return;
                }
            }

            _pawnHandle = h;
            IsCpuTempAvailable = true;
        }
        catch
        {
            IsCpuTempAvailable = false;
        }
    }

    private void TryInitNvml()
    {
        try
        {
            if (nvmlInit_v2() == 0)
            {
                _nvmlInitialized = true;
                if (nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) == 0 && _nvmlDevice != IntPtr.Zero)
                {
                    byte* nameBuf = stackalloc byte[96];
                    if (nvmlDeviceGetName(_nvmlDevice, (IntPtr)nameBuf, 96) == 0)
                    {
                        string full = Marshal.PtrToStringAnsi((IntPtr)nameBuf) ?? "NVIDIA GPU";
                        GpuName = full.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase).Trim();
                    }
                }
            }
        }
        catch
        {
            _nvmlInitialized = false;
        }
    }

    private void RebindAudioMeter()
    {
        ReleaseCom(ref _pAudioMeter);
        IntPtr pEnum = IntPtr.Zero;
        IntPtr pDev = IntPtr.Zero;
        try
        {
            Guid clsid = ClsidMMDeviceEnumerator;
            Guid iidEnum = IidIMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, 23, ref iidEnum, out pEnum) != 0 || pEnum == IntPtr.Zero)
                return;

            IntPtr* enumVtbl = *(IntPtr**)pEnum;
            var getDefault = (delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>)enumVtbl[4];
            if (getDefault(pEnum, 0, 0, &pDev) != 0 || pDev == IntPtr.Zero)
                return;

            IntPtr* devVtbl = *(IntPtr**)pDev;
            var activate = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, IntPtr, IntPtr*, int>)devVtbl[3];
            Guid iidMeter = IidIAudioMeterInfo;
            IntPtr pMeter = IntPtr.Zero;
            if (activate(pDev, &iidMeter, 23, IntPtr.Zero, &pMeter) == 0 && pMeter != IntPtr.Zero)
                _pAudioMeter = pMeter;
        }
        catch
        {
            ReleaseCom(ref _pAudioMeter);
        }
        finally
        {
            ReleaseCom(ref pDev);
            ReleaseCom(ref pEnum);
        }
    }

    private void TryInitLoopback()
    {
        ReleaseLoopback();
        IntPtr pEnum = IntPtr.Zero;
        IntPtr pDev = IntPtr.Zero;
        IntPtr pClient = IntPtr.Zero;
        IntPtr pWfx = IntPtr.Zero;

        try
        {
            Guid clsid = ClsidMMDeviceEnumerator;
            Guid iidEnum = IidIMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, 23, ref iidEnum, out pEnum) != 0 || pEnum == IntPtr.Zero)
                return;

            IntPtr* enumVtbl = *(IntPtr**)pEnum;
            var getDefault = (delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>)enumVtbl[4];
            if (getDefault(pEnum, 0, 0, &pDev) != 0 || pDev == IntPtr.Zero)
                return;

            IntPtr* devVtbl = *(IntPtr**)pDev;
            var activate = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, IntPtr, IntPtr*, int>)devVtbl[3];
            Guid iidClient = IidIAudioClient;
            if (activate(pDev, &iidClient, 23, IntPtr.Zero, &pClient) != 0 || pClient == IntPtr.Zero)
                return;

            IntPtr* acVtbl = *(IntPtr**)pClient;
            var getMixFormat = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)acVtbl[8];
            if (getMixFormat(pClient, &pWfx) != 0 || pWfx == IntPtr.Zero)
                return;

            var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(pWfx);
            _loopbackChannels = Math.Max(1, (int)wfx.nChannels);
            _loopbackSampleRate = Math.Max(8000, (int)wfx.nSamplesPerSec);
            _loopbackBits = wfx.wBitsPerSample;
            _loopbackIsFloat = wfx.wFormatTag == 3 || (wfx.wFormatTag == 0xFFFE && wfx.wBitsPerSample == 32);

            var init = (delegate* unmanaged[Stdcall]<IntPtr, int, uint, long, long, IntPtr, IntPtr, int>)acVtbl[3];
            // AUDCLNT_SHAREMODE_SHARED = 0, AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000, 50ms buffer
            if (init(pClient, 0, 0x00020000u, 500000, 0, pWfx, IntPtr.Zero) != 0)
                return;

            var getService = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)acVtbl[14];
            Guid iidCap = IidIAudioCaptureClient;
            IntPtr pCap = IntPtr.Zero;
            if (getService(pClient, &iidCap, &pCap) != 0 || pCap == IntPtr.Zero)
                return;

            var start = (delegate* unmanaged[Stdcall]<IntPtr, int>)acVtbl[10];
            if (start(pClient) != 0)
            {
                Marshal.Release(pCap);
                return;
            }

            _pAudioClient = pClient;
            _pCaptureClient = pCap;
            pClient = IntPtr.Zero; // Ownership transferred
        }
        catch
        {
            ReleaseLoopback();
        }
        finally
        {
            if (pWfx != IntPtr.Zero) Marshal.FreeCoTaskMem(pWfx);
            ReleaseCom(ref pClient);
            ReleaseCom(ref pDev);
            ReleaseCom(ref pEnum);
        }
    }

    private void ReleaseLoopback()
    {
        ReleaseCom(ref _pCaptureClient);
        if (_pAudioClient != IntPtr.Zero)
        {
            try
            {
                IntPtr* acVtbl = *(IntPtr**)_pAudioClient;
                var stop = (delegate* unmanaged[Stdcall]<IntPtr, int>)acVtbl[11];
                stop(_pAudioClient);
            }
            catch { }
            ReleaseCom(ref _pAudioClient);
        }
    }

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.Release(ptr);
            ptr = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        ReleaseLoopback();
        ReleaseCom(ref _pAudioMeter);

        if (_pawnHandle != IntPtr.Zero && _fnPawnClose != null)
        {
            try { _fnPawnClose(_pawnHandle); } catch { }
            _pawnHandle = IntPtr.Zero;
        }
        if (_pawnLib != IntPtr.Zero)
        {
            NativeLibrary.Free(_pawnLib);
            _pawnLib = IntPtr.Zero;
        }

        if (_nvmlInitialized)
        {
            try { nvmlShutdown(); } catch { }
            _nvmlInitialized = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint gpu; public uint memory; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong total; public ulong free; public ulong used; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetName(IntPtr device, IntPtr name, uint length);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, IntPtr lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);
}
