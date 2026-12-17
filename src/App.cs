using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace G14Guardian
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            using (var mutex = new Mutex(false, "Local\\G14Guardian"))
            {
                bool got;
                // When restarting as administrator, wait for the old copy to finish closing
                try { got = mutex.WaitOne(args.Any(a => a == "--elevated") ? 10000 : 0); }
                catch (AbandonedMutexException) { got = true; }
                if (!got)
                {
                    MessageBox.Show("G14 Guardian is already running. Look for its temperature icon near the clock (you may need to click the ^ arrow).",
                        "G14 Guardian", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => App.LogError("UI error", e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (s, e) => App.LogError("Fatal error", e.ExceptionObject as Exception);
                bool fromStartup = args.Any(a => a == "--startup");
                Application.Run(new App(fromStartup));
            }
        }
    }

    public class App : ApplicationContext
    {
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public Settings Settings;
        public readonly Sensors Sensors = new Sensors();
        public readonly BlackBox Box = new BlackBox();
        public Rules Rules;
        public readonly Assistant Assistant = new Assistant();
        public readonly IssueStore Issues = new IssueStore();
        public readonly SecurityWatch Security = new SecurityWatch();
        readonly EventWatch events = new EventWatch();
        ClipboardWatcher clip;

        public Reading Latest;
        public int BatteryHealth = -1;
        public string DriverSnapshot = "";
        public string LastCopiedLink = "";
        public event Action<Reading> NewReading;
        public event Action<SysEvent> NewEvent;

        readonly NotifyIcon tray = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly Control invoker = new Control();
        Dashboard dashboard;
        ToolStripMenuItem startupItem, pauseItem;
        DateTime popupsPausedUntil = DateTime.MinValue;

        DateTime lastTick = DateTime.Now, lastSlowCheck = DateTime.Now, lastMinute = DateTime.MinValue, settingsStamp;
        DateTime lastDefender = DateTime.Now, lastStartupScan = DateTime.Now;
        int securityBusy;
        string iconKey = "";
        IntPtr iconHandle = IntPtr.Zero;
        readonly System.Collections.Generic.Dictionary<string, DateTime> heatPopups = new System.Collections.Generic.Dictionary<string, DateTime>();

        public App(bool fromStartup)
        {
            invoker.CreateControl();
            Settings = Settings.Load();
            settingsStamp = File.GetLastWriteTimeUtc(Settings.FilePath);
            Rules = new Rules(Settings);
            BlackBox.CleanOldLogs(Settings.LogDays);
            Issues.AutoResolve();
            Issues.Changed += () => invoker.BeginInvoke(new Action(UpdateTooltip));

            BuildTray();
            SetIcon(-1, 0);
            tray.Visible = true;

            events.EventArrived += ev => invoker.BeginInvoke(new Action(() => OnSystemEvent(ev)));
            events.Start();
            Security.Found += f => invoker.BeginInvoke(new Action(() => OnSecurity(f)));

            if (Settings.WatchCopiedLinks)
            {
                try { clip = new ClipboardWatcher(); clip.TextCopied += OnCopied; }
                catch (Exception ex) { App.LogError("Clipboard watch unavailable", ex); }
            }

            timer.Interval = Settings.PollSeconds * 1000;
            timer.Tick += (s, e) => Tick();
            timer.Start();
            Tick();

            if (!Sensors.AsusAvailable)
                Issues.Raise("no-asus", "no-asus", "Can't read temperatures and fans",
                    "The ASUS System Control Interface driver isn't answering, so heat warnings are off. Everything else works.", 1, -1, DateTime.Now, "");

            // Heavier first checks once Windows has settled
            var once = new System.Windows.Forms.Timer();
            once.Interval = fromStartup ? 25000 : 2000;
            once.Tick += (s, e) =>
            {
                once.Stop(); once.Dispose();
                CheckForPreviousCrash();
                ScanHistory();
                SlowChecks();
                RunSecurity(true, true);
                Security.StartDefenderWatch();
            };
            once.Start();
        }

        void BuildTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Fix list", null, (s, e) => ShowDashboard("fix"));
            menu.Items.Add("Live temperatures", null, (s, e) => ShowDashboard("live"));
            menu.Items.Add("Security and link check", null, (s, e) => ShowDashboard("security"));
            menu.Items.Add("Ask the assistant", null, (s, e) => ShowDashboard("ai"));
            menu.Items.Add(new ToolStripSeparator());
            pauseItem = new ToolStripMenuItem("Pause pop-ups for 2 hours", null, (s, e) =>
            {
                popupsPausedUntil = popupsPausedUntil > DateTime.Now ? DateTime.MinValue : DateTime.Now.AddHours(2);
                pauseItem.Checked = popupsPausedUntil > DateTime.Now;
            });
            menu.Items.Add(pauseItem);
            startupItem = new ToolStripMenuItem("Start with Windows", null, (s, e) =>
            {
                Settings.SetStartWithWindows(!Settings.StartsWithWindows());
                startupItem.Checked = Settings.StartsWithWindows();
            });
            startupItem.Checked = Settings.StartsWithWindows();
            menu.Items.Add(startupItem);
            menu.Items.Add("Edit settings", null, (s, e) => Process.Start("notepad.exe", "\"" + Settings.FilePath + "\""));
            menu.Items.Add("Open logs folder", null, (s, e) => Process.Start("explorer.exe", "\"" + Settings.LogDir + "\""));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitThread());

            tray.ContextMenuStrip = menu;
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowDashboard(Issues.Open().Count > 0 ? "fix" : "live"); };
        }

        void Tick()
        {
            DateTime now = DateTime.Now;
            double dt = Math.Min(30, (now - lastTick).TotalSeconds);
            lastTick = now;

            Reading r;
            try { r = Sensors.Read(); }
            catch (Exception ex) { App.LogError("Sensor read failed", ex); return; }
            Latest = r;
            Box.Record(r);

            foreach (var a in Rules.Evaluate(r, dt)) HandleAlert(a);

            SetIcon(Math.Max(r.CpuTemp, r.GpuTemp), Rules.StatusLevel);
            UpdateTooltip();
            Toast.ReleaseHeld();

            var h = NewReading;
            if (h != null) h(r);

            if ((now - lastMinute).TotalSeconds >= 60) { lastMinute = now; MinuteChecks(); }
            if ((now - lastDefender).TotalMinutes >= 2) { lastDefender = now; RunSecurity(false, false); }
            if ((now - lastStartupScan).TotalMinutes >= 5) { lastStartupScan = now; RunSecurity(false, true); }
            if ((now - lastSlowCheck).TotalMinutes >= 30) { SlowChecks(); RunSecurity(true, true); }

            // Pick up edits to settings.json
            try
            {
                var stamp = File.GetLastWriteTimeUtc(Settings.FilePath);
                if (stamp != settingsStamp)
                {
                    settingsStamp = stamp;
                    Settings = Settings.Load();
                    Rules.Update(Settings);
                    timer.Interval = Settings.PollSeconds * 1000;
                }
            }
            catch { }
        }

        void UpdateTooltip()
        {
            var r = Latest;
            int open = Issues.Open().Count;
            string tip = "G14 Guardian - " + Rules.Status + (open > 0 ? " - " + open + " to fix" : "") +
                         (r == null ? "" : "\nCPU " + Reading.T(r.CpuTemp) + "  GPU " + (r.GpuTemp > 0 ? Reading.T(r.GpuTemp) : "off") + "  RAM " + r.RamPercent + "%");
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        // ------------------------------------------------------------------ alerts -> Fix list (+ pop-up only for heat)
        void HandleAlert(Alert a)
        {
            Box.LogEvent("[alert] " + a.Title + " - " + a.Text);
            DateTime now = DateTime.Now;
            switch (a.Key)
            {
                case "cpu-hot":
                case "gpu-hot":
                    Issues.Raise("hot", "hot", "Ran at the temperature limit", a.Title + ". " + a.Text, 1, 1, now, "");
                    HeatPopup(a);
                    break;
                case "fan-stopped":
                    Issues.Raise("fan-stopped", "fan-stopped", a.Title, a.Text, 2, 1, now, "");
                    HeatPopup(a);
                    break;
                case "break":
                    HeatPopup(a);
                    break;
                case "ram":
                    Issues.Raise("ram", "ram", "RAM keeps filling up", a.Text, 1, 1, now, "");
                    break;
                case "ultimate-batt":
                    Issues.Raise("ultimate-battery", "ultimate-battery", a.Title, a.Text, 0, 1, now, "");
                    break;
                case "idle-busy":
                    if (Issues.Raise("idle-busy", "idle-busy", a.Title, a.Text, 1, 1, now, ""))
                        Popup("security", a.Title, a.Text, 1, "fix");
                    break;
            }
        }

        void HeatPopup(Alert a)
        {
            if (!Settings.HeatPopups) return;
            DateTime last;
            if (heatPopups.TryGetValue(a.Key, out last) && (DateTime.Now - last).TotalMinutes < Settings.HeatPopupCooldownMinutes) return;
            heatPopups[a.Key] = DateTime.Now;
            Popup("heat", a.Title, a.Text, a.Severity, "live");
        }

        void Popup(string kind, string title, string text, int severity, string page)
        {
            if (DateTime.Now < popupsPausedUntil) return;
            if (kind == "security" && !Settings.SecurityPopups) return;
            Toast.Pop(kind, title, text.Length > 160 ? text.Substring(0, 157) + "..." : text, severity,
                       Settings.ToastSeconds, Settings.QuietWhileGaming, () => ShowDashboard(page));
        }

        void OnSystemEvent(SysEvent ev)
        {
            Box.LogEvent("[windows] " + ev.Category + " - " + ev.Meaning);
            if (ev.Category == "GPU driver reset" || ev.Category == "NVIDIA driver error" || ev.Category == "AMD driver error")
                Issues.Raise("gpu-resets", "gpu-resets", "Graphics driver keeps resetting", "Latest: " + ev.Meaning, 1, 1, ev.Time, "");
            else if (ev.Category == "Hardware error")
                Issues.Raise("whea", "whea", "Hardware errors reported", "Latest: " + ev.Meaning, ev.Severity, 1, ev.Time, "");
            else if (ev.Category == "Out of memory")
                Issues.Raise("ram", "ram", "RAM keeps filling up", ev.Meaning, 1, 1, ev.Time, "");
            var h = NewEvent;
            if (h != null) h(ev);
        }

        void OnSecurity(SecurityFinding f)
        {
            Box.LogEvent("[security] " + f.Title + " - " + f.Detail.Replace("\n", " | "));
            bool isNew = Issues.Raise(f.Id, f.Kind, f.Title, f.Detail, f.Severity, f.Kind == "threat" ? -1 : 1, DateTime.Now, f.Extra);
            if ((isNew || f.Popup) && f.Severity >= 1) Popup("security", f.Title, f.Detail, f.Severity, "fix");
        }

        void OnCopied(string text)
        {
            var urls = LinkChecker.FindUrls(text);
            if (urls.Count == 0) return;
            foreach (var u in urls.Take(5))
            {
                var v = LinkChecker.Check(u);
                if (v.Level >= 2)
                {
                    LastCopiedLink = u;
                    Box.LogEvent("[link] fake-looking link copied: " + u);
                    Popup("security", "That link looks fake: " + v.Host, v.Reasons[0], 2, "security");
                    return;
                }
            }
        }

        // ------------------------------------------------------------------ periodic work
        void MinuteChecks()
        {
            // Freeze reminder: one small pop-up every N hours while the freeze card is open
            var fr = Issues.Get("freeze");
            if (fr != null && fr.Status == "open" && !fr.Snoozed && Settings.FreezeReminderHours > 0 &&
                (DateTime.Now - Issue.Parse(fr.LastReminded)).TotalHours >= Settings.FreezeReminderHours)
            {
                Issues.MarkReminded("freeze");
                Popup("reminder", "Freezes still not fixed (" + fr.Count + " this week)", "Tap to see the next step to try. It takes 2 minutes.", 1, "fix");
            }
            if (DateTime.Now.Minute == 0) Issues.AutoResolve();
        }

        void RunSecurity(bool threats, bool startup)
        {
            if (Interlocked.Exchange(ref securityBusy, 1) == 1) return;
            bool tasks = threats;   // scheduled tasks are checked with the slow, half-hourly pass
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Security.RefreshDefender();
                    if (startup) Security.RefreshStartup(tasks);
                    if (threats) Security.RefreshThreats();
                }
                catch (Exception ex) { App.LogError("Security check failed", ex); }
                finally { Interlocked.Exchange(ref securityBusy, 0); }
            });
        }

        // Look back over the last 7 days of Windows' log and put recurring problems on the Fix list.
        void ScanHistory()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var ev = EventWatch.Recent(7, 400);
                invoker.BeginInvoke(new Action(() =>
                {
                    var freezes = ev.Where(e => e.Category == "Hard freeze / forced off" || e.Category == "Blue screen").ToList();
                    if (freezes.Count > 0)
                    {
                        int hard = freezes.Count(e => e.Category != "Blue screen"), bsod = freezes.Count - hard;
                        var codes = freezes.Where(e => e.Category == "Blue screen").Select(e => EventWatch.BugCheckCode(e.Raw)).Where(c => c != null).Distinct().ToArray();
                        string title = hard + " hard freeze" + (hard == 1 ? "" : "s") + (bsod > 0 ? " + " + bsod + " blue screen" + (bsod == 1 ? "" : "s") : "") + " in the last 7 days";
                        string detail = string.Join("\n", freezes.Take(4).Select(e => e.Time.ToString("ddd d MMM, h:mm tt") + ": " + e.Meaning).ToArray());
                        if (codes.Length > 0) detail = "Blue screen code " + string.Join(", ", codes) + ": " + EventWatch.BugCheckMeaning(codes[0]) + "\n\n" + detail;
                        bool isNew = Issues.Raise("freeze", "freeze", title, detail, 2, -freezes.Count, freezes.Max(e => e.Time), "");
                        if (isNew)
                        {
                            Issues.MarkReminded("freeze");
                            Popup("reminder", title, "Tap to see what's causing them and what to try first.", 2, "fix");
                        }
                    }
                    var resets = ev.Where(e => e.Category == "GPU driver reset" || e.Category.EndsWith("driver error")).ToList();
                    if (resets.Count >= 3)
                        Issues.Raise("gpu-resets", "gpu-resets", "Graphics driver reset " + resets.Count + " times this week", "Latest: " + resets[0].Meaning, 1, -resets.Count, resets[0].Time, "");
                    var whea = ev.Where(e => e.Category == "Hardware error").ToList();
                    if (whea.Count > 0)
                        Issues.Raise("whea", "whea", whea.Count + " hardware error(s) this week", "Latest: " + whea[0].Meaning, whea.Max(e => e.Severity), -whea.Count, whea[0].Time, "");
                }));
            });
        }

        // Every 30 minutes: did a graphics driver change behind your back? Battery health.
        void SlowChecks()
        {
            lastSlowCheck = DateTime.Now;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string drivers = Sensors.GraphicsDrivers();
                int health = Sensors.BatteryHealthPercent();
                invoker.BeginInvoke(new Action(() =>
                {
                    BatteryHealth = health;
                    if (health > 0 && health < 80)
                        Issues.Raise("battery-wear", "battery-wear", "Battery holds " + health + "% of its original charge",
                            "That's normal ageing for a laptop that's often hot and plugged in. A few habits slow it down.", health < 65 ? 1 : 0, -1, DateTime.Now, "");
                    if (drivers == "") return;
                    DriverSnapshot = drivers;
                    if (!string.IsNullOrEmpty(Settings.LastDriverSnapshot) && Settings.LastDriverSnapshot != drivers)
                    {
                        Box.LogEvent("[driver change] Before: " + Settings.LastDriverSnapshot + "  Now: " + drivers);
                        bool basic = drivers.Contains("Basic Display");
                        Issues.Raise("driver-change", "driver-change", basic ? "AMD graphics driver is missing" : "A graphics driver was changed",
                            "Before: " + Settings.LastDriverSnapshot.Replace(" | ", "\n        ") + "\nNow:    " + drivers.Replace(" | ", "\n        "),
                            basic ? 2 : 1, 1, DateTime.Now, "");
                    }
                    if (Settings.LastDriverSnapshot != drivers)
                    {
                        Settings.LastDriverSnapshot = drivers;
                        Settings.Save();
                        settingsStamp = File.GetLastWriteTimeUtc(Settings.FilePath);
                    }
                }));
            });
        }

        void CheckForPreviousCrash()
        {
            DateTime since;
            if (!DateTime.TryParse(Settings.LastCrashCheckUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out since))
                since = DateTime.UtcNow.AddDays(-3);
            Settings.LastCrashCheckUtc = DateTime.UtcNow.ToString("o");
            Settings.Save();
            settingsStamp = File.GetLastWriteTimeUtc(Settings.FilePath);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var crashes = EventWatch.CrashesSince(since.ToUniversalTime());
                if (crashes.Count == 0) return;
                DateTime newest = crashes.Max(c => c.Time);
                var group = crashes.Where(c => (newest - c.Time).TotalMinutes < 10).ToList();
                Box.BuildFreezeReport(group, Settings);
                invoker.BeginInvoke(new Action(() => Box.LogEvent("[freeze] previous session ended in a freeze/crash; report saved")));
            });
        }

        // ------------------------------------------------------------------ Fix-list buttons (they only OPEN things)
        public void OpenTarget(string target, Issue issue)
        {
            try
            {
                if (target == "app:ghelper")
                {
                    string path = null;
                    foreach (var p in Process.GetProcessesByName("GHelper"))
                    {
                        try { path = p.MainModule.FileName; } catch { }
                        p.Dispose();
                    }
                    if (path != null) Process.Start(path);
                    else MessageBox.Show("G-Helper isn't running. Open it from the folder you keep it in.", "G14 Guardian");
                }
                else if (target == "app:device-install-settings")
                {
                    Process.Start("SystemPropertiesHardware.exe");
                    MessageBox.Show("In the window that opened: click \"Device Installation Settings\", choose \"No\", then Save.\n\n" +
                                    "Windows Update will stop replacing your AMD/NVIDIA drivers with its own versions.", "G14 Guardian");
                }
                else if (target == "app:reliability") Process.Start("perfmon.exe", "/rel");
                else if (target.StartsWith("app:page:")) ShowDashboard(target.Substring(9));
                else if (target == "app:show-extra" || target == "app:virustotal-extra")
                {
                    string f = issue == null ? "" : issue.Extra;
                    if (string.IsNullOrEmpty(f) || !File.Exists(f)) { MessageBox.Show("The file isn't there any more (it may have been removed).", "G14 Guardian"); return; }
                    if (target == "app:show-extra") Process.Start("explorer.exe", "/select,\"" + f + "\"");
                    else Process.Start("https://www.virustotal.com/gui/file/" + Sha256(f));   // looks up the fingerprint only; the file isn't uploaded
                }
                else Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show("Couldn't open that: " + ex.Message, "G14 Guardian"); }
        }

        static string Sha256(string file)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(file))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        public void ExitForRestart() { ExitThread(); }

        public void ShowDashboard(string page)
        {
            if (dashboard == null || dashboard.IsDisposed)
            {
                dashboard = new Dashboard(this);
                dashboard.FormClosed += (s, e) =>
                {
                    dashboard = null;
                    GC.Collect();   // hand the dashboard's memory back so the tray app stays tiny
                };
            }
            dashboard.ShowPage(page);
            dashboard.Show();
            if (dashboard.WindowState == FormWindowState.Minimized) dashboard.WindowState = FormWindowState.Normal;
            dashboard.Activate();
        }

        // Tray icon: the hottest temperature as a number on a green / amber / red tile.
        void SetIcon(int temp, int level)
        {
            string key = temp + ":" + level;
            if (key == iconKey) return;
            iconKey = key;
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                Color bg = level >= 2 ? Color.FromArgb(220, 50, 47) : level == 1 ? Color.FromArgb(230, 150, 20) : Color.FromArgb(38, 160, 90);
                using (var b = new SolidBrush(bg))
                using (var path = RoundRect(new Rectangle(0, 0, 31, 31), 7))
                    g.FillPath(b, path);
                string txt = temp > 0 ? Math.Min(temp, 99).ToString() : "--";
                using (var font = new Font("Segoe UI", 19f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(txt, font, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
                IntPtr h = bmp.GetHicon();
                tray.Icon = Icon.FromHandle(h);
                if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
                iconHandle = h;
            }
        }

        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            tray.Visible = false;
            if (dashboard != null && !dashboard.IsDisposed) dashboard.Close();
            events.Dispose();
            Security.Dispose();
            if (clip != null) clip.Dispose();
            Box.Dispose();
            Sensors.Dispose();
            tray.Dispose();
            if (iconHandle != IntPtr.Zero) DestroyIcon(iconHandle);
            base.ExitThreadCore();
        }

        static readonly object errLock = new object();
        public static void LogError(string what, Exception ex)
        {
            try
            {
                lock (errLock)
                    File.AppendAllText(Path.Combine(Settings.LogDir, "app-errors.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + what + ": " + (ex == null ? "" : ex.ToString()) + "\r\n");
            }
            catch { }
        }
    }
}
