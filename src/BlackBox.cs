using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace G14Guardian
{
    // Like a plane's flight recorder: every reading goes to disk immediately (write-through),
    // so after a hard freeze we can see what the laptop was doing in its last minutes.
    public class BlackBox : IDisposable
    {
        public readonly DateTime SessionStart = DateTime.Now;
        readonly List<Reading> history = new List<Reading>();   // last 30 minutes in memory
        const int HistoryMinutes = 30;

        StreamWriter csv;
        string csvDay = "";
        readonly object gate = new object();

        public string LatestCrashReport = "";
        public DateTime LatestCrashTime = DateTime.MinValue;

        public void Record(Reading r)
        {
            lock (gate)
            {
                history.Add(r);
                DateTime cut = r.Time.AddMinutes(-HistoryMinutes);
                int drop = 0;
                while (drop < history.Count && history[drop].Time < cut) drop++;
                if (drop > 0) history.RemoveRange(0, drop);
            }
            try
            {
                string day = r.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (csv == null || day != csvDay)
                {
                    if (csv != null) csv.Dispose();
                    string path = Path.Combine(Settings.LogDir, "sensors-" + day + ".csv");
                    bool isNew = !File.Exists(path);
                    var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough);
                    csv = new StreamWriter(fs, new UTF8Encoding(false));
                    csv.AutoFlush = true;
                    if (isNew) csv.WriteLine(Reading.CsvHeader);
                    if (csvDay == "") csv.WriteLine("#session-start," + SessionStart.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    csvDay = day;
                }
                csv.WriteLine(r.ToCsv());
            }
            catch (Exception ex) { App.LogError("Could not write sensor log", ex); }
        }

        public List<Reading> History(int minutes)
        {
            lock (gate)
            {
                if (history.Count == 0) return new List<Reading>();
                DateTime cut = history[history.Count - 1].Time.AddMinutes(-minutes);
                return history.Where(h => h.Time >= cut).ToList();
            }
        }

        public void LogEvent(string line)
        {
            try
            {
                File.AppendAllText(Path.Combine(Settings.LogDir, "events.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line + "\r\n");
            }
            catch { }
        }

        public static void CleanOldLogs(int keepDays)
        {
            try
            {
                foreach (var f in Directory.GetFiles(Settings.LogDir, "sensors-*.csv"))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-keepDays)) File.Delete(f);
                foreach (var f in Directory.GetFiles(Settings.LogDir, "freeze-*.txt"))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-60)) File.Delete(f);
            }
            catch { }
        }

        // Readings recorded before this session started (i.e. the last moments of the previous session).
        public List<Reading> PreviousSessionTail(int minutes)
        {
            var all = new List<Reading>();
            try
            {
                for (int back = 2; back >= 0; back--)
                {
                    string day = SessionStart.AddDays(-back).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    string path = Path.Combine(Settings.LogDir, "sensors-" + day + ".csv");
                    if (!File.Exists(path)) continue;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var sr = new StreamReader(fs))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            var r = Reading.FromCsv(line);
                            if (r != null && r.Time < SessionStart.AddSeconds(-5)) all.Add(r);
                        }
                    }
                }
            }
            catch (Exception ex) { App.LogError("Could not read old sensor logs", ex); }
            if (all.Count == 0) return all;
            DateTime last = all[all.Count - 1].Time;
            return all.Where(r => r.Time >= last.AddMinutes(-minutes)).ToList();
        }

        // ------------------------------------------------------------------
        // The "what happened before my laptop froze" report.
        public string BuildFreezeReport(List<SysEvent> crashMarkers, Settings s)
        {
            var sb = new StringBuilder();
            var tail = PreviousSessionTail(10);
            SysEvent bsod = crashMarkers.FirstOrDefault(e => e.Category == "Blue screen");
            DateTime bootTime = crashMarkers.Max(e => e.Time);

            sb.AppendLine("WHAT HAPPENED BEFORE THE LAST FREEZE / CRASH");
            sb.AppendLine("Report made " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine(new string('=', 60));
            sb.AppendLine();
            sb.AppendLine(bsod != null ? "Type: BLUE SCREEN. " + bsod.Meaning
                                       : "Type: hard freeze / forced restart (no blue screen recorded).");

            var verdicts = new List<string>();
            var det = new StringBuilder();

            if (tail.Count == 0)
            {
                det.AppendLine();
                det.AppendLine("No sensor data from before the freeze. G14 Guardian probably wasn't running yet,");
                det.AppendLine("so the next freeze will give a much better report.");
            }
            else
            {
                Reading last = tail[tail.Count - 1];
                DateTime start = tail[0].Time;
                var last2 = tail.Where(r => r.Time >= last.Time.AddMinutes(-2)).ToList();
                int maxCpu = tail.Max(r => r.CpuTemp), maxGpu = tail.Max(r => r.GpuTemp);
                int maxCpu2 = last2.Max(r => r.CpuTemp), maxGpu2 = last2.Max(r => r.GpuTemp);
                int maxRam = tail.Max(r => r.RamPercent);
                var loads = tail.Where(r => r.CpuLoad >= 0).Select(r => r.CpuLoad).ToList();
                double avgLoad = loads.Count > 0 ? loads.Average() : -1;
                var modes = tail.Select(r => r.GpuMode).Distinct().ToList();
                var power = tail.Select(r => r.OnAC).Distinct().ToList();

                det.AppendLine();
                det.AppendLine("Last sign of life: " + last.Time.ToString("yyyy-MM-dd HH:mm:ss"));
                det.AppendLine("Windows started again: " + bootTime.ToString("yyyy-MM-dd HH:mm:ss") +
                              "  (" + Gap(bootTime - last.Time) + " later)");
                det.AppendLine();
                det.AppendLine("Final reading:  " + last.Describe());
                det.AppendLine(string.Format("Last {0:0} min:    CPU max {1}, GPU max {2}, RAM max {3}%, average CPU load {4:0}%",
                    (last.Time - start).TotalMinutes, Reading.T(maxCpu), Reading.T(maxGpu), maxRam, avgLoad));
                det.AppendLine("Last 2 min:     CPU max " + Reading.T(maxCpu2) + ", GPU max " + Reading.T(maxGpu2));
                if (modes.Count > 1) det.AppendLine("GPU mode changed during this time: " + string.Join(" -> ", modes.ToArray()));
                if (power.Count > 1) det.AppendLine("Charger was plugged in / unplugged during this time.");

                det.AppendLine();
                det.AppendLine("Minute by minute (max CPU / max GPU / max RAM / avg load):");
                foreach (var g in tail.GroupBy(r => new DateTime(r.Time.Year, r.Time.Month, r.Time.Day, r.Time.Hour, r.Time.Minute, 0)))
                {
                    var gl = g.Where(r => r.CpuLoad >= 0).Select(r => r.CpuLoad).ToList();
                    det.AppendLine(string.Format("  {0:HH:mm}  {1,6} {2,6}  RAM {3,3}%  load {4,3:0}%  {5}",
                        g.Key, Reading.T(g.Max(r => r.CpuTemp)), Reading.T(g.Max(r => r.GpuTemp)),
                        g.Max(r => r.RamPercent), gl.Count > 0 ? gl.Average() : 0, g.Last().GpuMode));
                }

                if (maxCpu2 >= s.CpuHot || maxGpu2 >= s.GpuHot)
                    verdicts.Add("HEAT: it was running at its limit in the final 2 minutes. Heat is a strong suspect.");
                else if (maxCpu >= s.CpuWarn || maxGpu >= s.GpuWarn)
                    verdicts.Add("Warm but not at the limit. Heat may have contributed but probably isn't the whole story.");
                if (maxRam >= 95)
                    verdicts.Add("MEMORY: RAM was almost full. Close background apps (browser, Discord) while gaming.");
                if (modes.Count > 1)
                    verdicts.Add("GPU MODE CHANGED just before the freeze. The iGPU/dGPU handoff is a suspect.");
                if (power.Count > 1)
                    verdicts.Add("The charger was plugged/unplugged shortly before. Power-state changes wake/sleep the RTX 4060.");

                // Windows events in the 30 minutes before the last reading
                var before = EventWatch.Recent(7, 300)
                    .Where(e => e.Time <= last.Time.AddMinutes(1) && e.Time >= last.Time.AddMinutes(-30)
                             && e.Category != "Hard freeze / forced off" && e.Category != "Unexpected shutdown")
                    .OrderBy(e => e.Time).ToList();
                det.AppendLine();
                det.AppendLine("Windows errors in the 30 minutes before:");
                if (before.Count == 0) det.AppendLine("  none");
                foreach (var e in before) det.AppendLine("  " + e);

                if (before.Any(e => e.Category.Contains("driver")))
                    verdicts.Add("GRAPHICS DRIVER errors came first. Do the clean DDU driver reinstall and block Windows Update driver swaps.");
                if (before.Any(e => e.Category == "Hardware error"))
                    verdicts.Add("HARDWARE errors (WHEA) came first. If you undervolt, undo it. If they keep happening, get it checked by ASUS.");
            }

            if (bsod != null)
            {
                string code = EventWatch.BugCheckCode(bsod.Raw);
                if (code == "0x101" || code == "0x124") verdicts.Add("The stop code points at CPU/hardware stability (undervolt, heat, or hardware).");
                if (code == "0x116" || code == "0x117" || code == "0x9F") verdicts.Add("The stop code points at the graphics drivers / dGPU power switching.");
            }

            if (verdicts.Count == 0 && tail.Count > 0)
                verdicts.Add("Normal temperatures and nothing logged first: a sudden hard lock. That pattern leans toward drivers " +
                             "hanging the whole system, firmware, or hardware rather than heat. Note what you were doing when it happened.");

            sb.AppendLine();
            sb.AppendLine("LIKELY CAUSES");
            foreach (var v in verdicts) sb.AppendLine("  - " + v);
            if (verdicts.Count == 0) sb.AppendLine("  - Not enough data yet.");
            sb.AppendLine();
            sb.AppendLine("DETAILS");
            sb.Append(det.ToString());
            sb.AppendLine();
            sb.AppendLine("Windows' own record:");
            foreach (var e in crashMarkers) sb.AppendLine("  " + e);

            string report = sb.ToString();
            try
            {
                File.WriteAllText(Path.Combine(Settings.LogDir, "freeze-" + bootTime.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".txt"), report);
            }
            catch { }
            LatestCrashReport = report;
            LatestCrashTime = bootTime;
            return report;
        }

        public static string LoadNewestFreezeReport()
        {
            try
            {
                var f = Directory.GetFiles(Settings.LogDir, "freeze-*.txt").OrderByDescending(x => x).FirstOrDefault();
                return f == null ? "" : File.ReadAllText(f);
            }
            catch { return ""; }
        }

        static string Gap(TimeSpan t)
        {
            if (t.TotalSeconds < 0) return "?";
            if (t.TotalMinutes < 1) return (int)t.TotalSeconds + " s";
            if (t.TotalHours < 1) return (int)t.TotalMinutes + " min";
            return t.TotalHours.ToString("0.0") + " h";
        }

        public void Dispose()
        {
            if (csv != null) { try { csv.Dispose(); } catch { } csv = null; }
        }
    }
}
