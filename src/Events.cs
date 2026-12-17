using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.RegularExpressions;

namespace G14Guardian
{
    public class SysEvent
    {
        public DateTime Time;
        public string Provider;
        public int Id;
        public string Category;   // short name, e.g. "GPU driver reset"
        public string Meaning;    // plain language
        public int Severity;      // 0 info, 1 warning, 2 serious
        public string Raw;        // first line of the Windows message

        public override string ToString()
        {
            return string.Format("{0:yyyy-MM-dd HH:mm:ss}  {1}: {2}", Time, Category, Meaning);
        }
    }

    // Reads and watches the Windows System log for the events that matter on this laptop,
    // and translates them into plain language.
    public class EventWatch : IDisposable
    {
        // Live-watched: things that happen while Windows is running.
        const string LiveQuery =
            "*[System[(Level=1 or Level=2 or Level=3) and (" +
            "(Provider[@Name='Display'] and EventID=4101) or " +
            "Provider[@Name='nvlddmkm'] or Provider[@Name='amdkmdag'] or Provider[@Name='amdkmdap'] or " +
            "Provider[@Name='Microsoft-Windows-WHEA-Logger'] or " +
            "(Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004))]]";

        // Logged at the next boot after a freeze / crash.
        const string CrashProviders =
            "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or " +
            "(Provider[@Name='EventLog'] and EventID=6008) or " +
            "(Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001) or " +
            "(Provider[@Name='BugCheck'] and EventID=1001)";

        EventLogWatcher watcher;
        public event Action<SysEvent> EventArrived;

        public void Start()
        {
            try
            {
                watcher = new EventLogWatcher(new EventLogQuery("System", PathType.LogName, LiveQuery));
                watcher.EventRecordWritten += (s, e) =>
                {
                    if (e.EventRecord == null) return;
                    SysEvent ev = Translate(e.EventRecord);
                    e.EventRecord.Dispose();
                    var h = EventArrived;
                    if (ev != null && h != null) h(ev);
                };
                watcher.Enabled = true;
            }
            catch (Exception ex) { App.LogError("Could not start watching the System log", ex); }
        }

        // Freeze/crash markers written since 'sinceUtc'.
        public static List<SysEvent> CrashesSince(DateTime sinceUtc)
        {
            return Query("(" + CrashProviders + ") and " + TimeFilter(sinceUtc), 50);
        }

        // Everything interesting in the last N days (for the Events tab and the AI).
        public static List<SysEvent> Recent(int days, int max)
        {
            string xpath = "(Level=1 or Level=2 or Level=3) and (" +
                "(Provider[@Name='Display'] and EventID=4101) or Provider[@Name='nvlddmkm'] or " +
                "Provider[@Name='amdkmdag'] or Provider[@Name='amdkmdap'] or Provider[@Name='Microsoft-Windows-WHEA-Logger'] or " +
                "(Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004) or " +
                CrashProviders + ") and " + TimeFilter(DateTime.UtcNow.AddDays(-days));
            return MergeFreezes(Query(xpath, max));
        }

        // Windows writes TWO entries per freeze when it boots again ("Kernel-Power 41" and "unexpected shutdown 6008").
        // Merge them into one line that says when it actually went down and when it came back.
        public static List<SysEvent> MergeFreezes(List<SysEvent> list)
        {
            var result = new List<SysEvent>();
            var used = new HashSet<SysEvent>();
            foreach (var e in list)
            {
                if (used.Contains(e)) continue;
                if (e.Category == "Hard freeze / forced off" || e.Category == "Unexpected shutdown")
                {
                    var pair = list.FirstOrDefault(o => o != e && !used.Contains(o) &&
                        (o.Category == "Hard freeze / forced off" || o.Category == "Unexpected shutdown") && o.Category != e.Category &&
                        Math.Abs((o.Time - e.Time).TotalMinutes) < 3);
                    var u6008 = e.Category == "Unexpected shutdown" ? e : pair;
                    used.Add(e); if (pair != null) used.Add(pair);
                    DateTime boot = e.Time;
                    DateTime? down = u6008 != null ? ParseShutdownTime(u6008.Raw) : null;
                    var m = new SysEvent { Provider = e.Provider, Id = 41, Category = "Hard freeze / forced off", Severity = 2, Raw = u6008 != null ? u6008.Raw : e.Raw };
                    m.Time = down.HasValue && down.Value <= boot ? down.Value : boot;
                    m.Meaning = down.HasValue && down.Value <= boot
                        ? string.Format("Froze or lost power around {0:h:mm tt}; Windows started again at {1:h:mm tt}{2}.", down.Value, boot,
                                        (boot - down.Value).TotalMinutes >= 2 ? " (" + Gap(boot - down.Value) + " later)" : "")
                        : "Froze or lost power; Windows started again at " + boot.ToString("h:mm tt") + ".";
                    result.Add(m);
                }
                else result.Add(e);
            }
            return result;
        }

