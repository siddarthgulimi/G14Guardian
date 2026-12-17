using System;
using System.Collections.Generic;
using System.Linq;

namespace G14Guardian
{
    public class Alert
    {
        public string Key;       // used for cooldown, e.g. "cpu-hot"
        public string Title;
        public string Text;
        public int Severity;     // 0 info, 1 warning, 2 serious
        public Alert(string key, string title, string text, int severity) { Key = key; Title = title; Text = text; Severity = severity; }
    }

    // Turns raw readings into "your laptop is telling you something" moments.
    public class Rules
    {
        Settings s;
        readonly Dictionary<string, DateTime> lastFired = new Dictionary<string, DateTime>();
        public DateTime PausedUntil = DateTime.MinValue;

        double cpuHotSec, gpuHotSec, warmSec, coolSec, fanStoppedSec, ramHighSec;
        string lastMode = null;
        bool warnedUltimateBattery;

        // busy-while-idle detector
        double idleBusySec;
        Dictionary<int, KeyValuePair<string, double>> cpuSnapshot;
        DateTime snapshotTime;

        public string Status = "Starting...";
        public int StatusLevel;    // 0 good, 1 warm, 2 hot

        public Rules(Settings settings) { s = settings; }
        public void Update(Settings settings) { s = settings; }

        public List<Alert> Evaluate(Reading r, double dt)
        {
            var alerts = new List<Alert>();

            bool cpuHot = r.CpuTemp >= s.CpuHot, gpuHot = r.GpuTemp >= s.GpuHot;
            bool warm = r.CpuTemp >= s.CpuWarn || r.GpuTemp >= s.GpuWarn;

            cpuHotSec = cpuHot ? cpuHotSec + dt : 0;
            gpuHotSec = gpuHot ? gpuHotSec + dt : 0;

            // Heat soak: how long it has been warm without a real breather
            if (warm) { warmSec += dt; coolSec = 0; }
            else
            {
                coolSec += dt;
                if (coolSec >= 90) warmSec = 0;   // 90 s of cooler running counts as a break
            }

            if (cpuHotSec >= s.HotSeconds)
                alerts.Add(new Alert("cpu-hot", "CPU is at its limit (" + r.CpuTemp + "°C)",
                    "It's been above " + s.CpuHot + "°C for " + (int)cpuHotSec + "s. Lift the back for airflow, switch G-Helper to Balanced, or cap your FPS.", 2));
            if (gpuHotSec >= s.HotSeconds)
                alerts.Add(new Alert("gpu-hot", "RTX 4060 is very hot (" + r.GpuTemp + "°C)",
                    "Above " + s.GpuHot + "°C for " + (int)gpuHotSec + "s. Cap the frame rate (e.g. 120) or lower graphics settings.", 2));
            if (warmSec >= s.BreakMinutes * 60)
            {
                alerts.Add(new Alert("break", "Good moment for a breather",
                    "It's been running warm for " + (int)(warmSec / 60) + " minutes. Pause in a menu for 2-3 minutes and let the fans catch up.", 1));
                warmSec = 0;
            }

            // Fans should be spinning when it's this hot
            fanStoppedSec = (r.CpuTemp >= 85 && r.CpuFan == 0) ? fanStoppedSec + dt : 0;
            if (fanStoppedSec >= 30)
                alerts.Add(new Alert("fan-stopped", "Fans aren't spinning",
                    "CPU is " + r.CpuTemp + "°C but the fan reads 0 rpm. Check your G-Helper fan curve; if it persists, the fan may need service.", 2));

            // RAM
            ramHighSec = r.RamPercent >= s.RamWarnPercent ? ramHighSec + dt : 0;
            if (ramHighSec >= 30)
                alerts.Add(new Alert("ram", "RAM almost full (" + r.RamPercent + "%)",
                    "Biggest users: " + Sensors.TopMemoryApps(3) + ". Close what you don't need before it starts stuttering.", 1));

            // GPU mode changes and Ultimate on battery
            if (lastMode != null && r.GpuMode != lastMode && r.GpuMode != "?" && lastMode != "?")
                alerts.Add(new Alert("mode-" + r.GpuMode, "GPU mode: " + lastMode + " -> " + r.GpuMode, "Logged so it can be matched against any freeze.", 0));
            lastMode = r.GpuMode;

            if (r.OnAC) warnedUltimateBattery = false;
            if (s.WarnUltimateOnBattery && !r.OnAC && r.GpuMode == "Ultimate" && !warnedUltimateBattery)
            {
                warnedUltimateBattery = true;
                alerts.Add(new Alert("ultimate-batt", "Ultimate mode on battery",
                    "The RTX 4060 stays on in Ultimate and drains the battery fast. Switch to Standard/Optimized in G-Helper (needs a restart).", 1));
            }

            // Busy while you're away (miners and other hidden background load show up here)
            if (s.WatchBusyWhileIdle) CheckIdleBusy(r, dt, alerts);

            // Overall status line
            if (cpuHot || gpuHot) { StatusLevel = 2; Status = "Running HOT"; }
            else if (warm) { StatusLevel = 1; Status = warmSec >= 60 ? "Warm for " + (int)(warmSec / 60) + " min" : "Warm"; }
            else { StatusLevel = 0; Status = "All good"; }

            // Cooldowns and pause
            var result = new List<Alert>();
            foreach (var a in alerts)
            {
                if (a.Severity < 2 && DateTime.Now < PausedUntil) continue;
                DateTime last;
                if (lastFired.TryGetValue(a.Key, out last) && (DateTime.Now - last).TotalMinutes < s.AlertCooldownMinutes) continue;
                lastFired[a.Key] = DateTime.Now;
                result.Add(a);
            }
            return result;
        }

        void CheckIdleBusy(Reading r, double dt, List<Alert> alerts)
        {
            bool idle = r.IdleSeconds >= 300;
            idleBusySec = (idle && r.CpuLoad >= 35) ? idleBusySec + dt : 0;

            if (idleBusySec >= 120 && cpuSnapshot == null)
            {
                cpuSnapshot = Sensors.ProcessCpuSnapshot();
                snapshotTime = DateTime.Now;
            }
            else if (cpuSnapshot != null && (DateTime.Now - snapshotTime).TotalSeconds >= 10)
            {
                var now = Sensors.ProcessCpuSnapshot();
                double wall = (DateTime.Now - snapshotTime).TotalMilliseconds * Environment.ProcessorCount;
                var top = now.Where(kv => cpuSnapshot.ContainsKey(kv.Key) && kv.Value.Key != "Idle")
                             .Select(kv => new KeyValuePair<string, double>(kv.Value.Key, kv.Value.Value - cpuSnapshot[kv.Key].Value))
                             .GroupBy(x => x.Key)
                             .Select(g => new KeyValuePair<string, double>(g.Key, g.Sum(x => x.Value)))
                             .OrderByDescending(x => x.Value).Take(3)
                             .Where(x => x.Value / wall > 0.03)
                             .Select(x => string.Format("{0} ({1:0}%)", x.Key, 100 * x.Value / wall)).ToList();
                cpuSnapshot = null;
                idleBusySec = 0;
                if (top.Count > 0)
                    alerts.Add(new Alert("idle-busy", "Busy while you were away",
                        "CPU at " + r.CpuLoad + "% with nobody using the laptop. Top: " + string.Join(", ", top.ToArray()) +
                        ". If you don't recognise one, run a Defender Offline scan.", 1));
            }
            if (!idle) cpuSnapshot = null;
        }
    }
}
