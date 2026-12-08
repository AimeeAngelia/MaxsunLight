using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using MaxsunLight.Engine;
using MaxsunLight.Models;
using MaxsunLight.Services;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using MediaColor = System.Windows.Media.Color;

namespace MaxsunLight;

public partial class MainWindow : Window
{
    private const string AutoStartRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutoStartValueName = "MaxsunLight";

    private readonly LightingEngine _engine;
    private readonly Forms.NotifyIcon _trayIcon;

    private sealed record NavItemRefs(Border Pill, System.Windows.Shapes.Path Icon, TextBlock Label);
    private sealed record ModeCardRefs(Border Card, System.Windows.Shapes.Path Icon, TextBlock Label);
    private sealed record SyncCardRefs(Border Card, TextBlock Title, TextBlock Desc, SyncTopology Value);

    private readonly NavItemRefs[] _navItems = new NavItemRefs[4];
    private readonly Dictionary<EffectKind, ModeCardRefs> _modeCards = [];
    private readonly Dictionary<EffectKind, Forms.ToolStripMenuItem> _trayEffectItems = [];
    private readonly List<SyncCardRefs> _syncCards = [];
    private readonly List<(ColorPreset Preset, Ellipse Ring)> _presetDots = [];
    private readonly List<(int PaletteIndex, Border Pill, TextBlock Label)> _palettePills = [];

    private readonly Border[] _topStripDots = new Border[20];
    private readonly Border[] _topRam0Dots = new Border[8];
    private readonly Border[] _topRam1Dots = new Border[8];

    private Forms.ToolStripMenuItem? _trayPowerItem;
    private int _activePage;
    private bool _initializingUi = true;
    private bool _explicitExit;
    private bool _sessionEnding;
    private OemGuardStatus _oemStatus = new(true, true, false, false, true);

    private sealed record EffectMeta(
        EffectKind Kind,
        int Category,
        string Title,
        string SvgPath,
        bool UsesColor,
        bool UsesSecondColor,
        bool UsesPalette,
        bool UsesRandomFlag,
        bool UsesBgFlag,
        bool UsesDirection,
        bool UsesSpeed,
        string? ShapeLabel);

    private sealed record ColorPreset(string Name, string PrimaryHex, string SecondaryHex);

    private static readonly (string Title, string Svg)[] NavMeta =
    [
        ("灯光工作室", "M12,3 L14.5,9.5 L21,12 L14.5,14.5 L12,21 L9.5,14.5 L3,12 L9.5,9.5 Z"),
        ("快捷场景",   "M4,5 L10,5 L10,11 L4,11 Z M14,5 L20,5 L20,11 L14,11 Z M4,14 L10,14 L10,20 L4,20 Z M14,14 L20,14 L20,20 L14,20 Z"),
        ("设备与校准", "M6,4 L18,4 L18,20 L6,20 Z M9,8 L15,8 M9,12 L15,12 M9,16 L13,16"),
        ("系统与防护", "M12,3 L19,6 L19,12 C19,16.5 16,19.8 12,21 C8,19.8 5,16.5 5,12 L5,6 Z M9.5,12 L11.5,14 L15,10"),
    ];

    private static readonly EffectMeta[] AllEffects =
    [
        // Group 0: 基础氛围 (5)
        new(EffectKind.Static,      0, "纯色", "M12,4 A8,8 0 1,0 12,20 A8,8 0 1,0 12,4 Z",
            true, false, false, false, false, false, false, null),
        new(EffectKind.Breathing,   0, "呼吸", "M12,6 A6,6 0 1,0 12,18 A6,6 0 1,0 12,6 M12,2 L12,4 M12,20 L12,22 M2,12 L4,12 M20,12 L22,12",
            true, true, true, true, true, false, true, null),
        new(EffectKind.ColorCycle,  0, "循环", "M4,12 A8,8 0 0,1 18,6.5 M20,12 A8,8 0 0,1 6,17.5 M15,6.5 L18.5,6.5 L18.5,3 M9,17.5 L5.5,17.5 L5.5,21",
            true, true, true, false, false, true, true, null),
        new(EffectKind.DualAurora,  0, "极光", "M12,3 L14.5,9.5 L21,12 L14.5,14.5 L12,21 L9.5,14.5 L3,12 L9.5,9.5 Z",
            true, true, true, false, false, true, true, "极光跨度"),
        new(EffectKind.Fire,        0, "火焰", "M12,3 C15,7 18,9.5 18,14 A6,6 0 1,1 6,14 C6,10.5 8.5,8.5 9.5,6 C10.5,8 12,8 12,3 Z",
            true, true, true, false, true, true, true, "火焰高度"),

        // Group 1: 动态流光 (6)
        new(EffectKind.RainbowFlow, 1, "流光", "M4,17 A8,8 0 0,1 20,17 M7,17 A5,5 0 0,1 17,17 M10,17 A2,2 0 0,1 14,17",
            true, true, true, false, false, true, true, "彩虹密度"),
        new(EffectKind.OceanWave,   1, "海浪", "M2,10 C5,6 9,6 12,10 C15,14 19,14 22,10 M2,16 C5,12 9,12 12,16 C15,20 19,20 22,16",
            true, true, true, false, true, true, true, "波浪密度"),
        new(EffectKind.Meteor,      1, "流星", "M4,20 L15,9 M15,5 L16.2,7.8 L19,9 L16.2,10.2 L15,13 L13.8,10.2 L11,9 L13.8,7.8 Z",
            true, true, false, true, true, true, true, "拖尾长度"),
        new(EffectKind.StarrySky,   1, "星夜", "M12,3 L13.8,8.2 L19,10 L13.8,11.8 L12,17 L10.2,11.8 L5,10 L10.2,8.2 Z M18,16 L18.8,18.2 L21,19 L18.8,19.8 L18,22 L17.2,19.8 L15,19 L17.2,18.2 Z",
            true, true, true, true, true, false, true, "繁星密度"),
        new(EffectKind.Scanner,     1, "扫描", "M3,12 L21,12 M7,7 L7,17 M17,7 L17,17",
            true, true, false, true, true, true, true, "光束宽度"),
        new(EffectKind.ColorStack,  1, "堆叠", "M4,18 L20,18 M4,14 L16,14 M4,10 L12,10 M4,6 L8,6",
            true, true, true, false, true, true, true, null),

        // Group 2: 智能联动 (4)
        new(EffectKind.SmartMonitor,    2, "监控", "M14,14.76 L14,5 A2,2 0 1,0 10,5 L10,14.76 A4,4 0 1,0 14,14.76 Z",
            false, false, false, false, false, false, false, null),
        new(EffectKind.MusicReactive,   2, "音乐", "M4,10 L4,14 M8,6 L8,18 M12,3 L12,21 M16,7 L16,17 M20,10 L20,14",
            true, true, false, false, true, false, false, null),
        new(EffectKind.ScreenAmbilight, 2, "屏幕", "M3,5 L21,5 L21,16 L3,16 Z M8,20 L16,20 M12,16 L12,20",
            false, false, false, false, false, false, true, null),
        new(EffectKind.InputReactive,   2, "键鼠", "M3,7 L21,7 L21,17 L3,17 Z M7,11 L9,11 M11,11 L13,11 M15,11 L17,11 M8,14 L16,14",
            true, true, false, true, true, false, true, null),
    ];

    private static readonly ColorPreset[] Presets =
    [
        new("纯净白", "#FFFFFF", "#E2E8F0"),
        new("Google 蓝", "#1A73E8", "#669DF6"),
        new("极光青", "#00E5FF", "#8B5CF6"),
        new("薄荷绿", "#10B981", "#06B6D4"),
        new("暖琥珀", "#F59E0B", "#EF4444"),
        new("樱花粉", "#F472B6", "#FB7185"),
        new("薰衣草", "#A855F7", "#6366F1"),
        new("落日橙", "#FF5722", "#FFC107"),
    ];

