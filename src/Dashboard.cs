using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace G14Guardian
{
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(18, 20, 24);
        public static readonly Color Panel = Color.FromArgb(28, 31, 38);
        public static readonly Color Panel2 = Color.FromArgb(36, 40, 49);
        public static readonly Color Text = Color.FromArgb(232, 232, 232);
        public static readonly Color Sub = Color.FromArgb(154, 160, 170);
        public static readonly Color Accent = Color.FromArgb(224, 56, 62);
        public static readonly Color Good = Color.FromArgb(52, 190, 110);
        public static readonly Color Warm = Color.FromArgb(240, 165, 40);
        public static readonly Color Hot = Color.FromArgb(235, 70, 60);
        public static readonly Color Cpu = Color.FromArgb(255, 140, 66);
        public static readonly Color Gpu = Color.FromArgb(118, 185, 0);

        public static Button Btn(string text, EventHandler click)
        {
            var b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Panel2;
            b.BackColor = Panel2;
            b.ForeColor = Text;
            b.Padding = new Padding(8, 3, 8, 3);
            b.Margin = new Padding(0, 0, 8, 8);
            b.Cursor = Cursors.Hand;
            if (click != null) b.Click += click;
            return b;
        }
    }

    class ChartPanel : Panel
    {
        public ChartPanel() { DoubleBuffered = true; ResizeRedraw = true; }
    }

    public class Dashboard : Form
    {
        readonly App app;
        readonly Panel content = new Panel();
        readonly Dictionary<string, Control> pages = new Dictionary<string, Control>();
        readonly Dictionary<string, Button> navButtons = new Dictionary<string, Button>();
        string currentPage = "";

        // live page
        readonly Dictionary<string, Label> tiles = new Dictionary<string, Label>();
        Label statusLabel, hintLabel;
        ChartPanel chart;

        // events page
        ListView eventList;

        // freeze page
        TextBox freezeBox;

        // assistant page
        RichTextBox chatBox;
        TextBox questionBox;
        Button sendButton;
        Label aiStatus;
        bool asking;

        public Dashboard(App app)
        {
            this.app = app;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "G14 Guardian";
            Size = new Size(980, 680);
            MinimumSize = new Size(820, 560);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            content.Dock = DockStyle.Fill;
            content.Padding = new Padding(18);
            Controls.Add(content);
            Controls.Add(BuildNav());

            pages["fix"] = BuildFixPage();
            pages["live"] = BuildLivePage();
            pages["security"] = BuildSecurityPage();
            pages["events"] = BuildEventsPage();
            pages["freeze"] = BuildFreezePage();
            pages["ai"] = BuildAiPage();
            foreach (var p in pages.Values) { p.Dock = DockStyle.Fill; p.Visible = false; content.Controls.Add(p); }

            ResumeLayout(false);

            app.NewReading += OnReading;
            app.NewEvent += OnEvent;
            Action onIssues = () => SafeInvoke(() => { if (currentPage == "fix") LoadFixList(); else UpdateNavCount(); });
            app.Issues.Changed += onIssues;
            FormClosed += (s, e) => { app.NewReading -= OnReading; app.NewEvent -= OnEvent; app.Issues.Changed -= onIssues; };
            UpdateNavCount();
            if (app.Latest != null) OnReading(app.Latest);
        }

        Control BuildNav()
        {
            var nav = new FlowLayoutPanel();
            nav.Dock = DockStyle.Left;
            nav.Width = 190;
            nav.FlowDirection = FlowDirection.TopDown;
            nav.WrapContents = false;
            nav.BackColor = Theme.Panel;
            nav.Padding = new Padding(12, 16, 12, 12);

            var title = new Label { Text = "G14 Guardian", AutoSize = true, Font = new Font("Segoe UI Semibold", 14f), ForeColor = Theme.Text, Margin = new Padding(4, 0, 0, 2) };
            var sub = new Label { Text = "Zephyrus G14 2024", AutoSize = true, ForeColor = Theme.Sub, Margin = new Padding(5, 0, 0, 18) };
            nav.Controls.Add(title);
            nav.Controls.Add(sub);

            AddNav(nav, "fix", "Fix list");
            AddNav(nav, "live", "Live");
            AddNav(nav, "security", "Security");
            AddNav(nav, "events", "Windows errors");
            AddNav(nav, "freeze", "Last freeze");
            AddNav(nav, "ai", "Ask the assistant");
            return nav;
        }

        void AddNav(FlowLayoutPanel nav, string key, string text)
        {
            var b = new Button();
            b.Text = text;
            b.TextAlign = ContentAlignment.MiddleLeft;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.ForeColor = Theme.Text;
            b.BackColor = Theme.Panel;
            b.Size = new Size(164, 38);
            b.Margin = new Padding(0, 0, 0, 4);
            b.Padding = new Padding(8, 0, 0, 0);
            b.Cursor = Cursors.Hand;
            b.Click += (s, e) => ShowPage(key);
            navButtons[key] = b;
            nav.Controls.Add(b);
        }

        public void ShowPage(string key)
        {
            if (!pages.ContainsKey(key)) key = "live";
            foreach (var kv in pages) kv.Value.Visible = kv.Key == key;
            foreach (var kv in navButtons)
            {
                kv.Value.BackColor = kv.Key == key ? Theme.Panel2 : Theme.Panel;
                kv.Value.ForeColor = kv.Key == key ? Color.White : Theme.Text;
            }
            bool changed = currentPage != key;
            currentPage = key;
            if (key == "events" && changed) LoadEvents();
            if (key == "freeze") LoadFreeze();
            if (key == "ai") questionBox.Focus();
            if (key == "fix") LoadFixList();
            if (key == "security") LoadSecurity();
        }

        // ================================================================ LIVE
        Control BuildLivePage()
        {
            var page = new Panel();

            var grid = new TableLayoutPanel();
            grid.Dock = DockStyle.Top;
            grid.Height = 170;
            grid.ColumnCount = 4;
            grid.RowCount = 2;
            for (int i = 0; i < 4; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            for (int i = 0; i < 2; i++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            string[,] names = { { "cpu", "CPU" }, { "gpu", "RTX 4060" }, { "fans", "Fans (CPU / GPU)" }, { "load", "CPU load" },
                                { "ram", "RAM" }, { "power", "Power" }, { "mode", "GPU mode" }, { "battery", "Battery health" } };
            for (int i = 0; i < 8; i++)
                grid.Controls.Add(Tile(names[i, 0], names[i, 1]), i % 4, i / 4);

            statusLabel = new Label { Dock = DockStyle.Top, Height = 44, Font = new Font("Segoe UI Semibold", 15f), ForeColor = Theme.Good, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(2, 8, 0, 0) };
            hintLabel = new Label { Dock = DockStyle.Top, Height = 40, ForeColor = Theme.Sub, Padding = new Padding(2, 0, 0, 0) };

            chart = new ChartPanel { Dock = DockStyle.Fill, BackColor = Theme.Panel };
            chart.Paint += PaintChart;

            page.Controls.Add(chart);
            page.Controls.Add(hintLabel);
            page.Controls.Add(statusLabel);
            page.Controls.Add(grid);
            return page;
        }

        Control Tile(string key, string title)
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Margin = new Padding(0, 0, 8, 8), Padding = new Padding(12, 8, 8, 6) };
            var v = new Label { Dock = DockStyle.Fill, Text = "...", Font = new Font("Segoe UI Semibold", 15f), ForeColor = Theme.Text, TextAlign = ContentAlignment.MiddleLeft };
            var t = new Label { Dock = DockStyle.Top, Text = title, ForeColor = Theme.Sub, Height = 20 };
            p.Controls.Add(v);
            p.Controls.Add(t);
            tiles[key] = v;
            return p;
        }

        void OnReading(Reading r)
        {
            if (IsDisposed) return;
            var s = app.Settings;
            SetTile("cpu", Reading.T(r.CpuTemp), TempColor(r.CpuTemp, s.CpuWarn, s.CpuHot));
            SetTile("gpu", r.GpuTemp > 0 ? Reading.T(r.GpuTemp) : (r.GpuMode == "Eco" ? "off (Eco)" : "asleep"), TempColor(r.GpuTemp, s.GpuWarn, s.GpuHot));
            SetTile("fans", (r.CpuFan < 0 ? "n/a" : r.CpuFan.ToString()) + " / " + (r.GpuFan < 0 ? "n/a" : r.GpuFan.ToString()) + " rpm", Theme.Text);
            SetTile("load", r.CpuLoad < 0 ? "..." : r.CpuLoad + "%", Theme.Text);
            SetTile("ram", string.Format("{0}%  {1:0.0} GB", r.RamPercent, r.RamUsedGb),
                    r.RamPercent >= s.RamWarnPercent ? Theme.Warm : Theme.Text);
            SetTile("power", (r.OnAC ? "Plugged in" : "Battery") + (r.BatteryPercent >= 0 ? "  " + r.BatteryPercent + "%" : ""), Theme.Text);
            SetTile("mode", r.GpuMode, r.GpuMode == "Ultimate" && !r.OnAC ? Theme.Warm : Theme.Text);
            SetTile("battery", app.BatteryHealth > 0 ? app.BatteryHealth + "% of new" : "n/a",
                    app.BatteryHealth > 0 && app.BatteryHealth < 80 ? Theme.Warm : Theme.Text);

            statusLabel.Text = app.Rules.Status;
            statusLabel.ForeColor = app.Rules.StatusLevel >= 2 ? Theme.Hot : app.Rules.StatusLevel == 1 ? Theme.Warm : Theme.Good;
            hintLabel.Text = Hint(r);
            if (currentPage == "security" && DateTime.Now.Second < 4) LoadSecurity();
            chart.Invalidate();
        }

        string Hint(Reading r)
        {
            var s = app.Settings;
            if (!app.Sensors.AsusAvailable) return "ASUS sensors not reachable: temperatures and fans need the ASUS System Control Interface driver.";
            if (r.CpuTemp >= s.CpuHot || r.GpuTemp >= s.GpuHot) return "At the limit. Raise the back of the laptop, cap FPS, or drop to Balanced in G-Helper.";
            if (r.CpuTemp >= s.CpuWarn || r.GpuTemp >= s.GpuWarn) return "Warm. Fine while gaming; a short pause in a menu every so often keeps it out of the red.";
            if (r.GpuMode == "Ultimate" && !r.OnAC) return "Ultimate on battery drains fast. Standard/Optimized is better unplugged (needs a restart).";
            if (r.GpuMode == "Standard" && r.GpuTemp > 0 && r.CpuLoad < 15) return "The RTX 4060 is awake while the laptop is quiet. Something (Discord, a browser) may be keeping it on.";
            return "Nothing to worry about.";
        }

        void SetTile(string key, string text, Color c) { tiles[key].Text = text; tiles[key].ForeColor = c; }

        static Color TempColor(int t, int warn, int hot)
        {
            if (t <= 0) return Theme.Sub;
            return t >= hot ? Theme.Hot : t >= warn ? Theme.Warm : Theme.Good;
        }

        void PaintChart(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rc = chart.ClientRectangle;
            float scale = g.DpiX / 96f;
            float left = 44 * scale, right = rc.Width - 14 * scale, top = 34 * scale, bottom = rc.Height - 26 * scale;
            if (right <= left || bottom <= top) return;
            const float tMin = 30, tMax = 105;
            DateTime end = DateTime.Now, start = end.AddMinutes(-10);
            Func<float, float> Y = t => bottom - (t - tMin) / (tMax - tMin) * (bottom - top);
            Func<DateTime, float> X = t => left + (float)((t - start).TotalSeconds / 600.0) * (right - left);

            using (var gridPen = new Pen(Color.FromArgb(48, 52, 62)))
            using (var subBrush = new SolidBrush(Theme.Sub))
            {
                foreach (int t in new[] { 40, 60, 80, 100 })
                {
                    g.DrawLine(gridPen, left, Y(t), right, Y(t));
                    g.DrawString(t + "°", Font, subBrush, 6 * scale, Y(t) - 8 * scale);
                }
                g.DrawString("-10 min", Font, subBrush, left, bottom + 4 * scale);
                var nowSize = g.MeasureString("now", Font);
                g.DrawString("now", Font, subBrush, right - nowSize.Width, bottom + 4 * scale);
            }
            using (var hotPen = new Pen(Color.FromArgb(150, Theme.Hot)) { DashStyle = DashStyle.Dash })
                g.DrawLine(hotPen, left, Y(app.Settings.CpuHot), right, Y(app.Settings.CpuHot));

            var data = app.Box.History(10);
            DrawSeries(g, data, r => r.CpuTemp, Theme.Cpu, X, Y, scale);
            DrawSeries(g, data, r => r.GpuTemp, Theme.Gpu, X, Y, scale);

            // legend
            float lx = left;
            foreach (var item in new[] { new KeyValuePair<string, Color>("CPU", Theme.Cpu), new KeyValuePair<string, Color>("RTX 4060", Theme.Gpu),
                                         new KeyValuePair<string, Color>("limit", Theme.Hot) })
            {
                using (var b = new SolidBrush(item.Value)) g.FillRectangle(b, lx, 12 * scale, 14 * scale, 4 * scale);
                using (var tb = new SolidBrush(Theme.Text)) g.DrawString(item.Key, Font, tb, lx + 18 * scale, 5 * scale);
                lx += (26 + g.MeasureString(item.Key, Font).Width / scale + 14) * scale;
            }
        }

        static void DrawSeries(Graphics g, List<Reading> data, Func<Reading, int> get, Color color,
                               Func<DateTime, float> X, Func<float, float> Y, float scale)
        {
            using (var pen = new Pen(color, 2.2f * scale))
            {
                PointF? prev = null;
                DateTime prevTime = DateTime.MinValue;
                foreach (var r in data)
                {
                    int v = get(r);
                    if (v <= 0) { prev = null; continue; }
                    var p = new PointF(X(r.Time), Y(v));
                    if (prev.HasValue && (r.Time - prevTime).TotalSeconds < 30) g.DrawLine(pen, prev.Value, p);
                    prev = p;
                    prevTime = r.Time;
                }
            }
        }

        // ================================================================ EVENTS
        Control BuildEventsPage()
        {
            var page = new Panel();
            var header = new Label { Dock = DockStyle.Top, Height = 52, ForeColor = Theme.Sub,
                Text = "Graphics driver resets, hardware errors, freezes and blue screens from the last 7 days, in plain language.\nNewest first. Double-click one to copy it." };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(0, 8, 0, 0) };
            bar.Controls.Add(Theme.Btn("Refresh", (s, e) => LoadEvents()));
            bar.Controls.Add(Theme.Btn("Ask the assistant about these", (s, e) => AskPreset("Look at my Windows errors from the last 7 days. What's the pattern, what's the most likely cause, and what should I do first?")));

            eventList = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, BackColor = Theme.Panel, ForeColor = Theme.Text, BorderStyle = BorderStyle.None, HeaderStyle = ColumnHeaderStyle.Nonclickable, ShowItemToolTips = true };
            eventList.Columns.Add("When", 175);
            eventList.Columns.Add("What", 190);
            eventList.Columns.Add("What it means", 600);
            eventList.Resize += (s, e) =>
            {
                int rest = eventList.ClientSize.Width - eventList.Columns[0].Width - eventList.Columns[1].Width - 4;
                if (rest > 200) eventList.Columns[2].Width = rest;
            };
            eventList.DoubleClick += (s, e) =>
            {
                if (eventList.SelectedItems.Count == 0) return;
                var it = eventList.SelectedItems[0];
                try { Clipboard.SetText(it.Text + "  " + it.SubItems[1].Text + ": " + it.SubItems[2].Text); } catch { }
            };
            page.Controls.Add(eventList);
            page.Controls.Add(bar);
            page.Controls.Add(header);
            return page;
        }

        void LoadEvents()
        {
            eventList.Items.Clear();
            eventList.Items.Add(new ListViewItem(new[] { "", "Loading...", "" }));
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var list = EventWatch.Recent(7, 300);
                if (IsDisposed) return;
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        eventList.BeginUpdate();
                        eventList.Items.Clear();
                        foreach (var ev in list) eventList.Items.Add(EventItem(ev));
                        if (list.Count == 0) eventList.Items.Add(new ListViewItem(new[] { "", "Nothing logged", "No driver resets, hardware errors or crashes in the last 7 days." }));
                        eventList.EndUpdate();
                    }));
                }
                catch (InvalidOperationException) { }
            });
        }

        static ListViewItem EventItem(SysEvent ev)
        {
            var it = new ListViewItem(new[] { ev.Time.ToString("ddd d MMM, h:mm tt"), ev.Category, ev.Meaning });
            it.ForeColor = ev.Severity >= 2 ? Theme.Hot : ev.Severity == 1 ? Theme.Warm : Theme.Text;
            it.ToolTipText = ev.Raw;
            return it;
        }

        void OnEvent(SysEvent ev)
        {
            if (IsDisposed || eventList.Items.Count == 0) return;
            eventList.Items.Insert(0, EventItem(ev));
        }

        // ================================================================ FREEZE
        Control BuildFreezePage()
        {
            var page = new Panel();
            var header = new Label { Dock = DockStyle.Top, Height = 46, ForeColor = Theme.Sub,
                Text = "After a freeze or blue screen, G14 Guardian replays what the laptop was doing in its last 10 minutes.\nEvery report is also saved in the logs folder." };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(0, 8, 0, 0) };
            bar.Controls.Add(Theme.Btn("Ask the assistant about this freeze", (s, e) => AskPreset("Read my latest freeze report. What most likely caused it, and what should I do, in order?")));
            bar.Controls.Add(Theme.Btn("Open logs folder", (s, e) => System.Diagnostics.Process.Start("explorer.exe", "\"" + Settings.LogDir + "\"")));
            freezeBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Theme.Panel, ForeColor = Theme.Text, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 10f) };
            page.Controls.Add(freezeBox);
            page.Controls.Add(bar);
            page.Controls.Add(header);
            return page;
        }

        void LoadFreeze()
        {
            string r = app.Box.LatestCrashReport;
            if (string.IsNullOrEmpty(r)) r = BlackBox.LoadNewestFreezeReport();
            if (string.IsNullOrEmpty(r))
                r = "No freezes or blue screens recorded since G14 Guardian started watching.\r\n\r\n" +
                    "Keep it running (tray menu > Start with Windows). If the laptop freezes, the next startup will show exactly what led up to it.";
            freezeBox.Text = r.Replace("\r\n", "\n").Replace("\n", "\r\n");
            freezeBox.SelectionStart = 0;
        }

        // ================================================================ FIX LIST
        FlowLayoutPanel fixFlow;
        Label fixHeader;

        Control BuildFixPage()
        {
            var page = new Panel();
            fixHeader = new Label { Dock = DockStyle.Top, Height = 52, ForeColor = Theme.Sub };
            fixFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Theme.Bg };
            fixFlow.Resize += (s, e) => SizeCards();
            page.Controls.Add(fixFlow);
            page.Controls.Add(fixHeader);
            return page;
        }

        void LoadFixList()
        {
            var open = app.Issues.Open();
            fixHeader.Text = open.Count == 0
                ? "Nothing needs your attention right now."
                : open.Count + " thing" + (open.Count == 1 ? "" : "s") + " to look at, most important first. Each card says what happened and what to do.\n" +
                  "Nothing here is changed automatically: the buttons only open the right place for you.";
            fixFlow.SuspendLayout();
            foreach (Control c in fixFlow.Controls.Cast<Control>().ToList()) c.Dispose();
            fixFlow.Controls.Clear();
            foreach (var i in open) fixFlow.Controls.Add(IssueCard(i));
            fixFlow.ResumeLayout();
            SizeCards();
            UpdateNavCount();
        }

        void UpdateNavCount()
        {
            Button b;
            if (navButtons.TryGetValue("fix", out b))
            {
                int n = app.Issues.Open().Count;
                b.Text = n > 0 ? "Fix list  (" + n + ")" : "Fix list";
            }
        }

        void SizeCards()
        {
            int w = fixFlow.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 6;
            if (w < 200) return;
            foreach (Control card in fixFlow.Controls)
            {
                card.MinimumSize = new Size(w, 0);
                card.MaximumSize = new Size(w, 0);
                foreach (Control c in card.Controls)
                    if (c is Label || c is FlowLayoutPanel) c.MaximumSize = new Size(w - card.Padding.Horizontal - 4, 0);
            }
        }

        Control IssueCard(Issue i)
        {
            var pb = Playbooks.For(i.Kind);
            Color stripe = i.Severity >= 2 ? Theme.Hot : i.Severity == 1 ? Theme.Warm : Theme.Good;
            var card = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Theme.Panel, Padding = new Padding(16, 12, 12, 10), Margin = new Padding(0, 0, 0, 10) };
            card.Paint += (s, e) => { using (var b = new SolidBrush(stripe)) e.Graphics.FillRectangle(b, 0, 0, 5 * e.Graphics.DpiX / 96f, card.Height); };

            card.Controls.Add(new Label { Text = i.Title, AutoSize = true, Font = new Font("Segoe UI Semibold", 12f), ForeColor = Color.White, Margin = new Padding(0, 0, 0, 2) });
            string when = i.Count > 1 ? "Seen " + i.Count + " times, last " + Friendly(i.LastSeenTime) : "Seen " + Friendly(i.LastSeenTime);
            card.Controls.Add(new Label { Text = when, AutoSize = true, ForeColor = Theme.Sub, Margin = new Padding(0, 0, 0, 6) });
            if (!string.IsNullOrEmpty(i.Detail))
                card.Controls.Add(new Label { Text = i.Detail, AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 0, 0, 6) });
            if (!string.IsNullOrEmpty(pb.Why))
                card.Controls.Add(new Label { Text = pb.Why, AutoSize = true, ForeColor = Theme.Sub, Font = new Font(Font, FontStyle.Italic), Margin = new Padding(0, 0, 0, 8) });

            var steps = new Label { AutoSize = true, ForeColor = Theme.Text, Visible = false, Margin = new Padding(0, 0, 0, 8),
                Text = string.Join("\n\n", pb.Steps.Select((st, n) => (n + 1) + ".  " + st).ToArray()) };
            card.Controls.Add(steps);

            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0) };
            Button show = null;
            if (pb.Steps.Length > 0)
            {
                show = Theme.Btn("Show me the fix", null);
                show.BackColor = Theme.Accent; show.FlatAppearance.BorderColor = Theme.Accent;
                show.Click += (s, e) => { steps.Visible = !steps.Visible; show.Text = steps.Visible ? "Hide steps" : "Show me the fix"; };
                buttons.Controls.Add(show);
            }
            foreach (var link in pb.Links)
            {
                var l = link;
                buttons.Controls.Add(Theme.Btn(l.Label, (s, e) => app.OpenTarget(l.Target, i)));
            }
            buttons.Controls.Add(Theme.Btn("Ask AI", (s, e) => AskPreset(pb.AskAi + "\n\nThe card says: " + i.Title + ". " + i.Detail)));
            buttons.Controls.Add(Theme.Btn("Fixed it", (s, e) => { app.Issues.SetStatus(i.Id, "done"); }));
            buttons.Controls.Add(Theme.Btn("Remind me in 10 h", (s, e) => { app.Issues.Snooze(i.Id, 10); LoadFixList(); }));
            buttons.Controls.Add(Theme.Btn("Not a problem", (s, e) => { app.Issues.SetStatus(i.Id, "ignored"); }));
            card.Controls.Add(buttons);
            return card;
        }

        static string Friendly(DateTime t)
        {
            if (t == DateTime.MinValue) return "recently";
            var d = DateTime.Now - t;
            if (d.TotalMinutes < 2) return "just now";
            if (d.TotalHours < 1) return (int)d.TotalMinutes + " min ago";
            if (d.TotalHours < 24) return (int)d.TotalHours + " h ago";
            return t.ToString("ddd d MMM, h:mm tt");
        }

        // ================================================================ SECURITY
        FlowLayoutPanel secFlow;
        Label defLabel, threatLabel, startupLabel, linkResult;
        TextBox linkBox;

        Control BuildSecurityPage()
        {
            var page = new Panel();
            secFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
            secFlow.Resize += (s, e) => SizeSections();

            // 1. Check a link or message
            var check = Section("Check a link or message before you click or log in");
            check.Controls.Add(Note("Paste a link, or a whole suspicious message/email. It's checked on this laptop for fake look-alike sites. " +
                                    "Links you copy anywhere are checked automatically, and you only get a pop-up if one looks fake."));
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 4) };
            linkBox = new TextBox { Width = 500, BackColor = Theme.Panel2, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 10.5f), Margin = new Padding(0, 2, 8, 0) };
            linkBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; CheckLinks(); } };
            row.Controls.Add(linkBox);
            var go = Theme.Btn("Check", (s, e) => CheckLinks()); go.BackColor = Theme.Accent; go.FlatAppearance.BorderColor = Theme.Accent;
            row.Controls.Add(go);
            check.Controls.Add(row);
            linkResult = new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 4, 0, 6) };
            check.Controls.Add(linkResult);
            var lrow = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
            lrow.Controls.Add(Theme.Btn("Ask AI: is this phishing?", (s, e) =>
            {
                if (linkBox.Text.Trim() == "") return;
                AskPreset("Is this a phishing link or scam message? Explain the signs and tell me the real website to use instead.\n\n" + linkBox.Text.Trim());
            }));
            lrow.Controls.Add(Theme.Btn("Look up on VirusTotal", (s, e) =>
            {
                var urls = LinkChecker.FindUrls(linkBox.Text);
                if (urls.Count > 0) app.OpenTarget("https://www.virustotal.com/gui/search/" + Uri.EscapeDataString(Uri.EscapeDataString(urls[0])), null);
            }));
            check.Controls.Add(lrow);
            secFlow.Controls.Add(check);

            // 2. Antivirus
            var av = Section("Antivirus (Microsoft Defender)");
            defLabel = new Label { AutoSize = true, ForeColor = Theme.Text };
            av.Controls.Add(defLabel);
            threatLabel = new Label { AutoSize = true, ForeColor = Theme.Text, Margin = new Padding(0, 8, 0, 4) };
            av.Controls.Add(threatLabel);
            var avb = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
            avb.Controls.Add(Theme.Btn("Windows Security", (s, e) => app.OpenTarget("windowsdefender://threat", null)));
            avb.Controls.Add(Theme.Btn("Protection settings", (s, e) => app.OpenTarget("windowsdefender://threatsettings", null)));
            avb.Controls.Add(Theme.Btn("See threat history (needs admin)", (s, e) => RestartAsAdmin()));
            avb.Controls.Add(Theme.Btn("Ask AI about my threats", (s, e) => AskPreset("Look at the Defender threats and auto-start programs on my laptop. Is my PC compromised, and what should I do, in order?")));
            av.Controls.Add(avb);
            secFlow.Controls.Add(av);

            // 3. Startup programs
            var st = Section("Programs that start with Windows");
            startupLabel = new Label { AutoSize = true, ForeColor = Theme.Text, Font = new Font("Consolas", 9f) };
            st.Controls.Add(startupLabel);
            var stb = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 6, 0, 0) };
            stb.Controls.Add(Theme.Btn("Startup apps", (s, e) => app.OpenTarget("ms-settings:startupapps", null)));
            stb.Controls.Add(Theme.Btn("Task Scheduler", (s, e) => app.OpenTarget("taskschd.msc", null)));
            stb.Controls.Add(Theme.Btn("Ask AI to review this list", (s, e) => AskPreset("Review the programs that start with Windows on my laptop. Which ones look unnecessary or suspicious, and why?")));
            st.Controls.Add(stb);
            secFlow.Controls.Add(st);

            // 4. Account was hacked
            var acc = Section("If an account was hacked (like your Instagram)");
            acc.Controls.Add(Note(
                "1.  Do these from your PHONE, not this laptop, until the laptop is clean. Malware on the laptop can copy new passwords as you type them.\n" +
                "2.  Email first (it resets everything else): change the Google password, run the Security Checkup, and sign out of all other devices.\n" +
                "3.  Instagram: use instagram.com/hacked if you're locked out. Then change the password, turn on 2FA with an authenticator app (not SMS), and remove unknown logins.\n" +
                "4.  Why it happened without a fake login page: password-stealing malware (common in cracked game files) copies saved browser passwords and logged-in sessions. " +
                "It doesn't need kernel access or a hypervisor, and a stolen session skips the password and 2FA entirely.\n" +
                "5.  You allowed antivirus-flagged files before, so the only reliable cleanup is a fresh Windows install (Settings > Recovery > Reset this PC > Remove everything > Cloud download). " +
                "Back up only your own files (projects, FL Studio and Premiere projects, photos), never .exe files or game folders.\n" +
                "6.  After that, use a password manager (e.g. Bitwarden). It only fills passwords on the real site, so a fake page gets nothing."));
            var accb = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 6, 0, 0) };
            accb.Controls.Add(Theme.Btn("instagram.com/hacked", (s, e) => app.OpenTarget("https://www.instagram.com/hacked/", null)));
            accb.Controls.Add(Theme.Btn("Google Security Checkup", (s, e) => app.OpenTarget("https://myaccount.google.com/security-checkup", null)));
            accb.Controls.Add(Theme.Btn("Bitwarden", (s, e) => app.OpenTarget("https://bitwarden.com", null)));
            accb.Controls.Add(Theme.Btn("Reset this PC", (s, e) => app.OpenTarget("ms-settings:recovery", null)));
            acc.Controls.Add(accb);
            secFlow.Controls.Add(acc);

            page.Controls.Add(secFlow);
            return page;
        }

        void SizeSections()
        {
            int w = secFlow.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 6;
            if (w < 200) return;
            foreach (Control sec in secFlow.Controls)
            {
                sec.MinimumSize = new Size(w, 0);
                sec.MaximumSize = new Size(w, 0);
                foreach (Control c in sec.Controls) if (c is Label || c is FlowLayoutPanel) c.MaximumSize = new Size(w - 34, 0);
            }
            if (linkBox != null) linkBox.Width = Math.Max(200, w - 160);
        }

        FlowLayoutPanel Section(string title)
        {
            var p = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Theme.Panel, Padding = new Padding(16, 12, 12, 12), Margin = new Padding(0, 0, 0, 10), Width = 700 };
            p.Controls.Add(new Label { Text = title, AutoSize = true, Font = new Font("Segoe UI Semibold", 12f), ForeColor = Color.White, Margin = new Padding(0, 0, 0, 6) });
            return p;
        }

        Label Note(string text) { return new Label { Text = text, AutoSize = true, ForeColor = Theme.Sub, Margin = new Padding(0, 0, 0, 4) }; }

        void LoadSecurity()
        {
            var d = app.Security.Defender;
            if (!d.Known) { defLabel.Text = "Checking Defender..."; defLabel.ForeColor = Theme.Sub; }
            else
            {
                bool other = d.Mode != "" && !d.Mode.StartsWith("Normal");
                defLabel.Text = (other ? "Another antivirus is in charge (Defender is in " + d.Mode + " mode).\n" : "") +
                    "Real-time protection: " + (d.RealTime ? "ON" : "OFF - turn it back on") + "\n" +
                    "Tamper protection: " + (d.Tamper ? "ON" : "OFF") + "\n" +
                    "Virus definitions: " + (d.SignatureAgeDays < 0 ? "?" : d.SignatureAgeDays == 0 ? "up to date" : d.SignatureAgeDays + " day(s) old") + "\n" +
                    "Last quick scan: " + (d.QuickScanAgeDays < 0 ? "never" : d.QuickScanAgeDays == 0 ? "today" : d.QuickScanAgeDays + " day(s) ago");
                defLabel.ForeColor = d.RealTime || other ? Theme.Text : Theme.Hot;
            }
            var t = app.Security.Threats;
            if (app.Security.ThreatsNeedAdmin) { threatLabel.Text = "Threat history: Windows only shows this to an administrator. Click \"See threat history\"."; threatLabel.ForeColor = Theme.Sub; }
            else if (t.Count == 0) { threatLabel.Text = "Threat history: nothing recorded."; threatLabel.ForeColor = Theme.Good; }
            else
            {
                threatLabel.Text = "Threat history (" + t.Count + "):\n" + string.Join("\n", t.Take(12).Select(x =>
                    "  " + (x.When == DateTime.MinValue ? "" : x.When.ToString("d MMM") + "  ") + x.Name + "\n     " + x.Kind + "  [" + x.Status + "]").ToArray());
                threatLabel.ForeColor = t.Any(x => x.StillThere) ? Theme.Hot : Theme.Text;
            }
            var su = app.Security.Startup;
            startupLabel.Text = su.Count == 0 ? "Reading..." : string.Join("\n", su.OrderByDescending(x => x.Suspicion != "").Select(x =>
                (x.Suspicion != "" ? "!! " : "   ") + x.Name + "   (" + x.Where + ")" + (x.Suspicion != "" ? "\n      " + x.Suspicion : "")).ToArray());
            if (!string.IsNullOrEmpty(app.LastCopiedLink) && linkBox.Text == "") { linkBox.Text = app.LastCopiedLink; CheckLinks(); }
            SizeSections();
        }

        void CheckLinks()
        {
            var urls = LinkChecker.FindUrls(linkBox.Text);
            if (urls.Count == 0) { linkResult.Text = "No link found in that text. Paste a web address, or ask the AI about the message."; linkResult.ForeColor = Theme.Sub; return; }
            var verdicts = urls.Take(5).Select(LinkChecker.Check).ToList();
            int worst = verdicts.Max(v => v.Level);
            linkResult.ForeColor = worst >= 2 ? Theme.Hot : worst == 1 ? Theme.Warm : Theme.Good;
            linkResult.Text = string.Join("\n\n", verdicts.Select(v => v.Headline.ToUpperInvariant() + ":  " + v.Host + "\n" +
                string.Join("\n", v.Reasons.Select(r => "  - " + r).ToArray())).ToArray());
        }

        void RestartAsAdmin()
        {
            if (MessageBox.Show(this, "Windows only shows Defender's threat history to an administrator. Restart G14 Guardian as administrator now?\n\n(It goes back to normal at your next sign-in.)",
                "G14 Guardian", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath, "--elevated") { UseShellExecute = true, Verb = "runas" };
                app.ExitForRestart();
                System.Diagnostics.Process.Start(psi);
            }
            catch { /* user said no to the Windows prompt */ }
        }

        // ================================================================ ASSISTANT
        Button stopButton;

        Control BuildAiPage()
        {
            var page = new Panel();
            var header = new Label { Dock = DockStyle.Top, Height = 46, ForeColor = Theme.Sub,
                Text = "Answers about this laptop's health and security, using its live sensors, error log, Fix list and security checks.\nNothing else on your PC is sent." };

            var presets = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, WrapContents = false };
            presets.Controls.Add(Theme.Btn("Why does it freeze?", (s, e) => AskPreset("Why does my laptop keep freezing? Use everything you can see.")));
            presets.Controls.Add(Theme.Btn("Is my PC infected?", (s, e) => AskPreset("Based on the security data, is my laptop likely infected? What should I do first?")));
            presets.Controls.Add(Theme.Btn("Best G-Helper setup?", (s, e) => AskPreset("Based on how I'm using it right now, what G-Helper mode, GPU mode and fan settings should I use?")));
            presets.Controls.Add(Theme.Btn("What should I fix first?", (s, e) => AskPreset("Look at my Fix list. What should I fix first, and how, step by step?")));

            chatBox = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BackColor = Theme.Panel, ForeColor = Theme.Text, BorderStyle = BorderStyle.None, Font = new Font("Segoe UI", 10.5f), DetectUrls = true };
            chatBox.Text = "Ask anything about your laptop's health or security, or click one of the buttons above.\n";

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = 92, Padding = new Padding(0, 10, 0, 0) };
            var row = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(0, 6, 0, 0) };
            row.Controls.Add(Theme.Btn("Set API key", (s, e) => SetApiKey()));
            row.Controls.Add(Theme.Btn("Copy report to paste into a chat", (s, e) => CopyReport()));
            row.Controls.Add(Theme.Btn("New conversation", (s, e) => { app.Assistant.Conversation.Clear(); chatBox.Clear(); }));
            aiStatus = new Label { AutoSize = true, ForeColor = Theme.Sub, Margin = new Padding(6, 7, 0, 0) };
            row.Controls.Add(aiStatus);

            var inputRow = new Panel { Dock = DockStyle.Top, Height = 34 };
            questionBox = new TextBox { Dock = DockStyle.Fill, BackColor = Theme.Panel2, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 11f) };
            questionBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Send(questionBox.Text); } };
            sendButton = Theme.Btn("Ask", (s, e) => Send(questionBox.Text));
            sendButton.Dock = DockStyle.Right;
            sendButton.BackColor = Theme.Accent;
            sendButton.FlatAppearance.BorderColor = Theme.Accent;
            stopButton = Theme.Btn("Stop", (s, e) => app.Assistant.Stop());
            stopButton.Dock = DockStyle.Right;
            stopButton.Visible = false;
            inputRow.Controls.Add(questionBox);
            inputRow.Controls.Add(sendButton);
            inputRow.Controls.Add(stopButton);

            bottom.Controls.Add(row);
            bottom.Controls.Add(inputRow);

            page.Controls.Add(chatBox);
            page.Controls.Add(bottom);
            page.Controls.Add(presets);
            page.Controls.Add(header);
            UpdateAiStatus();
            return page;
        }

        void UpdateAiStatus()
        {
            string p = app.Settings.ActiveProvider();
            aiStatus.Text = p == ""
                ? "No API key yet. A free Gemini key works, or copy the report into any chat."
                : "Using " + Settings.ProviderName(p) + " (" + app.Settings.ActiveModel() + ")";
        }

        void AskPreset(string q)
        {
            ShowPage("ai");
            Send(q);
        }

        void Send(string question)
        {
            question = (question ?? "").Trim();
            if (question.Length == 0 || asking) return;

            if (string.IsNullOrEmpty(app.Settings.GetApiKey()))
            {
                var choice = MessageBox.Show(this,
                    "The built-in assistant needs an API key. A free Gemini key from aistudio.google.com works (OpenAI and Claude keys work too).\n\n" +
                    "Yes = enter a key now\nNo = copy a full laptop report to paste into Gemini, ChatGPT or Claude instead",
                    "G14 Guardian", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (choice == DialogResult.Yes) { SetApiKey(); if (string.IsNullOrEmpty(app.Settings.GetApiKey())) return; }
                else { if (choice == DialogResult.No) CopyReport(question); return; }
            }

            asking = true;
            sendButton.Visible = false;
            stopButton.Visible = true;
            questionBox.Clear();
            Append("\nYou: ", Theme.Accent, true);
            Append(question + "\n", Theme.Text, false);
            Append("\nAssistant: ", Theme.Good, true);
            int answerStart = chatBox.TextLength;
            aiStatus.Text = "Reading your laptop's data...";
            var settings = app.Settings;
            bool gotAny = false;

            var t = new Thread(() =>
            {
                string answer = ""; bool failed = false;
                try
                {
                    string context = Assistant.BuildContext(app);
                    SafeInvoke(() => aiStatus.Text = "Thinking...");
                    answer = app.Assistant.Ask(settings, question, context, piece =>
                    {
                        gotAny = true;
                        SafeInvoke(() => { aiStatus.Text = "Answering..."; Append(piece.Replace("**", ""), Theme.Text, false); });
                    });
                }
                catch (Exception ex) { answer = ex.Message; failed = true; }
                SafeInvoke(() =>
                {
                    // Replace the streamed text with a tidied version of the full answer
                    chatBox.SelectionStart = answerStart;
                    chatBox.SelectionLength = chatBox.TextLength - answerStart;
                    chatBox.SelectionColor = failed ? Theme.Hot : Theme.Text;
                    chatBox.SelectionFont = new Font(chatBox.Font, FontStyle.Regular);
                    chatBox.SelectedText = (failed && gotAny ? "\n" : "") + CleanMarkdown(answer) + "\n";
                    chatBox.SelectionStart = chatBox.TextLength;
                    chatBox.ScrollToCaret();
                    asking = false;
                    sendButton.Visible = true;
                    stopButton.Visible = false;
                    UpdateAiStatus();
                    questionBox.Focus();
                });
            });
            t.IsBackground = true;
            t.Start();
        }

        void SafeInvoke(Action a)
        {
            if (IsDisposed) return;
            try { BeginInvoke(a); } catch (InvalidOperationException) { }
        }

        void Append(string text, Color color, bool bold)
        {
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.SelectionLength = 0;
            chatBox.SelectionColor = color;
            chatBox.SelectionFont = new Font(chatBox.Font, bold ? FontStyle.Bold : FontStyle.Regular);
            chatBox.AppendText(text);
            chatBox.SelectionStart = chatBox.TextLength;
            chatBox.ScrollToCaret();
        }

        static string CleanMarkdown(string s)
        {
            s = s.Replace("**", "");
            s = Regex.Replace(s, @"(?m)^#{1,6}\s*", "");
            s = Regex.Replace(s, @"(?m)^\s*\*\s", "- ");
            return s;
        }

        void SetApiKey()
        {
            using (var f = new Form())
            {
                f.Text = "Assistant API key";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.MinimizeBox = f.MaximizeBox = false;
                f.AutoScaleDimensions = new SizeF(96F, 96F);
                f.AutoScaleMode = AutoScaleMode.Dpi;
                f.ClientSize = new Size(500, 190);
                f.BackColor = Theme.Bg; f.ForeColor = Theme.Text; f.Font = Font;
                var lbl = new Label { Location = new Point(14, 12), Size = new Size(472, 76), ForeColor = Theme.Sub, Text =
                    "Paste a Gemini key (starts with AIza, free at aistudio.google.com), an OpenAI key (sk-...) or a Claude key (sk-ant-...). " +
                    "The app works out which one it is.\n\nStored encrypted; only your Windows account can read it. Leave empty and Save to remove it." };
                var box = new TextBox { Location = new Point(14, 96), Size = new Size(472, 26), UseSystemPasswordChar = true, BackColor = Theme.Panel2, ForeColor = Theme.Text };
                var ok = Theme.Btn("Save", null); ok.Location = new Point(14, 140); ok.DialogResult = DialogResult.OK;
                var cancel = Theme.Btn("Cancel", null); cancel.Location = new Point(100, 140); cancel.DialogResult = DialogResult.Cancel;
                f.Controls.AddRange(new Control[] { lbl, box, ok, cancel });
                f.AcceptButton = ok; f.CancelButton = cancel;
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    string key = box.Text.Trim();
                    app.Settings.SetApiKey(key);
                    app.Settings.Provider = "auto";
                    app.Settings.Save();
                    app.Assistant.Conversation.Clear();
                    UpdateAiStatus();
                }
            }
        }

        void CopyReport() { CopyReport(questionBox.Text.Trim()); }

        void CopyReport(string question)
        {
            aiStatus.Text = "Building report...";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string text = Assistant.BuildPasteableReport(app, question);
                SafeInvoke(() =>
                {
                    try { Clipboard.SetText(text); aiStatus.Text = "Copied. Paste it into Gemini, ChatGPT or Claude."; }
                    catch { aiStatus.Text = "Couldn't reach the clipboard, try again."; }
                });
            });
        }
    }
}
