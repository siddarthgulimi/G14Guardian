using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

namespace G14Guardian
{
    public class DefenderStatus
    {
        public bool Known;              // false = couldn't ask Defender
        public bool RealTime, Antivirus, Tamper;
        public string Mode = "";        // Normal / Passive (another antivirus is in charge)
        public int SignatureAgeDays = -1, QuickScanAgeDays = -1;
    }

    public class ThreatInfo
    {
        public DateTime When;
        public string Name = "", Status = "", Kind = "", Files = "";
        public bool StillThere;     // allowed / failed to remove
    }

    public class StartupItem
    {
        public string Key;      // unique id
        public string Name, Command, Where;
        public string Suspicion = "";   // non-empty = looks like malware persistence
    }

    // Read-only security checks. Nothing here changes Windows settings.
    public class SecurityWatch : IDisposable
    {
        public DefenderStatus Defender = new DefenderStatus();
        public List<ThreatInfo> Threats = new List<ThreatInfo>();
        public bool ThreatsNeedAdmin;
        public List<StartupItem> Startup = new List<StartupItem>();
        EventLogWatcher defenderWatcher;

        public event Action<SecurityFinding> Found;

        static string BaselinePath { get { return Path.Combine(Settings.AppDir, "startup-baseline.txt"); } }

        // ------------------------------------------------------------------ Defender
        public void RefreshDefender()
        {
            var d = new DefenderStatus();
            try
            {
                using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender",
                    "SELECT RealTimeProtectionEnabled, AntivirusEnabled, IsTamperProtected, AMRunningMode, AntivirusSignatureAge, QuickScanAge FROM MSFT_MpComputerStatus"))
                    foreach (ManagementObject o in s.Get())
                    {
                        d.Known = true;
                        d.RealTime = Bool(o, "RealTimeProtectionEnabled");
                        d.Antivirus = Bool(o, "AntivirusEnabled");
                        d.Tamper = Bool(o, "IsTamperProtected");
                        d.Mode = Str(o, "AMRunningMode");
                        d.SignatureAgeDays = Int(o, "AntivirusSignatureAge");
                        d.QuickScanAgeDays = Int(o, "QuickScanAge");
                    }
            }
            catch (Exception ex) { App.LogError("Defender status query failed", ex); }
            bool wasOn = !Defender.Known || Defender.RealTime;
            Defender = d;

