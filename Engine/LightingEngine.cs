using System.Diagnostics;
using System.Runtime.InteropServices;
using MaxsunLight.Hardware;
using MaxsunLight.Models;
using MaxsunLight.Sensors;
using Microsoft.Win32;

namespace MaxsunLight.Engine;

/// <summary>
/// Real-time background RGB render engine driving MAXSUN B650M WinUSB + DDR5 ENE SMBus.
/// Supports unified Mirror/Relay/Independent topologies, 15 dynamic &amp; reactive modes,
/// LED endpoint calibration wizard, and color byte-order testing.
/// </summary>
public sealed class LightingEngine : IDisposable
{
    private readonly MotherboardWinUsbDriver _mbDriver = new();
    private readonly EneDramSmbusDriver _ramDriver = new();
    private readonly SystemSensorProvider _sensors = new();
    private readonly RawInputTracker _rawInput = new();
    private readonly object _cfgLock = new();

    private LightConfig _config;
    private Thread? _worker;
    private volatile bool _running;
    private volatile bool _suspended;
    private volatile bool _dirtyFrame = true;
    private volatile bool _uiVisible = true;
    private long _stabilizeUntilTick = Environment.TickCount64 + 8000;

    // Calibration & color-order probe state
    private volatile int _calibrationChannel; // 0 = off | 1 | 2
    private readonly object _probeLock = new();
    private RgbColor? _colorTestTarget;
    private long _colorTestExpireTicks;

    // Synchronized spatial StarrySky buckets (32 buckets shared identically across Mirror/Relay)
    private const int StarBuckets = 32;
    private readonly double[] _starPhase = new double[StarBuckets];
    private readonly RgbColor[] _starColor = new RgbColor[StarBuckets];

    // 1D Fire heat simulation buffer (64 cells)
    private const int FireCells = 64;
    private readonly double[] _fireHeat = new double[FireCells];
    private readonly Random _rng = new();

    // Random hue latches for Breathing / Meteor
    private int _lastBreathCycle = -1;
    private RgbColor _breathRandomColor = new(0, 229, 255);
    private int _lastMeteorCycle = -1;
    private RgbColor _meteorRandomColor = new(0, 229, 255);

    public MotherboardWinUsbDriver Motherboard => _mbDriver;
    public EneDramSmbusDriver Ram => _ramDriver;
    public SystemSensorProvider Sensors => _sensors;
    public RawInputTracker RawInput => _rawInput;
    public AudioSpectrumData LatestSpectrum { get; private set; }

    /// <summary>
    /// Invoked (~20 FPS when UI is visible) with ( stripPreview24, ram0Preview8, ram1Preview8 ).
    /// </summary>
    public event Action<RgbColor[], RgbColor[], RgbColor[]>? FramePreviewReady;

    /// <summary>
    /// Invoked when hardware status or telemetry updates.
    /// </summary>
    public event Action? StatusUpdated;

