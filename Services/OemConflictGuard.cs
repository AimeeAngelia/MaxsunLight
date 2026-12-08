using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MaxsunLight.Services;

public sealed record OemGuardStatus(
    bool TaskDisabled,
    bool ServiceDisabled,
    bool ServiceRunning,
    bool ProcessRunning,
    bool ConfigAutoStartOff)
{
    public bool IsFullyProtected => TaskDisabled && ServiceDisabled && !ServiceRunning && !ProcessRunning;
}

/// <summary>
/// Detects and cleanly disables/restores MAXSUN Sync 2 OEM auto-start vectors
/// (Scheduled Task "\MaxsunSync2 Startup", service "MaxsunSyncService", and OEM processes)
/// using standard Windows UAC elevation only when explicitly invoked by the user.
/// </summary>
public static class OemConflictGuard
{
    private const string OemTaskName = @"\MaxsunSync2 Startup";
    private const string OemServiceName = "MaxsunSyncService";
    private const string OemConfigPath = @"C:\ProgramData\Maxsun\MaxsunSync2\config.json";
    private static readonly string[] OemProcessNames =
    [
        "MaxsunSync2",
        "AudioCapture",
        "InputCapture",
        "MonitorDataCapture"
    ];

    public static OemGuardStatus CheckStatus()
    {
        bool serviceDisabled = false;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{OemServiceName}", false);
            if (key == null)
            {
                serviceDisabled = true; // Not installed
            }
            else if (key.GetValue("Start") is int startVal)
            {
                serviceDisabled = startVal == 4; // 4 = SERVICE_DISABLED
            }
        }
        catch
        {
            serviceDisabled = false;
        }

        bool serviceRunning = false;
        try
        {
            serviceRunning = Process.GetProcessesByName(OemServiceName).Length > 0;
        }
        catch { }

        bool processRunning = false;
        foreach (string procName in OemProcessNames)
        {
            try
            {
                if (Process.GetProcessesByName(procName).Length > 0)
                {
                    processRunning = true;
                    break;
                }
            }
            catch { }
        }

        bool taskDisabled = true;
        try
        {
            var (code, stdout) = RunHidden("schtasks.exe", $"/Query /TN \"{OemTaskName}\" /FO CSV /NH", 2000);
            if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                taskDisabled = stdout.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
                               stdout.Contains("禁用", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch
        {
            taskDisabled = true;
        }

        bool cfgOff = true;
        try
        {
            if (File.Exists(OemConfigPath))
            {
                string txt = File.ReadAllText(OemConfigPath);
                cfgOff = !Regex.IsMatch(txt, "\"autoStart\"\\s*:\\s*true", RegexOptions.IgnoreCase);
            }
        }
        catch
        {
            cfgOff = true;
        }

        return new OemGuardStatus(taskDisabled, serviceDisabled, serviceRunning, processRunning, cfgOff);
    }

    public static bool RequestElevationAction(string flag)
    {
        try
        {
            string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
            if (string.IsNullOrEmpty(exePath))
                return false;

            var psi = new ProcessStartInfo(exePath, flag)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            using var proc = Process.Start(psi);
            if (proc == null)
                return false;

            proc.WaitForExit(12000);
            return proc.HasExited && proc.ExitCode == 0;
        }
        catch
        {
            return false; // User declined UAC
        }
    }

    public static int ExecuteDisableOemElevated()
    {
        try
        {
            RunHidden("schtasks.exe", $"/Change /TN \"{OemTaskName}\" /Disable", 4000);

            foreach (string procName in OemProcessNames)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        try { p.Kill(entireProcessTree: true); } catch { }
                    }
                }
                catch { }
            }

            RunHidden("sc.exe", $"stop {OemServiceName}", 4000);
            RunHidden("sc.exe", $"config {OemServiceName} start= disabled", 4000);

            // Force-kill MaxsunSyncService if it lingered
            try
            {
                foreach (var p in Process.GetProcessesByName(OemServiceName))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch { }

            if (File.Exists(OemConfigPath))
            {
                try
                {
                    string txt = File.ReadAllText(OemConfigPath);
                    string updated = Regex.Replace(
                        txt,
                        "(\"autoStart\"\\s*:\\s*)true",
                        "${1}false",
                        RegexOptions.IgnoreCase);
                    if (!string.Equals(txt, updated, StringComparison.Ordinal))
                        File.WriteAllText(OemConfigPath, updated);
                }
                catch { }
            }

            return 0;
        }
        catch
        {
            return 1;
        }
    }

    public static int ExecuteRestoreOemElevated()
    {
        try
        {
            RunHidden("schtasks.exe", $"/Change /TN \"{OemTaskName}\" /Enable", 4000);
            RunHidden("sc.exe", $"config {OemServiceName} start= demand", 4000);
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static (int ExitCode, string Output) RunHidden(string fileName, string arguments, int timeoutMs)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "");
        string output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(timeoutMs);
        return (proc.HasExited ? proc.ExitCode : -1, output);
    }
}