        // "The previous system shutdown at 2:25:39 PM on 12/4/2026 was unexpected."
        public static DateTime? ParseShutdownTime(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return null;
            string clean = new string(msg.Where(c => c != '\u200e' && c != '\u200f').ToArray());
            var m = Regex.Match(clean, @" at (.+?) on (.+?) was", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            DateTime t;
            if (DateTime.TryParse(m.Groups[2].Value + " " + m.Groups[1].Value, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out t)) return t;
            if (DateTime.TryParse(m.Groups[2].Value + " " + m.Groups[1].Value, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.AllowWhiteSpaces, out t)) return t;
            return null;
        }

        static string Gap(TimeSpan t)
        {
            if (t.TotalHours < 1) return (int)t.TotalMinutes + " min";
            return t.TotalHours.ToString("0.#") + " h";
        }

        static string TimeFilter(DateTime utc)
        {
            return "TimeCreated[@SystemTime>='" + utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) + "']";
        }

        static List<SysEvent> Query(string systemFilter, int max)
        {
            var list = new List<SysEvent>();
            try
            {
                var q = new EventLogQuery("System", PathType.LogName, "*[System[" + systemFilter + "]]");
                q.ReverseDirection = true; // newest first
                using (var reader = new EventLogReader(q))
                {
                    EventRecord rec;
                    while (list.Count < max && (rec = reader.ReadEvent()) != null)
                    {
                        using (rec)
                        {
                            var ev = Translate(rec);
                            if (ev != null) list.Add(ev);
                        }
                    }
                }
            }
            catch (Exception ex) { App.LogError("System log query failed", ex); }
            return list;
        }

        public static SysEvent Translate(EventRecord rec)
        {
            var ev = new SysEvent();
            ev.Time = rec.TimeCreated.HasValue ? rec.TimeCreated.Value : DateTime.Now;
            ev.Provider = rec.ProviderName ?? "";
            ev.Id = rec.Id;
            string msg = "";
            try { msg = rec.FormatDescription() ?? ""; } catch { }
            ev.Raw = msg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length > 0
                ? msg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim() : "";
            Explain(ev, msg);
            return ev;
        }

