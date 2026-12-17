using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace G14Guardian
{
    // One problem on the Fix list. Repeats of the same problem update the same card instead of piling up notifications.
    public class Issue
    {
        public string Id;          // stable key, e.g. "freeze" or "startup:SomeApp"
        public string Kind;        // which playbook explains and fixes it
        public string Title;
        public string Detail;      // what actually happened, in plain words
        public int Severity;       // 0 info, 1 worth fixing, 2 important
        public int Count;
        public string FirstSeen = "", LastSeen = "";
        public string Status = "open";     // open / done / ignored
        public string SnoozeUntil = "";
        public string LastReminded = "";
        public string Extra = "";          // e.g. a file path for "show in folder"

        public DateTime LastSeenTime { get { return Parse(LastSeen); } }
        public bool Snoozed { get { return Parse(SnoozeUntil) > DateTime.Now; } }

        public static string Stamp(DateTime t) { return t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); }
        public static DateTime Parse(string s)
        {
            DateTime t;
            return DateTime.TryParseExact(s ?? "", "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out t) ? t : DateTime.MinValue;
        }
    }

    public class IssueStore
    {
        readonly object gate = new object();
        List<Issue> items = new List<Issue>();
        public event Action Changed;
        static string FilePath { get { return Path.Combine(Settings.AppDir, "fix-list.json"); } }

        public IssueStore()
        {
            try
            {
                if (File.Exists(FilePath))
                    items = new JavaScriptSerializer().Deserialize<List<Issue>>(File.ReadAllText(FilePath)) ?? new List<Issue>();
            }
            catch (Exception ex) { App.LogError("Could not read fix-list.json", ex); }
        }

        // Record a problem. Returns true if it's new (or came back after you marked it done).
        public bool Raise(string id, string kind, string title, string detail, int severity, int countIncrement, DateTime when, string extra)
        {
            bool isNew;
            lock (gate)
            {
                var i = items.FirstOrDefault(x => x.Id == id);
                if (i == null)
                {
                    i = new Issue { Id = id, FirstSeen = Issue.Stamp(when) };
                    items.Add(i);
                    isNew = true;
                }
                else
                {
                    // A repeat after "done" reopens it; a repeat of an "ignored" one stays quiet.
                    isNew = i.Status == "done" && when > i.LastSeenTime;
                    if (isNew) { i.Status = "open"; i.Count = 0; }
                }
                i.Kind = kind; i.Title = title; i.Detail = detail; i.Severity = severity;
                i.Count = countIncrement < 0 ? -countIncrement : i.Count + countIncrement;   // negative = set an absolute count
                if (when > i.LastSeenTime) i.LastSeen = Issue.Stamp(when);
                if (!string.IsNullOrEmpty(extra)) i.Extra = extra;
            }
            Save();
            return isNew;
        }

        public void SetStatus(string id, string status)
        {
            lock (gate) { var i = items.FirstOrDefault(x => x.Id == id); if (i != null) i.Status = status; }
            Save();
        }

        public void Snooze(string id, int hours)
        {
            lock (gate) { var i = items.FirstOrDefault(x => x.Id == id); if (i != null) i.SnoozeUntil = Issue.Stamp(DateTime.Now.AddHours(hours)); }
            Save();
        }

        public void MarkReminded(string id)
        {
            lock (gate) { var i = items.FirstOrDefault(x => x.Id == id); if (i != null) i.LastReminded = Issue.Stamp(DateTime.Now); }
            Save(false);
        }

        public Issue Get(string id) { lock (gate) return items.FirstOrDefault(x => x.Id == id); }

        public List<Issue> Open()
        {
            lock (gate)
                return items.Where(x => x.Status == "open" && !x.Snoozed).OrderByDescending(x => x.Severity).ThenByDescending(x => x.LastSeen).ToList();
        }

        // Problems that stop happening tidy themselves away.
        public void AutoResolve()
        {
            bool changed = false;
            lock (gate)
            {
                foreach (var i in items.Where(x => x.Status == "open"))
                {
                    int days = Playbooks.AutoCloseDays(i.Kind);
                    if (days > 0 && i.LastSeenTime != DateTime.MinValue && (DateTime.Now - i.LastSeenTime).TotalDays >= days)
                    {
                        i.Status = "done";
                        changed = true;
                    }
                }
                items.RemoveAll(x => x.Status != "open" && (DateTime.Now - x.LastSeenTime).TotalDays > 90);
            }
            if (changed) Save();
        }

        void Save() { Save(true); }
        void Save(bool notify)
        {
            try
            {
                string json;
                lock (gate) json = new JavaScriptSerializer().Serialize(items);
                File.WriteAllText(FilePath, json);
            }
            catch (Exception ex) { App.LogError("Could not save fix-list.json", ex); }
            var h = Changed;
            if (notify && h != null) h();
        }
    }

    // A button on a Fix-list card. It only OPENS things (a settings page, a website, a folder); it never changes settings.
    public class FixLink
    {
        public string Label, Target;
        public FixLink(string label, string target) { Label = label; Target = target; }
    }

    public class Playbook
    {
        public string Why;
        public string[] Steps;
        public FixLink[] Links;
        public string AskAi;
    }

    public static class Playbooks
    {
        // Targets starting with "app:" are handled inside G14 Guardian.
        static readonly FixLink GHelper = new FixLink("Open G-Helper", "app:ghelper");
        static readonly FixLink GraphicsSettings = new FixLink("Windows graphics settings", "ms-settings:display-advancedgraphics");
        static readonly FixLink DeviceInstall = new FixLink("Stop Windows swapping drivers", "app:device-install-settings");
        static readonly FixLink DevMgr = new FixLink("Device Manager", "devmgmt.msc");
        static readonly FixLink Reliability = new FixLink("Reliability history", "app:reliability");
        static readonly FixLink FreezeReport = new FixLink("Last freeze report", "app:page:freeze");
        static readonly FixLink DefenderSettings = new FixLink("Virus protection settings", "windowsdefender://threatsettings");
        static readonly FixLink DefenderHome = new FixLink("Windows Security", "windowsdefender://threat");
        static readonly FixLink StartupApps = new FixLink("Startup apps", "ms-settings:startupapps");
        static readonly FixLink TaskSched = new FixLink("Task Scheduler", "taskschd.msc");
        static readonly FixLink ShowFile = new FixLink("Show the file", "app:show-extra");
        static readonly FixLink VirusTotal = new FixLink("Look it up on VirusTotal", "app:virustotal-extra");
        static readonly FixLink SecurityPage = new FixLink("Security page", "app:page:security");
        static readonly FixLink Ddu = new FixLink("DDU (driver cleaner)", "https://www.wagnardsoft.com");
        static readonly FixLink AsusSupport = new FixLink("ASUS drivers", "https://rog.asus.com/support/");
        static readonly FixLink ResetPc = new FixLink("Reset this PC", "ms-settings:recovery");

        public static int AutoCloseDays(string kind)
        {
            switch (kind)
            {
                case "freeze": return 7;
                case "gpu-resets": case "whea": return 7;
                case "hot": case "ram": case "ultimate-battery": case "idle-busy": return 3;
                case "driver-change": return 5;
                default: return 0;   // security items stay until you deal with them
            }
        }

        public static Playbook For(string kind)
        {
            Playbook p;
            if (!all.TryGetValue(kind ?? "", out p)) p = new Playbook { Why = "", Steps = new string[0], Links = new FixLink[0], AskAi = "Explain this problem and how to fix it." };
            return p;
        }

        static readonly Dictionary<string, Playbook> all = new Dictionary<string, Playbook>
        {
            { "freeze", new Playbook {
                Why = "Each hard freeze can corrupt files you had open, and they get worse if the cause isn't fixed. Do these in order and stop when the freezes stop.",
                Steps = new[] {
                    "TEST FIRST (no risk): in G-Helper switch GPU mode to Ultimate while plugged in, restart, and use the laptop normally for 2-3 days. If the freezes stop, the RTX 4060 waking/sleeping is the trigger (that's exactly what blue screen 0x9F means).",
                    "Stop Windows Update from replacing your graphics drivers: click \"Stop Windows swapping drivers\" and choose No.",
                    "Clean driver reinstall: download DDU, restart into Safe Mode, clean AMD then NVIDIA, restart, then install from G-Helper's driver list in this order: chipset, AMD graphics, NVIDIA graphics.",
                    "In AMD Software: Display tab, turn OFF Panel Self Refresh and Vari-Bright. Settings, turn OFF automatic driver updates.",
                    "In Discord and Brave settings, turn off Hardware acceleration (or set both to Power saving in Windows graphics settings) so they stop waking the RTX 4060.",
                    "Still freezing after all of that, or the laptop is also on the security list? A clean Windows reinstall fixes both. If it still freezes on a clean install, it's hardware: ASUS service." },
                Links = new[] { GHelper, DeviceInstall, Ddu, GraphicsSettings, FreezeReport, Reliability },
                AskAi = "Look at my freezes and blue screens. What's the most likely cause and which step should I do first?" } },

            { "gpu-resets", new Playbook {
                Why = "A graphics driver froze and Windows restarted it. A few is a nuisance; many usually come before a full freeze.",
                Steps = new[] {
                    "Note which driver it names (AMD or NVIDIA) on the Windows errors page.",
                    "AMD: turn off Panel Self Refresh and Vari-Bright in AMD Software. NVIDIA: install the Studio driver instead of Game Ready (Custom > Clean install).",
                    "Stop Windows Update from replacing graphics drivers.",
                    "If it keeps happening: clean reinstall with DDU (see the freeze card)." },
                Links = new[] { DeviceInstall, Ddu, DevMgr },
                AskAi = "My graphics driver keeps resetting. What should I do?" } },

            { "whea", new Playbook {
                Why = "The hardware itself reported an error. One or two corrected errors are harmless; repeated ones point at an unstable undervolt, heat or hardware.",
                Steps = new[] {
                    "If you undervolted in G-Helper, set it back to 0 and see if they stop.",
                    "Check the Live page: are temperatures hitting the limit when it happens?",
                    "If they continue at stock settings and normal temperatures: ASUS service. Mention the date of your last repaste, since this model uses liquid metal on the CPU." },
                Links = new[] { GHelper, Reliability },
                AskAi = "I'm getting WHEA hardware errors. How worried should I be and what should I do?" } },

            { "driver-change", new Playbook {
                Why = "A graphics driver was changed by Windows Update or AMD/NVIDIA software. If problems started right after, this is why.",
                Steps = new[] {
                    "If everything is fine: nothing to do, mark it done.",
                    "If problems started: Device Manager > Display adapters > the GPU > Properties > Driver > Roll Back Driver.",
                    "Stop Windows Update from replacing drivers, and turn off auto-update in AMD Software." },
                Links = new[] { DevMgr, DeviceInstall },
                AskAi = "A graphics driver just changed on my laptop. Should I keep it or roll it back?" } },

            { "hot", new Playbook {
                Why = "Running at the temperature limit for long stretches makes the laptop throttle (lower FPS) and wears the battery and fans faster.",
                Steps = new[] {
                    "Raise the back of the laptop 2-3 cm so the bottom vents can breathe; never game on a bed or lap.",
                    "Cap FPS at 120 in NVIDIA Control Panel or in-game; the screen can't show more.",
                    "Use Balanced in G-Helper unless a game really needs Turbo.",
                    "If it's hotter than it used to be at the same load: vents need cleaning or the repaste needs redoing." },
                Links = new[] { GHelper },
                AskAi = "My laptop has been running hot. What should I change?" } },

            { "fan-stopped", new Playbook {
                Why = "It was hot but the fan reported 0 rpm. That can cook the laptop.",
                Steps = new[] {
                    "Open G-Helper and check the fan curve isn't set to 0% at high temperatures.",
                    "Listen: if the fan really isn't spinning while hot, stop gaming and get it serviced." },
                Links = new[] { GHelper },
                AskAi = "My fans read 0 rpm while the CPU was hot. What should I check?" } },

            { "ram", new Playbook {
                Why = "With RAM nearly full, Windows starts using the SSD as memory, which causes stutters and can crash games.",
                Steps = new[] {
                    "Close browser tabs you aren't using; Brave and Chrome-based apps (Discord, Claude) each use several GB.",
                    "Before launching a big game or Premiere, close the browser.",
                    "16 GB is tight for Premiere + browser at once; that's normal for this model." },
                Links = new[] { new FixLink("Task Manager", "taskmgr.exe") },
                AskAi = "My RAM keeps filling up. What's using it and what should I close?" } },

            { "battery-wear", new Playbook {
                Why = "The battery holds less than when new. That's normal ageing, but heat and sitting at 100% speed it up.",
                Steps = new[] {
                    "In G-Helper set the battery charge limit to 80% (keep it there when you're mostly plugged in).",
                    "Avoid gaming while it's charging and hot if you can, and don't leave it in a closed bag running.",
                    "Below about 60-65% it's worth a replacement battery from ASUS service." },
                Links = new[] { GHelper },
                AskAi = "How is my battery doing and how do I make it last longer?" } },

            { "ultimate-battery", new Playbook {
                Why = "In Ultimate mode the RTX 4060 is always on, so the battery drains much faster.",
                Steps = new[] { "When you'll be on battery for a while: G-Helper > GPU mode Standard or Optimized, then restart." },
                Links = new[] { GHelper },
                AskAi = "Which GPU mode should I use on battery vs plugged in?" } },

            { "idle-busy", new Playbook {
                Why = "Something was using a lot of CPU while nobody was using the laptop. It's often an update or indexing, but hidden crypto miners from cracked games behave exactly like this.",
                Steps = new[] {
                    "Check the names in the card. Windows Update, antivirus scans and Steam downloads are normal.",
                    "Any name you don't recognise: look it up, and run a Microsoft Defender Offline scan (Windows Security > Virus & threat protection > Scan options).",
                    "If it keeps coming back after scans, see the clean-install advice on the Security page." },
                Links = new[] { DefenderHome, SecurityPage },
                AskAi = "Something was using my CPU while I was away. Is it a miner?" } },

            { "rtp-off", new Playbook {
                Why = "With real-time protection off, anything you download or run is not checked. It's the main way malware gets in.",
                Steps = new[] {
                    "Turn it back on: Virus protection settings > Real-time protection > On.",
                    "If something you want to run is blocked, that's the warning working. Don't turn protection off to get past it." },
                Links = new[] { DefenderSettings },
                AskAi = "Why does it matter that real-time protection was off?" } },

            { "threat", new Playbook {
                Why = "Microsoft Defender found something. If it says Allowed, that file is still on your PC and still running.",
                Steps = new[] {
                    "Open Windows Security > Protection history and check each item. Anything Allowed: choose Remove.",
                    "Stealers (PWS, Lumma, RedLine, Vidar and similar) mean: change passwords FROM YOUR PHONE, sign out all sessions, and plan a clean Windows reinstall.",
                    "Miners (CoinMiner) slow the laptop and cause heat. Remove and reinstall Windows if it comes back." },
                Links = new[] { DefenderHome, SecurityPage, ResetPc },
                AskAi = "Defender found threats on my laptop. What do they mean and what should I do?" } },

            { "exclusion", new Playbook {
                Why = "Something told Defender to skip scanning a folder or file. Malware does this to hide itself.",
                Steps = new[] {
                    "Windows Security > Virus & threat protection settings > Exclusions: remove anything you didn't add on purpose." },
                Links = new[] { DefenderSettings },
                AskAi = "An antivirus exclusion was added on my laptop. Is that dangerous?" } },

            { "startup", new Playbook {
                Why = "A program was set to start automatically with Windows. Real apps do this, but so does malware.",
                Steps = new[] {
                    "If you just installed or updated this app, it's fine: mark it done.",
                    "If you don't recognise it: turn it off in Startup apps (or Task Scheduler for tasks), then look the file up on VirusTotal.",
                    "Files in AppData/Temp folders, or ones run by powershell, wscript or mshta, are the usual signs of malware." },
                Links = new[] { StartupApps, TaskSched, ShowFile, VirusTotal },
                AskAi = "A new program was set to start with Windows on my laptop. Is it safe?" } },

            { "no-asus", new Playbook {
                Why = "Temperatures and fans come from the ASUS firmware driver. Without it the app can't warn you about heat.",
                Steps = new[] { "Install \"ASUS System Control Interface\" from ASUS's support page for the GA403UV (G-Helper needs it too), then restart." },
                Links = new[] { AsusSupport },
                AskAi = "How do I get ASUS sensors working?" } },
        };
    }
}