            if (d.Known && !d.RealTime && (d.Mode == "" || d.Mode.StartsWith("Normal")))
                Raise("rtp-off", "rtp-off", "Antivirus real-time protection is OFF",
                      "Microsoft Defender isn't checking files as they're downloaded or opened. Turn it back on.", 2, "", wasOn);
        }

        public void RefreshThreats()
        {
            var list = new List<ThreatInfo>();
            try
            {
                var names = new Dictionary<long, string>();
                using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender", "SELECT ThreatID, ThreatName FROM MSFT_MpThreat"))
                    foreach (ManagementObject o in s.Get()) names[Convert.ToInt64(o["ThreatID"])] = Str(o, "ThreatName");
                using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender",
                    "SELECT ThreatID, InitialDetectionTime, ThreatStatusID, Resources FROM MSFT_MpThreatDetection"))
                    foreach (ManagementObject o in s.Get())
                    {
                        var t = new ThreatInfo();
                        long id = Convert.ToInt64(o["ThreatID"]);
                        string nm; t.Name = names.TryGetValue(id, out nm) ? nm : "Threat " + id;
                        try { t.When = ManagementDateTimeConverter.ToDateTime(Str(o, "InitialDetectionTime")); } catch { t.When = DateTime.MinValue; }
                        int status = Int(o, "ThreatStatusID");
                        t.Status = StatusName(status);
                        t.StillThere = status == 1 || status == 5 || status >= 100;
                        var res = o["Resources"] as string[];
                        if (res != null) t.Files = string.Join("; ", res.Take(3).Select(r => Regex.Replace(r, @"^\w+:_", "")).ToArray());
                        t.Kind = Classify(t.Name);
                        list.Add(t);
                    }
                ThreatsNeedAdmin = false;
            }
            catch (ManagementException ex) { ThreatsNeedAdmin = ex.ErrorCode == ManagementStatus.AccessDenied; }
            catch (UnauthorizedAccessException) { ThreatsNeedAdmin = true; }
            catch (Exception ex) { App.LogError("Defender threat query failed", ex); }

            Threats = list.OrderByDescending(t => t.When).ToList();
            var bad = Threats.Where(t => t.StillThere && t.When > DateTime.Now.AddDays(-90)).ToList();
            if (bad.Count > 0)
            {
                var worst = bad.OrderByDescending(t => KindRank(t.Kind)).First();
                Raise("threat", "threat", bad.Count + " threat(s) still on this PC, worst: " + worst.Kind.Split(':')[0],
                      string.Join("\n", bad.Take(5).Select(t => t.Name + " - " + t.Kind + " (" + t.Status + ")").ToArray()), 2, "", false);
            }
        }

        static int KindRank(string k) { return k.StartsWith("Password") ? 5 : k.StartsWith("Backdoor") ? 4 : k.StartsWith("Trojan") ? 3 : k.StartsWith("Miner") ? 2 : 1; }

        public static string Classify(string name)
        {
            string n = (name ?? "").ToLowerInvariant();
            if (n.StartsWith("pws:") || Regex.IsMatch(n, "steal|lumma|redline|vidar|raccoon|stealc|agenttesla|formbook|azorult|risepro|meta.?stealer"))
                return "Password stealer: steals saved passwords and logged-in sessions";
            if (n.Contains("coinminer") || n.Contains("miner")) return "Miner: uses your CPU/GPU to mine crypto (heat, slowdowns)";
            if (n.StartsWith("backdoor:") || n.Contains("rat") && n.Contains(":")) return "Backdoor: lets someone control the PC remotely";
            if (n.StartsWith("ransom:")) return "Ransomware: encrypts files";
            if (n.StartsWith("hacktool:") || n.Contains("keygen") || n.Contains("crack") || n.Contains("patcher"))
                return "Crack/keygen tool: not always harmful itself, but a common hiding place for trojans";
            if (n.StartsWith("trojan") || n.Contains("dropper") || n.Contains("downloader")) return "Trojan: can download and run other malware";
            if (n.StartsWith("pua:") || n.Contains("adware")) return "Unwanted app / adware";
            return "Malware";
        }

        static string StatusName(int s)
        {
            switch (s)
            {
                case 1: return "Detected, not removed";
                case 2: return "Cleaned";
                case 3: return "Quarantined";
                case 4: return "Removed";
                case 5: return "ALLOWED by you";
                case 6: return "Blocked";
                case 102: return "Quarantine FAILED";
                case 103: return "Remove FAILED";
                default: return "Status " + s;
            }
        }

        // Live: Defender's own log (detections, protection turned off, settings changed).
        public void StartDefenderWatch()
        {
            try
            {
                var q = new EventLogQuery("Microsoft-Windows-Windows Defender/Operational", PathType.LogName,
                    "*[System[(EventID=1116 or EventID=1117 or EventID=5001 or EventID=5007)]]");
                defenderWatcher = new EventLogWatcher(q);
                defenderWatcher.EventRecordWritten += (s, e) =>
                {
                    if (e.EventRecord == null) return;
                    int id = e.EventRecord.Id;
                    string msg = "";
                    try { msg = e.EventRecord.FormatDescription() ?? ""; } catch { }
                    e.EventRecord.Dispose();
                    if (id == 5001) RefreshDefender();
                    else if (id == 1116 || id == 1117) RefreshThreats();
                    else if (id == 5007 && msg.IndexOf("Exclusions", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var m = Regex.Match(msg, @"New value:\s*(.+)", RegexOptions.IgnoreCase);
                        Raise("exclusion:" + DateTime.Now.ToString("yyyyMMddHHmm"), "exclusion", "An antivirus exclusion was added",
                              "Defender was told to skip: " + (m.Success ? m.Groups[1].Value.Trim() : "(see Windows Security)"), 2, "", true);
                    }
                };
                defenderWatcher.Enabled = true;
            }
            catch (Exception ex) { App.LogError("Could not watch the Defender log (needs admin on some PCs)", ex); }
        }

        // ------------------------------------------------------------------ programs that start with Windows
        public void RefreshStartup(bool includeTasks)
        {
            var items = new List<StartupItem>();
            ReadRun(items, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run (you)");
            ReadRun(items, Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "RunOnce (you)");
            ReadRun(items, Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Run", "Run (all users)");
            ReadRun(items, Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\RunOnce", "RunOnce (all users)");
            ReadRun(items, Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", "Run (all users, 32-bit)");
            ReadFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Startup folder (you)");
            ReadFolder(items, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Startup folder (all users)");
            if (includeTasks) ReadTasks(items);
            else items.AddRange(Startup.Where(i => i.Where == "Scheduled task"));   // keep last known tasks

            foreach (var i in items) i.Suspicion = Suspicious(i.Command);
            Startup = items;

            // Compare with what we saw before
            var known = new HashSet<string>();
            bool firstRun = !File.Exists(BaselinePath);
            try { if (!firstRun) foreach (var l in File.ReadAllLines(BaselinePath)) known.Add(l); } catch { }
            foreach (var i in items)
            {
                bool isNew = !firstRun && !known.Contains(i.Key);
                if (isNew || (firstRun && i.Suspicion != ""))
                    Raise("startup:" + i.Key, "startup",
                          (isNew ? "New auto-start: " : "Suspicious auto-start: ") + i.Name,
                          i.Where + "\n" + i.Command + (i.Suspicion != "" ? "\nWhy it looks suspicious: " + i.Suspicion : ""),
                          i.Suspicion != "" ? 2 : 1, ExtractPath(i.Command), isNew);
            }
            // Only programs that exist now count as known; tasks are only refreshed every half hour
            try
            {
                var keep = includeTasks ? items.Select(i => i.Key) : items.Select(i => i.Key).Concat(known.Where(k => k.StartsWith("task|")));
                File.WriteAllLines(BaselinePath, keep.Distinct().ToArray());
            }
            catch { }
        }

        static void ReadRun(List<StartupItem> items, RegistryKey hive, string path, string where)
        {
            try
            {
                using (var k = hive.OpenSubKey(path))
                {
                    if (k == null) return;
                    foreach (var n in k.GetValueNames())
                    {
                        string cmd = Convert.ToString(k.GetValue(n));
                        items.Add(new StartupItem { Key = "reg|" + where + "|" + n, Name = n == "" ? "(default)" : n, Command = cmd, Where = where });
                    }
                }
            }
            catch { }
        }

        static void ReadFolder(List<StartupItem> items, string folder, string where)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                foreach (var f in Directory.GetFiles(folder))
                {
                    if (Path.GetFileName(f).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    items.Add(new StartupItem { Key = "file|" + f, Name = Path.GetFileNameWithoutExtension(f), Command = f, Where = where });
                }
            }
            catch { }
        }

        static void ReadTasks(List<StartupItem> items)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", "/query /fo CSV /v /nh")
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
                string output;
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(20000);
                }
                var seen = new HashSet<string>();
                foreach (var line in output.Split('\n'))
                {
                    var cols = Csv(line.Trim());
                    if (cols.Count < 9) continue;
                    string name = cols[1], cmd = cols[8];
                    if (!name.StartsWith("\\") || name.StartsWith("\\Microsoft\\", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!seen.Add(name)) continue;
                    items.Add(new StartupItem { Key = "task|" + name, Name = name.TrimStart('\\'), Command = cmd, Where = "Scheduled task" });
                }
            }
            catch (Exception ex) { App.LogError("Could not list scheduled tasks", ex); }
        }

        static List<string> Csv(string line)
        {
            var cols = new List<string>();
            var sb = new StringBuilder();
            bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') { if (q && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = !q; }
                else if (c == ',' && !q) { cols.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(c);
            }
            cols.Add(sb.ToString());
            return cols;
        }

        // Signs commonly seen in malware that keeps itself running.
        public static string Suspicious(string cmd)
        {
            string c = (cmd ?? "").ToLowerInvariant();
            var why = new List<string>();
            if (Regex.IsMatch(c, @"powershell.*(-enc|-e |-encodedcommand|-w hidden|-windowstyle hidden|frombase64|iex|invoke-expression|downloadstring)")) why.Add("runs hidden or encoded PowerShell");
            if (Regex.IsMatch(c, @"\b(wscript|cscript|mshta)\b") || Regex.IsMatch(c, @"\.(vbs|vbe|js|jse|hta)\b")) why.Add("runs a script file");
            if (Regex.IsMatch(c, @"regsvr32.*/i:http|rundll32.*(javascript|http)|certutil.*-urlcache|bitsadmin")) why.Add("downloads or runs code in an unusual way");
            if (Regex.IsMatch(c, @"\\appdata\\local\\temp\\|\\windows\\temp\\|\\users\\public\\")) why.Add("runs from a temporary or public folder");
            else if (Regex.IsMatch(c, @"\\appdata\\roaming\\[^\\]+\.exe") ) why.Add("an .exe sitting loose in AppData\\Roaming");
            if (Regex.IsMatch(c, @"\\(programdata|appdata\\roaming|appdata\\local)\\[a-z0-9]{8,}\\[a-z0-9]{6,}\.exe")) why.Add("random-looking folder and file names");
            return string.Join(", ", why.ToArray());
        }

        public static string ExtractPath(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return "";
            string c = Environment.ExpandEnvironmentVariables(cmd.Trim());
            if (c.StartsWith("\"")) { int end = c.IndexOf('"', 1); return end > 1 ? c.Substring(1, end - 1) : c.Trim('"'); }
            var m = Regex.Match(c, @"^(.+?\.(exe|bat|cmd|vbs|js|ps1|lnk|dll))", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : c.Split(' ')[0];
        }

        // ------------------------------------------------------------------ plumbing
        void Raise(string id, string kind, string title, string detail, int severity, string extra, bool popup)
        {
            var h = Found;
            if (h != null) h(new SecurityFinding { Id = id, Kind = kind, Title = title, Detail = detail, Severity = severity, Extra = extra, Popup = popup });
        }

        public string Summary()
        {
            var sb = new StringBuilder();
            var d = Defender;
            if (!d.Known) sb.AppendLine("Defender status: unknown");
            else sb.AppendLine(string.Format("Defender: real-time {0}, tamper protection {1}, mode {2}, definitions {3} day(s) old, last quick scan {4} day(s) ago",
                d.RealTime ? "ON" : "OFF", d.Tamper ? "ON" : "OFF", d.Mode, d.SignatureAgeDays, d.QuickScanAgeDays));
            if (ThreatsNeedAdmin) sb.AppendLine("Threat history: needs admin to read");
            else
            {
                sb.AppendLine("Threats in Defender history: " + Threats.Count);
                foreach (var t in Threats.Take(10))
                    sb.AppendLine("  " + t.When.ToString("yyyy-MM-dd") + "  " + t.Name + " | " + t.Kind + " | " + t.Status + (t.Files != "" ? " | " + t.Files : ""));
            }
            var sus = Startup.Where(s => s.Suspicion != "").ToList();
            sb.AppendLine("Auto-start entries: " + Startup.Count + (sus.Count > 0 ? ", suspicious: " + sus.Count : ""));
            foreach (var s in Startup.Take(40))
                sb.AppendLine("  [" + s.Where + "] " + s.Name + " = " + s.Command + (s.Suspicion != "" ? "   <-- " + s.Suspicion : ""));
            return sb.ToString();
        }

        static bool Bool(ManagementObject o, string k) { try { return o[k] != null && (bool)o[k]; } catch { return false; } }
        static int Int(ManagementObject o, string k) { try { return o[k] == null ? -1 : Convert.ToInt32(o[k]); } catch { return -1; } }
        static string Str(ManagementObject o, string k) { try { return Convert.ToString(o[k] ?? ""); } catch { return ""; } }

        public void Dispose()
        {
            if (defenderWatcher != null) { try { defenderWatcher.Enabled = false; defenderWatcher.Dispose(); } catch { } }
        }
    }

    public class SecurityFinding
    {
        public string Id, Kind, Title, Detail, Extra;
        public int Severity;
        public bool Popup;
    }

    // ====================================================================== links
    public class LinkVerdict
    {
        public string Url = "", Host = "", RealDomain = "";
        public int Level;               // 0 looks fine, 1 be careful, 2 likely fake / dangerous
        public List<string> Reasons = new List<string>();
        public string Headline
        {
            get { return Level >= 2 ? "Looks FAKE / dangerous" : Level == 1 ? "Be careful" : "No obvious warning signs"; }
        }
    }

    public static class LinkChecker
    {
        static readonly Dictionary<string, string> Brands = new Dictionary<string, string>
        {
            { "instagram", "instagram.com" }, { "facebook", "facebook.com" }, { "whatsapp", "whatsapp.com" }, { "google", "google.com" },
            { "gmail", "gmail.com" }, { "youtube", "youtube.com" }, { "microsoft", "microsoft.com" }, { "outlook", "outlook.com" },
            { "apple", "apple.com" }, { "icloud", "icloud.com" },
            { "amazon", "amazon.in" }, { "paypal", "paypal.com" }, { "netflix", "netflix.com" }, { "discord", "discord.com" },
            { "steam", "steampowered.com" }, { "steamcommunity", "steamcommunity.com" }, { "epicgames", "epicgames.com" },
            { "riotgames", "riotgames.com" }, { "github", "github.com" }, { "twitter", "x.com" }, { "telegram", "telegram.org" },
            { "snapchat", "snapchat.com" }, { "linkedin", "linkedin.com" }, { "spotify", "spotify.com" }, { "flipkart", "flipkart.com" },
            { "paytm", "paytm.com" }, { "phonepe", "phonepe.com" }, { "sbi", "onlinesbi.sbi" }, { "hdfc", "hdfcbank.com" },
            { "icici", "icicibank.com" }, { "meta", "meta.com" }, { "asus", "asus.com" }, { "nvidia", "nvidia.com" }, { "amd", "amd.com" }
        };
        // Other genuine domains for the same brands
        static readonly HashSet<string> Genuine = new HashSet<string> {
            "instagram.com", "cdninstagram.com", "facebook.com", "fb.com", "messenger.com", "whatsapp.com", "whatsapp.net", "wa.me",
            "google.com", "google.co.in", "gmail.com", "youtube.com", "youtu.be", "googleusercontent.com", "googleapis.com", "gstatic.com",
            "googlevideo.com", "youtube-nocookie.com", "bing.com", "msn.com", "xbox.com", "skype.com", "azure.com", "windows.net",
            "sharepoint.com", "onedrive.com", "office365.com", "amazonaws.com", "amazon.co.uk", "geforce.com", "steamusercontent.com", "microsoft.com", "microsoftonline.com",
            "live.com", "outlook.com", "office.com", "apple.com", "icloud.com", "amazon.in", "amazon.com", "paypal.com", "netflix.com",
            "discord.com", "discord.gg", "discordapp.com", "steampowered.com", "steamcommunity.com", "steamstatic.com", "epicgames.com",
            "riotgames.com", "github.com", "x.com", "twitter.com", "t.co", "telegram.org", "t.me", "snapchat.com", "linkedin.com",
            "spotify.com", "flipkart.com", "paytm.com", "phonepe.com", "onlinesbi.sbi", "sbi.co.in", "hdfcbank.com", "icicibank.com",
            "asus.com", "nvidia.com", "amd.com", "meta.com", "anthropic.com", "claude.ai", "openai.com", "chatgpt.com" };
        static readonly string[] Shorteners = { "bit.ly", "tinyurl.com", "cutt.ly", "rb.gy", "is.gd", "goo.gl", "shorturl.at", "ow.ly", "tiny.cc", "rebrand.ly", "linktr.ee" };
        static readonly string[] RiskyTlds = { "zip", "mov", "xyz", "top", "click", "tk", "ml", "ga", "cf", "gq", "icu", "cam", "rest", "sbs", "cfd", "monster", "lol", "quest", "buzz", "live", "support", "help", "online", "site", "fun" };
        static readonly string[] TwoPartTlds = { "co.in", "co.uk", "com.au", "co.jp", "org.in", "net.in", "gov.in", "ac.in", "com.br", "co.za" };
        static readonly string[] Bait = { "login", "signin", "verify", "verification", "secure", "account", "update", "confirm", "wallet", "recover", "unlock", "support", "gift", "nitro", "free", "bonus", "reward", "copyright", "appeal", "badge" };

        public static List<string> FindUrls(string text)
        {
            var list = new List<string>();
            foreach (Match m in Regex.Matches(text ?? "", @"(https?://|www\.)[^\s<>""')\]]+", RegexOptions.IgnoreCase))
                list.Add(m.Value.TrimEnd('.', ',', ';', '!'));
            if (list.Count == 0)
            {
                string t = (text ?? "").Trim();
                if (Regex.IsMatch(t, @"^[a-z0-9.-]+\.[a-z]{2,}(/\S*)?$", RegexOptions.IgnoreCase)) list.Add(t);
            }
            return list.Distinct().ToList();
        }

        public static LinkVerdict Check(string raw)
        {
            var v = new LinkVerdict { Url = (raw ?? "").Trim() };
            string u = v.Url;
            if (Regex.IsMatch(u, @"^(javascript|data|vbscript):", RegexOptions.IgnoreCase)) { v.Level = 2; v.Reasons.Add("It runs code instead of opening a website."); return v; }
            if (!Regex.IsMatch(u, @"^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase)) u = "http://" + u;
            Uri uri;
            if (!Uri.TryCreate(u, UriKind.Absolute, out uri)) { v.Level = 1; v.Reasons.Add("That doesn't look like a normal web address."); return v; }

            string host = uri.Host.ToLowerInvariant().TrimEnd('.');
            if (host.StartsWith("www.")) host = host.Substring(4);
            v.Host = host;
            string domain = Registrable(host);
            v.RealDomain = domain;
            string label = domain.Split('.')[0];

            if (u.Contains("@") && Regex.IsMatch(u, @"^[a-z]+://[^/]*@", RegexOptions.IgnoreCase))
            { v.Level = 2; v.Reasons.Add("It has an @ before the real address, a trick to make it look like a different site. It actually goes to " + host + "."); }
            if (host.Contains("xn--") || host.Any(ch => ch > 127))
            { v.Level = 2; v.Reasons.Add("The address uses look-alike letters from other alphabets (e.g. a Cyrillic 'а' instead of 'a')."); }
            bool isIp = Regex.IsMatch(host, @"^\d{1,3}(\.\d{1,3}){3}$");
            if (isIp && Regex.IsMatch(host, @"^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|127\.)"))
            { v.Reasons.Add("This is a device on your own network (like your Wi-Fi router), not a website."); return v; }
            if (isIp)
            { v.Level = Math.Max(v.Level, 1); v.Reasons.Add("It's a bare number (IP address) instead of a website name. Real login pages never look like this."); }

            bool genuine = Genuine.Contains(domain);
            if (!genuine)
            {
                foreach (var b in Brands)
                {
                    string brand = b.Key;
                    bool mentions = host.Contains(brand) && (brand.Length >= 5 || brand == "meta");
                    bool lookalike = label != brand && brand.Length >= 5 && (Distance(Normalize(label), brand) <= 1 || Normalize(label) == brand);
                    if (mentions || lookalike)
                    {
                        v.Level = 2;
                        v.Reasons.Add(lookalike
                            ? "\"" + domain + "\" is a look-alike of " + b.Value + ". The real site is " + b.Value + "."
                            : "It mentions " + brand + " but the site is actually " + domain + ". The real one ends in " + b.Value + ".");
                        break;
                    }
                }
            }
            if (Shorteners.Contains(domain))
            { v.Level = Math.Max(v.Level, 1); v.Reasons.Add("It's a short link, so you can't see where it really goes. Don't log in to anything it opens."); }
            string tld = domain.Substring(domain.LastIndexOf('.') + 1);
            if (!genuine && RiskyTlds.Contains(tld))
            { v.Level = Math.Max(v.Level, 1); v.Reasons.Add("The ending ." + tld + " is cheap and heavily used for scam sites."); }
            if (host.Split('.').Length >= 5)
            { v.Level = Math.Max(v.Level, 1); v.Reasons.Add("It has a long chain of sub-names, often used to hide the real site."); }
            if (!genuine && Bait.Any(w => host.Contains(w)))
            { v.Level = Math.Max(v.Level, 1); v.Reasons.Add("The address uses bait words (login, verify, free, gift...) on a site that isn't a known brand."); }
            if (uri.Scheme == "http" && !genuine && Regex.IsMatch(uri.PathAndQuery, "login|signin|password|account", RegexOptions.IgnoreCase))
            { v.Level = Math.Max(v.Level, 1); v.Reasons.Add("It asks you to log in without a secure (https) connection."); }

            if (v.Reasons.Count == 0)
                v.Reasons.Add(genuine ? "This is the genuine " + domain + " site." : "Nothing suspicious in the address itself. A clean address doesn't prove a site is safe: never enter passwords on a page you reached from a message.");
            return v;
        }

        static string Registrable(string host)
        {
            var parts = host.Split('.');
            if (parts.Length <= 2) return host;
            string last2 = parts[parts.Length - 2] + "." + parts[parts.Length - 1];
            if (TwoPartTlds.Contains(last2)) return parts[parts.Length - 3] + "." + last2;
            return last2;
        }

        static string Normalize(string s)
        {
            return s.Replace("rn", "m").Replace("vv", "w").Replace("0", "o").Replace("1", "l").Replace("3", "e").Replace("5", "s").Replace("-", "");
        }

        static int Distance(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }
    }

    // Watches the clipboard for copied links (checked locally, never sent anywhere).
    public class ClipboardWatcher : NativeWindow, IDisposable
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        const int WM_CLIPBOARDUPDATE = 0x031D;
        public event Action<string> TextCopied;
        string last = "";

        public ClipboardWatcher()
        {
            CreateHandle(new CreateParams());
            try { AddClipboardFormatListener(Handle); } catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string t = Clipboard.GetText();
                        if (t != last && t.Length < 2000) { last = t; var h = TextCopied; if (h != null) h(t); }
                    }
                }
                catch { }
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            try { RemoveClipboardFormatListener(Handle); } catch { }
            DestroyHandle();
        }
    }
}
