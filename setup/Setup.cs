using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LarpMeterSetup
{
    /// <summary>
    /// LarpMeterSetup.exe [/silent] [/nostart] [/noautostart]
    /// LarpMeterSetup.exe /uninstall [/silent] [/removesettings]
    /// Per-user: needs no admin rights. A copy of this program is kept as the uninstaller.
    /// Installing also replaces Usage Widget, the app's name before 1.4.
    /// </summary>
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            bool Has(string name) => args.Any(a => a.TrimStart('/', '-').Equals(name, StringComparison.OrdinalIgnoreCase));
            bool uninstall = Has("uninstall");

            if (Has("silent"))
            {
                try
                {
                    if (uninstall) { Installer.Uninstall(Has("removesettings")); Installer.RemoveSelfOnExit(); }
                    else Installer.Install(autoStart: !Has("noautostart") && Installer.AutoStartDefault, start: !Has("nostart"));
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex.Message);
                    return 1;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm(uninstall));
            if (uninstall && !Installer.IsInstalled) Installer.RemoveSelfOnExit();
            return 0;
        }
    }

    static class Installer
    {
        const string AppName = "LarpMeter";
        const string OldName = "UsageWidget"; // the app before 1.4
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string UninstallKeys = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\";
        const string UninstallKey = UninstallKeys + AppName;

        static readonly string Programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs");
        static readonly string Dir = Path.Combine(Programs, AppName);
        static readonly string Exe = Path.Combine(Dir, AppName + ".exe");
        static readonly string Uninstaller = Path.Combine(Dir, "uninstall.exe");
        static readonly string Shortcut = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Larp Meter.lnk");
        static readonly string SettingsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);

        static readonly string OldDir = Path.Combine(Programs, OldName);
        static readonly string OldExe = Path.Combine(OldDir, OldName + ".exe");

        public static string Version => Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

        public static bool IsInstalled => File.Exists(Exe);

        /// <summary>Usage Widget, the app before it was renamed, is installed.</summary>
        public static bool OldInstalled => File.Exists(OldExe);

        /// <summary>On for a first install; an update (also from Usage Widget) keeps whatever the user chose.</summary>
        public static bool AutoStartDefault
        {
            get
            {
                string name = IsInstalled ? AppName : OldInstalled ? OldName : null;
                if (name == null) return true;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey)) return key?.GetValue(name) != null;
            }
        }

        public static void Install(bool autoStart, bool start)
        {
            StopWidget();
            Directory.CreateDirectory(Dir);
            Extract(AppName + ".exe", Exe);
            Extract(AppName + ".exe.config", Exe + ".config");
            string self = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(self, Uninstaller, StringComparison.OrdinalIgnoreCase)) File.Copy(self, Uninstaller, true);

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (autoStart) key.SetValue(AppName, "\"" + Exe + "\"");
                else key.DeleteValue(AppName, false);
            }

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", "Larp Meter");
                key.SetValue("DisplayVersion", Version);
                key.SetValue("DisplayIcon", Exe);
                key.SetValue("InstallLocation", Dir);
                key.SetValue("UninstallString", "\"" + Uninstaller + "\" /uninstall");
                key.SetValue("QuietUninstallString", "\"" + Uninstaller + "\" /uninstall /silent");
                key.SetValue("EstimatedSize", (int)(new DirectoryInfo(Dir).GetFiles().Sum(f => f.Length) / 1024), RegistryValueKind.DWord);
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            CreateShortcut();
            RemoveOld(); // the app moves its settings over when it starts
            if (start) Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Dir });
        }

        public static void Uninstall(bool removeSettings)
        {
            StopWidget();
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey)) key.DeleteValue(AppName, false);
            File.Delete(Shortcut);
            File.Delete(Exe);
            File.Delete(Exe + ".config");
            RemoveOld();
            if (removeSettings)
                foreach (string settings in new[] { SettingsDir, Path.Combine(Path.GetDirectoryName(SettingsDir), OldName) })
                    if (Directory.Exists(settings)) Directory.Delete(settings, true);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
        }

        /// <summary>Removes Usage Widget, the app before it was renamed: files, startup entry, shortcut, Apps entry.</summary>
        static void RemoveOld()
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey)) key.DeleteValue(OldName, false);
            File.Delete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Usage Widget.lnk"));
            foreach (string file in new[] { OldExe, OldExe + ".config", Path.Combine(OldDir, "uninstall.exe") })
                try { File.Delete(file); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            try { if (Directory.Exists(OldDir) && !Directory.EnumerateFileSystemEntries(OldDir).Any()) Directory.Delete(OldDir); }
            catch (IOException) { }
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeys + OldName, false);
        }

        /// <summary>
        /// A running program can't delete itself, so a hidden shell removes the uninstaller just after we exit.
        /// Call this last. "rmdir" without /s only removes the folder if nothing else is in it.
        /// </summary>
        public static void RemoveSelfOnExit()
        {
            if (File.Exists(Uninstaller))
                Process.Start(new ProcessStartInfo("cmd.exe",
                    "/d /c ping -n 3 127.0.0.1 >nul & del /f /q \"" + Uninstaller + "\" & rmdir \"" + Dir + "\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetTempPath(),
                });
        }

        static void StopWidget()
        {
            foreach (Process process in Process.GetProcessesByName(AppName).Concat(Process.GetProcessesByName(OldName)))
                using (process)
                {
                    try { process.Kill(); } catch (InvalidOperationException) { continue; /* already exited */ }
                    process.WaitForExit(5000);
                }
        }

        static void Extract(string resource, string path)
        {
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                // Windows can hold the old file for a moment after the widget stops.
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        source.Position = 0;
                        using (FileStream target = File.Create(path)) source.CopyTo(target);
                        return;
                    }
                    catch (Exception ex) when (attempt < 10 && (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        Thread.Sleep(200);
                    }
                }
            }
        }

        static void CreateShortcut()
        {
            Type type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return; // Windows Script Host is turned off; the Start menu entry is optional
            object shell = Activator.CreateInstance(type);
            object link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { Shortcut });
            void Set(string name, string value) =>
                link.GetType().InvokeMember(name, BindingFlags.SetProperty, null, link, new object[] { value });
            Set("TargetPath", Exe);
            Set("WorkingDirectory", Dir);
            Set("Description", "Claude, Codex and Antigravity limits, live token use and GitHub activity");
            link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        }
    }

    sealed class SetupForm : Form
    {
        public SetupForm(bool uninstall)
        {
            bool update = Installer.IsInstalled || Installer.OldInstalled;
            string verb = uninstall ? "Uninstall" : update ? "Update" : "Install";

            Text = "Larp Meter Setup";
            Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            Font = new Font("Segoe UI", 9f);
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            ClientSize = new Size(400, 172);

            var title = new Label
            {
                Text = uninstall ? "Uninstall Larp Meter" : "Larp Meter " + Installer.Version,
                Font = new Font("Segoe UI Semibold", 13f),
                AutoSize = true,
                Location = new Point(18, 16),
            };
            var text = new Label
            {
                Text = uninstall
                    ? "This removes the widget from this PC. Your Claude, Codex and Antigravity logins aren't touched."
                    : !Installer.IsInstalled && Installer.OldInstalled
                        ? "Replaces Usage Widget, the app's old name, and keeps your settings and window spots."
                        : "Your Claude, Codex and Antigravity limits, live token use and GitHub activity, on your desktop. "
                            + "No admin rights needed.",
                Location = new Point(20, 48),
                Size = new Size(362, 38),
            };
            var option = new CheckBox
            {
                Text = uninstall ? "Also delete my widget settings" : "Start with Windows",
                Checked = !uninstall && Installer.AutoStartDefault,
                AutoSize = true,
                Location = new Point(22, 94),
            };
            var go = new Button { Text = verb, Size = new Size(92, 28), Location = new Point(192, 130), FlatStyle = FlatStyle.System };
            var cancel = new Button { Text = "Cancel", Size = new Size(92, 28), Location = new Point(290, 130), FlatStyle = FlatStyle.System };

            go.Click += (s, e) =>
            {
                UseWaitCursor = true;
                go.Enabled = cancel.Enabled = false;
                try
                {
                    if (uninstall) Installer.Uninstall(option.Checked);
                    else Installer.Install(option.Checked, start: true);
                }
                catch (Exception ex)
                {
                    UseWaitCursor = false;
                    go.Enabled = cancel.Enabled = true;
                    MessageBox.Show(this, verb + " didn't finish: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                UseWaitCursor = false;
                title.Text = uninstall ? "Larp Meter is removed" : "Larp Meter is running";
                text.Text = uninstall
                    ? "You can close this window."
                    : "It sits on your desktop, under other windows. Click its tray icon to bring it up, or right-click it for options.";
                option.Visible = go.Visible = false;
                cancel.Text = "Close";
                cancel.Enabled = true;
                cancel.Focus();
            };
            cancel.Click += (s, e) => Close();

            Controls.AddRange(new Control[] { title, text, option, go, cancel });
            AcceptButton = go;
            CancelButton = cancel;
        }
    }
}
