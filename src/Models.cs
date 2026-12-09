using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

namespace UsageWidget
{
    enum Provider { Codex, Claude, Antigravity }

    /// <summary>One rate-limit window, e.g. "Session" (5 hours) or "Weekly".</summary>
    sealed class LimitWindow
    {
        public string Label;        // short label for the row
        public string FullLabel;    // longer label for the tooltip
        public double UsedPercent;  // 0..100
        public DateTime? ResetsAt;  // UTC
        public int? WindowMinutes;  // 300 for a 5-hour window, 10080 for weekly
        public int Order;           // display order within the account

        /// <summary>True once the reset time has passed, so the data predates a fresh window.</summary>
        public bool HasRolledOver(DateTime utcNow) => ResetsAt.HasValue && ResetsAt.Value <= utcNow;

        public double LeftPercent(DateTime utcNow) =>
            HasRolledOver(utcNow) ? 100 : Math.Max(0, Math.Min(100, 100 - UsedPercent));

        /// <summary>Share of the window still to run (0..1); the "even pace" mark on the bar.</summary>
        public double? PaceFraction(DateTime utcNow)
        {
            if (!ResetsAt.HasValue || !WindowMinutes.HasValue || WindowMinutes.Value <= 0 || HasRolledOver(utcNow)) return null;
            double fraction = (ResetsAt.Value - utcNow).TotalMinutes / WindowMinutes.Value;
            return Math.Max(0, Math.Min(1, fraction));
        }
    }

    sealed class Snapshot
    {
        public string Plan;
        public string AccountName; // e.g. email, if the service reports one
        public readonly List<LimitWindow> Windows = new List<LimitWindow>();
    }

    /// <summary>Live state for one signed-in account, owned by the UI thread.</summary>
    sealed class AccountState
    {
        public UsageSource Source;
        public string Key => Source.Key;
        public Provider Provider => Source.Provider;
        public string Name;                 // account label when a provider has several accounts
        public string Plan;
        public List<LimitWindow> Windows;   // null until the first successful fetch
        public string Error;                // last error, null when the last fetch succeeded
        public bool AuthProblem;            // the error needs the user to sign in again
        public DateTime? UpdatedAt;         // UTC of the last successful fetch
        public DateTime NextDue = DateTime.MinValue;
        public int Failures;
        public bool InFlight;
    }

    static class Palette
    {
        public static readonly Color Background = Color.FromArgb(13, 13, 12);
        public static readonly Color Border = Color.FromArgb(40, 39, 36);
        public static readonly Color Text = Color.FromArgb(243, 235, 216);
        public static readonly Color Dim = Color.FromArgb(158, 151, 135);
        public static readonly Color Faint = Color.FromArgb(98, 95, 87);
        public static readonly Color Track = Color.FromArgb(22, 22, 20);
        public static readonly Color Hatch = Color.FromArgb(46, 45, 41);
        public static readonly Color Amber = Color.FromArgb(234, 178, 76);
        public static readonly Color Red = Color.FromArgb(232, 98, 80);

        public static Color Accent(Provider p)
        {
            switch (p)
            {
                case Provider.Codex: return Color.FromArgb(196, 192, 170);
                case Provider.Claude: return Color.FromArgb(217, 119, 87);
                default: return Color.FromArgb(122, 138, 255);
            }
        }

        /// <summary>Bar fill: the accent blended into the background so text stays readable.</summary>
        public static Color Fill(Provider p) => Blend(Accent(p), Background, 0.42);

        public static Color Blend(Color a, Color b, double amountOfA) => Color.FromArgb(
            (int)(a.R * amountOfA + b.R * (1 - amountOfA)),
            (int)(a.G * amountOfA + b.G * (1 - amountOfA)),
            (int)(a.B * amountOfA + b.B * (1 - amountOfA)));
    }

    static class Files
    {
        /// <summary>Reads a file another process may be rewriting (credential files) without locking it.</summary>
        public static string ReadShared(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream))
                return reader.ReadToEnd();
        }

        public static string ExpandHome(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Substring(Math.Min(2, path.Length)));
            try { return Path.GetFullPath(path); } catch { return null; }
        }
    }
}