    public LightingEngine(LightConfig initialConfig)
    {
        _config = initialConfig;
        for (int i = 0; i < StarBuckets; i++)
        {
            _starPhase[i] = _rng.NextDouble() * Math.PI * 2.0;
            _starColor[i] = RgbColor.White;
        }
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public void SetUiVisible(bool visible) => _uiVisible = visible;

    public void SetLedCalibrationProbe(int? channelIndex)
    {
        _calibrationChannel = (channelIndex is 1 or 2) ? channelIndex.Value : 0;
        _dirtyFrame = true;
    }

    public int? ActiveCalibrationChannel => _calibrationChannel is 1 or 2 ? _calibrationChannel : null;

    public void TriggerColorOrderTest(RgbColor pureColor, int durationMs = 1800)
    {
        lock (_probeLock)
        {
            _colorTestTarget = pureColor;
            _colorTestExpireTicks = Environment.TickCount64 + durationMs;
        }
        _dirtyFrame = true;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        _mbDriver.Connect();
        _ramDriver.Connect();
        StatusUpdated?.Invoke();

        _worker = new Thread(RenderLoop)
        {
            Name = "MaxsunLight-RenderEngine",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _worker.Start();
    }

    public void ApplyConfig(Action<LightConfig> mutator, bool save = true)
    {
        lock (_cfgLock)
        {
            mutator(_config);
            if (save) _config.Save();
        }
        _dirtyFrame = true;
    }

    public LightConfig SnapshotConfig()
    {
        lock (_cfgLock)
        {
            return _config.Clone();
        }
    }

    public void ReconnectHardware()
    {
        _mbDriver.Connect();
        _ramDriver.Connect();
        _dirtyFrame = true;
        StatusUpdated?.Invoke();
    }

    public static string? DetectConflictingProcess()
    {
        string[] conflicts = ["MaxsunSyncService", "MaxsunSync2", "SignalRgb", "OpenRGB"];
        foreach (string name in conflicts)
        {
            try
            {
                if (Process.GetProcessesByName(name).Length > 0)
                    return name;
            }
            catch { }
        }
        return null;
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            _suspended = true;
        }
        else if (e.Mode == PowerModes.Resume)
        {
            Task.Run(async () =>
            {
                await Task.Delay(3500);
                _mbDriver.Connect();
                if (!_ramDriver.IsConnected) _ramDriver.Connect();
                else _ramDriver.ReinitializeDirectMode();
                _suspended = false;
                _stabilizeUntilTick = Environment.TickCount64 + 8000;
                _dirtyFrame = true;
                StatusUpdated?.Invoke();
            });
        }
    }

    private void RenderLoop()
    {
        // Initialize COM MTA on the worker thread so WASAPI loopback works reliably
        int coHr = CoInitializeEx(IntPtr.Zero, 0);
        try
        {
            var sw = Stopwatch.StartNew();
            long lastReconnectMs = 0;
            long lastPreviewMs = 0;
            long lastStatusMs = 0;
            long lastStaticPushMs = 0;

            RgbColor[] ch1Buf  = new RgbColor[128];
            RgbColor[] ch2Buf  = new RgbColor[128];
            RgbColor[] z5Buf   = new RgbColor[6];
            RgbColor[] ram0Buf = new RgbColor[8];
            RgbColor[] ram1Buf = new RgbColor[8];
            RgbColor[] zero128 = new RgbColor[128];
            RgbColor[] zero8   = new RgbColor[8];
            RgbColor[] zero6   = new RgbColor[6];

            while (_running)
            {
                if (_suspended)
                {
                    Thread.Sleep(250);
                    continue;
                }

                long nowMs = sw.ElapsedMilliseconds;
                var cfg = SnapshotConfig();

                if (nowMs - lastStatusMs >= 1500)
                {
                    _sensors.UpdateTelemetryIfDue();
                    StatusUpdated?.Invoke();
                    lastStatusMs = nowMs;
                }

                if ((!_mbDriver.IsConnected || !_ramDriver.IsConnected) && nowMs - lastReconnectMs >= 3500)
                {
                    bool changed = false;
                    if (!_mbDriver.IsConnected && _mbDriver.Connect()) changed = true;
                    if (!_ramDriver.IsConnected && _ramDriver.Connect()) changed = true;
                    if (changed)
                    {
                        _dirtyFrame = true;
                        StatusUpdated?.Invoke();
                    }
                    lastReconnectMs = nowMs;
                }

                RgbColor? colorProbe = null;
                lock (_probeLock)
                {
                    if (_colorTestTarget.HasValue)
                    {
                        if (Environment.TickCount64 <= _colorTestExpireTicks)
                            colorProbe = _colorTestTarget.Value;
                        else
                            _colorTestTarget = null;
                    }
                }

                int rawCalib = _calibrationChannel;
                int? calibCh = rawCalib is 1 or 2 ? rawCalib : null;
                bool isStaticOrOff = !colorProbe.HasValue && !calibCh.HasValue &&
                                     (!cfg.LightsEnabled || cfg.Brightness == 0 || cfg.Effect == EffectKind.Static);

                long staticIntervalMs = Environment.TickCount64 < _stabilizeUntilTick ? 1200 : 2500;
                if (isStaticOrOff && !_dirtyFrame && (nowMs - lastStaticPushMs < staticIntervalMs))
                {
                    Thread.Sleep(45);
                    continue;
                }

                _dirtyFrame = false;
                lastStaticPushMs = nowMs;

                int n1 = Math.Clamp(cfg.Channel1LedCount, 1, 128);
                int n2 = Math.Clamp(cfg.Channel2LedCount, 1, 128);
                double tSec = sw.Elapsed.TotalSeconds;

                RgbColor accent12V;
                if (colorProbe.HasValue)
                {
                    RgbColor pCol = colorProbe.Value;
                    ch1Buf.AsSpan(0, n1).Fill(pCol);
                    ch2Buf.AsSpan(0, n2).Fill(pCol);
                    z5Buf.AsSpan().Fill(pCol);
                    ram0Buf.AsSpan().Fill(pCol);
                    ram1Buf.AsSpan().Fill(pCol);
                    accent12V = pCol;
                }
                else if (calibCh.HasValue)
                {
                    RenderCalibrationProbe(calibCh.Value, tSec, ch1Buf.AsSpan(0, n1), ch2Buf.AsSpan(0, n2), z5Buf, ram0Buf, ram1Buf, out accent12V);
                }
                else
                {
                    ComputeEffectFrame(cfg, tSec, ch1Buf.AsSpan(0, n1), ch2Buf.AsSpan(0, n2), z5Buf, ram0Buf, ram1Buf, out accent12V);
                }

                // Push to Motherboard with configured byte order (default RBG)
                if (_mbDriver.IsConnected)
                {
                    if (colorProbe.HasValue || calibCh.HasValue || (cfg.LightsEnabled && cfg.MotherboardEnabled && cfg.Brightness > 0))
                    {
                        _mbDriver.WriteFrame(ch1Buf.AsSpan(0, n1), ch2Buf.AsSpan(0, n2), accent12V, z5Buf, cfg.MotherboardColorOrder);
                    }
                    else
                    {
                        _mbDriver.WriteFrame(zero128.AsSpan(0, n1), zero128.AsSpan(0, n2), RgbColor.Black, zero6, cfg.MotherboardColorOrder);
                    }
                }

                // Push to DDR5 RAM
                if (_ramDriver.IsConnected)
                {
                    if (colorProbe.HasValue || (cfg.LightsEnabled && cfg.RamEnabled && cfg.Brightness > 0))
                    {
                        _ramDriver.WriteFrame(ram0Buf, ram1Buf);
                    }
                    else
                    {
                        _ramDriver.WriteFrame(zero8, zero8);
                    }
                }

                // Update UI preview bar (~20 FPS when window visible)
                if (_uiVisible && FramePreviewReady != null && (nowMs - lastPreviewMs >= 48))
                {
                    lastPreviewMs = nowMs;
                    var strip24 = new RgbColor[24];
                    for (int i = 0; i < 24; i++)
                    {
                        bool mbOn = colorProbe.HasValue || calibCh.HasValue || (cfg.LightsEnabled && cfg.MotherboardEnabled && cfg.Brightness > 0);
                        strip24[i] = mbOn ? ch1Buf[(i * n1) / 24] : new RgbColor(218, 220, 224);
                    }

                    var r0 = new RgbColor[8];
                    var r1 = new RgbColor[8];
                    for (int i = 0; i < 8; i++)
                    {
                        bool ramOn = colorProbe.HasValue || (cfg.LightsEnabled && cfg.RamEnabled && cfg.Brightness > 0);
                        r0[i] = ramOn ? ram0Buf[i] : new RgbColor(218, 220, 224);
                        r1[i] = ramOn ? ram1Buf[i] : new RgbColor(218, 220, 224);
                    }

                    FramePreviewReady.Invoke(strip24, r0, r1);
                }

                long elapsedFrame = sw.ElapsedMilliseconds - nowMs;
                int sleepMs = (int)Math.Max(4, 31 - elapsedFrame);
                Thread.Sleep(sleepMs);
            }
        }
        finally
        {
            if (coHr is 0 or 1)
                CoUninitialize();
        }
    }

    private static void RenderCalibrationProbe(
        int channelIndex,
        double tSec,
        Span<RgbColor> ch1,
        Span<RgbColor> ch2,
        Span<RgbColor> z5,
        Span<RgbColor> ram0,
        Span<RgbColor> ram1,
        out RgbColor accent12V)
    {
        var guideBlue = new RgbColor(0, 35, 95);
        bool blinkWhite = ((int)(tSec * 2.5) % 2) == 0;
        var endpoint = blinkWhite ? RgbColor.White : new RgbColor(255, 30, 0);

        ch1.Clear();
        ch2.Clear();
        z5.Clear();
        ram0.Fill(guideBlue);
        ram1.Fill(guideBlue);
        accent12V = RgbColor.Black;

        Span<RgbColor> target = channelIndex == 1 ? ch1 : ch2;
        if (target.Length == 1)
        {
            target[0] = endpoint;
        }
        else if (target.Length > 1)
        {
            target[..^1].Fill(guideBlue);
            target[^1] = endpoint;
        }
    }

    private void ComputeEffectFrame(
        LightConfig cfg,
        double t,
        Span<RgbColor> ch1,
        Span<RgbColor> ch2,
        Span<RgbColor> z5,
        Span<RgbColor> ram0,
        Span<RgbColor> ram1,
        out RgbColor accent12V)
    {
        if (!cfg.LightsEnabled || cfg.Brightness <= 0)
        {
            ch1.Clear(); ch2.Clear(); z5.Clear(); ram0.Clear(); ram1.Clear();
            accent12V = RgbColor.Black;
            return;
        }

        double bri = cfg.Brightness / 100.0;
        double spd = 0.25 + (cfg.Speed / 100.0) * 2.75;
        double shape = Math.Clamp(cfg.DensityOrLength / 100.0, 0.05, 1.0);
        double dirSign = cfg.Direction == EffectDirection.Reverse ? -1.0 : 1.0;

        RgbColor c1 = cfg.GetPrimary();
        RgbColor c2 = cfg.GetSecondary();
        RgbColor customBg = cfg.UseBackgroundColor ? cfg.GetBackground() : RgbColor.Black;

        switch (cfg.Effect)
        {
            case EffectKind.Static:
            {
                RgbColor col = c1.Scale(bri);
                RgbColor ramCol = cfg.SyncMode == SyncTopology.IndependentRam ? c2.Scale(bri) : col;
                ch1.Fill(col); ch2.Fill(col); z5.Fill(col);
                ram0.Fill(ramCol); ram1.Fill(ramCol);
                accent12V = col;
                break;
            }

            case EffectKind.Breathing:
            {
                double phase = t * spd * 1.4;
                int cycleIdx = (int)Math.Floor(phase / (Math.PI * 2.0));
                if (cfg.RandomColors && cycleIdx != _lastBreathCycle)
                {
                    _lastBreathCycle = cycleIdx;
                    _breathRandomColor = RgbColor.FromHsv(_rng.NextDouble() * 360.0, 0.92, 1.0);
                }

                double breath = Math.Pow(0.5 - 0.5 * Math.Cos(phase), 1.35);
                RgbColor activeColor = cfg.RandomColors
                    ? _breathRandomColor
                    : (cfg.PaletteIndex > 0
                        ? ColorPalettes.Sample(cfg.PaletteIndex, c1, c2, (cycleIdx % 7) / 7.0)
                        : ((cycleIdx % 2 == 1) ? c2 : c1));

                RgbColor floorCol = cfg.UseBackgroundColor ? customBg.Scale(bri * 0.45) : activeColor.Scale(bri * 0.04);
                RgbColor col = RgbColor.Lerp(floorCol, activeColor.Scale(bri), breath);
                RgbColor ramCol = cfg.SyncMode == SyncTopology.IndependentRam ? c2.Scale(bri * (0.1 + 0.9 * breath)) : col;

                ch1.Fill(col); ch2.Fill(col); z5.Fill(col);
                ram0.Fill(ramCol); ram1.Fill(ramCol);
                accent12V = col;
                break;
            }

            case EffectKind.ColorCycle:
            {
                int pal = cfg.PaletteIndex == 0 ? 1 : cfg.PaletteIndex;
                double p = (t * spd * 0.16 * dirSign) % 1.0;
                if (p < 0) p += 1.0;
                RgbColor col = ColorPalettes.Sample(pal, c1, c2, p).Scale(bri);
                RgbColor ramCol = cfg.SyncMode == SyncTopology.IndependentRam ? c2.Scale(bri) : col;

                ch1.Fill(col); ch2.Fill(col); z5.Fill(col);
                ram0.Fill(ramCol); ram1.Fill(ramCol);
                accent12V = col;
                break;
            }

            case EffectKind.DualAurora:
            {
                double spread = 0.5 + shape * 1.8;
                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double p = ApplyDirection(pos, cfg.Direction) * spread - t * spd * 0.28 * dirSign;
                    return ColorPalettes.Sample(cfg.PaletteIndex, c1, c2, p).Scale(bri);
                });
                accent12V = ColorPalettes.Sample(cfg.PaletteIndex, c1, c2, -t * spd * 0.28 * dirSign).Scale(bri);
                break;
            }

            case EffectKind.Fire:
            {
                UpdateFireBuffer(spd, shape);
                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double dPos = cfg.Direction == EffectDirection.Reverse ? (1.0 - pos)
                        : (cfg.Direction == EffectDirection.CenterOrBounce ? Math.Abs(pos - 0.5) * 2.0 : pos);
                    double fIdx = Math.Clamp(dPos * (FireCells - 1), 0.0, FireCells - 1);
                    int i0 = (int)fIdx;
                    int i1 = Math.Min(i0 + 1, FireCells - 1);
                    double heat = _fireHeat[i0] + (_fireHeat[i1] - _fireHeat[i0]) * (fIdx - i0);

                    RgbColor cLow = cfg.UseBackgroundColor ? customBg : new RgbColor(20, 4, 0);
                    RgbColor cMid = cfg.PaletteIndex == 0 ? c2 : new RgbColor(220, 40, 0);
                    RgbColor cTip = cfg.PaletteIndex == 0 ? c1 : new RgbColor(255, 195, 25);

                    RgbColor col = heat < 0.45
                        ? RgbColor.Lerp(cLow, cMid, heat / 0.45)
                        : (heat < 0.82
                            ? RgbColor.Lerp(cMid, cTip, (heat - 0.45) / 0.37)
                            : RgbColor.Lerp(cTip, RgbColor.White, (heat - 0.82) / 0.18));
                    return col.Scale(bri);
                });
                accent12V = new RgbColor(255, 90, 10).Scale(bri * (0.6 + 0.4 * _fireHeat[0]));
                break;
            }

            case EffectKind.RainbowFlow:
            {
                int pal = cfg.PaletteIndex == 0 ? 1 : cfg.PaletteIndex;
                double cycles = 0.35 + shape * 2.4;
                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double p = ApplyDirection(pos, cfg.Direction) * cycles - t * spd * 0.30 * dirSign;
                    return ColorPalettes.Sample(pal, c1, c2, p).Scale(bri);
                });
                accent12V = ColorPalettes.Sample(pal, c1, c2, -t * spd * 0.30 * dirSign).Scale(bri);
                break;
            }

            case EffectKind.OceanWave:
            {
                double freq = 1.0 + shape * 2.5;
                RgbColor baseTrough = cfg.UseBackgroundColor ? customBg : c2;
                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double dp = ApplyDirection(pos, cfg.Direction);
                    double w1 = Math.Sin(dp * Math.PI * 2.0 * freq - t * spd * 2.6 * dirSign);
                    double w2 = Math.Sin(dp * Math.PI * 1.5 * freq + t * spd * 1.4 * dirSign);
                    double mix = Math.Clamp(0.5 + 0.30 * w1 + 0.20 * w2, 0.0, 1.0);
                    double crest = Math.Pow(Math.Max(0.0, w1), 3.0) * 0.35;
                    RgbColor waveCol = cfg.PaletteIndex > 0
                        ? ColorPalettes.Sample(cfg.PaletteIndex, c1, c2, dp - t * spd * 0.15 * dirSign)
                        : RgbColor.Lerp(baseTrough, c1, mix);
                    return RgbColor.Lerp(waveCol, RgbColor.White, crest).Scale(bri);
                });
                accent12V = RgbColor.Lerp(baseTrough, c1, 0.5 + 0.5 * Math.Sin(t * spd * 1.8)).Scale(bri);
                break;
            }

            case EffectKind.Meteor:
            {
                double rawPhase = t * spd * 0.52;
                int mCycle = (int)Math.Floor(rawPhase);
                if (cfg.RandomColors && mCycle != _lastMeteorCycle)
                {
                    _lastMeteorCycle = mCycle;
                    _meteorRandomColor = RgbColor.FromHsv(_rng.NextDouble() * 360.0, 0.92, 1.0);
                }

                double frac = rawPhase - mCycle;
                double head;
                double sweepDir;
                if (cfg.Direction == EffectDirection.CenterOrBounce)
                {
                    bool goingBack = (mCycle % 2) == 1;
                    head = goingBack ? (1.0 - frac) : frac;
                    sweepDir = goingBack ? -1.0 : 1.0;
                }
                else if (cfg.Direction == EffectDirection.Reverse)
                {
                    head = 1.0 - frac;
                    sweepDir = -1.0;
                }
                else
                {
                    head = frac;
                    sweepDir = 1.0;
                }

                double tailLen = 0.14 + shape * 0.55;
                RgbColor meteorCol = cfg.RandomColors ? _meteorRandomColor : c1;
                RgbColor bg = cfg.UseBackgroundColor ? customBg.Scale(0.35) : c2.Scale(0.05);

                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double dist = sweepDir > 0 ? (head - pos) : (pos - head);
                    if (cfg.Direction != EffectDirection.CenterOrBounce && dist < 0)
                        dist += 1.0;

                    if (dist >= 0 && dist < tailLen)
                    {
                        double intensity = Math.Pow(1.0 - dist / tailLen, 2.2);
                        RgbColor tip = RgbColor.Lerp(RgbColor.White, meteorCol, Math.Min(1.0, dist * 5.0));
                        return RgbColor.Lerp(bg, tip, intensity).Scale(bri);
                    }
                    return bg.Scale(bri);
                });
                accent12V = meteorCol.Scale(bri * 0.65);
                break;
            }

            case EffectKind.StarrySky:
            {
                double densityThreshold = 0.08 + shape * 0.85;
                for (int i = 0; i < StarBuckets; i++)
                {
                    _starPhase[i] += 0.045 * spd * (0.45 + (i % 5) * 0.22);
                    if (_starPhase[i] > Math.PI * 2.0)
                    {
                        _starPhase[i] -= Math.PI * 2.0;
                        bool activeStar = _rng.NextDouble() < densityThreshold;
                        if (!activeStar)
                        {
                            _starColor[i] = RgbColor.Black;
                        }
                        else if (cfg.RandomColors)
                        {
                            _starColor[i] = RgbColor.FromHsv(_rng.NextDouble() * 360.0, 0.88, 1.0);
                        }
                        else if (cfg.PaletteIndex > 0)
                        {
                            _starColor[i] = ColorPalettes.Sample(cfg.PaletteIndex, c1, c2, _rng.NextDouble());
                        }
                        else
                        {
                            _starColor[i] = _rng.NextDouble() < 0.55 ? c1 : RgbColor.White;
                        }
                    }
                }

                RgbColor skyBg = (cfg.UseBackgroundColor ? customBg : c2.Scale(0.12)).Scale(bri);
                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    int b = Math.Clamp((int)(pos * (StarBuckets - 1)), 0, StarBuckets - 1);
                    double tw = Math.Max(0.0, Math.Sin(_starPhase[b]));
                    double glow = Math.Pow(tw, 3.8);
                    return RgbColor.Lerp(skyBg, _starColor[b].Scale(bri), glow);
                });
                accent12V = skyBg;
                break;
            }

            case EffectKind.Scanner:
            {
                double cycle = t * spd * 0.72;
                double tri = 1.0 - Math.Abs((cycle % 2.0) - 1.0); // smooth 0 -> 1 -> 0
                double sigma = 0.035 + shape * 0.14;
                RgbColor bg = cfg.UseBackgroundColor ? customBg.Scale(0.35) : c2.Scale(0.05);
                RgbColor beamCol = cfg.RandomColors
                    ? ColorPalettes.Sample(1, c1, c2, t * 0.12)
                    : c1;

                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double d;
                    if (cfg.Direction == EffectDirection.CenterOrBounce)
                    {
                        double pSym = Math.Abs(pos - 0.5) * 2.0; // dual mirrored beams
                        d = Math.Abs(pSym - tri);
                    }
                    else
                    {
                        double headPos = cfg.Direction == EffectDirection.Reverse ? (1.0 - tri) : tri;
                        d = Math.Abs(pos - headPos);
                    }

                    double intensity = Math.Exp(-(d * d) / (2.0 * sigma * sigma));
                    RgbColor hot = RgbColor.Lerp(beamCol, RgbColor.White, intensity * 0.45);
                    return RgbColor.Lerp(bg, hot, intensity).Scale(bri);
                });
                accent12V = beamCol.Scale(bri * 0.7);
                break;
            }

            case EffectKind.ColorStack:
            {
                const int slots = 8;
                double stepRate = t * spd * 2.4;
                int totalBlocks = slots * (slots + 1) / 2;
                int cycleSlot = ((int)Math.Floor(stepRate)) % (totalBlocks + 6);
                RgbColor bg = cfg.UseBackgroundColor ? customBg.Scale(0.35) : c2.Scale(0.06);

                // Compute filled count & sliding head position
                int locked = 0;
                int accum = 0;
                int activeSlot = -1;
                double runnerPos = 0;
                int sIdx = 0;
                while (sIdx < slots)
                {
                    int travelSteps = slots - sIdx;
                    if (cycleSlot < accum + travelSteps)
                    {
                        activeSlot = sIdx;
                        double localStep = cycleSlot - accum + (stepRate - Math.Floor(stepRate));
                        runnerPos = Math.Clamp(1.0 - localStep / slots, 0.0, 1.0);
                        break;
                    }
                    accum += travelSteps;
                    locked++;
                    sIdx++;
                }

                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double p = cfg.Direction == EffectDirection.Reverse ? (1.0 - pos) : pos;
                    double lockedLimit = locked / (double)slots;
                    if (p < lockedLimit)
                    {
                        double colorT = cfg.PaletteIndex > 0 ? p : Math.Floor(p * slots) / slots;
                        return ColorPalettes.Sample(cfg.PaletteIndex == 0 ? 1 : cfg.PaletteIndex, c1, c2, colorT).Scale(bri);
                    }
                    if (activeSlot >= 0 && Math.Abs(p - runnerPos) < (0.55 / slots))
                    {
                        return ColorPalettes.Sample(cfg.PaletteIndex == 0 ? 1 : cfg.PaletteIndex, c1, c2, activeSlot / (double)slots).Scale(bri);
                    }
                    return bg.Scale(bri);
                });
                accent12V = c1.Scale(bri * 0.7);
                break;
            }

            case EffectKind.SmartMonitor:
            {
                double val = _sensors.GetMetricValue(cfg.MonitorSource);
                double lo = cfg.ThresholdLow;
                double hi = Math.Max(lo + 5.0, cfg.ThresholdHigh);
                double ratio = Math.Clamp((val - lo) / (hi - lo), 0.0, 1.0);

                RgbColor cLow = cfg.GetLowColor();
                RgbColor cMid = cfg.GetMidColor();
                RgbColor cHigh = cfg.GetHighColor();
                RgbColor activeCol = ratio < 0.5
                    ? RgbColor.Lerp(cLow, cMid, ratio * 2.0)
                    : RgbColor.Lerp(cMid, cHigh, (ratio - 0.5) * 2.0);

                if (cfg.MonitorStyle == MonitorDisplayStyle.ProgressBar)
                {
                    // Display ratio as a clean unified level bar (0..1) on both Motherboard and RAM
                    double clampedRatio = Math.Max(0.08, ratio);
                    RgbColor barBg = (cfg.UseBackgroundColor ? customBg : cLow.Scale(0.10)).Scale(bri);
                    MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                    {
                        double p = cfg.Direction == EffectDirection.Reverse ? (1.0 - pos) : pos;
                        if (p <= clampedRatio)
                        {
                            double localT = Math.Clamp(p, 0.0, 1.0);
                            RgbColor seg = localT < 0.5
                                ? RgbColor.Lerp(cLow, cMid, localT * 2.0)
                                : RgbColor.Lerp(cMid, cHigh, (localT - 0.5) * 2.0);
                            return seg.Scale(bri);
                        }
                        return barBg;
                    });
                    accent12V = activeCol.Scale(bri);
                }
                else
                {
                    double pulse = 0.88 + 0.12 * Math.Sin(t * (ratio > 0.75 ? 4.5 : 1.6));
                    MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                    {
                        double shimmer = 0.90 + 0.10 * Math.Sin(pos * Math.PI * 2.0 - t * 2.0);
                        return activeCol.Scale(bri * pulse * shimmer);
                    });
                    accent12V = activeCol.Scale(bri * pulse);
                }
                break;
            }

            case EffectKind.MusicReactive:
            {
                var spec = _sensors.SampleAudioSpectrum(cfg.AudioGain / 100.0);
                LatestSpectrum = spec;

                RgbColor cBass = cfg.GetBassColor();
                RgbColor cMid = cfg.GetAudioMidColor();
                RgbColor cTreble = cfg.GetTrebleColor();
                RgbColor bg = (cfg.UseBackgroundColor ? customBg : cTreble.Scale(0.08)).Scale(bri);
                double energy = (spec.Left + spec.Right) * 0.5;

                switch (cfg.MusicMode)
                {
                    case MusicReactiveStyle.TriBandSpectrum:
                    {
                        MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                        {
                            double d = Math.Abs(pos - 0.5) * 2.0; // 0 center (Bass) -> 0.5 Mid -> 1.0 outer (Treble)
                            if (d < 0.35)
                            {
                                double k = Math.Clamp(spec.Bass * 1.15 - d * 1.2, 0.0, 1.0);
                                return RgbColor.Lerp(bg, cBass.Scale(bri), k);
                            }
                            if (d < 0.72)
                            {
                                double k = Math.Clamp(spec.Mid * 1.2 - (d - 0.35) * 1.3, 0.0, 1.0);
                                return RgbColor.Lerp(bg, cMid.Scale(bri), k);
                            }
                            double kt = Math.Clamp(spec.Treble * 1.25 - (d - 0.72) * 1.5, 0.0, 1.0);
                            return RgbColor.Lerp(bg, cTreble.Scale(bri), kt);
                        });
                        accent12V = RgbColor.Lerp(cBass, cMid, spec.Mid).Scale(bri * Math.Max(0.15, energy));
                        break;
                    }

                    case MusicReactiveStyle.SingleBar:
                    {
                        MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                        {
                            double p = cfg.Direction == EffectDirection.Reverse ? (1.0 - pos) : pos;
                            if (p <= energy)
                            {
                                double grad = p / Math.Max(0.05, energy);
                                RgbColor bar = RgbColor.Lerp(c1, c2, grad);
                                if (spec.Beat > 0.65 && grad > 0.78)
                                    bar = RgbColor.Lerp(bar, RgbColor.White, (spec.Beat - 0.65) * 2.0);
                                return bar.Scale(bri);
                            }
                            return bg;
                        });
                        accent12V = RgbColor.Lerp(c2, c1, energy).Scale(bri * Math.Max(0.15, energy));
                        break;
                    }

                    case MusicReactiveStyle.BeatFlash:
                    {
                        double flash = Math.Clamp(0.08 + Math.Max(spec.Bass, spec.Beat) * 0.92, 0.0, 1.0);
                        RgbColor col = RgbColor.Lerp(c2, c1, spec.Mid).Scale(bri * flash);
                        if (spec.Beat > 0.72)
                            col = RgbColor.Lerp(col, RgbColor.White.Scale(bri), (spec.Beat - 0.72) * 1.8);
                        ch1.Fill(col); ch2.Fill(col); z5.Fill(col);
                        RgbColor ramCol = cfg.SyncMode == SyncTopology.IndependentRam ? c2.Scale(bri * flash) : col;
                        ram0.Fill(ramCol); ram1.Fill(ramCol);
                        accent12V = col;
                        break;
                    }

                    case MusicReactiveStyle.CenterSymmetric:
                    default:
                    {
                        // Unified center-symmetric VU bar across BOTH motherboard and RAM so they pulse together!
                        MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                        {
                            double dist = Math.Abs(pos - 0.5) * 2.0;
                            if (dist <= energy)
                            {
                                double grad = dist / Math.Max(0.05, energy);
                                RgbColor bar = RgbColor.Lerp(c1, c2, grad);
                                if (spec.Beat > 0.65 && grad > 0.78)
                                    bar = RgbColor.Lerp(bar, RgbColor.White, (spec.Beat - 0.65) * 2.0);
                                return bar.Scale(bri);
                            }
                            double edge = Math.Max(0.0, 1.0 - (dist - energy) * 8.0);
                            return RgbColor.Lerp(bg, c2.Scale(bri * 0.55), edge);
                        });
                        accent12V = RgbColor.Lerp(c2, c1, energy).Scale(bri * Math.Max(0.15, energy));
                        break;
                    }
                }
                break;
            }

            case EffectKind.ScreenAmbilight:
            {
                var zones = _sensors.SampleScreenZones(
                    cfg.ScreenRegion,
                    cfg.ScreenSaturation / 100.0,
                    cfg.ScreenMinFloor / 100.0,
                    cfg.Speed / 100.0);

                int zLen = zones.Length;
                MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                {
                    double p = cfg.Direction == EffectDirection.Reverse ? (1.0 - pos) : pos;
                    double f = p * (zLen - 1);
                    int idx = Math.Clamp((int)f, 0, zLen - 1);
                    int next = Math.Min(idx + 1, zLen - 1);
                    return RgbColor.Lerp(zones[idx], zones[next], f - idx).Scale(bri);
                });
                accent12V = zones[zLen / 2].Scale(bri);
                break;
            }

            case EffectKind.InputReactive:
            {
                Span<RawInputTracker.InputPulse> pulses = stackalloc RawInputTracker.InputPulse[16];
                int pCount = _rawInput.SampleActivePulses(cfg.InputSource, pulses, out double heat);
                RgbColor bg = (cfg.UseBackgroundColor ? customBg : c2.Scale(0.08)).Scale(bri);

                if (cfg.InputStyle == InputReactiveStyle.TypingHeat)
                {
                    RgbColor heatCol = heat < 0.5
                        ? RgbColor.Lerp(c2, c1, heat * 2.0)
                        : RgbColor.Lerp(c1, RgbColor.White, (heat - 0.5) * 1.5);
                    RgbColor outCol = RgbColor.Lerp(bg, heatCol.Scale(bri), Math.Clamp(0.12 + heat * 0.88, 0.0, 1.0));
                    ch1.Fill(outCol); ch2.Fill(outCol); z5.Fill(outCol);
                    RgbColor ramCol = cfg.SyncMode == SyncTopology.IndependentRam ? c2.Scale(bri) : outCol;
                    ram0.Fill(ramCol); ram1.Fill(ramCol);
                    accent12V = outCol;
                }
                else if (cfg.InputStyle == InputReactiveStyle.FullFlash)
                {
                    RgbColor acc = bg;
                    for (int k = 0; k < pCount; k++)
                    {
                        double decay = Math.Exp(-pulses[k].AgeSec * (2.5 + spd * 1.8));
                        RgbColor pCol = cfg.RandomColors ? RgbColor.FromHsv(pulses[k].RandomHue, 0.92, 1.0) : c1;
                        acc = RgbColor.AddClamped(acc, pCol.Scale(bri * decay));
                    }
                    ch1.Fill(acc); ch2.Fill(acc); z5.Fill(acc);
                    RgbColor ramCol = cfg.SyncMode == SyncTopology.IndependentRam ? c2.Scale(bri) : acc;
                    ram0.Fill(ramCol); ram1.Fill(ramCol);
                    accent12V = acc;
                }
                else
                {
                    double waveSpeed = 0.65 + spd * 0.85;
                    var pulseCopy = pulses[..pCount].ToArray();
                    MapDevices(cfg, ch1, ch2, z5, ram0, ram1, bri, pos =>
                    {
                        RgbColor acc = bg;
                        for (int k = 0; k < pulseCopy.Length; k++)
                        {
                            var ev = pulseCopy[k];
                            double radius = ev.AgeSec * waveSpeed;
                            double ringDist = Math.Abs(Math.Abs(pos - ev.Origin01) - radius);
                            if (ringDist < 0.14)
                            {
                                double ringGlow = (1.0 - ringDist / 0.14) * Math.Exp(-ev.AgeSec * 2.0);
                                RgbColor pCol = cfg.RandomColors ? RgbColor.FromHsv(ev.RandomHue, 0.92, 1.0) : c1;
                                acc = RgbColor.AddClamped(acc, pCol.Scale(bri * ringGlow));
                            }
                        }
                        return acc;
                    });
                    accent12V = pCount > 0 ? c1.Scale(bri * Math.Exp(-pulses[0].AgeSec * 2.5)) : bg;
                }
                break;
            }

            default:
                accent12V = c1.Scale(bri);
                break;
        }
    }

    /// <summary>
    /// Maps normalized [0..1] effect evaluator across Motherboard &amp; RAM using the chosen SyncTopology.
    /// Mirror mode uses identical 0..1 coordinates with ZERO phase offset so motherboard and RAM stay 100% synced.
    /// </summary>
    private static void MapDevices(
        LightConfig cfg,
        Span<RgbColor> ch1,
        Span<RgbColor> ch2,
        Span<RgbColor> z5,
        Span<RgbColor> ram0,
        Span<RgbColor> ram1,
        double bri,
        Func<double, RgbColor> sampler)
    {
        if (cfg.SyncMode == SyncTopology.Relay)
        {
            int total = Math.Max(2, ch1.Length + ram0.Length + ram1.Length + ch2.Length);
            int idx = 0;

            for (int i = 0; i < ch1.Length; i++)
                ch1[i] = sampler((idx++) / (double)(total - 1));

            for (int i = 0; i < ram0.Length; i++)
                ram0[i] = sampler((idx++) / (double)(total - 1));

            for (int i = 0; i < ram1.Length; i++)
                ram1[i] = sampler((idx++) / (double)(total - 1));

            for (int i = 0; i < ch2.Length; i++)
                ch2[i] = sampler((idx++) / (double)(total - 1));

            for (int i = 0; i < z5.Length; i++)
                z5[i] = sampler(z5.Length > 1 ? i / (double)(z5.Length - 1) : 0.0);
        }
        else
        {
            for (int i = 0; i < ch1.Length; i++)
                ch1[i] = sampler(ch1.Length > 1 ? i / (double)(ch1.Length - 1) : 0.0);

            for (int i = 0; i < ch2.Length; i++)
                ch2[i] = sampler(ch2.Length > 1 ? i / (double)(ch2.Length - 1) : 0.0);

            for (int i = 0; i < z5.Length; i++)
                z5[i] = sampler(z5.Length > 1 ? i / (double)(z5.Length - 1) : 0.0);

            if (cfg.SyncMode == SyncTopology.IndependentRam)
            {
                RgbColor ramStatic = cfg.GetSecondary().Scale(bri);
                ram0.Fill(ramStatic);
                ram1.Fill(ramStatic);
            }
            else
            {
                for (int i = 0; i < ram0.Length; i++)
                {
                    RgbColor c = sampler(ram0.Length > 1 ? i / (double)(ram0.Length - 1) : 0.0);
                    ram0[i] = c;
                    if (i < ram1.Length) ram1[i] = c;
                }
            }
        }
    }

    private static double ApplyDirection(double pos, EffectDirection dir) => dir switch
    {
        EffectDirection.Reverse        => 1.0 - pos,
        EffectDirection.CenterOrBounce => Math.Abs(pos - 0.5) * 2.0,
        _                              => pos
    };

    private void UpdateFireBuffer(double spd, double shape)
    {
        double cooling = 0.04 + (1.0 - shape) * 0.09;
        for (int i = 0; i < FireCells; i++)
        {
            _fireHeat[i] = Math.Max(0.0, _fireHeat[i] - cooling * _rng.NextDouble() * (0.4 + spd * 0.4));
        }

        for (int i = FireCells - 1; i >= 2; i--)
        {
            _fireHeat[i] = (_fireHeat[i - 1] + _fireHeat[i - 2] * 2.0) / 3.0;
        }

        if (_rng.NextDouble() < 0.72)
        {
            int sparkIdx = _rng.Next(0, Math.Min(6, FireCells));
            _fireHeat[sparkIdx] = Math.Min(1.0, _fireHeat[sparkIdx] + 0.55 + _rng.NextDouble() * 0.45);
        }
    }

    public void Stop(bool turnOffLights)
    {
        _running = false;
        _worker?.Join(1200);
        _worker = null;

        if (turnOffLights)
        {
            try { _mbDriver.TurnOffAll(); } catch { }
            try { _ramDriver.TurnOffAll(); } catch { }
        }
    }

    public void Dispose()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        var cfg = SnapshotConfig();
        Stop(cfg.TurnOffOnExit);
        _rawInput.Dispose();
        _mbDriver.Dispose();
        _ramDriver.Dispose();
        _sensors.Dispose();
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();
}
