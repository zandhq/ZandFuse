using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace ZandFuse.Service;

/// <summary>Registers and removes the Windows service. Runs elevated, started by the setup or the app.</summary>
internal static class Installer
{
    private const string Name = "ZandMultiNet";

    public static int Install(string? owner)
    {
        string exe = Environment.ProcessPath!;
        // The service runs as SYSTEM. From a folder anyone can write to, that would hand out admin rights.
        string[] safe = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)];
        if (!safe.Any(s => exe.StartsWith(s + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) { Console.Error.WriteLine("Install ZandFuse to Program Files first."); return 2; }
        if (owner is not null)
        {
            SecurityIdentifier sid;
            try { sid = new SecurityIdentifier(owner); } catch (ArgumentException) { return 3; }
            using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\ZandFuse");
            key.SetValue("Owner", sid.Value);
        }
        using (var existing = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}"))
        {
            if (existing is null) { if (Control("create", Name, "binPath=", $"\"{exe}\"", "start=", "auto", "DisplayName=", "Zand MultiNet") != 0) return 4; }
            else { Stop(); Control("config", Name, "binPath=", $"\"{exe}\"", "start=", "auto"); }
        }
        Control("description", Name, "Shares internet traffic between connections and applies the connection chosen for each app.");
        Control("failure", Name, "reset=", "86400", "actions=", "restart/2000/restart/10000/restart/60000");
        return Control("start", Name) == 0 ? 0 : 5;
    }

    public static int Uninstall()
    {
        Stop();
        WifiPolicy.Apply(false);
        return Control("delete", Name) is 0 or 1060 ? 0 : 6;
    }

    private static void Stop()
    {
        if (Control("stop", Name) != 0) return;
        for (int i = 0; i < 100; i++)
        {
            var others = Process.GetProcessesByName("ZandFuse.Service").Where(p => p.Id != Environment.ProcessId && p.SessionId == 0).ToList();
            if (others.Count == 0) return;
            Thread.Sleep(150);
        }
    }

    private static int Control(params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (string a in arguments) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}