        public static void Explain(SysEvent ev, string msg)
        {
            string p = ev.Provider;
            string lower = (msg ?? "").ToLowerInvariant();

            if (p == "Display" && ev.Id == 4101)
            {
                string who = lower.Contains("amdkmd") ? "AMD (Radeon 780M)" : lower.Contains("nvlddmkm") ? "NVIDIA (RTX 4060)" : "A graphics";
                ev.Category = "GPU driver reset";
                ev.Meaning = who + " driver froze for 2+ seconds and Windows restarted it (the black flash / short freeze).";
                ev.Severity = 1;
            }
            else if (p == "nvlddmkm")
            {
                ev.Category = "NVIDIA driver error";
                ev.Meaning = ev.Id == 153 ? "The RTX 4060 hung and was reset." :
                             "The RTX 4060 driver reported an error (id " + ev.Id + ").";
                ev.Severity = 1;
            }
            else if (p.StartsWith("amdkmd"))
            {
                ev.Category = "AMD driver error";
                ev.Meaning = "The Radeon 780M (built-in graphics) driver reported an error (id " + ev.Id + ").";
                ev.Severity = 1;
            }
            else if (p == "Microsoft-Windows-WHEA-Logger")
            {
                ev.Category = "Hardware error";
                if (ev.Id == 18 || ev.Id == 1)
                {
                    ev.Meaning = "A FATAL hardware error was reported (CPU/memory/PCIe). Repeated ones point at heat, an unstable undervolt, or hardware.";
                    ev.Severity = 2;
                }
                else
                {
                    ev.Meaning = "A hardware error was reported and corrected (often PCIe). A few are harmless; many in a row are worth investigating.";
                    ev.Severity = 1;
                }
            }
            else if (p == "Microsoft-Windows-Resource-Exhaustion-Detector")
            {
                ev.Category = "Out of memory";
                ev.Meaning = "RAM and page file were nearly full; Windows may have closed apps.";
                ev.Severity = 1;
            }
            else if (p == "Microsoft-Windows-Kernel-Power" && ev.Id == 41)
            {
                ev.Category = "Hard freeze / forced off";
                ev.Meaning = "The laptop stopped without shutting down cleanly (freeze you forced off, crash, or power loss). Logged when it started again.";
                ev.Severity = 2;
            }
            else if (p == "EventLog" && ev.Id == 6008)
            {
                ev.Category = "Unexpected shutdown";
                ev.Meaning = ev.Raw;
                ev.Severity = 2;
            }
            else if (ev.Id == 1001 && (p == "BugCheck" || p == "Microsoft-Windows-WER-SystemErrorReporting"))
            {
                ev.Category = "Blue screen";
                string code = BugCheckCode(msg);
                ev.Meaning = "Windows crashed with stop code " + (code ?? "?") + ". " + BugCheckMeaning(code);
                ev.Severity = 2;
            }
            else
            {
                ev.Category = p;
                ev.Meaning = ev.Raw;
            }
        }

        public static string BugCheckCode(string msg)
        {
            var m = Regex.Match(msg ?? "", @"0x[0-9a-fA-F]{8}");
            if (!m.Success) return null;
            uint v;
            if (uint.TryParse(m.Value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v))
                return "0x" + v.ToString("X");
            return m.Value;
        }

        public static string BugCheckMeaning(string code)
        {
            switch (code)
            {
                case "0x116": return "VIDEO_TDR_FAILURE: a graphics driver hung and could not recover. Points at GPU drivers (or GPU heat).";
                case "0x117": return "VIDEO_TDR_TIMEOUT: a graphics driver hung. Points at GPU drivers.";
                case "0x9F": return "DRIVER_POWER_STATE_FAILURE: a driver failed while a device was powering on/off (sleep, or the dGPU waking/sleeping).";
                case "0x124": return "WHEA_UNCORRECTABLE_ERROR: the hardware itself reported a fatal error. Heat, an unstable undervolt, or hardware.";
                case "0x101": return "CLOCK_WATCHDOG_TIMEOUT: a CPU core stopped responding. Very often an undervolt that is too aggressive.";
                case "0x133": return "DPC_WATCHDOG_VIOLATION: a driver took too long. Often storage, Wi-Fi or graphics drivers.";
                case "0x1A": return "MEMORY_MANAGEMENT: memory corruption. Run Windows Memory Diagnostic.";
                case "0x50": return "PAGE_FAULT_IN_NONPAGED_AREA: a driver touched bad memory. Usually a driver bug, sometimes RAM.";
                case "0xA": return "IRQL_NOT_LESS_OR_EQUAL: a driver bug, sometimes unstable RAM/CPU.";
                case "0xD1": return "DRIVER_IRQL_NOT_LESS_OR_EQUAL: a driver bug. The dump file names the driver.";
                case "0x3B": return "SYSTEM_SERVICE_EXCEPTION: usually a driver (graphics drivers are common culprits).";
                case "0x7E": return "SYSTEM_THREAD_EXCEPTION_NOT_HANDLED: usually a driver.";
                case "0xEF": return "CRITICAL_PROCESS_DIED: a core Windows process died. Run sfc /scannow and DISM.";
                default: return "Open the dump in C:\\Windows\\Minidump with WinDbg (!analyze -v) to see which driver.";
            }
        }

        public void Dispose()
        {
            if (watcher != null)
            {
                try { watcher.Enabled = false; watcher.Dispose(); } catch { }
                watcher = null;
            }
        }
    }
}
