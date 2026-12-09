using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace UsageWidget
{
    /// <summary>
    /// The desktop widget: one borderless, self-painted window. It redraws only when data changes
    /// or on the slow countdown tick, so it costs almost no CPU while idle.
    /// </summary>
    sealed class WidgetForm : Form
    {
        // Layout in logical pixels at 100% scaling.
        const float BaseWidth = 356, Pad = 12, HeaderHeight = 24, RowHeight = 22, SectionGap = 8, FooterHeight = 18;
        const float Indent = 15, Gap = 8, PercentWidth = 40, ResetWidth = 56, BarHeight = 9;

        const TextFormatFlags TextBase = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
            | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        // Measuring with EndEllipsis set truncates the result, so measure with plain flags.
        const TextFormatFlags MeasureFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        sealed class Hit
        {
            public Rectangle Bounds;
            public string Tip;
            public Action Click;
        }

        readonly UsageService service;
        readonly Settings settings;
        readonly ToolTip tip = new ToolTip { ShowAlways = true, UseAnimation = false, UseFading = false };
        readonly Timer tipTimer = new Timer { Interval = 450 };
        readonly List<Hit> hits = new List<Hit>();
        Hit hover;
        float scale = 1;
        Font headerFont, labelFont, percentFont, smallFont;
        HatchBrush hatchBrush;
        int labelWidth;
        bool roundedByDwm;

        public WidgetForm(UsageService service, Settings settings, ContextMenuStrip menu, Icon icon)
        {
            this.service = service;
            this.settings = settings;
            Text = "Usage Widget";
            Icon = icon;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Palette.Background;
            ContextMenuStrip = menu;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw, true);

            if (settings.X != int.MinValue) Location = new Point(settings.X, settings.Y);
            tipTimer.Tick += (s, e) => ShowTip();
            service.Changed += Relayout;
        }

        // Tool window: no taskbar button, no Alt+Tab entry. Never steal focus when shown.
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            roundedByDwm = Native.TryRoundCorners(Handle, ColorTranslator.ToWin32(Palette.Border));
            UpdateScale();
            ApplyMode();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                service.Changed -= Relayout;
                tipTimer.Dispose();
                tip.Dispose();
                DisposeResources();
            }
            base.Dispose(disposing);
        }

        // ---- placement -----------------------------------------------------------------------

        public void ApplyMode()
        {
            if (!IsHandleCreated) return;
            double opacity = settings.Opacity / 100.0;
            if (Math.Abs(Opacity - opacity) > 0.001) Opacity = opacity;
            bool onTop = settings.Mode == WindowMode.OnTop;
            if (TopMost != onTop) TopMost = onTop;
            Native.SetOwner(Handle, settings.Mode == WindowMode.Desktop ? Native.FindWindow("Progman", null) : IntPtr.Zero);
            if (settings.Mode == WindowMode.Desktop) Native.SendToBottom(Handle);
        }

        /// <summary>Brings the widget up briefly (tray click). In desktop mode it drops back when you click elsewhere.</summary>
        public void Peek()
        {
            if (!Visible) Show();
            Activate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            HideTip();
            if (settings.Mode == WindowMode.Desktop && IsHandleCreated) Native.SendToBottom(Handle);
        }

        public void EnsureOnScreen()
        {
            Rectangle bounds = Bounds;
            Screen screen = Screen.AllScreens.FirstOrDefault(s =>
            {
                Rectangle overlap = Rectangle.Intersect(s.WorkingArea, bounds);
                return overlap.Width >= Math.Min(80, bounds.Width) && overlap.Height >= Math.Min(40, bounds.Height);
            });
            if (settings.X == int.MinValue || screen == null)
            {
                Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                Location = new Point(wa.Right - Width - S(24), wa.Top + S(24));
                return;
            }
            Rectangle area = screen.WorkingArea;
            Location = new Point(
                Math.Max(area.Left, Math.Min(bounds.X, area.Right - bounds.Width)),
                Math.Max(area.Top, Math.Min(bounds.Y, area.Bottom - bounds.Height)));
        }

        void SnapToEdges()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea, b = Bounds;
            int snap = S(16), x = b.X, y = b.Y;
            if (Math.Abs(b.Left - area.Left) <= snap) x = area.Left;
            else if (Math.Abs(b.Right - area.Right) <= snap) x = area.Right - b.Width;
            if (Math.Abs(b.Top - area.Top) <= snap) y = area.Top;
            else if (Math.Abs(b.Bottom - area.Bottom) <= snap) y = area.Bottom - b.Height;
            Location = new Point(x, y);
        }

        // ---- scaling & layout ----------------------------------------------------------------

        int S(float logical) => (int)Math.Round(logical * scale);

        void UpdateScale()
        {
            scale = Native.DpiFor(Handle) / 96f * settings.Scale;
            DisposeResources();
            headerFont = new Font("Segoe UI Semibold", 13f * scale, GraphicsUnit.Pixel);
            labelFont = new Font("Segoe UI", 12f * scale, GraphicsUnit.Pixel);
            percentFont = new Font("Segoe UI Semibold", 12.5f * scale, GraphicsUnit.Pixel);
            smallFont = new Font("Segoe UI", 11f * scale, GraphicsUnit.Pixel);
            hatchBrush = new HatchBrush(HatchStyle.BackwardDiagonal, Palette.Hatch, Palette.Track);
            Relayout();
        }

        public void ApplySettings()
        {
            if (!IsHandleCreated) return;
            UpdateScale();
            ApplyMode();
        }

        void DisposeResources()
        {
            headerFont?.Dispose();
            labelFont?.Dispose();
            percentFont?.Dispose();
            smallFont?.Dispose();
            hatchBrush?.Dispose();
        }

        /// <summary>Resizes the window to fit the current accounts; the top edge stays put.</summary>
        public void Relayout()
        {
            if (labelFont == null || IsDisposed) return;
            List<AccountState> accounts = service.Visible.ToList();

            int widest = S(56);
            foreach (AccountState a in accounts)
                foreach (LimitWindow w in a.Windows ?? Enumerable.Empty<LimitWindow>())
                    widest = Math.Max(widest, TextRenderer.MeasureText(w.Label, labelFont, Size.Empty, MeasureFlags).Width + 1 + S(2));
            labelWidth = Math.Min(widest, S(132));

            int height = S(Pad);
            if (accounts.Count == 0) height += S(52);
            foreach (AccountState a in accounts)
                height += S(HeaderHeight) + Math.Max(1, a.Windows?.Count ?? 0) * S(RowHeight) + S(SectionGap);
            height += S(FooterHeight) + S(Pad) - S(4);

            var size = new Size(S(BaseWidth), height);
            if (ClientSize != size)
            {
                ClientSize = size;
                EnsureOnScreen();
            }
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_DPICHANGED)
            {
                // Moved to a monitor with different scaling: rebuild fonts and sizes for it.
                var suggested = (Native.RECT)Marshal.PtrToStructure(m.LParam, typeof(Native.RECT));
                Location = new Point(suggested.Left, suggested.Top);
                UpdateScale();
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
        }

        // ---- painting ------------------------------------------------------------------------

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Palette.Background);
            hits.Clear();
            if (labelFont == null) return;

            DateTime now = DateTime.UtcNow;
            int x = S(Pad), y = S(Pad), width = ClientSize.Width - 2 * S(Pad);
            List<AccountState> accounts = service.Visible.ToList();

            if (accounts.Count == 0)
            {
                string message = service.Discovered
                    ? "No signed-in accounts found.\nSign in to Claude Code, Codex, or Antigravity in T3 Code."
                    : "Looking for accounts…";
                TextRenderer.DrawText(g, message, labelFont, new Rectangle(x, y, width, S(52)), Palette.Dim,
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                y += S(52);
            }

            foreach (AccountState account in accounts)
            {
                DrawHeader(g, account, new Rectangle(x, y, width, S(HeaderHeight)), now);
                y += S(HeaderHeight);
                if (account.Windows == null || account.Windows.Count == 0)
                {
                    var row = new Rectangle(x, y, width, S(RowHeight));
                    string message = account.Error ?? "Loading…";
                    Color color = account.Error == null ? Palette.Faint : account.AuthProblem ? Palette.Amber : Palette.Red;
                    TextRenderer.DrawText(g, message, smallFont, Rectangle.FromLTRB(x + S(Indent), row.Y, row.Right, row.Bottom), color, TextBase);
                    hits.Add(new Hit { Bounds = row, Tip = account.Error });
                    y += S(RowHeight);
                }
                else
                {
                    foreach (LimitWindow window in account.Windows)
                    {
                        DrawRow(g, account, window, new Rectangle(x, y, width, S(RowHeight)), now);
                        y += S(RowHeight);
                    }
                }
                y += S(SectionGap);
            }

            DrawFooter(g, new Rectangle(x, y - S(4), width, S(FooterHeight)));

            if (!roundedByDwm)
                using (var pen = new Pen(Palette.Border))
                    g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        void DrawHeader(Graphics g, AccountState account, Rectangle r, DateTime now)
        {
            int dot = S(8);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(Palette.Accent(account.Provider)))
                g.FillEllipse(brush, r.X, r.Y + (r.Height - dot) / 2f, dot, dot);
            g.SmoothingMode = SmoothingMode.None;

            // Right side: plan, or a short status when something is wrong.
            string status;
            Color statusColor;
            if (account.Error != null && account.Windows != null) { status = "stale"; statusColor = Palette.Amber; }
            else if (account.Error != null) { status = account.AuthProblem ? "sign in" : "error"; statusColor = account.AuthProblem ? Palette.Amber : Palette.Red; }
            else if (account.Windows == null) { status = "…"; statusColor = Palette.Faint; }
            else { status = account.Plan ?? ""; statusColor = Palette.Dim; }
            int statusWidth = status.Length == 0 ? 0 : TextRenderer.MeasureText(g, status, smallFont, Size.Empty, MeasureFlags).Width + 1;
            TextRenderer.DrawText(g, status, smallFont, new Rectangle(r.Right - statusWidth, r.Y, statusWidth, r.Height), statusColor, TextBase);

            string title = account.Provider.ToString();
            int titleX = r.X + S(Indent);
            int titleWidth = TextRenderer.MeasureText(g, title, headerFont, Size.Empty, MeasureFlags).Width + 1;
            TextRenderer.DrawText(g, title, headerFont, new Rectangle(titleX, r.Y, titleWidth + S(2), r.Height), Palette.Text, TextBase);

            string name = account.Name;
            if (!string.IsNullOrEmpty(name) && !name.Equals(title, StringComparison.OrdinalIgnoreCase))
            {
                var nameRect = Rectangle.FromLTRB(titleX + titleWidth + S(6), r.Y, r.Right - statusWidth - S(8), r.Bottom);
                TextRenderer.DrawText(g, "· " + name, labelFont, nameRect, Palette.Dim, TextBase);
            }

            hits.Add(new Hit { Bounds = r, Tip = HeaderTip(account) });
        }

        void DrawRow(Graphics g, AccountState account, LimitWindow window, Rectangle r, DateTime now)
        {
            double left = window.LeftPercent(now);
            bool rolledOver = window.HasRolledOver(now);

            var labelRect = new Rectangle(r.X + S(Indent), r.Y, labelWidth, r.Height);
            TextRenderer.DrawText(g, window.Label, labelFont, labelRect, Palette.Dim, TextBase);

            var percentRect = new Rectangle(labelRect.Right + S(Gap) / 2, r.Y, S(PercentWidth), r.Height);
            Color percentColor = left < 10 ? Palette.Red : left < 25 ? Palette.Amber : Palette.Text;
            TextRenderer.DrawText(g, Math.Floor(left) + "%", percentFont, percentRect, percentColor, TextBase | TextFormatFlags.Right);

            var resetRect = new Rectangle(r.Right - S(ResetWidth), r.Y, S(ResetWidth), r.Height);
            string reset = rolledOver ? "reset" : window.ResetsAt.HasValue ? "↻ " + Countdown(window.ResetsAt.Value - now) : "";
            TextRenderer.DrawText(g, reset, smallFont, resetRect, Palette.Faint, TextBase | TextFormatFlags.Right);

            int barHeight = S(BarHeight), barTop = r.Y + (r.Height - barHeight) / 2;
            var bar = Rectangle.FromLTRB(percentRect.Right + S(Gap), barTop, resetRect.Left - S(Gap), barTop + barHeight);
            DrawBar(g, bar, left / 100, window.PaceFraction(now), Palette.Fill(account.Provider));

            hits.Add(new Hit { Bounds = r, Tip = RowTip(account, window, now) });
        }

        /// <summary>Solid part = what's left; hatched part = what's used; tick = even-pace point.</summary>
        void DrawBar(Graphics g, Rectangle bar, double leftFraction, double? pace, Color fill)
        {
            if (bar.Width < 6) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = RoundedRect(bar, Math.Min(bar.Height / 2f, 3.5f * scale)))
            {
                int split = bar.X + (int)Math.Round(bar.Width * Math.Max(0, Math.Min(1, leftFraction)));
                if (split > bar.X)
                {
                    g.SetClip(Rectangle.FromLTRB(bar.X - 1, bar.Y - 1, split, bar.Bottom + 1));
                    using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                }
                if (split < bar.Right)
                {
                    g.SetClip(Rectangle.FromLTRB(split, bar.Y - 1, bar.Right + 1, bar.Bottom + 1));
                    g.FillPath(hatchBrush, path);
                }
                g.ResetClip();
            }
            if (pace.HasValue)
            {
                float px = Math.Max(bar.X + 1, Math.Min(bar.Right - 1, bar.X + (float)(bar.Width * pace.Value)));
                float top = bar.Y - 2.5f * scale, bottom = bar.Bottom + 2.5f * scale;
                using (var outline = new Pen(Palette.Background, 3.2f * scale)) g.DrawLine(outline, px, top, px, bottom);
                using (var tick = new Pen(Palette.Text, 1.4f * scale)) g.DrawLine(tick, px, top, px, bottom);
            }
            g.SmoothingMode = SmoothingMode.None;
        }

        void DrawFooter(Graphics g, Rectangle r)
        {
            DateTime? updated = service.LastUpdated;
            string status = service.Busy ? "Checking…" : updated.HasValue ? "Updated " + updated.Value.ToLocalTime().ToString("t") : "";
            TextRenderer.DrawText(g, status, smallFont, r, Palette.Faint, TextBase);

            const string link = "Refresh";
            int linkWidth = TextRenderer.MeasureText(g, link, smallFont, Size.Empty, MeasureFlags).Width + 1;
            var linkRect = new Rectangle(r.Right - linkWidth, r.Y, linkWidth, r.Height);
            Rectangle target = Rectangle.Inflate(linkRect, S(6), S(3));
            bool hot = hover != null && hover.Bounds == target;
            TextRenderer.DrawText(g, link, smallFont, linkRect, hot ? Palette.Text : Palette.Dim, TextBase);
            hits.Add(new Hit { Bounds = target, Tip = "Check every account now", Click = service.RefreshNow });
        }

        static GraphicsPath RoundedRect(Rectangle r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2;
            if (d < 1) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ---- text helpers --------------------------------------------------------------------

        static string Countdown(TimeSpan t)
        {
            if (t.TotalSeconds <= 0) return "now";
            if (t.TotalMinutes < 60) return Math.Max(1, (int)Math.Ceiling(t.TotalMinutes)) + "m";
            if (t.TotalHours < 24) return (int)t.TotalHours + "h " + t.Minutes + "m";
            return (int)t.TotalDays + "d " + t.Hours + "h";
        }

        static string AccountTitle(AccountState a) =>
            a.Provider + (string.IsNullOrEmpty(a.Name) || a.Name.Equals(a.Provider.ToString(), StringComparison.OrdinalIgnoreCase) ? "" : " · " + a.Name);

        string RowTip(AccountState account, LimitWindow window, DateTime now)
        {
            double left = window.LeftPercent(now);
            var sb = new StringBuilder();
            sb.AppendLine($"{AccountTitle(account)} — {window.FullLabel}");
            sb.AppendLine($"{Math.Floor(left)}% left ({Math.Round(100 - left, 1)}% used)");
            if (window.HasRolledOver(now))
                sb.AppendLine("This window has reset. New numbers arrive with the next check.");
            else if (window.ResetsAt.HasValue)
                sb.AppendLine($"Resets {window.ResetsAt.Value.ToLocalTime():ddd MMM d, h:mm tt} (in {Countdown(window.ResetsAt.Value - now)})");
            else if (left >= 100)
                sb.AppendLine("Not started. The window starts when you next use it.");

            double? pace = window.PaceFraction(now);
            if (pace.HasValue)
            {
                double even = pace.Value * 100;
                string verdict = left < even - 3 ? "using it faster than an even pace"
                    : left > even + 3 ? "below an even pace" : "right on an even pace";
                sb.AppendLine($"Tick mark: {Math.Round(even)}% would be left at an even pace. You're {verdict}.");
            }
            if (account.Error != null) sb.AppendLine("⚠ " + account.Error);
            return sb.ToString().TrimEnd();
        }

        string HeaderTip(AccountState account)
        {
            var sb = new StringBuilder();
            sb.AppendLine(AccountTitle(account) + (account.Plan != null ? " · " + account.Plan : ""));
            sb.AppendLine(account.Source.Location);
            if (account.UpdatedAt.HasValue) sb.AppendLine("Updated " + account.UpdatedAt.Value.ToLocalTime().ToString("T"));
            if (account.Error != null) sb.AppendLine("⚠ " + account.Error);
            TimeSpan next = account.NextDue - DateTime.UtcNow;
            if (!account.InFlight && next > TimeSpan.Zero) sb.AppendLine("Next check in " + Countdown(next));
            return sb.ToString().TrimEnd();
        }

        // ---- mouse: drag anywhere, click links, per-row tooltips --------------------------------

        Hit HitAt(Point p) => hits.LastOrDefault(h => h.Bounds.Contains(p));

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            HideTip();
            Hit hit = HitAt(e.Location);
            if (hit?.Click != null) { hit.Click(); return; }

            // Let Windows run the move loop; SendMessage returns when the drag ends.
            Native.ReleaseCapture();
            Native.SendMessage(Handle, Native.WM_NCLBUTTONDOWN, new IntPtr(Native.HTCAPTION), IntPtr.Zero);
            SnapToEdges();
            settings.X = Left;
            settings.Y = Top;
            settings.Save();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Hit hit = HitAt(e.Location);
            Cursor = hit?.Click != null ? Cursors.Hand : Cursors.Default;
            if (hit?.Bounds == hover?.Bounds) return;
            bool repaint = hit?.Click != null || hover?.Click != null;
            HideTip();
            hover = hit;
            if (hit?.Tip != null) tipTimer.Start();
            if (repaint) Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            bool repaint = hover?.Click != null;
            hover = null;
            HideTip();
            if (repaint) Invalidate();
        }

        void ShowTip()
        {
            tipTimer.Stop();
            Point p = PointToClient(Cursor.Position);
            Hit hit = HitAt(p);
            if (hit?.Tip == null || !ClientRectangle.Contains(p)) return;
            tip.Show(hit.Tip, this, p.X + S(14), p.Y + S(18), 20000);
        }

        void HideTip()
        {
            tipTimer.Stop();
            if (IsHandleCreated) tip.Hide(this);
        }
    }
}
