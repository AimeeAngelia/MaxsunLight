using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaxsunLight.Models;

public enum ColorByteOrder
{
    RBG = 0,
    RGB = 1,
    GRB = 2,
    BGR = 3
}

public enum SyncTopology
{
    Mirror = 0,
    Relay = 1,
    IndependentRam = 2
}

public enum EffectKind
{
    // Group 0: 基础氛围
    Static,
    Breathing,
    ColorCycle,
    DualAurora,
    Fire,
    // Group 1: 动态流光
    RainbowFlow,
    OceanWave,
    Meteor,
    StarrySky,
    Scanner,
    ColorStack,
    // Group 2: 智能联动
    SmartMonitor,
    MusicReactive,
    ScreenAmbilight,
    InputReactive
}

public enum EffectDirection
{
    Forward = 0,
    Reverse = 1,
    CenterOrBounce = 2
}

public enum MonitorSourceKind
{
    GpuTemp = 0,
    GpuLoad = 1,
    GpuVram = 2,
    CpuLoad = 3,
    SystemRam = 4,
    CpuTemp = 5
}

public enum MonitorDisplayStyle
{
    SmoothColor = 0,
    ProgressBar = 1
}

public enum MusicReactiveStyle
{
    CenterSymmetric = 0,
    SingleBar = 1,
    TriBandSpectrum = 2,
    BeatFlash = 3
}

public enum ScreenSampleRegion
{
    FullScreen = 0,
    Edges = 1,
    CinemaTopBottom = 2,
    CenterFocus = 3
}

public enum InputTriggerSource
{
    KeyboardAndMouse = 0,
    KeyboardOnly = 1,
    MouseOnly = 2
}

public enum InputReactiveStyle
{
    Ripple = 0,
    FullFlash = 1,
    TypingHeat = 2
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static readonly RgbColor Black = new(0, 0, 0);
    public static readonly RgbColor White = new(255, 255, 255);

    public RgbColor Scale(double factor)
    {
        factor = Math.Clamp(factor, 0.0, 1.0);
        return new RgbColor(
            (byte)Math.Round(R * factor),
            (byte)Math.Round(G * factor),
            (byte)Math.Round(B * factor));
    }

    public static RgbColor Lerp(RgbColor a, RgbColor b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return new RgbColor(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    public static RgbColor AddClamped(RgbColor a, RgbColor b)
    {
        return new RgbColor(
            (byte)Math.Min(255, a.R + b.R),
            (byte)Math.Min(255, a.G + b.G),
            (byte)Math.Min(255, a.B + b.B));
    }

    public static RgbColor FromHsv(double h, double s, double v)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 1.0);
        v = Math.Clamp(v, 0.0, 1.0);

        double c = v * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = v - c;

        (double r1, double g1, double b1) = (h / 60.0) switch
        {
            < 1.0 => (c, x, 0.0),
            < 2.0 => (x, c, 0.0),
            < 3.0 => (0.0, c, x),
            < 4.0 => (0.0, x, c),
            < 5.0 => (x, 0.0, c),
            _     => (c, 0.0, x)
        };

        return new RgbColor(
            (byte)Math.Round((r1 + m) * 255.0),
            (byte)Math.Round((g1 + m) * 255.0),
            (byte)Math.Round((b1 + m) * 255.0));
    }

    public (double H, double S, double V) ToHsv()
    {
        double r = R / 255.0, g = G / 255.0, b = B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;

        double h = 0.0;
        if (d > 1e-6)
        {
            if (max == r) h = 60.0 * (((g - b) / d) % 6.0);
            else if (max == g) h = 60.0 * (((b - r) / d) + 2.0);
            else h = 60.0 * (((r - g) / d) + 4.0);
        }
        if (h < 0) h += 360.0;
        double s = max <= 1e-6 ? 0.0 : d / max;
        return (h, s, max);
    }

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    public static RgbColor FromHex(string? hex, RgbColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return new RgbColor(r, g, b);
        }
        return fallback;
    }
}

public static class ColorPalettes
{
    public sealed record PaletteInfo(int Index, string Name, RgbColor[] Stops);

