using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsageWidget
{
    enum WindowMode { Desktop, Normal, OnTop }

    /// <summary>Plain key=value settings in %APPDATA%\UsageWidget\settings.ini.</summary>
    sealed class Settings
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UsageWidget");
        public static string FilePath => Path.Combine(Folder, "settings.ini");

        public int X = int.MinValue;
        public int Y = int.MinValue;
        public WindowMode Mode = WindowMode.Desktop;
        public int Opacity = 100;          // percent
        public float Scale = 1f;           // on top of the monitor's DPI scaling
        public int RefreshSeconds = 60;
        public bool TrayIcon = true;
        public string ClaudeDirs = "";     // extra Claude config dirs, ';' separated
        public string CodexDirs = "";      // extra Codex homes, ';' separated
        public string T3Dir = "";          // T3 Code data dir if not ~/.t3
        public string HiddenAccounts = ""; // account keys to hide, ';' separated

        public static Settings Load()
        {
            var s = new Settings();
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
                        case "x": int.TryParse(value, out s.X); break;
                        case "y": int.TryParse(value, out s.Y); break;
                        case "mode":
                            s.Mode = value == "top" ? WindowMode.OnTop : value == "normal" ? WindowMode.Normal : WindowMode.Desktop;
                            break;
                        case "opacity": if (int.TryParse(value, out int o)) s.Opacity = Math.Max(30, Math.Min(100, o)); break;
                        case "scale":
                            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float sc))
                                s.Scale = Math.Max(0.6f, Math.Min(2f, sc));
                            break;
                        case "refresh_seconds": if (int.TryParse(value, out int r)) s.RefreshSeconds = Math.Max(20, Math.Min(3600, r)); break;
                        case "tray_icon": s.TrayIcon = value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase); break;
                        case "claude_dirs": s.ClaudeDirs = value; break;
                        case "codex_dirs": s.CodexDirs = value; break;
                        case "t3_dir": s.T3Dir = value; break;
                        case "hidden_accounts": s.HiddenAccounts = value; break;
                    }
                }
            }
            catch { /* unreadable settings: fall back to defaults */ }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var sb = new StringBuilder();
                sb.AppendLine("# Usage Widget settings. Most options are in the widget's right-click menu.");
                sb.AppendLine("# Edit while the widget is closed, or use 'Reload settings' from the menu.");
                sb.AppendLine($"x={X}");
                sb.AppendLine($"y={Y}");
                sb.AppendLine("# mode: desktop (stays under other windows) | normal | top (always on top)");
                sb.AppendLine("mode=" + (Mode == WindowMode.OnTop ? "top" : Mode == WindowMode.Normal ? "normal" : "desktop"));
                sb.AppendLine($"opacity={Opacity}");
                sb.AppendLine("scale=" + Scale.ToString("0.##", CultureInfo.InvariantCulture));
                sb.AppendLine($"refresh_seconds={RefreshSeconds}");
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
        const string ValueName = "UsageWidget";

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
            }
        }
    }
}
