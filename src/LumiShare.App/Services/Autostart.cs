using System.Diagnostics;
using Microsoft.Win32;

namespace LumiShare.App;

public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "HuaweiShare";
    private const string LegacyValueName = "LumiShare";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (key == null) return false;
            foreach (var name in new[] { ValueName, LegacyValueName })
            {
                if (key.GetValue(name) is string s && s.Length > 0) return true;
            }
            return false;
        }
        catch { return false; }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (exe == null) return;
                key.DeleteValue(LegacyValueName, false);
                key.SetValue(ValueName, $"\"{exe}\" --minimized");
            }
            else
            {
                key.DeleteValue(ValueName, false);
                key.DeleteValue(LegacyValueName, false);
            }
        }
        catch { }
    }
}

public static class FirewallHelper
{
    private const string RuleName = "HuaweiShare";

    public static bool RulesPresent()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", $"advfirewall firewall show rule name={RuleName}")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return false;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            return output.Contains(RuleName, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static void RequestElevatedFix()
    {
        try
        {
            var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (exe == null) return;
            Process.Start(new ProcessStartInfo(exe, "--firewall-elevated")
            {
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch { }
    }

    public static int ApplyRules()
    {
        var exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (exe == null) return 1;
        var commands = new[]
        {
            $"advfirewall firewall delete rule name={RuleName}",
            $"advfirewall firewall add rule name={RuleName} dir=in action=allow program=\"{exe}\" enable=yes profile=any",
            $"advfirewall firewall add rule name={RuleName} dir=out action=allow program=\"{exe}\" enable=yes profile=any",
            $"advfirewall firewall add rule name={RuleName}-TCP dir=in action=allow protocol=TCP localport=5684 profile=any",
            $"advfirewall firewall add rule name={RuleName}-UDP dir=in action=allow protocol=UDP localport=5684 profile=any",
        };
        foreach (var args in commands)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo("netsh", args)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                });
                p?.WaitForExit(4000);
            }
            catch { }
        }
        return 0;
    }
}