    public static readonly PaletteInfo[] All =
    [
        new(0, "自定义双色", []),
        new(1, "全彩光谱", [
            new(255, 45, 85), new(255, 149, 0), new(255, 214, 10),
            new(48, 209, 88), new(0, 229, 255), new(26, 115, 232), new(175, 82, 222)
        ]),
        new(2, "赛博霓虹", [
            new(0, 229, 255), new(26, 115, 232), new(168, 85, 247), new(255, 45, 120)
        ]),
        new(3, "冰海极光", [
            new(0, 245, 160), new(0, 217, 245), new(26, 115, 232), new(56, 189, 248)
        ]),
        new(4, "落日熔金", [
            new(255, 59, 48), new(255, 149, 0), new(255, 204, 0), new(255, 94, 98)
        ]),
        new(5, "樱花晚霞", [
            new(255, 117, 140), new(244, 114, 182), new(192, 132, 252), new(251, 113, 133)
        ]),
        new(6, "翡翠森林", [
            new(16, 185, 129), new(132, 204, 22), new(6, 182, 212), new(5, 150, 105)
        ]),
    ];

    /// <summary>
    /// Samples closed-loop multi-stop gradient at normalized pos01 in [0, 1].
    /// Wraps seamlessly between last stop and first stop so spatial/cyclic modes never show seams.
    /// </summary>
    public static RgbColor Sample(int paletteIndex, RgbColor primary, RgbColor secondary, double pos01)
    {
        double p = pos01 - Math.Floor(pos01);
        if (paletteIndex <= 0 || paletteIndex >= All.Length)
        {
            double wave = 0.5 - 0.5 * Math.Cos(p * Math.PI * 2.0);
            return RgbColor.Lerp(primary, secondary, wave);
        }

        RgbColor[] stops = All[paletteIndex].Stops;
        if (stops.Length == 0) return primary;
        if (stops.Length == 1) return stops[0];

        double scaled = p * stops.Length;
        int idx0 = ((int)Math.Floor(scaled)) % stops.Length;
        int idx1 = (idx0 + 1) % stops.Length;
        double frac = scaled - Math.Floor(scaled);
        return RgbColor.Lerp(stops[idx0], stops[idx1], frac);
    }
}

public sealed class ScenePreset
{
    public string Name { get; set; } = "新场景";
    public bool IsBuiltIn { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EffectKind Effect { get; set; } = EffectKind.DualAurora;

    public string PrimaryColor { get; set; } = "#1A73E8";
    public string SecondaryColor { get; set; } = "#8B5CF6";
    public int PaletteIndex { get; set; } = 0;
    public int Brightness { get; set; } = 85;
    public int Speed { get; set; } = 50;
    public int DensityOrLength { get; set; } = 50;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EffectDirection Direction { get; set; } = EffectDirection.Forward;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MonitorSourceKind MonitorSource { get; set; } = MonitorSourceKind.GpuTemp;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MusicReactiveStyle MusicMode { get; set; } = MusicReactiveStyle.CenterSymmetric;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ScreenSampleRegion ScreenRegion { get; set; } = ScreenSampleRegion.FullScreen;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public InputReactiveStyle InputStyle { get; set; } = InputReactiveStyle.Ripple;

    public static ScenePreset[] BuiltInScenes =>
    [
        new()
        {
            Name = "极光同步",
            IsBuiltIn = true,
            Effect = EffectKind.DualAurora,
            PrimaryColor = "#1A73E8",
            SecondaryColor = "#8B5CF6",
            PaletteIndex = 2,
            Brightness = 85,
            Speed = 48,
            DensityOrLength = 50,
            Direction = EffectDirection.Forward
        },
        new()
        {
            Name = "纯净白光",
            IsBuiltIn = true,
            Effect = EffectKind.Static,
            PrimaryColor = "#FFFFFF",
            SecondaryColor = "#E2E8F0",
            PaletteIndex = 0,
            Brightness = 80,
            Speed = 50,
            DensityOrLength = 50
        },
        new()
        {
            Name = "音乐派对",
            IsBuiltIn = true,
            Effect = EffectKind.MusicReactive,
            PrimaryColor = "#00E5FF",
            SecondaryColor = "#A855F7",
            MusicMode = MusicReactiveStyle.TriBandSpectrum,
            Brightness = 95,
            Speed = 65
        },
        new()
        {
            Name = "影院屏幕",
            IsBuiltIn = true,
            Effect = EffectKind.ScreenAmbilight,
            ScreenRegion = ScreenSampleRegion.Edges,
            Brightness = 90,
            Speed = 55
        },
        new()
        {
            Name = "显卡温控",
            IsBuiltIn = true,
            Effect = EffectKind.SmartMonitor,
            MonitorSource = MonitorSourceKind.GpuTemp,
            Brightness = 85,
            Speed = 50
        }
    ];
}

public sealed class LightConfig
{
    public bool LightsEnabled { get; set; } = true;
    public bool MotherboardEnabled { get; set; } = true;
    public bool RamEnabled { get; set; } = true;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SyncTopology SyncMode { get; set; } = SyncTopology.Mirror;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ColorByteOrder MotherboardColorOrder { get; set; } = ColorByteOrder.RBG;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EffectKind Effect { get; set; } = EffectKind.DualAurora;

