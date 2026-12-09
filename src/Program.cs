using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using FormsTimer = System.Windows.Forms.Timer;

namespace UsageWidget
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            using (var mutex = new Mutex(true, @"Local\UsageWidget.SingleInstance", out bool firstInstance))
            {
                if (!firstInstance) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new WidgetApp());
                GC.KeepAlive(mutex);
            }
        }
    }

    /// <summary>App lifetime: tray icon, shared menu, timers, and the widget window.</summary>
    sealed class WidgetApp : ApplicationContext
    {
        readonly Settings settings = Settings.Load();
        readonly UsageService service;
        readonly Icon icon;
        readonly ContextMenuStrip menu;
        readonly NotifyIcon tray;
        readonly FormsTimer tick = new FormsTimer { Interval = 15000 };
        readonly FormsTimer rebuild = new FormsTimer { Interval = 3000 };
        WidgetForm form;
        bool exiting;

        public WidgetApp()
        {
            service = new UsageService(settings);
            icon = LoadIcon();
            menu = BuildMenu();
            tray = new NotifyIcon { Icon = icon, Text = "Usage Widget", ContextMenuStrip = menu, Visible = settings.TrayIcon };
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) form?.Peek(); };

            CreateForm();
            service.Changed += UpdateTrayText;
            service.Discover();
            service.Tick();

            tick.Tick += (s, e) =>
            {
                service.Tick();
                form?.Invalidate(); // countdowns
            };
            tick.Start();
            rebuild.Tick += (s, e) => { rebuild.Stop(); CreateForm(); };

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }

        void CreateForm()
        {
            if (exiting) return;
            WidgetForm old = form;
            form = new WidgetForm(service, settings, menu, icon);
            form.HandleDestroyed += OnFormHandleDestroyed;
            form.FormClosing += OnFormClosing;
            form.Show();
            if (old != null)
            {
                old.HandleDestroyed -= OnFormHandleDestroyed;
                old.FormClosing -= OnFormClosing;
                try { old.Dispose(); } catch { /* already gone */ }
            }
        }

        // If Explorer restarts, Windows destroys windows owned by the old desktop. Rebuild ours.
        void OnFormHandleDestroyed(object sender, EventArgs e)
        {
            if (exiting || sender != form || ((Form)sender).RecreatingHandle) return;
            rebuild.Start();
        }

        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (exiting) return;
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; return; } // Alt+F4: use the menu's Exit
            ExitApp(disposeForm: false); // Windows is shutting down or logging off; the form closes itself
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) OnUi(() => service.RefreshSoon(TimeSpan.FromSeconds(8)));
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e) => OnUi(() => form?.EnsureOnScreen());

        void OnUi(Action action)
        {
            WidgetForm f = form;
            if (f != null && f.IsHandleCreated && !f.IsDisposed)
                try { f.BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        void UpdateTrayText()
        {
            DateTime now = DateTime.UtcNow;
            string summary = string.Join(" · ", service.Visible
                .Where(a => a.Windows != null && a.Windows.Count > 0)
                .Select(a => (string.IsNullOrEmpty(a.Name) ? a.Provider.ToString() : a.Name) + " "
                    + Math.Floor(a.Windows.Min(w => w.LeftPercent(now))) + "%"));
            string text = summary.Length == 0 ? "Usage Widget" : summary + " left";
            tray.Text = text.Length > 63 ? text.Substring(0, 62) + "…" : text; // Windows caps tray tips at 63 chars
        }

        // ---- menu ------------------------------------------------------------------------------

        ContextMenuStrip BuildMenu()
        {
            var m = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };

            m.Items.Add(Item("Refresh now", () => service.RefreshNow()));
            m.Items.Add(new ToolStripSeparator());

            var position = new ToolStripMenuItem("Position");
            position.DropDownItems.Add(Choice("On desktop (under windows)", () => settings.Mode == WindowMode.Desktop, () => SetMode(WindowMode.Desktop)));
            position.DropDownItems.Add(Choice("Normal window", () => settings.Mode == WindowMode.Normal, () => SetMode(WindowMode.Normal)));
            position.DropDownItems.Add(Choice("Always on top", () => settings.Mode == WindowMode.OnTop, () => SetMode(WindowMode.OnTop)));
            m.Items.Add(position);

            var size = new ToolStripMenuItem("Size");
            foreach (var (label, value) in new[] { ("Small", 0.85f), ("Medium", 1f), ("Large", 1.15f), ("Extra large", 1.3f) })
                size.DropDownItems.Add(Choice(label, () => Math.Abs(settings.Scale - value) < 0.01, () => { settings.Scale = value; Apply(); }));
            m.Items.Add(size);

            var opacity = new ToolStripMenuItem("Opacity");
            foreach (int value in new[] { 100, 90, 80, 70, 60 })
                opacity.DropDownItems.Add(Choice(value + "%", () => settings.Opacity == value, () => { settings.Opacity = value; Apply(); }));
            m.Items.Add(opacity);

            var interval = new ToolStripMenuItem("Check every");
            foreach (var (label, seconds) in new[] { ("30 seconds", 30), ("1 minute", 60), ("2 minutes", 120), ("5 minutes", 300) })
                interval.DropDownItems.Add(Choice(label, () => settings.RefreshSeconds == seconds, () => { settings.RefreshSeconds = seconds; settings.Save(); }));
            m.Items.Add(interval);

            var accounts = new ToolStripMenuItem("Accounts");
            accounts.DropDownItems.Add(new ToolStripMenuItem("(none found)") { Enabled = false });
            m.Items.Add(accounts);
            m.Items.Add(new ToolStripSeparator());

            var startup = Item("Start with Windows", () => { AutoStart.Set(!AutoStart.IsEnabled()); });
            m.Items.Add(startup);
            var trayItem = Item("Show tray icon", () => { settings.TrayIcon = !settings.TrayIcon; tray.Visible = settings.TrayIcon; settings.Save(); });
            m.Items.Add(trayItem);
            m.Items.Add(Item("Edit settings file", OpenSettingsFile));
            m.Items.Add(Item("Reload settings", ReloadSettings));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("Exit", ExitApp));

            m.Opening += (s, e) =>
            {
                startup.Checked = SafeAutoStartEnabled();
                trayItem.Checked = settings.TrayIcon;
                foreach (ToolStripMenuItem parent in new[] { position, size, opacity, interval })
                    foreach (ToolStripMenuItem child in parent.DropDownItems.OfType<ToolStripMenuItem>())
                        child.Checked = child.Tag is Func<bool> isChecked && isChecked();

                accounts.DropDownItems.Clear();
                foreach (AccountState account in service.Accounts)
                {
                    AccountState a = account;
                    string label = a.Provider + (string.IsNullOrEmpty(a.Name) ? "" : " · " + a.Name);
                    accounts.DropDownItems.Add(new ToolStripMenuItem(label, null, (o, ev) =>
                    {
                        settings.SetHidden(a.Key, !settings.IsHidden(a.Key));
                        settings.Save();
                        form?.Relayout();
                        UpdateTrayText();
                        service.Tick();
                    }) { Checked = !settings.IsHidden(a.Key), ToolTipText = a.Source.Location });
                }
                if (accounts.DropDownItems.Count == 0) accounts.DropDownItems.Add(new ToolStripMenuItem("(none found)") { Enabled = false });
            };
            return m;
        }

        static ToolStripMenuItem Item(string text, Action onClick) => new ToolStripMenuItem(text, null, (s, e) => onClick());

        static ToolStripMenuItem Choice(string text, Func<bool> isChecked, Action onClick) =>
            new ToolStripMenuItem(text, null, (s, e) => onClick()) { Tag = isChecked };

        static bool SafeAutoStartEnabled()
        {
            try { return AutoStart.IsEnabled(); } catch { return false; }
        }

        void SetMode(WindowMode mode)
        {
            settings.Mode = mode;
            Apply();
        }

        void Apply()
        {
            settings.Save();
            form?.ApplySettings();
        }

        void OpenSettingsFile()
        {
            settings.Save();
            try { Process.Start(new ProcessStartInfo("notepad.exe", "\"" + Settings.FilePath + "\"") { UseShellExecute = true }); }
            catch { /* no editor */ }
        }

        void ReloadSettings()
        {
            Settings loaded = Settings.Load();
            settings.Mode = loaded.Mode;
            settings.Opacity = loaded.Opacity;
            settings.Scale = loaded.Scale;
            settings.RefreshSeconds = loaded.RefreshSeconds;
            settings.TrayIcon = loaded.TrayIcon;
            settings.ClaudeDirs = loaded.ClaudeDirs;
            settings.CodexDirs = loaded.CodexDirs;
            settings.T3Dir = loaded.T3Dir;
            settings.HiddenAccounts = loaded.HiddenAccounts;
            tray.Visible = settings.TrayIcon;
            form?.ApplySettings();
            service.RefreshNow();
        }

        void ExitApp() => ExitApp(disposeForm: true);

        void ExitApp(bool disposeForm)
        {
            if (exiting) return;
            exiting = true;
            settings.Save();
            tick.Stop();
            rebuild.Stop();
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            tray.Visible = false;
            tray.Dispose();
            if (disposeForm) form?.Dispose();
            ExitThread();
        }

        static Icon LoadIcon()
        {
            try
            {
                using (Stream stream = typeof(WidgetApp).Assembly.GetManifestResourceStream("app.ico"))
                    if (stream != null) return new Icon(stream, SystemInformation.SmallIconSize);
            }
            catch { /* fall through */ }
            return SystemIcons.Application;
        }
    }
}
