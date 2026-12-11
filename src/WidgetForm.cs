using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace UsageWidget
{
    /// <summary>
    /// One of the widget's windows (plan limits, live tokens or GitHub): borderless and self-painted.
    /// It redraws only when data changes or on the slow countdown tick, so it costs almost no CPU while idle.
    /// </summary>
    sealed class WidgetForm : Form
    {
        // Layout in logical pixels at 100% scaling.
        const float BaseWidth = 356, Pad = 12, HeaderHeight = 24, RowHeight = 22, SectionGap = 8, FooterHeight = 18;
        const float Indent = 15, Gap = 8, PercentWidth = 40, ResetWidth = 56, BarHeight = 9;
        const float ChartHeight = 62, AxisHeight = 16, IdleGap = 4;
        const float MonthRow = 15, CellStep = 13, CellGap = 3, CommitRow = 19;
        const float PaneGap = 8, SnapDistance = 16;
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        const TextFormatFlags TextBase = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
            | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        // Measuring with EndEllipsis set truncates the result, so measure with plain flags.
        const TextFormatFlags MeasureFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        sealed class Hit
        {
            public Rectangle Bounds;
            public string Tip;
            public Action Click;
            public string Tag;  // identifies a chart point, for the hover crosshair
        }

        readonly Sections pane;
        readonly UsageService service;
        readonly Settings settings;
        readonly TokenFeed feed;
        readonly GitHubFeed github;
        readonly Func<IEnumerable<WidgetForm>> panes;
        readonly Action<Sections> toggle;
        readonly Action<int> switchRange;
        readonly ToolTip tip = new ToolTip { ShowAlways = true, UseAnimation = false, UseFading = false };
        readonly Timer tipTimer = new Timer { Interval = 450 };
        readonly List<Hit> hits = new List<Hit>();
        Hit hover;
        float scale = 1;
        Font headerFont, labelFont, percentFont, smallFont;
        HatchBrush hatchBrush;
        int labelWidth, resetWidth;
        bool roundedByDwm;
        bool makeRoom;

        /// <param name="pane">What this window shows.</param>
        /// <param name="panes">All of the widget's windows, this one included.</param>
        public WidgetForm(Sections pane, UsageService service, Settings settings, TokenFeed feed, GitHubFeed github, ContextMenuStrip menu, Icon icon,
            Func<IEnumerable<WidgetForm>> panes, Action<Sections> toggle, Action<int> switchRange)
        {
            this.pane = pane;
            this.service = service;
            this.settings = settings;
            this.feed = feed;
            this.github = github;
            this.panes = panes;
            this.toggle = toggle;
            this.switchRange = switchRange;
            Text = "Usage Widget · " + pane;
            Icon = icon;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Palette.Background;
            ContextMenuStrip = menu;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw, true);

            Point? saved = settings.PositionOf(pane);
            if (saved.HasValue) Location = saved.Value;
            tipTimer.Tick += (s, e) => ShowTip();
            if (Showing(Sections.Limits | Sections.Tokens)) service.Changed += Relayout; // accounts come and go
        }

        public Sections Pane => pane;

        /// <summary>
        /// Opened from a link or the menu: if another window has taken its spot since, it goes beside them instead.
        /// (Not at startup, where windows that will shrink once their data loads could look in the way.)
        /// </summary>
        public void MakeRoomOnOpen() => makeRoom = true;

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

        /// <summary>Brings the window up briefly (tray click). In desktop mode it drops back when you click elsewhere.</summary>
        public void Peek()
        {
            if (!Visible) Show();
            Activate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            HideTip();
            if (settings.Mode != WindowMode.Desktop || !IsHandleCreated) return;
            // Back under other windows, all together, unless the click went to another of the widget's windows.
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (settings.Mode != WindowMode.Desktop || ActiveForm is WidgetForm) return;
                    foreach (WidgetForm p in panes())
                        if (p.IsHandleCreated && !p.IsDisposed) Native.SendToBottom(p.Handle);
                }));
            }
            catch (InvalidOperationException) { /* closing */ }
        }

        /// <summary>The widget's other windows that are on screen.</summary>
        IEnumerable<WidgetForm> Others() => panes().Where(p => p != this && p.IsHandleCreated && !p.IsDisposed && p.Visible);

        public void EnsureOnScreen()
        {
            Rectangle bounds = Bounds;
            bool placed = settings.PositionOf(pane).HasValue;
            Screen screen = Screen.AllScreens.FirstOrDefault(s =>
            {
                Rectangle overlap = Rectangle.Intersect(s.WorkingArea, bounds);
                return overlap.Width >= Math.Min(80, bounds.Width) && overlap.Height >= Math.Min(40, bounds.Height);
            });
            bool taken = makeRoom && placed && Others().Any(o => o.Bounds.IntersectsWith(bounds));
            makeRoom = false;
            if (!placed || screen == null || taken)
            {
                Location = FreeSpot(bounds.Size);
                if (!placed || taken) // stay where it was put, even as the others move
                {
                    settings.SetPosition(pane, Location);
                    settings.Save();
                }
                return;
            }
            Rectangle area = screen.WorkingArea;
            Location = new Point(
                Math.Max(area.Left, Math.Min(bounds.X, area.Right - bounds.Width)),
                Math.Max(area.Top, Math.Min(bounds.Y, area.Bottom - bounds.Height)));
        }

        /// <summary>
        /// Where a window goes when it has no place yet: beside the other windows, in a row along their tops
        /// (left first, as the first one sits top right), else under one; failing all that, the top right of the main screen.
        /// </summary>
        Point FreeSpot(Size size)
        {
            int gap = S(PaneGap);
            List<Rectangle> others = Others().Select(o => o.Bounds).ToList();
            var sides = new Func<Rectangle, Point>[]
            {
                o => new Point(o.Left - gap - size.Width, o.Top),
                o => new Point(o.Right + gap, o.Top),
                o => new Point(o.Left, o.Bottom + gap),
            };
            foreach (Func<Rectangle, Point> side in sides)
                foreach (Rectangle o in others)
                {
                    var spot = new Rectangle(side(o), size);
                    Rectangle clearance = Rectangle.Inflate(spot, gap - 1, gap - 1);
                    if (Screen.AllScreens.Any(s => s.WorkingArea.Contains(spot)) && !others.Any(r => r.IntersectsWith(clearance)))
                        return spot.Location;
                }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            return new Point(wa.Right - size.Width - S(24), wa.Top + S(24));
        }

        /// <summary>After a drag: snap to the screen's edges, and beside, above, below or in line with the other windows.</summary>
        void SnapToEdges()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea, b = Bounds;
            int snap = S(SnapDistance), gap = S(PaneGap);
            var xs = new List<int> { area.Left, area.Right - b.Width };
            var ys = new List<int> { area.Top, area.Bottom - b.Height };
            foreach (WidgetForm other in Others())
            {
                Rectangle o = other.Bounds;
                bool rowsMeet = b.Top <= o.Bottom + gap + snap && b.Bottom >= o.Top - gap - snap;
                bool columnsMeet = b.Left <= o.Right + gap + snap && b.Right >= o.Left - gap - snap;
                if (rowsMeet) xs.AddRange(new[] { o.Right + gap, o.Left - gap - b.Width, o.Left, o.Right - b.Width });
                if (columnsMeet) ys.AddRange(new[] { o.Bottom + gap, o.Top - gap - b.Height, o.Top, o.Bottom - b.Height });
            }
            Location = new Point(Nearest(xs, b.X, snap), Nearest(ys, b.Y, snap));
        }

        static int Nearest(List<int> candidates, int value, int within)
        {
            int best = value, distance = within + 1;
            foreach (int c in candidates)
                if (Math.Abs(c - value) < distance) { best = c; distance = Math.Abs(c - value); }
            return best;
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

        bool Showing(Sections section) => (pane & section) != 0;

        /// <summary>Accounts that get a card: all of them with limits on, otherwise those with a token log.</summary>
        List<AccountState> CardAccounts()
        {
            if (Showing(Sections.Limits)) return service.Visible.ToList();
            if (Showing(Sections.Tokens)) return service.Visible.Where(a => TokenFeed.Supports(a.Provider)).ToList();
            return new List<AccountState>();
        }

        bool ShowsAccountMessage(List<AccountState> accounts) =>
            accounts.Count == 0 && (Showing(Sections.Limits) || Showing(Sections.Tokens));

        /// <summary>Resizes the window to fit what it shows; the top edge stays put.</summary>
        public void Relayout()
        {
            if (labelFont == null || IsDisposed) return;
            List<AccountState> accounts = CardAccounts();

            int widest = S(56);
            foreach (AccountState a in accounts)
                foreach (LimitWindow w in a.Windows ?? Enumerable.Empty<LimitWindow>())
                    widest = Math.Max(widest, TextRenderer.MeasureText(w.Label, labelFont, Size.Empty, MeasureFlags).Width + 1 + S(2));
            labelWidth = Math.Min(widest, S(132));
            // Small fonts don't shrink in step with the layout, so size the countdown column by its widest text.
            resetWidth = Math.Max(S(ResetWidth), TextRenderer.MeasureText("↻ 00h 00m", smallFont, Size.Empty, MeasureFlags).Width + 1);

            int height = S(Pad);
            if (ShowsAccountMessage(accounts)) height += S(52);
            foreach (AccountState a in accounts) height += CardHeight(a);
            if (Showing(Sections.GitHub)) height += GitHubHeight();
            height += S(FooterHeight) + S(Pad) - S(4);
            SetHeight(height);
        }

        // Must match DrawCard.
        int CardHeight(AccountState a)
        {
            bool limits = Showing(Sections.Limits);
            int height = S(HeaderHeight);
            if (limits) height += Math.Max(1, a.Windows?.Count ?? 0) * S(RowHeight);
            if (Showing(Sections.Tokens) && TokenFeed.Supports(a.Provider))
            {
                bool idle = Idle(ReadTokens(a));
                if (!limits && idle) return height + S(IdleGap);
                height += idle ? S(AxisHeight) : S(ChartHeight) + S(AxisHeight);
            }
            return height + S(SectionGap);
        }

        // Must match DrawGitHub.
        int GitHubHeight()
        {
            int height = S(HeaderHeight);
            if (github.Weeks == null) height += S(RowHeight);
            else height += S(MonthRow) + 7 * S(CellStep) + S(4) + S(AxisHeight) + github.Commits.Count * S(CommitRow);
            return height + S(SectionGap);
        }

        void SetHeight(int height)
        {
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
            List<AccountState> accounts = CardAccounts();
            if (ShowsAccountMessage(accounts))
            {
                string message = !service.Discovered ? "Looking for accounts…"
                    : Showing(Sections.Limits) ? "No signed-in accounts found.\nSign in to Claude Code, Codex, or Antigravity in T3 Code."
                    : "No Claude Code or Codex accounts found.\nAntigravity keeps no local token log, so it only has limits.";
                TextRenderer.DrawText(g, message, labelFont, new Rectangle(x, y, width, S(52)), Palette.Dim,
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                y += S(52);
            }
            foreach (AccountState account in accounts) y = DrawCard(g, account, x, y, width, now);
            if (Showing(Sections.GitHub)) y = DrawGitHub(g, x, y, width, now);
            DrawFooter(g, new Rectangle(x, y - S(4), width, S(FooterHeight)));

            if (!roundedByDwm)
                using (var pen = new Pen(Palette.Border))
                    g.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        /// <summary>One account: header, then its limit bars and/or its token chart.</summary>
        int DrawCard(Graphics g, AccountState account, int x, int y, int width, DateTime now)
        {
            bool limits = Showing(Sections.Limits);
            bool tokens = Showing(Sections.Tokens) && TokenFeed.Supports(account.Provider);
            TokenFeed.Series series = tokens ? ReadTokens(account) : default(TokenFeed.Series);
            var header = new Rectangle(x, y, width, S(HeaderHeight));

            if (limits) DrawHeader(g, account, header, now);
            else if (Idle(series))
            {
                const string idle = "idle";
                int idleWidth = TextRenderer.MeasureText(g, idle, smallFont, Size.Empty, MeasureFlags).Width + 1;
                TextRenderer.DrawText(g, idle, smallFont, new Rectangle(header.Right - idleWidth, header.Y, idleWidth, header.Height), Palette.Faint, TextBase);
                DrawTitle(g, account, header, idleWidth, TokenTip(account, series));
                return y + S(HeaderHeight) + S(IdleGap);
            }
            else DrawTokenHeader(g, account, series, header);
            y += S(HeaderHeight);

            if (limits)
            {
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
                    foreach (LimitWindow window in account.Windows)
                    {
                        DrawRow(g, account, window, new Rectangle(x, y, width, S(RowHeight)), now);
                        y += S(RowHeight);
                    }
            }

            if (tokens)
            {
                if (Idle(series)) // with limits on: one quiet line instead of an empty chart
                {
                    var row = Rectangle.FromLTRB(x + S(Indent), y, x + width, y + S(AxisHeight));
                    TextRenderer.DrawText(g, "No tokens in the last " + RangeName, smallFont, row, Palette.Faint, TextBase);
                    hits.Add(new Hit { Bounds = row, Tip = TokenTip(account, series) });
                    y += S(AxisHeight);
                }
                else
                {
                    var chart = Rectangle.FromLTRB(x + S(Indent), y + S(3), x + width, y + S(ChartHeight));
                    DrawChart(g, account, series, chart, BucketMinutes, (long)Math.Floor((now - Epoch).TotalMinutes));
                    y += S(ChartHeight);

                    var axis = Rectangle.FromLTRB(chart.Left, y, chart.Right, y + S(AxisHeight));
                    string start = settings.TokenRange >= 1440 ? "24h ago" : settings.TokenRange >= 360 ? "6h ago" : "1h ago";
                    int at = Run(g, start, axis, axis.Left, Palette.Faint);
                    if (limits && series.Ready) // the header shows the plan, so the total goes here
                    {
                        at = Run(g, "· " + Tokens(series.Total), axis, at + S(4), Palette.Dim);
                        string change = Change(series, out bool up);
                        if (change.Length > 0) Run(g, change, axis, at + S(5), up ? Palette.Amber : Palette.Faint);
                    }
                    string rate = series.Ready ? "now · " + Tokens(series.LastFive / 5) + "/min" : "now";
                    TextRenderer.DrawText(g, rate, smallFont, axis, series.LastFive > 0 ? Palette.Dim : Palette.Faint, TextBase | TextFormatFlags.Right);
                    hits.Add(new Hit { Bounds = axis, Tip = TokenTip(account, series) });
                    y += S(AxisHeight);
                }
            }
            return y + S(SectionGap);
        }

        /// <summary>Draws small text at x and returns where it ends.</summary>
        int Run(Graphics g, string text, Rectangle row, int x, Color color)
        {
            int width = TextRenderer.MeasureText(g, text, smallFont, Size.Empty, MeasureFlags).Width + 1;
            TextRenderer.DrawText(g, text, smallFont, Rectangle.FromLTRB(x, row.Y, Math.Min(row.Right, x + width), row.Bottom), color, TextBase);
            return x + width;
        }

        void DrawHeader(Graphics g, AccountState account, Rectangle r, DateTime now)
        {
            // Right side: plan, or a short status when something is wrong.
            string status;
            Color statusColor;
            if (account.Error != null && account.Windows != null) { status = "stale"; statusColor = Palette.Amber; }
            else if (account.Error != null) { status = account.AuthProblem ? "sign in" : "error"; statusColor = account.AuthProblem ? Palette.Amber : Palette.Red; }
            else if (account.Windows == null) { status = "…"; statusColor = Palette.Faint; }
            else { status = account.Plan ?? ""; statusColor = Palette.Dim; }
            int statusWidth = DrawRight(g, status, r, statusColor);
            DrawTitle(g, account, r, statusWidth, HeaderTip(account));
        }

        /// <summary>Small text flush right in a header; returns its width.</summary>
        int DrawRight(Graphics g, string text, Rectangle r, Color color)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int width = TextRenderer.MeasureText(g, text, smallFont, Size.Empty, MeasureFlags).Width + 1;
            TextRenderer.DrawText(g, text, smallFont, new Rectangle(r.Right - width, r.Y, width, r.Height), color, TextBase);
            return width;
        }

        /// <summary>Token view without limits: total for the range and the change from the period before.</summary>
        void DrawTokenHeader(Graphics g, AccountState account, TokenFeed.Series series, Rectangle header)
        {
            string total = series.Ready ? Tokens(series.Total) : "…";
            bool up = false;
            string change = series.Ready ? Change(series, out up) : "";
            int right = header.Right;
            if (change.Length > 0) right -= DrawRight(g, change, header, up ? Palette.Amber : Palette.Dim) + S(6);
            int totalWidth = TextRenderer.MeasureText(g, total, percentFont, Size.Empty, MeasureFlags).Width + 1;
            TextRenderer.DrawText(g, total, percentFont, new Rectangle(right - totalWidth, header.Y, totalWidth, header.Height), Palette.Text, TextBase);
            DrawTitle(g, account, header, header.Right - right + totalWidth, TokenTip(account, series));
        }

        /// <summary>Accent dot, provider and account name, leaving <paramref name="rightWidth"/> free on the right.</summary>
        void DrawTitle(Graphics g, AccountState account, Rectangle r, int rightWidth, string tooltip) =>
            DrawTitle(g, Palette.Accent(account.Provider), account.Provider.ToString(), account.Name, r, rightWidth, tooltip);

        void DrawTitle(Graphics g, Color accent, string title, string name, Rectangle r, int rightWidth, string tooltip)
        {
            int dot = S(8);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var brush = new SolidBrush(accent))
                g.FillEllipse(brush, r.X, r.Y + (r.Height - dot) / 2f, dot, dot);
            g.SmoothingMode = SmoothingMode.None;

            int titleX = r.X + S(Indent);
            int titleWidth = TextRenderer.MeasureText(g, title, headerFont, Size.Empty, MeasureFlags).Width + 1;
            TextRenderer.DrawText(g, title, headerFont, new Rectangle(titleX, r.Y, titleWidth + S(2), r.Height), Palette.Text, TextBase);

            if (!string.IsNullOrEmpty(name) && !name.Equals(title, StringComparison.OrdinalIgnoreCase))
            {
                var nameRect = Rectangle.FromLTRB(titleX + titleWidth + S(6), r.Y, r.Right - rightWidth - S(8), r.Bottom);
                TextRenderer.DrawText(g, "· " + name, labelFont, nameRect, Palette.Dim, TextBase);
            }

            hits.Add(new Hit { Bounds = r, Tip = tooltip });
        }

        // ---- GitHub ----------------------------------------------------------------------------

        static readonly Color[] ContributionColors =
        {
            Color.FromArgb(31, 31, 28), Color.FromArgb(14, 68, 41), Color.FromArgb(0, 109, 50),
            Color.FromArgb(38, 166, 65), Color.FromArgb(57, 211, 83),
        };

        /// <summary>Contribution calendar like github.com (newest week on the right), a stats line and the latest commits.</summary>
        int DrawGitHub(Graphics g, int x, int y, int width, DateTime now)
        {
            var header = new Rectangle(x, y, width, S(HeaderHeight));
            string status;
            Color statusColor;
            if (github.Error != null && github.Weeks != null) { status = "stale"; statusColor = Palette.Amber; }
            else if (github.Error != null) { status = github.AuthProblem ? "sign in" : "error"; statusColor = github.AuthProblem ? Palette.Amber : Palette.Red; }
            else if (github.Weeks == null) { status = "…"; statusColor = Palette.Faint; }
            else { status = github.Total.ToString("N0") + " this year"; statusColor = Palette.Dim; }
            int statusWidth = DrawRight(g, status, header, statusColor);
            DrawTitle(g, ContributionColors[4], "GitHub", github.Login, header, statusWidth, GitHubTip());
            y += S(HeaderHeight);

            if (github.Weeks == null)
            {
                var row = Rectangle.FromLTRB(x + S(Indent), y, x + width, y + S(RowHeight));
                string message = github.Error ?? "Loading…";
                Color color = github.Error == null ? Palette.Faint : github.AuthProblem ? Palette.Amber : Palette.Red;
                TextRenderer.DrawText(g, message, smallFont, row, color, TextBase);
                hits.Add(new Hit { Bounds = row, Tip = github.Error });
                return y + S(RowHeight) + S(SectionGap);
            }

            int step = S(CellStep), cell = step - S(CellGap);
            int left = x + S(Indent);
            int weeks = Math.Min(github.Weeks.Count, (x + width - left + S(CellGap)) / step);
            int gridLeft = x + width - (weeks * step - S(CellGap));
            List<List<GitHubDay>> shown = github.Weeks.Skip(github.Weeks.Count - weeks).ToList();
            GitHubDay today = github.Today;

            // Month names above the week that holds the 1st, as on github.com.
            int labelEnd = int.MinValue;
            for (int w = 0; w < weeks; w++)
            {
                GitHubDay first = shown[w].FirstOrDefault(d => d.Date.Day == 1);
                int labelX = gridLeft + w * step;
                if (first == null || labelX < labelEnd) continue;
                labelEnd = Run(g, first.Date.ToString("MMM"), new Rectangle(labelX, y, S(40), S(MonthRow)), labelX, Palette.Faint) + S(4);
            }
            y += S(MonthRow);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            for (int w = 0; w < weeks; w++)
                foreach (GitHubDay day in shown[w])
                {
                    var box = new Rectangle(gridLeft + w * step, y + (int)day.Date.DayOfWeek * step, cell, cell);
                    using (GraphicsPath path = RoundedRect(box, 2f * scale))
                    using (var brush = new SolidBrush(ContributionColors[Math.Max(0, Math.Min(4, day.Level))]))
                        g.FillPath(brush, path);
                    if (day == today)
                        using (GraphicsPath path = RoundedRect(Rectangle.Inflate(box, 1, 1), 2.5f * scale))
                        using (var pen = new Pen(Palette.Dim)) g.DrawPath(pen, path);
                    hits.Add(new Hit
                    {
                        Bounds = new Rectangle(box.X, box.Y, step, step),
                        Tip = (day.Count == 0 ? "No" : day.Count.ToString("N0")) + (day.Count == 1 ? " contribution" : " contributions")
                            + " on " + day.Date.ToString("ddd, MMM d") + (day == today ? " (today)" : ""),
                    });
                }
            g.SmoothingMode = SmoothingMode.None;
            y += 7 * step + S(4);

            var stats = Rectangle.FromLTRB(left, y, x + width, y + S(AxisHeight));
            int streak = github.Streak;
            int at = Run(g, "Today " + (today?.Count ?? 0), stats, stats.Left, Palette.Dim);
            at = Run(g, "· This week " + github.ThisWeek, stats, at + S(5), Palette.Faint);
            at = Run(g, "· " + streak + "-day streak", stats, at + S(5), Palette.Faint);
            DrawLegend(g, stats, at + S(10));
            y += S(AxisHeight);

            foreach (GitHubCommit commit in github.Commits)
            {
                var row = Rectangle.FromLTRB(left, y, x + width, y + S(CommitRow));
                Rectangle target = Rectangle.FromLTRB(x, row.Y, row.Right, row.Bottom);
                bool hot = hover != null && hover.Bounds == target;
                string age = Ago(now - commit.When);
                int ageWidth = DrawRight(g, age, row, Palette.Faint);
                int repoWidth = Math.Min(TextRenderer.MeasureText(g, commit.Repo, smallFont, Size.Empty, MeasureFlags).Width + 1, S(104));
                TextRenderer.DrawText(g, commit.Repo, smallFont, new Rectangle(row.X, row.Y, repoWidth, row.Height), Palette.Faint, TextBase);
                TextRenderer.DrawText(g, commit.Message, labelFont,
                    Rectangle.FromLTRB(row.X + repoWidth + S(7), row.Y, row.Right - ageWidth - S(8), row.Bottom),
                    hot ? Palette.Text : Palette.Dim, TextBase);
                string url = commit.Url;
                hits.Add(new Hit
                {
                    Bounds = target,
                    Tip = commit.Repo + "\n" + commit.Message + "\n" + commit.When.ToLocalTime().ToString("ddd MMM d, h:mm tt") + "\nClick to open on GitHub",
                    Click = url == null ? (Action)null : () => OpenUrl(url),
                });
                y += S(CommitRow);
            }
            return y + S(SectionGap);
        }

        /// <summary>"Less ▪▪▪▪▪ More", flush right; left out when it would reach <paramref name="minLeft"/>.</summary>
        void DrawLegend(Graphics g, Rectangle row, int minLeft)
        {
            int box = S(8), gap = S(2);
            int moreWidth = TextRenderer.MeasureText(g, "More", smallFont, Size.Empty, MeasureFlags).Width + 1;
            int lessWidth = TextRenderer.MeasureText(g, "Less", smallFont, Size.Empty, MeasureFlags).Width + 1;
            int right = row.Right - moreWidth;
            int boxesLeft = right - S(4) - 5 * box - 4 * gap;
            if (boxesLeft - S(4) - lessWidth < minLeft) return;
            TextRenderer.DrawText(g, "More", smallFont, new Rectangle(right, row.Y, moreWidth, row.Height), Palette.Faint, TextBase);
            for (int i = 0; i < 5; i++)
                using (var brush = new SolidBrush(ContributionColors[i]))
                    g.FillRectangle(brush, boxesLeft + i * (box + gap), row.Y + (row.Height - box) / 2, box, box);
            TextRenderer.DrawText(g, "Less", smallFont, new Rectangle(boxesLeft - S(4) - lessWidth, row.Y, lessWidth, row.Height), Palette.Faint, TextBase);
        }

        string GitHubTip()
        {
            var sb = new StringBuilder();
            sb.AppendLine("GitHub" + (github.Login != null ? " · " + github.Login : ""));
            if (github.Weeks != null) sb.AppendLine($"{github.Total:N0} contributions in the last year");
            if (github.UpdatedAt.HasValue) sb.AppendLine("Updated " + github.UpdatedAt.Value.ToLocalTime().ToString("t") + " (every 10 minutes)");
            if (github.Error != null) sb.AppendLine("⚠ " + github.Error);
            sb.AppendLine("Read with the GitHub CLI (gh). Click a commit to open it.");
            return sb.ToString().TrimEnd();
        }

        static string Ago(TimeSpan t)
        {
            if (t.TotalMinutes < 1) return "now";
            if (t.TotalHours < 1) return (int)t.TotalMinutes + "m";
            if (t.TotalDays < 1) return (int)t.TotalHours + "h";
            if (t.TotalDays < 30) return (int)t.TotalDays + "d";
            return (int)(t.TotalDays / 30) + "mo";
        }

        static void OpenUrl(string url)
        {
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { /* no browser */ }
        }

        // ---- live tokens -----------------------------------------------------------------------

        TokenFeed.Series ReadTokens(AccountState account) => feed.Read(account.Key, settings.TokenRange, BucketMinutes);

        /// <summary>No tokens in the whole range: no empty chart for this account.</summary>
        static bool Idle(TokenFeed.Series series) => series.Ready && series.Total == 0;

        int BucketMinutes => settings.TokenRange >= 1440 ? 15 : settings.TokenRange >= 360 ? 5 : 1;

        string RangeName => settings.TokenRange >= 1440 ? "24 hours" : settings.TokenRange >= 360 ? "6 hours" : "hour";

        /// <summary>Tokens per minute as a line over a fading area, newest on the right.</summary>
        void DrawChart(Graphics g, AccountState account, TokenFeed.Series series, Rectangle r, int bucket, long nowMinute)
        {
            using (var baseline = new Pen(Palette.Border)) g.DrawLine(baseline, r.Left, r.Bottom - 1, r.Right, r.Bottom - 1);
            long[] buckets = series.Buckets;
            long max = buckets.Max();
            if (!series.Ready || max == 0)
            {
                string note = !series.Ready ? "Reading logs…" : "No tokens in the last " + RangeName;
                TextRenderer.DrawText(g, note, smallFont, r, Palette.Faint, TextBase | TextFormatFlags.HorizontalCenter);
                return;
            }

            double top = NiceCeiling(max / (double)bucket * 1.12);
            using (var grid = new Pen(Palette.Border) { DashStyle = DashStyle.Dot })
            {
                g.DrawLine(grid, r.Left, r.Top, r.Right, r.Top);
                g.DrawLine(grid, r.Left, r.Top + r.Height / 2, r.Right, r.Top + r.Height / 2);
            }
            TextRenderer.DrawText(g, Tokens((long)top) + "/min", smallFont, new Rectangle(r.Left + S(2), r.Top + S(1), r.Width, S(14)),
                Palette.Faint, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

            int n = buckets.Length;
            var points = new PointF[n];
            float step = n > 1 ? (r.Width - 1f) / (n - 1) : 0;
            for (int k = 0; k < n; k++)
                points[k] = new PointF(r.Left + k * step,
                    r.Bottom - 1 - (float)(buckets[k] / (double)bucket / top * (r.Height - 2)));

            Color accent = Palette.Accent(account.Provider);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var area = new GraphicsPath())
            {
                area.AddLines(points);
                area.AddLine(points[n - 1].X, r.Bottom, points[0].X, r.Bottom);
                area.CloseFigure();
                using (var fill = new LinearGradientBrush(new Rectangle(r.X, r.Y - 1, r.Width, r.Height + 2),
                    Color.FromArgb(110, accent), Color.FromArgb(0, accent), LinearGradientMode.Vertical))
                    g.FillPath(fill, area);
            }
            using (var line = new Pen(accent, 1.6f * scale) { LineJoin = LineJoin.Round })
                if (n > 1) g.DrawLines(line, points);

            string prefix = account.Key + "#";
            int hovered = hover?.Tag != null && hover.Tag.StartsWith(prefix) && int.TryParse(hover.Tag.Substring(prefix.Length), out int h) ? h : -1;
            if (hovered >= 0 && hovered < n)
                using (var cross = new Pen(Palette.Faint)) g.DrawLine(cross, points[hovered].X, r.Top, points[hovered].X, r.Bottom - 1);
            Dot(g, points[hovered >= 0 && hovered < n ? hovered : n - 1], accent);
            g.SmoothingMode = SmoothingMode.None;

            // One hover column per point, each with its own tooltip.
            long firstMinute = nowMinute - (long)n * bucket + 1;
            for (int k = 0; k < n; k++)
            {
                int left = k == 0 ? r.Left : (int)((points[k - 1].X + points[k].X) / 2);
                int rightEdge = k == n - 1 ? r.Right : (int)((points[k].X + points[k + 1].X) / 2);
                hits.Add(new Hit
                {
                    Bounds = Rectangle.FromLTRB(left, r.Top, Math.Max(left + 1, rightEdge), r.Bottom),
                    Tip = PointTip(firstMinute + (long)k * bucket, bucket, buckets[k], k == n - 1),
                    Tag = prefix + k,
                });
            }
        }

        void Dot(Graphics g, PointF p, Color color)
        {
            float outer = 3.6f * scale, inner = 2.4f * scale;
            using (var ring = new SolidBrush(Palette.Background)) g.FillEllipse(ring, p.X - outer, p.Y - outer, outer * 2, outer * 2);
            using (var fill = new SolidBrush(color)) g.FillEllipse(fill, p.X - inner, p.Y - inner, inner * 2, inner * 2);
        }

        static double NiceCeiling(double value)
        {
            if (value <= 0) return 1;
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
            foreach (double f in new[] { 1, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10 })
                if (f * magnitude >= value) return f * magnitude;
            return 10 * magnitude;
        }

        static string Tokens(long n)
        {
            if (n < 1000) return n.ToString("N0");
            if (n < 100_000) return (n / 1000.0).ToString("0.#") + "K";
            if (n < 1_000_000) return (n / 1000.0).ToString("0") + "K";
            if (n < 100_000_000) return (n / 1_000_000.0).ToString("0.##") + "M";
            if (n < 1_000_000_000) return (n / 1_000_000.0).ToString("0") + "M";
            return (n / 1_000_000_000.0).ToString("0.##") + "B";
        }

        /// <summary>"▲ 38%" against the period before, or "" when there's nothing to compare with.</summary>
        static string Change(TokenFeed.Series series, out bool up)
        {
            up = false;
            if (!series.Previous.HasValue) return "";
            long before = series.Previous.Value, now = series.Total;
            if (before == 0) { up = now > 0; return now > 0 ? "▲ new" : ""; }
            double ratio = (now - before) / (double)before;
            up = ratio > 0;
            if (ratio >= 9.995) return "▲ " + (now / (double)before).ToString("0") + "×";
            return (up ? "▲ " : ratio < 0 ? "▼ " : "") + Math.Abs(Math.Round(ratio * 100)) + "%";
        }

        string PointTip(long minute, int bucket, long tokens, bool current)
        {
            DateTime start = Epoch.AddMinutes(minute).ToLocalTime();
            string when = bucket == 1 ? start.ToString("t") : start.ToString("h:mm") + "–" + start.AddMinutes(bucket).ToString("t");
            string text = when + (current ? " (so far)" : "") + "\n" + tokens.ToString("N0") + " tokens";
            if (bucket > 1) text += " · " + Tokens(tokens / bucket) + "/min";
            return text;
        }

        string TokenTip(AccountState account, TokenFeed.Series series)
        {
            var sb = new StringBuilder();
            sb.AppendLine(AccountTitle(account));
            if (series.Ready)
            {
                sb.AppendLine($"{series.Total:N0} tokens in the last {RangeName}");
                if (series.Previous.HasValue) sb.AppendLine($"{series.Previous.Value:N0} in the {RangeName} before");
                sb.AppendLine($"{series.LastFive:N0} in the last 5 minutes");
            }
            else sb.AppendLine("Reading the last 24 hours of logs…");
            sb.AppendLine("Input, output and cached tokens, from the logs in");
            sb.AppendLine(account.Source.Location);
            return sb.ToString().TrimEnd();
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

            var resetRect = new Rectangle(r.Right - resetWidth, r.Y, resetWidth, r.Height);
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

        /// <summary>Left: graph range (token window) or last update. Right: Refresh, and links that open or close each window.</summary>
        void DrawFooter(Graphics g, Rectangle r)
        {
            if (Showing(Sections.Tokens))
            {
                int left = r.Left;
                foreach (var (label, minutes, name) in new[] { ("1h", 60, "hour"), ("6h", 360, "6 hours"), ("24h", 1440, "24 hours") })
                {
                    int m = minutes;
                    left = Link(g, label, r, left, alignRight: false, "Graph the last " + name, () => switchRange(m),
                        selected: settings.TokenRange == minutes);
                }
            }
            else
            {
                bool limits = Showing(Sections.Limits);
                DateTime? updated = limits ? service.LastUpdated : github.UpdatedAt;
                bool busy = limits ? service.Busy : github.Busy;
                string status = busy ? "Checking…" : updated.HasValue ? "Updated " + updated.Value.ToLocalTime().ToString("t") : "";
                TextRenderer.DrawText(g, status, smallFont, r, Palette.Faint, TextBase);
            }

            int right = r.Right;
            if (!Showing(Sections.Tokens)) // the graph reads new log lines every few seconds by itself
                right = Link(g, "Refresh", r, right, alignRight: true,
                    Showing(Sections.Limits) ? "Check every account now" : "Check GitHub now", CheckNow) - S(4);
            foreach (var (label, section, what) in new[] { ("GitHub", Sections.GitHub, "GitHub activity"),
                ("Tokens", Sections.Tokens, "live token graph"), ("Limits", Sections.Limits, "plan limits") })
            {
                Sections one = section;
                bool open = (settings.Show & one) != 0;
                string tooltip = one != pane ? (open ? "Close" : "Open") + " the " + what + " window"
                    : settings.Show == pane ? "The last window stays open. To quit, right-click › Exit." : "Close this window";
                right = Link(g, label, r, right, alignRight: true, tooltip, () => toggle(one), selected: open, gap: S(9));
            }
        }

        void CheckNow()
        {
            if (Showing(Sections.Limits)) service.RefreshNow();
            if (Showing(Sections.GitHub)) github.RefreshNow();
        }

        /// <summary>Draws a clickable word and returns the next free x (moving left when right-aligned).</summary>
        int Link(Graphics g, string text, Rectangle row, int at, bool alignRight, string tooltip, Action click, bool selected = false, int gap = -1)
        {
            int width = TextRenderer.MeasureText(g, text, smallFont, Size.Empty, MeasureFlags).Width + 1;
            var rect = new Rectangle(alignRight ? at - width : at, row.Y, width, row.Height);
            Rectangle target = Rectangle.Inflate(rect, S(5), S(3));
            bool hot = hover != null && hover.Bounds == target;
            TextRenderer.DrawText(g, text, smallFont, rect, selected || hot ? Palette.Text : Palette.Faint, TextBase);
            if (selected)
                using (var pen = new Pen(Palette.Dim, Math.Max(1, scale)))
                    g.DrawLine(pen, rect.Left, rect.Bottom - S(1), rect.Right - 1, rect.Bottom - S(1));
            hits.Add(new Hit { Bounds = target, Tip = tooltip, Click = click });
            if (gap < 0) gap = alignRight ? S(14) : S(12);
            return alignRight ? rect.Left - gap : rect.Right + gap;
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
            settings.SetPosition(pane, Location);
            settings.Save();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Hit hit = HitAt(e.Location);
            Cursor = hit?.Click != null ? Cursors.Hand : Cursors.Default;
            if (hit?.Bounds == hover?.Bounds) return;
            bool repaint = hit?.Click != null || hover?.Click != null || hit?.Tag != null || hover?.Tag != null;
            HideTip();
            hover = hit;
            if (hit?.Tip != null) tipTimer.Start();
            if (repaint) Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            bool repaint = hover?.Click != null || hover?.Tag != null;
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
