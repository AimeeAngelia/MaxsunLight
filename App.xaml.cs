using System.Reflection;
using System.Windows;
using MaxsunLight.Engine;
using MaxsunLight.Models;
using MaxsunLight.Services;

namespace MaxsunLight;

public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\MaxsunLight_SingleInstance_Mutex";
    private const string EventName = @"Local\MaxsunLight_Activate_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private LightingEngine? _engine;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--disable-maxsun-oem", StringComparison.OrdinalIgnoreCase)))
        {
            int code = OemConflictGuard.ExecuteDisableOemElevated();
            Shutdown(code);
            return;
        }

        if (e.Args.Any(a => a.Equals("--restore-maxsun-oem", StringComparison.OrdinalIgnoreCase)))
        {
            int code = OemConflictGuard.ExecuteRestoreOemElevated();
            Shutdown(code);
            return;
        }

        if (e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            RunSelfTestAndExit();
            return;
        }

        _instanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(EventName);
                evt.Set();
            }
            catch { }
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);

        SessionEnding += (_, _) =>
        {
            _mainWindow?.NotifySystemSessionEnding();
            _engine?.SnapshotConfig().Save();
        };

        var config = LightConfig.Load();
        _engine = new LightingEngine(config);
        _engine.Start();

        bool startMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-m", StringComparison.OrdinalIgnoreCase));

        _mainWindow = new MainWindow(_engine, startMinimized);
        MainWindow = _mainWindow;

        if (!startMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            _engine.SetUiVisible(false);
        }

        ThreadPool.RegisterWaitForSingleObject(
            _activateEvent,
            (_, _) => Dispatcher.BeginInvoke(() => _mainWindow?.RestoreFromTray()),
            null,
            -1,
            executeOnlyOnce: false);
    }

    public static System.Drawing.Icon LoadEmbeddedAppIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MaxsunLight.Resources.app.ico");
            if (stream != null)
                return new System.Drawing.Icon(stream);
        }
        catch { }

        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var bg = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(26, 115, 232));
            g.FillEllipse(bg, 2, 2, 28, 28);
            using var core = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            g.FillEllipse(core, 10, 10, 12, 12);
        }
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    private void RunSelfTestAndExit()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            var cfg = LightConfig.Load();
            cfg.MotherboardColorOrder = ColorByteOrder.RBG;
            cfg.SyncMode = SyncTopology.Mirror;

            using var engine = new LightingEngine(cfg);
            int previewFrames = 0;
            engine.FramePreviewReady += (_, _, _) => Interlocked.Increment(ref previewFrames);
            engine.Start();
            Thread.Sleep(250);

            sb.AppendLine($"MB_Connected={engine.Motherboard.IsConnected} | {engine.Motherboard.StatusText}");
            sb.AppendLine($"RAM_Connected={engine.Ram.IsConnected} | Modules={engine.Ram.ModuleCount} | {engine.Ram.StatusText}");
            sb.AppendLine($"Sensors=GPU:{engine.Sensors.GpuName} Temp={engine.Sensors.GpuTempC}C GpuLoad={engine.Sensors.GpuLoadPercent}% Vram={engine.Sensors.GpuVramPercent}% CpuLoad={engine.Sensors.CpuLoadPercent}% Ram={engine.Sensors.SystemRamPercent}% CpuTempAvail={engine.Sensors.IsCpuTempAvailable}");

            var oem = OemConflictGuard.CheckStatus();
            sb.AppendLine($"OemGuard=Protected:{oem.IsFullyProtected} TaskDis:{oem.TaskDisabled} SvcDis:{oem.ServiceDisabled}");

            var allEffects = Enum.GetValues<EffectKind>();
            foreach (var eff in allEffects)
            {
                if (eff == EffectKind.InputReactive)
                    engine.RawInput.InjectTestPulse();
                engine.ApplyConfig(c => c.Effect = eff, save: false);
                Thread.Sleep(90);
            }
            sb.AppendLine($"TestedEffects={allEffects.Length}");

            foreach (var topo in Enum.GetValues<SyncTopology>())
            {
                engine.ApplyConfig(c =>
                {
                    c.Effect = EffectKind.DualAurora;
                    c.SyncMode = topo;
                }, save: false);
                Thread.Sleep(80);
            }

            engine.ApplyConfig(c =>
            {
                c.LightsEnabled = true;
                c.MotherboardEnabled = true;
                c.RamEnabled = true;
                c.MotherboardColorOrder = ColorByteOrder.RBG;
                c.SyncMode = SyncTopology.Mirror;
                c.Effect = EffectKind.DualAurora;
                c.PrimaryColor = "#1A73E8";
                c.SecondaryColor = "#8B5CF6";
                c.MinimizeToTrayOnClose = true;
            }, save: true);
            Thread.Sleep(220);

            var reloaded = LightConfig.Load();
            sb.AppendLine($"ConfigReloaded=Effect:{reloaded.Effect} Order:{reloaded.MotherboardColorOrder} MinTray:{reloaded.MinimizeToTrayOnClose}");

            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            sb.AppendLine($"PreviewFrames={previewFrames}");
            sb.AppendLine($"WorkingSetMB={proc.WorkingSet64 / (1024.0 * 1024.0):F1}");
            sb.AppendLine("SELF_TEST=PASS");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"SELF_TEST=FAIL: {ex}");
        }

        string reportPath = System.IO.Path.Combine(AppContext.BaseDirectory, "selftest.log");
        System.IO.File.WriteAllText(reportPath, sb.ToString());
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _engine?.Dispose();
        _activateEvent?.Dispose();
        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }
}