    public string PrimaryColor { get; set; } = "#1A73E8";
    public string SecondaryColor { get; set; } = "#8B5CF6";
    public string BackgroundColor { get; set; } = "#0A192F";
    public bool UseBackgroundColor { get; set; } = false;
    public bool RandomColors { get; set; } = false;
    public int PaletteIndex { get; set; } = 0;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EffectDirection Direction { get; set; } = EffectDirection.Forward;

    public int DensityOrLength { get; set; } = 50;
    public int Brightness { get; set; } = 85;
    public int Speed { get; set; } = 50;

    public int Channel1LedCount { get; set; } = 20;
    public int Channel2LedCount { get; set; } = 20;

    // Smart Monitor parameters
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MonitorSourceKind MonitorSource { get; set; } = MonitorSourceKind.GpuTemp;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MonitorDisplayStyle MonitorStyle { get; set; } = MonitorDisplayStyle.SmoothColor;

    public string LowColor { get; set; } = "#00C3FF";
    public string MidColor { get; set; } = "#10B981";
    public string HighColor { get; set; } = "#EF4444";
    public int ThresholdLow { get; set; } = 42;
    public int ThresholdHigh { get; set; } = 75;

    // Music Reactive parameters
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MusicReactiveStyle MusicMode { get; set; } = MusicReactiveStyle.CenterSymmetric;

    public string BassColor { get; set; } = "#FF2A54";
    public string AudioMidColor { get; set; } = "#00E5FF";
    public string TrebleColor { get; set; } = "#A855F7";
    public int AudioGain { get; set; } = 55;

    // Screen Ambilight parameters
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ScreenSampleRegion ScreenRegion { get; set; } = ScreenSampleRegion.FullScreen;

    public int ScreenSaturation { get; set; } = 50;
    public int ScreenMinFloor { get; set; } = 8;

    // Input Reactive parameters
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public InputTriggerSource InputSource { get; set; } = InputTriggerSource.KeyboardAndMouse;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public InputReactiveStyle InputStyle { get; set; } = InputReactiveStyle.Ripple;

    // App behavior & custom scenes
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool TurnOffOnExit { get; set; } = false;
    public List<ScenePreset> CustomScenes { get; set; } = [];

    public RgbColor GetPrimary() => RgbColor.FromHex(PrimaryColor, new RgbColor(26, 115, 232));
    public RgbColor GetSecondary() => RgbColor.FromHex(SecondaryColor, new RgbColor(139, 92, 246));
    public RgbColor GetBackground() => RgbColor.FromHex(BackgroundColor, new RgbColor(10, 25, 47));
    public RgbColor GetLowColor() => RgbColor.FromHex(LowColor, new RgbColor(0, 195, 255));
    public RgbColor GetMidColor() => RgbColor.FromHex(MidColor, new RgbColor(16, 185, 129));
    public RgbColor GetHighColor() => RgbColor.FromHex(HighColor, new RgbColor(239, 68, 68));
    public RgbColor GetBassColor() => RgbColor.FromHex(BassColor, new RgbColor(255, 42, 84));
    public RgbColor GetAudioMidColor() => RgbColor.FromHex(AudioMidColor, new RgbColor(0, 229, 255));
    public RgbColor GetTrebleColor() => RgbColor.FromHex(TrebleColor, new RgbColor(168, 85, 247));