    public MainWindow(LightingEngine engine, bool startedMinimized)
    {
        _engine = engine;
        InitializeComponent();

        using var appIco = App.LoadEmbeddedAppIcon();
        Icon = Imaging.CreateBitmapSourceFromHIcon(
            appIco.Handle,
            Int32Rect.Empty,
            BitmapSizeOptions.FromEmptyOptions());

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        _engine.RawInput.AttachToHwnd(hwnd);

        BuildNavRail();
        BuildTopVisualizer();
        BuildAllEffectGroups();
        BuildPalettePills();
        BuildColorSwatches();
        BuildDynamicOptionPills();
        BuildSyncTopologyCards();
        RebuildScenesGallery();

        _trayIcon = CreateTrayIcon();

        SyncUiFromConfig();
        _initializingUi = false;

        RefreshOemGuardAsync();
        RefreshHardwareStatusUi();

        _engine.FramePreviewReady += OnFramePreviewReady;
        _engine.StatusUpdated += () => Dispatcher.BeginInvoke(RefreshHardwareStatusUi);

        if (startedMinimized)
        {
            Hide();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        int cornerPref = 2; // DWMWCP_ROUND on Windows 11
        DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
    }

    public void NotifySystemSessionEnding() => _sessionEnding = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        _engine.SetLedCalibrationProbe(null);
        var cfg = _engine.SnapshotConfig();
        cfg.Save();

        if (!_explicitExit && !_sessionEnding && cfg.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            _engine.SetUiVisible(false);
            Hide();
            return;
        }

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.OnClosing(e);
    }

    private static EffectMeta GetEffectMeta(EffectKind kind) =>
        AllEffects.FirstOrDefault(m => m.Kind == kind) ?? AllEffects[0];

