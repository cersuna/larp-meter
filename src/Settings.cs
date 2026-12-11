using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace LarpMeter
{
    enum WindowMode { Desktop, Normal, OnTop }

    /// <summary>The widget's windows; any combination can be open.</summary>
    [Flags]
    enum Sections { Limits = 1, Tokens = 2, GitHub = 4 }

    /// <summary>Plain key=value settings in %APPDATA%\LarpMeter\settings.ini.</summary>
    sealed class Settings
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LarpMeter");
        public static string FilePath => Path.Combine(Folder, "settings.ini");

        /// <summary>Every window, in menu order.</summary>
        public static readonly Sections[] Panes = { Sections.Limits, Sections.Tokens, Sections.GitHub };

        readonly Dictionary<Sections, Point> positions = new Dictionary<Sections, Point>(); // windows never moved have none
        public WindowMode Mode = WindowMode.Desktop;
        public int Opacity = 100;          // percent
        public float Scale = 1f;           // on top of the monitor's DPI scaling
        public int RefreshSeconds = 60;
        public Sections Show = Sections.Limits;
        public int TokenRange = 60;        // minutes shown by the token graph: 60, 360 or 1440
        public bool TrayIcon = true;
        public string ClaudeDirs = "";     // extra Claude config dirs, ';' separated
        public string CodexDirs = "";      // extra Codex homes, ';' separated
        public string T3Dir = "";          // T3 Code data dir if not ~/.t3
        public string HiddenAccounts = ""; // account keys to hide, ';' separated

        public Point? PositionOf(Sections pane) => positions.TryGetValue(pane, out Point p) ? p : (Point?)null;

        public void SetPosition(Sections pane, Point p) => positions[pane] = p;

        /// <summary>Before 1.4 the app was called Usage Widget: bring its settings over, once.</summary>
        static void MoveOldSettings()
        {
            try
            {
                // Beside the current folder (not a fixed path), so a redirected folder never touches the real one.
                string oldFolder = Path.Combine(Path.GetDirectoryName(Folder), "UsageWidget");
                string oldFile = Path.Combine(oldFolder, "settings.ini");
                if (File.Exists(FilePath) || !File.Exists(oldFile)) return;
                Directory.CreateDirectory(Folder);
                File.Move(oldFile, FilePath);
                string probe = Path.Combine(oldFolder, "claude-probe"); // an empty working folder, made again when needed
                if (Directory.Exists(probe) && !Directory.EnumerateFileSystemEntries(probe).Any()) Directory.Delete(probe);
                if (!Directory.EnumerateFileSystemEntries(oldFolder).Any()) Directory.Delete(oldFolder);
            }
            catch { /* start with defaults */ }
        }

        public static Settings Load()
        {
            MoveOldSettings();
            var s = new Settings();
            bool sawSections = false;
            string oldView = null;
            var coords = new Dictionary<string, int>();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string raw in File.ReadAllLines(FilePath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = line.Substring(eq + 1).Trim();
                    switch (key)
                    {
                        case "mode":
                            s.Mode = value == "top" ? WindowMode.OnTop : value == "normal" ? WindowMode.Normal : WindowMode.Desktop;
                            break;
                        case "opacity": if (int.TryParse(value, out int o)) s.Opacity = Math.Max(30, Math.Min(100, o)); break;
                        case "scale":
                            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float sc))
                                s.Scale = Math.Max(0.6f, Math.Min(2f, sc));
                            break;
                        case "sections":
                            sawSections = true;
                            Sections show = 0;
                            foreach (string name in value.Split(',', ';', ' '))
                                if (Enum.TryParse(name.Trim(), true, out Sections one)) show |= one;
                            if (show != 0) s.Show = show;
                            break;
                        case "view": oldView = value; break; // before 1.2: one view at a time
                        case "token_range":
                            if (int.TryParse(value, out int range)) s.TokenRange = range >= 1440 ? 1440 : range >= 360 ? 360 : 60;
                            break;
                        case "refresh_seconds": if (int.TryParse(value, out int r)) s.RefreshSeconds = Math.Max(20, Math.Min(3600, r)); break;
                        case "tray_icon": s.TrayIcon = value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase); break;
                        case "claude_dirs": s.ClaudeDirs = value; break;
                        case "codex_dirs": s.CodexDirs = value; break;
                        case "t3_dir": s.T3Dir = value; break;
                        case "hidden_accounts": s.HiddenAccounts = value; break;
                        default: // limits_x, tokens_y ... and x, y from before 1.3
                            if ((key == "x" || key == "y" || key.EndsWith("_x") || key.EndsWith("_y")) && int.TryParse(value, out int n)) coords[key] = n;
                            break;
                    }
                }
            }
            catch { /* unreadable settings: fall back to defaults */ }
            if (!sawSections && oldView == "tokens") s.Show = Sections.Tokens;

            foreach (Sections pane in Panes)
            {
                string name = pane.ToString().ToLowerInvariant();
                if (coords.TryGetValue(name + "_x", out int px) && coords.TryGetValue(name + "_y", out int py)) s.positions[pane] = new Point(px, py);
            }
            // Before 1.3 everything was one window: its spot goes to the first window that's open.
            if (s.positions.Count == 0 && coords.TryGetValue("x", out int x) && coords.TryGetValue("y", out int y) && x != int.MinValue)
                s.positions[Panes.First(p => (s.Show & p) != 0)] = new Point(x, y);
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var sb = new StringBuilder();
                sb.AppendLine("# Larp Meter settings. Most options are in the widget's right-click menu.");
                sb.AppendLine("# Edit while the widget is closed, or use 'Reload settings' from the menu.");
                sb.AppendLine("# mode: desktop (stays under other windows) | normal | top (always on top)");
                sb.AppendLine("mode=" + (Mode == WindowMode.OnTop ? "top" : Mode == WindowMode.Normal ? "normal" : "desktop"));
                sb.AppendLine($"opacity={Opacity}");
                sb.AppendLine("scale=" + Scale.ToString("0.##", CultureInfo.InvariantCulture));
                sb.AppendLine($"refresh_seconds={RefreshSeconds}");
                sb.AppendLine("# sections: the windows that are open, any of limits, tokens (live token graph), github");
                sb.AppendLine("sections=" + string.Join(",", Panes.Where(one => (Show & one) != 0).Select(one => one.ToString().ToLowerInvariant())));
                sb.AppendLine("# token_range: 60 | 360 | 1440 minutes");
                sb.AppendLine($"token_range={TokenRange}");
                sb.AppendLine("# Where each window sits on screen; a window without one goes beside the others.");
                foreach (Sections pane in Panes)
                    if (positions.TryGetValue(pane, out Point p))
                    {
                        string name = pane.ToString().ToLowerInvariant();
                        sb.AppendLine($"{name}_x={p.X}");
                        sb.AppendLine($"{name}_y={p.Y}");
                    }
                sb.AppendLine("tray_icon=" + (TrayIcon ? "1" : "0"));
                sb.AppendLine("# Extra accounts: folders separated by ';'. ~/.claude, ~/.codex, CLAUDE_CONFIG_DIR,");
                sb.AppendLine("# CODEX_HOME and every account set up in T3 Code are found automatically.");
                sb.AppendLine("claude_dirs=" + ClaudeDirs);
                sb.AppendLine("codex_dirs=" + CodexDirs);
                sb.AppendLine("t3_dir=" + T3Dir);
                sb.AppendLine("hidden_accounts=" + HiddenAccounts);
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { /* best effort */ }
        }

        public static IEnumerable<string> SplitList(string value) =>
            (value ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim()).Where(v => v.Length > 0);

        public bool IsHidden(string key) => SplitList(HiddenAccounts).Contains(key, StringComparer.OrdinalIgnoreCase);

        public void SetHidden(string key, bool hidden)
        {
            var keys = SplitList(HiddenAccounts).Where(k => !k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hidden) keys.Add(key);
            HiddenAccounts = string.Join(";", keys);
        }
    }

    /// <summary>Start-with-Windows via the per-user Run key (no admin rights needed).</summary>
    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "LarpMeter";
        const string OldValueName = "UsageWidget"; // before 1.4

        public static bool IsEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key?.GetValue(ValueName) is string;
        }

        public static void Set(bool enabled)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) key.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
                else key.DeleteValue(ValueName, false);
                key.DeleteValue(OldValueName, false);
            }
        }
    }
}
