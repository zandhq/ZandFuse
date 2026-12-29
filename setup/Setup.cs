// The installer and, compiled without the payload, the uninstaller.
// Built with the C# 5 compiler that ships inside Windows, so it runs on any Windows 11 PC as is.
//
// The window runs with normal rights. Only the step that needs them starts again elevated, and gets
// the account that asked, so the app belongs to the right person even if somebody else types the password.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ZandFuse Setup")]
[assembly: AssemblyProduct("ZandFuse")]

internal static class Setup
{
    private const string Product = "ZandFuse", Version = BuildInfo.Version; // BuildInfo is written by build.ps1
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZandFuse";
    private static readonly string Target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Product);
    private static readonly string Shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "ZandFuse.lnk");
    private static readonly string AppExe = Path.Combine(Target, "ZandFuse.exe");
    private static readonly string ServiceExe = Path.Combine(Target, "ZandFuse.Service.exe");
    // Up to version 1.1.3 the app had another name. Installing over it takes its data along and removes it.
    private const string OldProduct = "Zand Download Manager", OldKey = @"SOFTWARE\ZandDM", NewKey = @"SOFTWARE\ZandFuse";
    private static readonly string OldTarget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), OldProduct);
    private static readonly string OldAppExe = Path.Combine(OldTarget, "ZandDM.exe");
    private static readonly string OldServiceExe = Path.Combine(OldTarget, "ZandDM.Service.exe");
    private static string _error;

    private static bool HasPayload { get { return Assembly.GetExecutingAssembly().GetManifestResourceInfo("payload.zip") != null; } }

    [STAThread]
    private static int Main(string[] args)
    {
        var a = new List<string>(args);
        // Started by the app, we would inherit its folder as ours, and Windows does not let go of a folder somebody works in.
        Environment.CurrentDirectory = Environment.SystemDirectory;
        if (a.Contains("/elevated-install")) return Guard(delegate { Install(Owner(a)); });
        if (a.Contains("/elevated-remove")) return Guard(Remove);
        if (a.Contains("/S")) return HasPayload ? RunInstall(a.Contains("/nostart")) : RunRemove(a.Contains("/forget"));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Dialog(HasPayload, HasPayload && a.Contains("/update")));
        return 0;
    }

    private static string Owner(List<string> a)
    {
        int i = a.IndexOf("/owner");
        return new SecurityIdentifier(i >= 0 && i + 1 < a.Count ? a[i + 1] : "").Value;
    }

    private static int Guard(Action work)
    {
        try { work(); return 0; }
        catch (Exception e)
        {
            // Only administrators can write here, so nobody can plant a message or a link for us to follow.
            try { using (var k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\ZandFuse")) k.SetValue("SetupError", e.Message); } catch (Exception) { }
            return 1;
        }
    }

    // ------------------------------------------------------------ normal rights

    public static string LastError { get { return _error; } }

    public static int RunInstall(bool noStart)
    {
        CloseApp();
        string sid = WindowsIdentity.GetCurrent().User.Value;
        int code = Elevate("/elevated-install /owner " + sid);
        // The app itself must run with normal rights, so it is started from here and not from the elevated part.
        if (code == 0 && !noStart) Process.Start(new ProcessStartInfo(AppExe) { UseShellExecute = true, WorkingDirectory = Target });
        return code;
    }

    public static int RunRemove(bool forget)
    {
        CloseApp();
        int code = Elevate("/elevated-remove");
        if (code != 0) return code;
        using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true)) if (run != null) run.DeleteValue("ZandFuse", false);
        foreach (string browser in new[] { @"Google\Chrome", @"Microsoft\Edge", @"BraveSoftware\Brave-Browser", "Chromium" })
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\" + browser + @"\NativeMessagingHosts\com.zandfuse.host", false);
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Product);
        if (forget && Directory.Exists(data)) try { Directory.Delete(data, true); } catch (IOException) { }
        return 0;
    }

    /// <summary>Asks the running app to save its downloads and close.</summary>
    private static void CloseApp()
    {
        foreach (string exe in new[] { AppExe, OldAppExe })
        {
            if (!File.Exists(exe)) continue;
            try { using (var p = Process.Start(new ProcessStartInfo(exe, "--exit") { UseShellExecute = false })) p.WaitForExit(5000); }
            catch (System.ComponentModel.Win32Exception) { continue; }
            for (int i = 0; i < 60 && Running(exe); i++) Thread.Sleep(200);
        }
    }

    private static bool Running(string exe)
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            using (p) try { if (string.Equals(p.MainModule.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; } catch (Exception) { }
        return false;
    }

    /// <summary>Given up: brings back the version that was running before.</summary>
    private static void Reopen()
    {
        string exe = File.Exists(AppExe) ? AppExe : OldAppExe;
        if (File.Exists(exe) && !Running(exe)) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) }).Dispose();
    }

    private static int Elevate(string arguments)
    {
        try
        {
            using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, arguments) { UseShellExecute = true, Verb = "runas" }))
            {
                p.WaitForExit();
                if (p.ExitCode != 0)
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ZandFuse")) _error = k == null ? "Something went wrong." : (k.GetValue("SetupError") as string) ?? "Something went wrong.";
                return p.ExitCode;
            }
        }
        catch (System.ComponentModel.Win32Exception) { _error = "Windows needs your permission to continue. Nothing was changed."; return 2; }
    }

    // ------------------------------------------------------------ elevated

    private static void Install(string owner)
    {
        string fresh = Target + ".new", old = Target + ".old";
        foreach (string leftover in new[] { fresh, old }) if (Directory.Exists(leftover)) Directory.Delete(leftover, true);
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read)) zip.ExtractToDirectory(fresh);

        bool service = File.Exists(ServiceExe), update = Directory.Exists(Target), renamed = !update && File.Exists(OldServiceExe);
        if (service || renamed) StopService();
        try { if (update) Retry(delegate { Directory.Move(Target, old); }, "Something still uses the program folder. Close other windows that show it and try again."); }
        catch (Exception)
        {
            // Nothing was replaced yet, so the version that is there goes on working.
            if (service) Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), "start ZandMultiNet");
            try { Directory.Delete(fresh, true); } catch (IOException) { }
            throw;
        }
        try
        {
            Retry(delegate { Directory.Move(fresh, Target); }, "The program folder could not be created.");
            if (renamed) TakeOver();
            int code = Run(ServiceExe, "--install " + owner);
            if (code != 0) throw new InvalidOperationException("The background service could not be started (code " + code + ").");
        }
        catch (Exception)
        {
            // Put the previous version back rather than leave nothing.
            if (update || renamed)
            {
                StopService();
                if (Directory.Exists(Target)) Directory.Delete(Target, true);
                if (update) Directory.Move(old, Target);
                Run(update ? ServiceExe : OldServiceExe, "--install " + owner);
            }
            throw;
        }
        if (renamed) RemoveOldName();
        if (Directory.Exists(old)) try { Directory.Delete(old, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }

        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic link = shell.CreateShortcut(Shortcut);
        link.TargetPath = AppExe;
        link.WorkingDirectory = Target;
        link.Description = "Combine internet connections, choose one per app, download faster";
        link.Save();

        long size = 0;
        foreach (string f in Directory.GetFiles(Target, "*", SearchOption.AllDirectories)) size += new FileInfo(f).Length;
        using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", Product);
            k.SetValue("DisplayVersion", Version);
            k.SetValue("DisplayIcon", AppExe);
            k.SetValue("Publisher", "Zand");
            k.SetValue("InstallLocation", Target);
            k.SetValue("UninstallString", "\"" + Path.Combine(Target, "Uninstall.exe") + "\"");
            k.SetValue("QuietUninstallString", "\"" + Path.Combine(Target, "Uninstall.exe") + "\" /S");
            k.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
    }

    private static void Remove()
    {
        // Also puts Windows' own Wi-Fi setting back if ZandFuse had changed it.
        int code = Run(ServiceExe, "--uninstall");
        if (code != 0) throw new InvalidOperationException("The background service could not be removed (code " + code + ").");
        File.Delete(Shortcut);
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
        Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\ZandFuse", false);
        string data = SharedData(Product);
        if (Directory.Exists(data)) Directory.Delete(data, true);

        string self = Application.ExecutablePath;
        foreach (string f in Directory.GetFiles(Target, "*", SearchOption.AllDirectories))
            if (!string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) Retry(delegate { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); }, "ZandFuse is still in use. Close it and try again.");
        // A running program cannot delete itself; Windows' own shell clears the folder a moment later.
        string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Process.Start(new ProcessStartInfo(cmd, "/d /c ping -n 4 127.0.0.1 >nul & rd /s /q \"" + Target + "\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory });
    }

    private static void StopService()
    {
        Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), "stop ZandMultiNet");
        for (int i = 0; i < 100 && Process.GetProcessesByName("ZandFuse.Service").Length + Process.GetProcessesByName("ZandDM.Service").Length > 0; i++) Thread.Sleep(150);
    }

    private static string SharedData(string product) { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), product); }

    /// <summary>Copies rules, monthly usage and the remembered Windows Wi-Fi setting. The old ones stay until all went well.</summary>
    private static void TakeOver()
    {
        using (var from = Registry.LocalMachine.OpenSubKey(OldKey))
        using (var to = Registry.LocalMachine.CreateSubKey(NewKey))
            if (from != null) foreach (string name in from.GetValueNames()) to.SetValue(name, from.GetValue(name), from.GetValueKind(name));
        if (!Directory.Exists(SharedData(OldProduct))) return;
        Directory.CreateDirectory(SharedData(Product));
        foreach (string f in Directory.GetFiles(SharedData(OldProduct))) File.Copy(f, Path.Combine(SharedData(Product), Path.GetFileName(f)), true);
    }

    private static void RemoveOldName()
    {
        File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), OldProduct + ".lnk"));
        Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\ZandDM", false);
        Registry.LocalMachine.DeleteSubKeyTree(OldKey, false);
        foreach (string folder in new[] { SharedData(OldProduct), OldTarget })
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static int Run(string exe, string arguments)
    {
        using (var p = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false, CreateNoWindow = true })) { p.WaitForExit(); return p.ExitCode; }
    }

    private static void Retry(Action work, string otherwise)
    {
        for (int i = 0; ; i++)
        {
            try { work(); return; }
            catch (Exception e)
            {
                if (!(e is IOException || e is UnauthorizedAccessException)) throw;
                if (i == 25) throw new InvalidOperationException(otherwise);
                Thread.Sleep(200);
            }
        }
    }

    // ------------------------------------------------------------ window

    private sealed class Dialog : Form
    {
        private readonly bool _install, _update;
        private readonly Label _title, _text;
        private readonly Button _go, _close;
        private readonly CheckBox _option;
        private readonly ProgressBar _bar;
        private bool _finished;

        /// <param name="update">Started by the app itself: begins at once and closes when done.</param>
        public Dialog(bool install, bool update)
        {
            _install = install;
            _update = update;
            AutoScaleMode = AutoScaleMode.None; // scaled by hand below, once everything is in place
            Text = install ? "ZandFuse Setup" : "Remove ZandFuse";
            Font = new Font("Segoe UI", 9.75f);
            BackColor = Color.White;
            ForeColor = Color.FromArgb(28, 28, 28);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 236);
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

            var logo = new PictureBox { Image = new Icon(Icon, 48, 48).ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(24, 26, 48, 48) };
            _title = new Label { Text = install ? "Install ZandFuse" : "Remove ZandFuse?", Font = new Font("Segoe UI Semibold", 15f), Bounds = new Rectangle(86, 22, 370, 32) };
            _text = new Label
            {
                Bounds = new Rectangle(88, 58, 368, 72),
                Text = install ? "Use several internet connections at once, choose one per app, and download faster. Windows asks for permission once, for the background service."
                               : "Your connections go back to how Windows handles them. Files you downloaded stay where they are.",
            };
            _option = new CheckBox { Text = "Also delete my settings and download list", Bounds = new Rectangle(90, 132, 366, 26), Visible = !install };
            _bar = new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Bounds = new Rectangle(90, 146, 366, 6), Visible = false };
            _go = new Button { Text = install ? "Install" : "Remove", Bounds = new Rectangle(248, 184, 100, 32), FlatStyle = FlatStyle.System };
            _close = new Button { Text = "Cancel", Bounds = new Rectangle(356, 184, 100, 32), FlatStyle = FlatStyle.System };
            _go.Click += OnGo;
            _close.Click += delegate { Close(); };
            AcceptButton = _go;
            CancelButton = _close;
            Controls.AddRange(new Control[] { logo, _title, _text, _option, _bar, _go, _close });
            using (var g = CreateGraphics()) Scale(new SizeF(g.DpiX / 96f, g.DpiY / 96f));
            FormClosing += delegate(object s, FormClosingEventArgs e) { if (_bar.Visible) e.Cancel = true; };
            if (!update) return;
            Shown += OnGo;
            FormClosed += delegate { if (!_finished) Reopen(); };
        }

        private async void OnGo(object sender, EventArgs e)
        {
            if (_finished) { Close(); return; }
            _go.Enabled = _close.Enabled = false;
            _option.Visible = false;
            _bar.Visible = true;
            _title.Text = _update ? "Updating to " + Version + "..." : _install ? "Installing..." : "Removing...";
            if (_update) _text.Text = "Windows asks for permission once. The app opens again by itself, and running downloads continue.";
            bool forget = _option.Checked;
            int code = await Task.Run(delegate { return _install ? RunInstall(false) : RunRemove(forget); });
            _bar.Visible = false;
            _go.Enabled = _close.Enabled = true;
            if (code == 0)
            {
                _finished = true;
                if (_update) { Close(); return; }
                _title.Text = _install ? "ZandFuse is ready" : "ZandFuse was removed";
                _text.Text = _install ? "It is open now. You can find it in the Start menu later." : "Thanks for trying it.";
                _go.Text = "Done";
                _close.Visible = false;
                _go.Location = _close.Location;
            }
            else
            {
                _title.Text = _update ? "Not updated" : _install ? "Not installed" : "Not removed";
                _text.Text = LastError ?? "Something went wrong.";
                _go.Text = "Try again";
            }
        }
    }
}