    private void BuildNavRail()
    {
        NavRailPanel.Children.Clear();
        for (int i = 0; i < NavMeta.Length; i++)
        {
            int idx = i;
            var iconPath = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(NavMeta[i].Svg),
                StrokeThickness = 1.85,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = System.Windows.Media.Brushes.Transparent
            };
            var box = new Viewbox
            {
                Width = 17,
                Height = 17,
                Margin = new Thickness(0, 0, 11, 0),
                Child = iconPath
            };
            var lbl = new TextBlock
            {
                Text = NavMeta[i].Title,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            var row = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            row.Children.Add(box);
            row.Children.Add(lbl);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = row
            };
            pill.MouseLeftButtonUp += (_, _) => SwitchPage(idx);
            pill.MouseEnter += (_, _) =>
            {
                if (_activePage != idx)
                    pill.Background = new SolidColorBrush(MediaColor.FromRgb(227, 233, 242));
            };
            pill.MouseLeave += (_, _) =>
            {
                if (_activePage != idx)
                    pill.Background = System.Windows.Media.Brushes.Transparent;
            };

            _navItems[i] = new NavItemRefs(pill, iconPath, lbl);
            NavRailPanel.Children.Add(pill);
        }
        SwitchPage(0);
    }

    private void SwitchPage(int index)
    {
        _activePage = index;
        PageTitleText.Text = NavMeta[index].Title;

        PageStudio.Visibility  = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageScenes.Visibility  = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageDevices.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageSystem.Visibility  = index == 3 ? Visibility.Visible : Visibility.Collapsed;

        var selBg = new SolidColorBrush(MediaColor.FromRgb(211, 227, 253));
        var selFg = new SolidColorBrush(MediaColor.FromRgb(11, 87, 208));
        var idleFg = new SolidColorBrush(MediaColor.FromRgb(68, 71, 70));

        for (int i = 0; i < _navItems.Length; i++)
        {
            if (_navItems[i] == null) continue;
            bool active = i == index;
            _navItems[i].Pill.Background = active ? selBg : System.Windows.Media.Brushes.Transparent;
            _navItems[i].Icon.Stroke = active ? selFg : idleFg;
            _navItems[i].Label.Foreground = active ? selFg : idleFg;
            _navItems[i].Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        if (index == 1)
            RebuildScenesGallery();
        else if (index == 3)
            RefreshOemGuardAsync();
    }

    private void BuildTopVisualizer()
    {
        for (int i = 0; i < 20; i++)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(1, 0, 1, 0),
                Background = new SolidColorBrush(MediaColor.FromRgb(218, 220, 224))
            };
            _topStripDots[i] = b;
            TopStripPreview.Children.Add(b);
        }
        for (int i = 0; i < 8; i++)
        {
            var r0 = new Border
            {
                CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(0.8, 0, 0.8, 0),
                Background = new SolidColorBrush(MediaColor.FromRgb(218, 220, 224))
            };
            var r1 = new Border
            {
                CornerRadius = new CornerRadius(1.5),
                Margin = new Thickness(0.8, 0, 0.8, 0),
                Background = new SolidColorBrush(MediaColor.FromRgb(218, 220, 224))
            };
            _topRam0Dots[i] = r0;
            _topRam1Dots[i] = r1;
            TopRam0Preview.Children.Add(r0);
            TopRam1Preview.Children.Add(r1);
        }
    }

    private void BuildAllEffectGroups()
    {
        Group0Grid.Children.Clear();
        Group1Grid.Children.Clear();
        Group2Grid.Children.Clear();
        _modeCards.Clear();

        foreach (var meta in AllEffects)
        {
            var iconPath = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(meta.SvgPath),
                Stroke = new SolidColorBrush(MediaColor.FromRgb(95, 99, 104)),
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = System.Windows.Media.Brushes.Transparent
            };

            var iconBox = new Viewbox
            {
                Width = 20,
                Height = 20,
                Margin = new Thickness(0, 0, 0, 7),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Child = iconPath
            };

            var label = new TextBlock
            {
                Text = meta.Title,
                FontSize = 12.5,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(MediaColor.FromRgb(60, 64, 67))
            };

            var stack = new StackPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(iconBox);
            stack.Children.Add(label);

            var tile = new Border
            {
                CornerRadius = new CornerRadius(12),
                Margin = new Thickness(3.5),
                Padding = new Thickness(6, 10, 6, 10),
                Background = new SolidColorBrush(MediaColor.FromRgb(248, 249, 250)),
                BorderBrush = new SolidColorBrush(MediaColor.FromRgb(236, 239, 244)),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = stack
            };

            tile.MouseLeftButtonUp += (_, _) => SelectEffect(meta.Kind);
            tile.MouseEnter += (_, _) =>
            {
                var cfg = _engine.SnapshotConfig();
                if (!(cfg.Effect == meta.Kind && cfg.LightsEnabled))
                    tile.Background = new SolidColorBrush(MediaColor.FromRgb(238, 241, 246));
            };
            tile.MouseLeave += (_, _) =>
            {
                var cfg = _engine.SnapshotConfig();
                if (!(cfg.Effect == meta.Kind && cfg.LightsEnabled))
                    tile.Background = new SolidColorBrush(MediaColor.FromRgb(248, 249, 250));
            };

            _modeCards[meta.Kind] = new ModeCardRefs(tile, iconPath, label);

            if (meta.Category == 0) Group0Grid.Children.Add(tile);
            else if (meta.Category == 1) Group1Grid.Children.Add(tile);
            else Group2Grid.Children.Add(tile);
        }
    }

    private void BuildPalettePills()
    {
        PalettePillsPanel.Children.Clear();
        _palettePills.Clear();

        foreach (var pal in ColorPalettes.All)
        {
            var lbl = new TextBlock { Text = pal.Name, FontSize = 11.5 };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 0, 5, 4),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = lbl
            };

            int idx = pal.Index;
            pill.MouseLeftButtonUp += (_, _) =>
            {
                _engine.ApplyConfig(cfg =>
                {
                    cfg.LightsEnabled = true;
                    cfg.PaletteIndex = idx;
                    cfg.RandomColors = false;
                });
                SyncUiFromConfig();
            };

            _palettePills.Add((idx, pill, lbl));
            PalettePillsPanel.Children.Add(pill);
        }
    }

    private void BuildColorSwatches()
    {
        PresetSwatchesPanel.Children.Clear();
        _presetDots.Clear();

        foreach (var preset in Presets)
        {
            RgbColor c1 = RgbColor.FromHex(preset.PrimaryHex, RgbColor.White);
            RgbColor c2 = RgbColor.FromHex(preset.SecondaryHex, RgbColor.White);

            System.Windows.Media.Brush fillBrush = preset.PrimaryHex.Equals("#FFFFFF", StringComparison.OrdinalIgnoreCase)
                ? new SolidColorBrush(MediaColor.FromRgb(255, 255, 255))
                : new LinearGradientBrush(
                    MediaColor.FromRgb(c1.R, c1.G, c1.B),
                    MediaColor.FromRgb(c2.R, c2.G, c2.B),
                    new System.Windows.Point(0, 0),
                    new System.Windows.Point(1, 1));

            var outerRing = new Ellipse
            {
                Width = 26,
                Height = 26,
                Stroke = System.Windows.Media.Brushes.Transparent,
                StrokeThickness = 2
            };

            var colorCircle = new Ellipse
            {
                Width = 20,
                Height = 20,
                Fill = fillBrush,
                Stroke = new SolidColorBrush(MediaColor.FromArgb(35, 0, 0, 0)),
                StrokeThickness = 1
            };

            var host = new Grid
            {
                Width = 28,
                Height = 28,
                Margin = new Thickness(0, 0, 4, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = preset.Name,
                Background = System.Windows.Media.Brushes.Transparent
            };
            host.Children.Add(outerRing);
            host.Children.Add(colorCircle);

            host.MouseLeftButtonUp += (_, _) =>
            {
                _engine.ApplyConfig(cfg =>
                {
                    cfg.LightsEnabled = true;
                    cfg.PaletteIndex = 0;
                    cfg.RandomColors = false;
                    cfg.PrimaryColor = preset.PrimaryHex;
                    cfg.SecondaryColor = preset.SecondaryHex;
                });
                SyncUiFromConfig();
            };

            _presetDots.Add((preset, outerRing));
            PresetSwatchesPanel.Children.Add(host);
        }
    }

    private void BuildDynamicOptionPills()
    {
        BuildOptionPillGroup(MonitorSourcePills,
        [
            ("GPU 温度", MonitorSourceKind.GpuTemp),
            ("GPU 占用", MonitorSourceKind.GpuLoad),
            ("显存占用", MonitorSourceKind.GpuVram),
            ("CPU 占用", MonitorSourceKind.CpuLoad),
            ("内存占用", MonitorSourceKind.SystemRam),
            ("CPU 温度", MonitorSourceKind.CpuTemp),
        ],
        v => _engine.ApplyConfig(c => c.MonitorSource = v));

        BuildOptionPillGroup(MonitorStylePills,
        [
            ("平滑变色", MonitorDisplayStyle.SmoothColor),
            ("进度灯条", MonitorDisplayStyle.ProgressBar),
        ],
        v => _engine.ApplyConfig(c => c.MonitorStyle = v));

        BuildOptionPillGroup(MusicStylePills,
        [
            ("中心对称", MusicReactiveStyle.CenterSymmetric),
            ("单向频谱", MusicReactiveStyle.SingleBar),
            ("三频色彩", MusicReactiveStyle.TriBandSpectrum),
            ("节拍脉冲", MusicReactiveStyle.BeatFlash),
        ],
        v => _engine.ApplyConfig(c => c.MusicMode = v));

        BuildOptionPillGroup(ScreenRegionPills,
        [
            ("全屏均衡", ScreenSampleRegion.FullScreen),
            ("四周边缘", ScreenSampleRegion.Edges),
            ("上下影院", ScreenSampleRegion.CinemaTopBottom),
            ("中心聚焦", ScreenSampleRegion.CenterFocus),
        ],
        v => _engine.ApplyConfig(c => c.ScreenRegion = v));

        BuildOptionPillGroup(InputSourcePills,
        [
            ("键鼠全部", InputTriggerSource.KeyboardAndMouse),
            ("仅键盘",   InputTriggerSource.KeyboardOnly),
            ("仅鼠标",   InputTriggerSource.MouseOnly),
        ],
        v => _engine.ApplyConfig(c => c.InputSource = v));

        BuildOptionPillGroup(InputStylePills,
        [
            ("水波涟漪", InputReactiveStyle.Ripple),
            ("全灯脉冲", InputReactiveStyle.FullFlash),
            ("打字升温", InputReactiveStyle.TypingHeat),
        ],
        v => _engine.ApplyConfig(c => c.InputStyle = v));

        BuildOptionPillGroup(DirectionPillsPanel,
        [
            ("正向", EffectDirection.Forward),
            ("反向", EffectDirection.Reverse),
            ("对称", EffectDirection.CenterOrBounce),
        ],
        v => _engine.ApplyConfig(c => c.Direction = v));

        BuildOptionPillGroup(ColorOrderPills,
        [
            ("RBG (铭瑄默认)", ColorByteOrder.RBG),
            ("RGB",           ColorByteOrder.RGB),
            ("GRB",           ColorByteOrder.GRB),
            ("BGR",           ColorByteOrder.BGR),
        ],
        v => _engine.ApplyConfig(c => c.MotherboardColorOrder = v));
    }

    private void BuildSyncTopologyCards()
    {
        SyncTopologyGrid.Children.Clear();
        _syncCards.Clear();

        var items = new (SyncTopology Val, string Title, string Desc)[]
        {
            (SyncTopology.Mirror,         "镜像同步", "主板与内存完全同色同频"),
            (SyncTopology.Relay,          "空间顺延", "流光依次流经主板和内存"),
            (SyncTopology.IndependentRam, "内存独立", "主板动态，内存常亮副色"),
        };

        foreach (var (val, title, desc) in items)
        {
            var tbTitle = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 3) };
            var tbDesc = new TextBlock { Text = desc, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            var sp = new StackPanel();
            sp.Children.Add(tbTitle);
            sp.Children.Add(tbDesc);

            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 8, 0),
                BorderThickness = new Thickness(1.2),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = sp
            };

            var captured = val;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _engine.ApplyConfig(c => c.SyncMode = captured);
                SyncUiFromConfig();
            };

            _syncCards.Add(new SyncCardRefs(card, tbTitle, tbDesc, val));
            SyncTopologyGrid.Children.Add(card);
        }
    }

    private void BuildOptionPillGroup<T>(WrapPanel host, (string Label, T Value)[] items, Action<T> onSelect) where T : notnull
    {
        host.Children.Clear();
        foreach (var (label, value) in items)
        {
            var tb = new TextBlock { Text = label, FontSize = 11.5 };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 5, 4),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = value,
                Child = tb
            };
            T captured = value;
            pill.MouseLeftButtonUp += (_, _) =>
            {
                onSelect(captured);
                SyncUiFromConfig();
            };
            host.Children.Add(pill);
        }
    }

    private static void UpdatePillGroupSelection<T>(WrapPanel host, T selectedValue) where T : notnull
    {
        var selBg = new SolidColorBrush(MediaColor.FromRgb(211, 227, 253));
        var selBdr = new SolidColorBrush(MediaColor.FromRgb(211, 227, 253));
        var selFg = new SolidColorBrush(MediaColor.FromRgb(11, 87, 208));
        var idleBg = new SolidColorBrush(MediaColor.FromRgb(248, 249, 250));
        var idleBdr = new SolidColorBrush(MediaColor.FromRgb(218, 220, 224));
        var idleFg = new SolidColorBrush(MediaColor.FromRgb(60, 64, 67));

        foreach (var child in host.Children)
        {
            if (child is Border pill && pill.Child is TextBlock tb && pill.Tag is T val)
            {
                bool active = EqualityComparer<T>.Default.Equals(val, selectedValue);
                pill.Background = active ? selBg : idleBg;
                pill.BorderBrush = active ? selBdr : idleBdr;
                tb.Foreground = active ? selFg : idleFg;
                tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
    }

    private void RebuildScenesGallery()
    {
        ScenesGalleryGrid.Children.Clear();
        var cfg = _engine.SnapshotConfig();
        var allScenes = ScenePreset.BuiltInScenes.Concat(cfg.CustomScenes).ToList();

        foreach (var scene in allScenes)
        {
            var meta = GetEffectMeta(scene.Effect);
            RgbColor c1 = RgbColor.FromHex(scene.PrimaryColor, new RgbColor(26, 115, 232));
            RgbColor c2 = RgbColor.FromHex(scene.SecondaryColor, new RgbColor(139, 92, 246));

            var strip = new Border
            {
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 0, 10),
                Background = new LinearGradientBrush(
                    MediaColor.FromRgb(c1.R, c1.G, c1.B),
                    MediaColor.FromRgb(c2.R, c2.G, c2.B),
                    new System.Windows.Point(0, 0),
                    new System.Windows.Point(1, 0))
            };

            var titleTb = new TextBlock
            {
                Text = scene.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(MediaColor.FromRgb(31, 31, 31))
            };

            var infoTb = new TextBlock
            {
                Text = $"{meta.Title}  ·  亮度 {scene.Brightness}%",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(MediaColor.FromRgb(95, 99, 104)),
                Margin = new Thickness(0, 3, 0, 12)
            };

            var btnApply = new System.Windows.Controls.Button
            {
                Content = "应用此场景",
                Style = (Style)FindResource("M3PillButtonStyle"),
                Background = new SolidColorBrush(MediaColor.FromRgb(232, 240, 254)),
                Foreground = new SolidColorBrush(MediaColor.FromRgb(11, 87, 208)),
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(12, 5, 12, 5)
            };
            var captured = scene;
            btnApply.Click += (_, _) => ApplyScene(captured);

            var btnRow = new DockPanel();
            btnRow.Children.Add(btnApply);

            if (!scene.IsBuiltIn)
            {
                var btnDel = new System.Windows.Controls.Button
                {
                    Content = "删除",
                    Style = (Style)FindResource("M3PillButtonStyle"),
                    Background = new SolidColorBrush(MediaColor.FromRgb(252, 232, 230)),
                    Foreground = new SolidColorBrush(MediaColor.FromRgb(197, 34, 31)),
                    Padding = new Thickness(10, 5, 10, 5),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right
                };
                DockPanel.SetDock(btnDel, Dock.Right);
                btnDel.Click += (_, _) =>
                {
                    _engine.ApplyConfig(c => c.CustomScenes.RemoveAll(s => s.Name == captured.Name));
                    RebuildScenesGallery();
                };
                btnRow.Children.Insert(0, btnDel);
            }

            var content = new StackPanel();
            content.Children.Add(strip);
            content.Children.Add(titleTb);
            content.Children.Add(infoTb);
            content.Children.Add(btnRow);

            var card = new Border
            {
                Background = System.Windows.Media.Brushes.White,
                BorderBrush = new SolidColorBrush(MediaColor.FromRgb(232, 234, 237)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(15, 13, 15, 13),
                Margin = new Thickness(0, 0, 10, 10),
                Child = content
            };

            ScenesGalleryGrid.Children.Add(card);
        }
    }

    private void ApplyScene(ScenePreset scene)
    {
        _engine.SetLedCalibrationProbe(null);
        _engine.ApplyConfig(cfg =>
        {
            cfg.LightsEnabled = true;
            cfg.Effect = scene.Effect;
            cfg.PrimaryColor = scene.PrimaryColor;
            cfg.SecondaryColor = scene.SecondaryColor;
            cfg.PaletteIndex = scene.PaletteIndex;
            cfg.Brightness = scene.Brightness;
            cfg.Speed = scene.Speed;
            cfg.DensityOrLength = scene.DensityOrLength;
            cfg.Direction = scene.Direction;
            cfg.MonitorSource = scene.MonitorSource;
            cfg.MusicMode = scene.MusicMode;
            cfg.ScreenRegion = scene.ScreenRegion;
            cfg.InputStyle = scene.InputStyle;
            cfg.RandomColors = false;
        });

        SyncUiFromConfig();
        SwitchPage(0);
    }

    private void SaveCurrentAsScene(string? customName)
    {
        _engine.ApplyConfig(cfg =>
        {
            var meta = GetEffectMeta(cfg.Effect);
            string name = string.IsNullOrWhiteSpace(customName)
                ? $"{meta.Title} #{cfg.CustomScenes.Count + 1}"
                : customName.Trim();

            cfg.CustomScenes.RemoveAll(s => !s.IsBuiltIn && s.Name == name);
            cfg.CustomScenes.Add(new ScenePreset
            {
                Name = name,
                IsBuiltIn = false,
                Effect = cfg.Effect,
                PrimaryColor = cfg.PrimaryColor,
                SecondaryColor = cfg.SecondaryColor,
                PaletteIndex = cfg.PaletteIndex,
                Brightness = cfg.Brightness,
                Speed = cfg.Speed,
                DensityOrLength = cfg.DensityOrLength,
                Direction = cfg.Direction,
                MonitorSource = cfg.MonitorSource,
                MusicMode = cfg.MusicMode,
                ScreenRegion = cfg.ScreenRegion,
                InputStyle = cfg.InputStyle
            });
        });

        RebuildScenesGallery();
    }

    private void BtnQuickSaveScene_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentAsScene(null);
        SwitchPage(1);
    }

    private void BtnSaveNamedScene_Click(object sender, RoutedEventArgs e)
    {
        SaveCurrentAsScene(TxtSceneName.Text);
        TxtSceneName.Text = "";
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();

        var openItem = new Forms.ToolStripMenuItem("打开灯光控制中心");
        openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
        openItem.Click += (_, _) => RestoreFromTray();
        menu.Items.Add(openItem);

        _trayPowerItem = new Forms.ToolStripMenuItem("关闭灯光");
        _trayPowerItem.Click += (_, _) => ToggleMasterPower();
        menu.Items.Add(_trayPowerItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        foreach (var meta in AllEffects)
        {
            var item = new Forms.ToolStripMenuItem(meta.Title);
            var captured = meta.Kind;
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => SelectEffect(captured));
            _trayEffectItems[meta.Kind] = item;
            menu.Items.Add(item);
        }

        menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem("彻底退出");
        exitItem.Click += (_, _) =>
        {
            _explicitExit = true;
            _engine.SnapshotConfig().Save();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            System.Windows.Application.Current.Shutdown();
        };
        menu.Items.Add(exitItem);

        var notify = new Forms.NotifyIcon
        {
            Text = "MaxsunLight · 铭瑄桌面灯控",
            Icon = App.LoadEmbeddedAppIcon(),
            ContextMenuStrip = menu,
            Visible = true
        };
        notify.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
                Dispatcher.BeginInvoke(RestoreFromTray);
        };

        return notify;
    }

    private void SelectEffect(EffectKind kind)
    {
        _engine.SetLedCalibrationProbe(null);
        _engine.ApplyConfig(cfg =>
        {
            cfg.Effect = kind;
            cfg.LightsEnabled = true;
        });
        SyncUiFromConfig();
    }

    private void ToggleMasterPower()
    {
        _engine.ApplyConfig(cfg => cfg.LightsEnabled = !cfg.LightsEnabled);
        SyncUiFromConfig();
    }

    private void SyncUiFromConfig()
    {
        _initializingUi = true;
        var cfg = _engine.SnapshotConfig();
        var meta = GetEffectMeta(cfg.Effect);

        SwitchPower.IsChecked = cfg.LightsEnabled;
        ChkMotherboard.IsChecked = cfg.MotherboardEnabled;
        ChkRam.IsChecked = cfg.RamEnabled;

        InspectorModeBadge.Text = meta.Title;

        SliderBrightness.Value = cfg.Brightness;
        LblBrightness.Text = $"{cfg.Brightness}%";
        SliderSpeed.Value = cfg.Speed;
        LblSpeed.Text = $"{cfg.Speed}%";
        SliderShape.Value = cfg.DensityOrLength;
        LblShapeValue.Text = $"{cfg.DensityOrLength}%";
        SliderCh1.Value = cfg.Channel1LedCount;
        LblCh1Count.Text = $"{cfg.Channel1LedCount} 颗";
        SliderCh2.Value = cfg.Channel2LedCount;
        LblCh2Count.Text = $"{cfg.Channel2LedCount} 颗";
        ChkMinToTray.IsChecked = cfg.MinimizeToTrayOnClose;
        ChkOffOnExit.IsChecked = cfg.TurnOffOnExit;
        ChkAutoStart.IsChecked = IsAutoStartEnabled();

        if (_trayPowerItem != null)
            _trayPowerItem.Text = cfg.LightsEnabled ? "关闭灯光" : "开启灯光";

        UpdateModeTileVisuals(cfg);
        UpdateSyncCardVisuals(cfg.SyncMode);

        foreach (var (kind, item) in _trayEffectItems)
            item.Checked = (kind == cfg.Effect) && cfg.LightsEnabled;

        MonitorOptionsPanel.Visibility = cfg.Effect == EffectKind.SmartMonitor ? Visibility.Visible : Visibility.Collapsed;
        MusicOptionsPanel.Visibility   = cfg.Effect == EffectKind.MusicReactive ? Visibility.Visible : Visibility.Collapsed;
        ScreenOptionsPanel.Visibility  = cfg.Effect == EffectKind.ScreenAmbilight ? Visibility.Visible : Visibility.Collapsed;
        InputOptionsPanel.Visibility   = cfg.Effect == EffectKind.InputReactive ? Visibility.Visible : Visibility.Collapsed;

        UpdatePillGroupSelection(MonitorSourcePills, cfg.MonitorSource);
        UpdatePillGroupSelection(MonitorStylePills, cfg.MonitorStyle);
        LblMonitorLive.Text = _engine.Sensors.FormatMetric(cfg.MonitorSource);
        BtnElevateCpuTemp.Visibility = (cfg.MonitorSource == MonitorSourceKind.CpuTemp && !_engine.Sensors.IsCpuTempAvailable)
            ? Visibility.Visible : Visibility.Collapsed;

        string unit = (cfg.MonitorSource is MonitorSourceKind.GpuTemp or MonitorSourceKind.CpuTemp) ? "°C" : "%";
        SliderThreshLow.Value = cfg.ThresholdLow;
        SliderThreshHigh.Value = cfg.ThresholdHigh;
        LblThreshLow.Text = $"{cfg.ThresholdLow}{unit}";
        LblThreshHigh.Text = $"{cfg.ThresholdHigh}{unit}";

        MonLowCircle.Fill  = ToMediaBrush(cfg.GetLowColor());
        MonMidCircle.Fill  = ToMediaBrush(cfg.GetMidColor());
        MonHighCircle.Fill = ToMediaBrush(cfg.GetHighColor());

        UpdatePillGroupSelection(MusicStylePills, cfg.MusicMode);
        MusicTriBandColors.Visibility = cfg.MusicMode == MusicReactiveStyle.TriBandSpectrum ? Visibility.Visible : Visibility.Collapsed;
        SliderAudioGain.Value = cfg.AudioGain;
        LblAudioGain.Text = $"{cfg.AudioGain}%";
        MusicBassCircle.Fill   = ToMediaBrush(cfg.GetBassColor());
        MusicMidCircle.Fill    = ToMediaBrush(cfg.GetAudioMidColor());
        MusicTrebleCircle.Fill = ToMediaBrush(cfg.GetTrebleColor());

        UpdatePillGroupSelection(ScreenRegionPills, cfg.ScreenRegion);
        SliderScreenSat.Value = cfg.ScreenSaturation;
        LblScreenSat.Text = $"{cfg.ScreenSaturation}%";
        SliderScreenFloor.Value = cfg.ScreenMinFloor;
        LblScreenFloor.Text = $"{cfg.ScreenMinFloor}%";

        UpdatePillGroupSelection(InputSourcePills, cfg.InputSource);
        UpdatePillGroupSelection(InputStylePills, cfg.InputStyle);

        bool showColors = meta.UsesColor && !(cfg.Effect == EffectKind.MusicReactive && cfg.MusicMode == MusicReactiveStyle.TriBandSpectrum);
        ColorOptionsPanel.Visibility = showColors ? Visibility.Visible : Visibility.Collapsed;
        PaletteRow.Visibility = meta.UsesPalette ? Visibility.Visible : Visibility.Collapsed;
        BtnPickSecondary.Visibility = (meta.UsesSecondColor && cfg.PaletteIndex == 0) ? Visibility.Visible : Visibility.Collapsed;
        ChkRandomColor.Visibility = meta.UsesRandomFlag ? Visibility.Visible : Visibility.Collapsed;
        ChkUseBgColor.Visibility = meta.UsesBgFlag ? Visibility.Visible : Visibility.Collapsed;
        ChkRandomColor.IsChecked = cfg.RandomColors;
        ChkUseBgColor.IsChecked = cfg.UseBackgroundColor;
        BtnPickBackground.Visibility = (meta.UsesBgFlag && cfg.UseBackgroundColor) ? Visibility.Visible : Visibility.Collapsed;

        var selBg = new SolidColorBrush(MediaColor.FromRgb(211, 227, 253));
        var selBdr = new SolidColorBrush(MediaColor.FromRgb(211, 227, 253));
        var selFg = new SolidColorBrush(MediaColor.FromRgb(11, 87, 208));
        var idleBg = new SolidColorBrush(MediaColor.FromRgb(248, 249, 250));
        var idleBdr = new SolidColorBrush(MediaColor.FromRgb(218, 220, 224));
        var idleFg = new SolidColorBrush(MediaColor.FromRgb(60, 64, 67));
        foreach (var (palIdx, pill, lbl) in _palettePills)
        {
            bool active = palIdx == cfg.PaletteIndex;
            pill.Background = active ? selBg : idleBg;
            pill.BorderBrush = active ? selBdr : idleBdr;
            lbl.Foreground = active ? selFg : idleFg;
            lbl.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        PrimaryCircle.Fill = ToMediaBrush(cfg.GetPrimary());
        SecondaryCircle.Fill = ToMediaBrush(cfg.GetSecondary());
        BackgroundCircle.Fill = ToMediaBrush(cfg.GetBackground());

        var ringBrush = new SolidColorBrush(MediaColor.FromRgb(26, 115, 232));
        foreach (var (preset, ring) in _presetDots)
        {
            bool match = !cfg.RandomColors && cfg.PaletteIndex == 0 &&
                         preset.PrimaryHex.Equals(cfg.PrimaryColor, StringComparison.OrdinalIgnoreCase) &&
                         (!meta.UsesSecondColor || preset.SecondaryHex.Equals(cfg.SecondaryColor, StringComparison.OrdinalIgnoreCase));
            ring.Stroke = match ? ringBrush : System.Windows.Media.Brushes.Transparent;
        }

        bool hasShape = !string.IsNullOrEmpty(meta.ShapeLabel);
        DirectionShapeRow.Visibility = (meta.UsesDirection || hasShape) ? Visibility.Visible : Visibility.Collapsed;
        DirectionPillsPanel.Visibility = meta.UsesDirection ? Visibility.Visible : Visibility.Collapsed;
        ShapeSliderBox.Visibility = hasShape ? Visibility.Visible : Visibility.Collapsed;
        if (hasShape) LblShapeTitle.Text = meta.ShapeLabel;
        UpdatePillGroupSelection(DirectionPillsPanel, cfg.Direction);

        SpeedRow.Visibility = meta.UsesSpeed ? Visibility.Visible : Visibility.Collapsed;
        LblSpeedTitle.Text = cfg.Effect == EffectKind.ScreenAmbilight ? "响应平滑" : "动态速度";

        UpdatePillGroupSelection(ColorOrderPills, cfg.MotherboardColorOrder);
        UpdateLocateButtons();

        if (!cfg.LightsEnabled)
        {
            var offBrush = new SolidColorBrush(MediaColor.FromRgb(218, 220, 224));
            foreach (var d in _topStripDots) d.Background = offBrush;
            foreach (var d in _topRam0Dots) d.Background = offBrush;
            foreach (var d in _topRam1Dots) d.Background = offBrush;
        }

        RefreshSubtitleText(cfg);
        _initializingUi = false;
    }

    private void UpdateModeTileVisuals(LightConfig cfg)
    {
        var activeBg = new SolidColorBrush(MediaColor.FromRgb(211, 227, 253));
        var activeBdr = new SolidColorBrush(MediaColor.FromRgb(26, 115, 232));
        var idleBg   = new SolidColorBrush(MediaColor.FromRgb(248, 249, 250));
        var idleBdr  = new SolidColorBrush(MediaColor.FromRgb(236, 239, 244));
        var activeFg = new SolidColorBrush(MediaColor.FromRgb(11, 87, 208));
        var idleIcon = new SolidColorBrush(MediaColor.FromRgb(95, 99, 104));
        var idleText = new SolidColorBrush(MediaColor.FromRgb(60, 64, 67));

        foreach (var (kind, refs) in _modeCards)
        {
            bool active = (kind == cfg.Effect) && cfg.LightsEnabled;
            refs.Card.Background = active ? activeBg : idleBg;
            refs.Card.BorderBrush = active ? activeBdr : idleBdr;
            refs.Icon.Stroke = active ? activeFg : idleIcon;
            refs.Label.Foreground = active ? activeFg : idleText;
            refs.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateSyncCardVisuals(SyncTopology selected)
    {
        var selBg = new SolidColorBrush(MediaColor.FromRgb(232, 240, 254));
        var selBdr = new SolidColorBrush(MediaColor.FromRgb(26, 115, 232));
        var selFg = new SolidColorBrush(MediaColor.FromRgb(11, 87, 208));
        var idleBg = new SolidColorBrush(MediaColor.FromRgb(248, 249, 250));
        var idleBdr = new SolidColorBrush(MediaColor.FromRgb(226, 231, 238));
        var idleTitle = new SolidColorBrush(MediaColor.FromRgb(31, 31, 31));
        var idleDesc = new SolidColorBrush(MediaColor.FromRgb(95, 99, 104));

        foreach (var item in _syncCards)
        {
            bool active = item.Value == selected;
            item.Card.Background = active ? selBg : idleBg;
            item.Card.BorderBrush = active ? selBdr : idleBdr;
            item.Title.Foreground = active ? selFg : idleTitle;
            item.Desc.Foreground = active ? selFg : idleDesc;
        }
    }

    private static SolidColorBrush ToMediaBrush(RgbColor c) =>
        new(MediaColor.FromRgb(c.R, c.G, c.B));

    private void OnFramePreviewReady(RgbColor[] strip24, RgbColor[] ram0, RgbColor[] ram1)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            var cfg = _engine.SnapshotConfig();
            if (!cfg.LightsEnabled || cfg.Brightness == 0)
                return;

            for (int i = 0; i < 20; i++)
            {
                int src = (i * 24) / 20;
                _topStripDots[i].Background = ToMediaBrush(strip24[src]);
            }
            for (int i = 0; i < 8; i++)
            {
                _topRam0Dots[i].Background = ToMediaBrush(ram0[i]);
                _topRam1Dots[i].Background = ToMediaBrush(ram1[i]);
            }

            if (cfg.Effect == EffectKind.MusicReactive)
            {
                var spec = _engine.LatestSpectrum;
                BarBass.Width   = Math.Max(3, spec.Bass * 28.0);
                BarMid.Width    = Math.Max(3, spec.Mid * 28.0);
                BarTreble.Width = Math.Max(3, spec.Treble * 28.0);
            }
        });
    }

    private void RefreshOemGuardAsync()
    {
        Task.Run(() =>
        {
            var status = OemConflictGuard.CheckStatus();
            Dispatcher.BeginInvoke(() =>
            {
                _oemStatus = status;
                ApplyOemGuardUi();
                RefreshAlertBanner();
            });
        });
    }

    private void ApplyOemGuardUi()
    {
        var okFg = new SolidColorBrush(MediaColor.FromRgb(19, 115, 51));
        var warnFg = new SolidColorBrush(MediaColor.FromRgb(176, 96, 0));

        LblOemTaskStatus.Text = _oemStatus.TaskDisabled ? "已禁用" : "仍开启 (开机自启)";
        LblOemTaskStatus.Foreground = _oemStatus.TaskDisabled ? okFg : warnFg;

        LblOemSvcStatus.Text = (_oemStatus.ServiceDisabled && !_oemStatus.ServiceRunning)
            ? "已彻底禁用"
            : (_oemStatus.ServiceRunning ? "正在运行！" : "未彻底禁用");
        LblOemSvcStatus.Foreground = (_oemStatus.ServiceDisabled && !_oemStatus.ServiceRunning) ? okFg : warnFg;

        LblUsbLockStatus.Text = _engine.Motherboard.IsConnected ? "已独占锁定主板" : "等待主板连接";
        LblUsbLockStatus.Foreground = _engine.Motherboard.IsConnected ? okFg : warnFg;

        if (_oemStatus.IsFullyProtected)
        {
            OemShieldBadge.Background = new SolidColorBrush(MediaColor.FromRgb(230, 244, 234));
            OemShieldBadgeText.Text = "已全面防护";
            OemShieldBadgeText.Foreground = okFg;
        }
        else
        {
            OemShieldBadge.Background = new SolidColorBrush(MediaColor.FromRgb(254, 247, 224));
            OemShieldBadgeText.Text = "存在干扰风险";
            OemShieldBadgeText.Foreground = warnFg;
        }
    }

    private void RefreshHardwareStatusUi()
    {
        var cfg = _engine.SnapshotConfig();
        RefreshSubtitleText(cfg);

        bool mbOk = _engine.Motherboard.IsConnected;
        bool ramOk = _engine.Ram.IsConnected;
        var green = new SolidColorBrush(MediaColor.FromRgb(30, 142, 62));
        var red   = new SolidColorBrush(MediaColor.FromRgb(217, 48, 37));
        MbDot.Fill = mbOk ? green : red;
        RamDot.Fill = ramOk ? green : red;

        if (cfg.Effect == EffectKind.SmartMonitor)
            LblMonitorLive.Text = _engine.Sensors.FormatMetric(cfg.MonitorSource);

        ApplyOemGuardUi();
        RefreshAlertBanner();
    }

    private void RefreshAlertBanner()
    {
        bool mbOk = _engine.Motherboard.IsConnected;
        string? conflict = LightingEngine.DetectConflictingProcess();

        if (!string.IsNullOrEmpty(conflict))
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBanner.Background = new SolidColorBrush(MediaColor.FromRgb(252, 232, 230));
            AlertBannerText.Foreground = new SolidColorBrush(MediaColor.FromRgb(197, 34, 31));
            AlertBannerText.Text = $"检测到 {conflict} 正在运行并可能抢占灯光，建议一键屏蔽原厂自启与后台服务。";
            BtnBannerAction.Content = "一键屏蔽并关闭";
            BtnBannerAction.Background = new SolidColorBrush(MediaColor.FromRgb(197, 34, 31));
            BtnBannerAction.Tag = "disable_oem";
        }
        else if (!_oemStatus.IsFullyProtected)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBanner.Background = new SolidColorBrush(MediaColor.FromRgb(254, 247, 224));
            AlertBannerText.Foreground = new SolidColorBrush(MediaColor.FromRgb(138, 75, 0));
            AlertBannerText.Text = "检测到 MAXSUN 原厂计划任务 (\\MaxsunSync2 Startup) 仍处于启用状态，开机 30 秒后可能抢占灯光。";
            BtnBannerAction.Content = "一键彻底屏蔽";
            BtnBannerAction.Background = new SolidColorBrush(MediaColor.FromRgb(176, 96, 0));
            BtnBannerAction.Tag = "disable_oem";
        }
        else if (!mbOk)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBanner.Background = new SolidColorBrush(MediaColor.FromRgb(252, 232, 230));
            AlertBannerText.Foreground = new SolidColorBrush(MediaColor.FromRgb(197, 34, 31));
            AlertBannerText.Text = $"主板状态：{_engine.Motherboard.StatusText}";
            BtnBannerAction.Content = "重试连接";
            BtnBannerAction.Background = new SolidColorBrush(MediaColor.FromRgb(197, 34, 31));
            BtnBannerAction.Tag = "reconnect";
        }
        else
        {
            AlertBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshSubtitleText(LightConfig cfg)
    {
        bool mbOk = _engine.Motherboard.IsConnected;
        bool ramOk = _engine.Ram.IsConnected;

        if (!cfg.LightsEnabled)
        {
            StatusDot.Fill = new SolidColorBrush(MediaColor.FromRgb(154, 160, 166));
            StatusSubtitle.Text = "灯光已关闭";
            return;
        }

        StatusDot.Fill = new SolidColorBrush((mbOk && ramOk)
            ? MediaColor.FromRgb(30, 142, 62)
            : MediaColor.FromRgb(249, 171, 0));

        var parts = new List<string>();
        if (mbOk) parts.Add("主板 B650M");
        if (ramOk) parts.Add($"内存 ×{_engine.Ram.ModuleCount}");

        string syncName = cfg.SyncMode switch
        {
            SyncTopology.Relay          => "空间顺延",
            SyncTopology.IndependentRam => "内存独立",
            _                           => "镜像同步"
        };

        string devSummary = parts.Count > 0 ? $"{string.Join(" · ", parts)} 已同步 · {syncName}" : "正在连接设备...";
        if (cfg.Effect == EffectKind.SmartMonitor)
            devSummary += $"  ·  {_engine.Sensors.FormatMetric(cfg.MonitorSource)}";

        StatusSubtitle.Text = devSummary;
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        _engine.SetUiVisible(true);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (e.ClickCount == 2) ToggleMaximize();
        else DragMove();
    }

    private void SwitchPower_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingUi) return;
        bool on = SwitchPower.IsChecked == true;
        _engine.ApplyConfig(cfg => cfg.LightsEnabled = on);
        SyncUiFromConfig();
    }

    private void BtnMin_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnMaxRestore_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        bool maxed = WindowState == WindowState.Maximized;
        RootGrid.Margin = maxed ? new Thickness(7) : new Thickness(0);
        MaxRestoreIcon.Data = Geometry.Parse(maxed
            ? "M 2,0 L 9,0 L 9,7 M 0,2 L 7,2 L 7,9 L 0,9 Z"
            : "M 0,0 L 9,0 L 9,9 L 0,9 Z");
        _engine.SetUiVisible(WindowState != WindowState.Minimized && IsVisible);
    }

    private void BtnBannerAction_Click(object sender, RoutedEventArgs e)
    {
        if (BtnBannerAction.Tag is string tag && tag == "reconnect")
            _engine.ReconnectHardware();
        else
            DisableOemWithPrompt();
    }

    private void BtnDisableOem_Click(object sender, RoutedEventArgs e) => DisableOemWithPrompt();

    private void BtnRestoreOem_Click(object sender, RoutedEventArgs e)
    {
        Task.Run(() =>
        {
            OemConflictGuard.RequestElevationAction("--restore-maxsun-oem");
            RefreshOemGuardAsync();
        });
    }

    private void DisableOemWithPrompt()
    {
        Task.Run(() =>
        {
            bool ok = OemConflictGuard.RequestElevationAction("--disable-maxsun-oem");
            if (ok)
            {
                Thread.Sleep(300);
                _engine.ReconnectHardware();
            }
            RefreshOemGuardAsync();
        });
    }

    private void BtnReconnect_Click(object sender, RoutedEventArgs e) => _engine.ReconnectHardware();

    private void DeviceToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingUi) return;
        bool mb = ChkMotherboard.IsChecked == true;
        bool ram = ChkRam.IsChecked == true;
        _engine.ApplyConfig(cfg =>
        {
            cfg.MotherboardEnabled = mb;
            cfg.RamEnabled = ram;
        });
    }

    private void ChkModeFlag_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingUi) return;
        bool rnd = ChkRandomColor.IsChecked == true;
        bool useBg = ChkUseBgColor.IsChecked == true;
        _engine.ApplyConfig(cfg =>
        {
            cfg.RandomColors = rnd;
            cfg.UseBackgroundColor = useBg;
        });
        SyncUiFromConfig();
    }

    private void BtnPickPrimary_Click(object sender, RoutedEventArgs e)
    {
        var cur = _engine.SnapshotConfig().GetPrimary();
        if (PickColorDialog(cur, out RgbColor picked))
        {
            _engine.ApplyConfig(cfg =>
            {
                cfg.PrimaryColor = picked.ToHex();
                cfg.PaletteIndex = 0;
                cfg.RandomColors = false;
                cfg.LightsEnabled = true;
            });
            SyncUiFromConfig();
        }
    }

    private void BtnPickSecondary_Click(object sender, RoutedEventArgs e)
    {
        var cur = _engine.SnapshotConfig().GetSecondary();
        if (PickColorDialog(cur, out RgbColor picked))
        {
            _engine.ApplyConfig(cfg =>
            {
                cfg.SecondaryColor = picked.ToHex();
                cfg.PaletteIndex = 0;
                cfg.RandomColors = false;
                cfg.LightsEnabled = true;
            });
            SyncUiFromConfig();
        }
    }

    private void BtnPickBackground_Click(object sender, RoutedEventArgs e)
    {
        var cur = _engine.SnapshotConfig().GetBackground();
        if (PickColorDialog(cur, out RgbColor picked))
        {
            _engine.ApplyConfig(cfg =>
            {
                cfg.BackgroundColor = picked.ToHex();
                cfg.UseBackgroundColor = true;
            });
            SyncUiFromConfig();
        }
    }

    private void BtnMonColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string slot) return;
        var cfg = _engine.SnapshotConfig();
        RgbColor cur = slot switch
        {
            "Mid"  => cfg.GetMidColor(),
            "High" => cfg.GetHighColor(),
            _      => cfg.GetLowColor()
        };
        if (PickColorDialog(cur, out RgbColor picked))
        {
            _engine.ApplyConfig(c =>
            {
                if (slot == "Mid") c.MidColor = picked.ToHex();
                else if (slot == "High") c.HighColor = picked.ToHex();
                else c.LowColor = picked.ToHex();
            });
            SyncUiFromConfig();
        }
    }

    private void BtnMusicColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string band) return;
        var cfg = _engine.SnapshotConfig();
        RgbColor cur = band switch
        {
            "Mid"    => cfg.GetAudioMidColor(),
            "Treble" => cfg.GetTrebleColor(),
            _        => cfg.GetBassColor()
        };
        if (PickColorDialog(cur, out RgbColor picked))
        {
            _engine.ApplyConfig(c =>
            {
                if (band == "Mid") c.AudioMidColor = picked.ToHex();
                else if (band == "Treble") c.TrebleColor = picked.ToHex();
                else c.BassColor = picked.ToHex();
            });
            SyncUiFromConfig();
        }
    }

    private static bool PickColorDialog(RgbColor initial, out RgbColor result)
    {
        using var dlg = new Forms.ColorDialog
        {
            Color = System.Drawing.Color.FromArgb(initial.R, initial.G, initial.B),
            FullOpen = true,
            AnyColor = true
        };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            result = new RgbColor(dlg.Color.R, dlg.Color.G, dlg.Color.B);
            return true;
        }
        result = initial;
        return false;
    }

    private void SliderThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int lo = (int)Math.Round(SliderThreshLow.Value);
        int hi = (int)Math.Round(SliderThreshHigh.Value);
        if (hi < lo + 5)
        {
            hi = Math.Min(100, lo + 5);
            if (lo > hi - 5) lo = Math.Max(5, hi - 5);
        }
        _engine.ApplyConfig(cfg =>
        {
            cfg.ThresholdLow = lo;
            cfg.ThresholdHigh = hi;
        });
        var curCfg = _engine.SnapshotConfig();
        string unit = (curCfg.MonitorSource is MonitorSourceKind.GpuTemp or MonitorSourceKind.CpuTemp) ? "°C" : "%";
        LblThreshLow.Text = $"{lo}{unit}";
        LblThreshHigh.Text = $"{hi}{unit}";
    }

    private void SliderAudioGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int val = (int)Math.Round(e.NewValue);
        LblAudioGain.Text = $"{val}%";
        _engine.ApplyConfig(cfg => cfg.AudioGain = val);
    }

    private void SliderScreen_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int sat = (int)Math.Round(SliderScreenSat.Value);
        int flr = (int)Math.Round(SliderScreenFloor.Value);
        LblScreenSat.Text = $"{sat}%";
        LblScreenFloor.Text = $"{flr}%";
        _engine.ApplyConfig(cfg =>
        {
            cfg.ScreenSaturation = sat;
            cfg.ScreenMinFloor = flr;
        });
    }

    private void SliderShape_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int val = (int)Math.Round(e.NewValue);
        LblShapeValue.Text = $"{val}%";
        _engine.ApplyConfig(cfg => cfg.DensityOrLength = val);
    }

    private void SliderBrightness_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int val = (int)Math.Round(e.NewValue);
        LblBrightness.Text = $"{val}%";
        _engine.ApplyConfig(cfg => cfg.Brightness = val);
    }

    private void SliderSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int val = (int)Math.Round(e.NewValue);
        LblSpeed.Text = $"{val}%";
        _engine.ApplyConfig(cfg => cfg.Speed = val);
    }

    private void SliderLedCount_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingUi) return;
        int c1 = (int)Math.Round(SliderCh1.Value);
        int c2 = (int)Math.Round(SliderCh2.Value);
        LblCh1Count.Text = $"{c1} 颗";
        LblCh2Count.Text = $"{c2} 颗";
        _engine.ApplyConfig(cfg =>
        {
            cfg.Channel1LedCount = c1;
            cfg.Channel2LedCount = c2;
        });
    }

    private void BtnLedPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.Tag?.ToString(), out int count))
        {
            count = Math.Clamp(count, 1, 128);
            _engine.ApplyConfig(cfg =>
            {
                cfg.Channel1LedCount = count;
                cfg.Channel2LedCount = count;
            });
            SyncUiFromConfig();
        }
    }

    private void BtnLocateChannel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && int.TryParse(btn.Tag?.ToString(), out int ch))
        {
            int? next = _engine.ActiveCalibrationChannel == ch ? null : ch;
            _engine.SetLedCalibrationProbe(next);
            UpdateLocateButtons();
        }
    }

    private void UpdateLocateButtons()
    {
        int? active = _engine.ActiveCalibrationChannel;
        StyleLocateButton(BtnLocateCh1, active == 1);
        StyleLocateButton(BtnLocateCh2, active == 2);
    }

    private static void StyleLocateButton(System.Windows.Controls.Button btn, bool active)
    {
        btn.Content = active ? "关闭定位" : "定位末端";
        btn.Background = new SolidColorBrush(active ? MediaColor.FromRgb(211, 227, 253) : MediaColor.FromRgb(241, 243, 244));
        btn.Foreground = new SolidColorBrush(active ? MediaColor.FromRgb(11, 87, 208) : MediaColor.FromRgb(60, 64, 67));
    }

    private void BtnTestColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _engine.SetLedCalibrationProbe(null);
            UpdateLocateButtons();
            _engine.TriggerColorOrderTest(RgbColor.FromHex(hex, RgbColor.White), 1800);
        }
    }

    private void BtnElevateCpuTemp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (string.IsNullOrEmpty(exePath)) return;

            Process.Start(new ProcessStartInfo(exePath) { UseShellExecute = true, Verb = "runas" });

            _explicitExit = true;
            _engine.SnapshotConfig().Save();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            System.Windows.Application.Current.Shutdown();
        }
        catch { }
    }

    private void ChkOption_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingUi) return;
        bool minTray = ChkMinToTray.IsChecked == true;
        bool offExit = ChkOffOnExit.IsChecked == true;
        _engine.ApplyConfig(cfg =>
        {
            cfg.MinimizeToTrayOnClose = minTray;
            cfg.TurnOffOnExit = offExit;
        });
    }

    private void ChkAutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingUi) return;
        SetAutoStart(ChkAutoStart.IsChecked == true);
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, false);
            return key?.GetValue(AutoStartValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch { return false; }
    }

    private static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutoStartRegKey, true);
            if (key == null) return;
            if (enable)
            {
                string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrEmpty(exePath))
                    key.SetValue(AutoStartValueName, $"\"{exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(AutoStartValueName, false);
            }
        }
        catch { }
    }

    private void BtnShortcut_Click(object sender, RoutedEventArgs e)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string lnkPath = System.IO.Path.Combine(desktop, "MaxsunLight 灯光控制.lnk");
        BtnShortcut.Content = CreateShortcut(lnkPath) ? "✓ 已创建到桌面" : "创建失败";
    }

    private void BtnStartMenuShortcut_Click(object sender, RoutedEventArgs e)
    {
        string startMenu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        string lnkPath = System.IO.Path.Combine(startMenu, "MaxsunLight 灯光控制.lnk");
        BtnStartMenuShortcut.Content = CreateShortcut(lnkPath) ? "✓ 已固定到开始菜单" : "创建失败";
    }

    private void BtnOpenConfigDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? dir = System.IO.Path.GetDirectoryName(LightConfig.ConfigPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch { }
    }

    private static bool CreateShortcut(string lnkPath)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (string.IsNullOrEmpty(exePath)) return false;

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType != null)
            {
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic shortcut = shell.CreateShortcut(lnkPath);
                shortcut.TargetPath = exePath;
                shortcut.WorkingDirectory = System.IO.Path.GetDirectoryName(exePath);
                shortcut.Description = "MaxsunLight 铭瑄桌面灯控中心";
                shortcut.IconLocation = $"{exePath},0";
                shortcut.Save();
                return true;
            }
        }
        catch { }
        return false;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
}