    public LightConfig Clone()
    {
        return new LightConfig
        {
            LightsEnabled = LightsEnabled,
            MotherboardEnabled = MotherboardEnabled,
            RamEnabled = RamEnabled,
            SyncMode = SyncMode,
            MotherboardColorOrder = MotherboardColorOrder,
            Effect = Effect,
            PrimaryColor = PrimaryColor,
            SecondaryColor = SecondaryColor,
            BackgroundColor = BackgroundColor,
            UseBackgroundColor = UseBackgroundColor,
            RandomColors = RandomColors,
            PaletteIndex = PaletteIndex,
            Direction = Direction,
            DensityOrLength = DensityOrLength,
            Brightness = Brightness,
            Speed = Speed,
            Channel1LedCount = Channel1LedCount,
            Channel2LedCount = Channel2LedCount,
            MonitorSource = MonitorSource,
            MonitorStyle = MonitorStyle,
            LowColor = LowColor,
            MidColor = MidColor,
            HighColor = HighColor,
            ThresholdLow = ThresholdLow,
            ThresholdHigh = ThresholdHigh,
            MusicMode = MusicMode,
            BassColor = BassColor,
            AudioMidColor = AudioMidColor,
            TrebleColor = TrebleColor,
            AudioGain = AudioGain,
            ScreenRegion = ScreenRegion,
            ScreenSaturation = ScreenSaturation,
            ScreenMinFloor = ScreenMinFloor,
            InputSource = InputSource,
            InputStyle = InputStyle,
            MinimizeToTrayOnClose = MinimizeToTrayOnClose,
            TurnOffOnExit = TurnOffOnExit,
            CustomScenes = CustomScenes.Select(s => new ScenePreset
            {
                Name = s.Name,
                IsBuiltIn = s.IsBuiltIn,
                Effect = s.Effect,
                PrimaryColor = s.PrimaryColor,
                SecondaryColor = s.SecondaryColor,
                PaletteIndex = s.PaletteIndex,
                Brightness = s.Brightness,
                Speed = s.Speed,
                DensityOrLength = s.DensityOrLength,
                Direction = s.Direction,
                MonitorSource = s.MonitorSource,
                MusicMode = s.MusicMode,
                ScreenRegion = s.ScreenRegion,
                InputStyle = s.InputStyle
            }).ToList()
        };
    }

    public static string ConfigPath
    {
        get
        {
            string localDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MaxsunLight");
            Directory.CreateDirectory(localDir);
            return Path.Combine(localDir, "config.json");
        }
    }

    private static readonly object SaveLock = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    public static LightConfig Load()
    {
        foreach (string path in new[] { ConfigPath, ConfigPath + ".tmp" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                string json = File.ReadAllText(path);
                var cfg = JsonSerializer.Deserialize<LightConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    cfg.Brightness = Math.Clamp(cfg.Brightness, 0, 100);
                    cfg.Speed = Math.Clamp(cfg.Speed, 1, 100);
                    cfg.DensityOrLength = Math.Clamp(cfg.DensityOrLength, 5, 100);
                    cfg.Channel1LedCount = Math.Clamp(cfg.Channel1LedCount, 1, 128);
                    cfg.Channel2LedCount = Math.Clamp(cfg.Channel2LedCount, 1, 128);
                    cfg.PaletteIndex = Math.Clamp(cfg.PaletteIndex, 0, ColorPalettes.All.Length - 1);
                    cfg.ThresholdLow = Math.Clamp(cfg.ThresholdLow, 5, 95);
                    cfg.ThresholdHigh = Math.Clamp(cfg.ThresholdHigh, cfg.ThresholdLow + 5, 100);
                    cfg.AudioGain = Math.Clamp(cfg.AudioGain, 10, 100);
                    cfg.ScreenSaturation = Math.Clamp(cfg.ScreenSaturation, 0, 100);
                    cfg.ScreenMinFloor = Math.Clamp(cfg.ScreenMinFloor, 0, 35);
                    cfg.CustomScenes ??= [];
                    return cfg;
                }
            }
            catch
            {
                // Try backup or use defaults
            }
        }
        return new LightConfig();
    }

    public void Save()
    {
        lock (SaveLock)
        {
            try
            {
                string json = JsonSerializer.Serialize(this, JsonOpts);
                string target = ConfigPath;
                string tmp = target + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, target, overwrite: true);
            }
            catch
            {
                // Non-fatal
            }
        }
    }
}
