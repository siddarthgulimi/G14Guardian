using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace G14Guardian
{
    public class Reading
    {
        public DateTime Time;
        public int CpuTemp = -1;      // °C, -1 = not available
        public int GpuTemp = -1;      // °C, -1 = asleep / not available
        public int CpuFan = -1;       // RPM (approx.)
        public int GpuFan = -1;
        public int CpuLoad = -1;      // %
        public int RamPercent;
        public double RamUsedGb, RamTotalGb;
        public bool OnAC = true;
        public int BatteryPercent = -1;
        public string GpuMode = "?";  // Eco / Standard / Ultimate
        public uint IdleSeconds;

        public const string CsvHeader = "time,cpu_c,gpu_c,cpu_fan_rpm,gpu_fan_rpm,cpu_load,ram_pct,on_ac,battery_pct,gpu_mode";

        public string ToCsv()
        {
            return string.Join(",", new string[] {
                Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                CpuTemp.ToString(), GpuTemp.ToString(), CpuFan.ToString(), GpuFan.ToString(),
                CpuLoad.ToString(), RamPercent.ToString(), OnAC ? "1" : "0", BatteryPercent.ToString(), GpuMode });
        }

        public static Reading FromCsv(string line)
        {
            if (string.IsNullOrEmpty(line) || line.StartsWith("#") || line.StartsWith("time")) return null;
            string[] p = line.Split(',');
            if (p.Length < 10) return null;
            DateTime t;
            if (!DateTime.TryParseExact(p[0], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t)) return null;
            var r = new Reading();
            r.Time = t;
            r.CpuTemp = ToInt(p[1]); r.GpuTemp = ToInt(p[2]); r.CpuFan = ToInt(p[3]); r.GpuFan = ToInt(p[4]);
            r.CpuLoad = ToInt(p[5]); r.RamPercent = ToInt(p[6]); r.OnAC = p[7] == "1"; r.BatteryPercent = ToInt(p[8]);
            r.GpuMode = p[9];
            return r;
        }

        static int ToInt(string s) { int v; return int.TryParse(s, out v) ? v : -1; }

        public string Describe()
        {
            string gb = RamTotalGb > 0 ? string.Format(" ({0:0.0}/{1:0.0} GB)", RamUsedGb, RamTotalGb) : "";
            return string.Format("CPU {0}, GPU {1}, fans {2}/{3}, CPU load {4}%, RAM {5}%{6}, {7}{8}, GPU mode {9}",
                T(CpuTemp), GpuTemp > 0 ? T(GpuTemp) : "asleep/off", Fan(CpuFan), Fan(GpuFan), CpuLoad, RamPercent,
                gb, OnAC ? "plugged in" : "on battery",
                BatteryPercent >= 0 ? " " + BatteryPercent + "%" : "", GpuMode);
        }

        public static string T(int c) { return c > 0 ? c + "°C" : "n/a"; }
        public static string Fan(int rpm) { return rpm < 0 ? "n/a" : (rpm == 0 ? "stopped" : rpm + " rpm"); }
    }

    // Talks to ASUS firmware the same way G-Helper does (the ATKACPI device).
    // Read-only: we only ever call DSTS ("get device status"), never DEVS ("set").
    public class AsusAcpi : IDisposable
    {
        const uint CONTROL_CODE = 0x0022240C;
        const uint DSTS = 0x53545344;

        public const uint Temp_CPU = 0x00120094;
        public const uint Temp_GPU = 0x00120097;
        public const uint Fan_CPU = 0x00110013;
        public const uint Fan_GPU = 0x00110014;
        public const uint GPU_Eco = 0x00090020;
        public const uint GPU_Mux = 0x00090016;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, uint inSize, byte[] outBuf, uint outSize, ref uint returned, IntPtr overlapped);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        IntPtr handle = new IntPtr(-1);
        public bool Available { get { return handle != new IntPtr(-1) && handle != IntPtr.Zero; } }

        public AsusAcpi()
        {
            try
            {
                // GENERIC_READ|GENERIC_WRITE, FILE_SHARE_READ|WRITE, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL
                handle = CreateFile(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            }
            catch { handle = new IntPtr(-1); }
        }

        // Returns int.MinValue when the call fails.
        public int Get(uint deviceId)
        {
            if (!Available) return int.MinValue;
            try
            {
                byte[] args = new byte[8];
                BitConverter.GetBytes(deviceId).CopyTo(args, 0);
                byte[] buf = new byte[8 + args.Length];
                BitConverter.GetBytes(DSTS).CopyTo(buf, 0);
                BitConverter.GetBytes((uint)args.Length).CopyTo(buf, 4);
                Array.Copy(args, 0, buf, 8, args.Length);
                byte[] outBuf = new byte[16];
                uint ret = 0;
                if (!DeviceIoControl(handle, CONTROL_CODE, buf, (uint)buf.Length, outBuf, (uint)outBuf.Length, ref ret, IntPtr.Zero))
                    return int.MinValue;
                return BitConverter.ToInt32(outBuf, 0) - 65536;
            }
            catch { return int.MinValue; }
        }

        public void Dispose()
        {
            if (Available) CloseHandle(handle);
            handle = new IntPtr(-1);
        }
    }

    public class Sensors : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        [DllImport("user32.dll")]
        static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

        readonly AsusAcpi acpi = new AsusAcpi();
        long lastIdle, lastKernel, lastUser;

        public bool AsusAvailable { get { return acpi.Available; } }

        public Reading Read()
        {
            var r = new Reading();
            r.Time = DateTime.Now;

            // Temperatures + fans from ASUS firmware
            int t = acpi.Get(AsusAcpi.Temp_CPU);
            r.CpuTemp = (t > 0 && t < 120) ? t : -1;
            t = acpi.Get(AsusAcpi.Temp_GPU);
            r.GpuTemp = (t > 0 && t < 120) ? t : -1;
            r.CpuFan = FanRpm(acpi.Get(AsusAcpi.Fan_CPU));
            r.GpuFan = FanRpm(acpi.Get(AsusAcpi.Fan_GPU));

            // GPU mode
            int eco = acpi.Get(AsusAcpi.GPU_Eco);
            int mux = acpi.Get(AsusAcpi.GPU_Mux);
            if (eco == 1) r.GpuMode = "Eco";
            else if (mux == 0) r.GpuMode = "Ultimate";
            else if (mux == 1 || eco == 0) r.GpuMode = "Standard";
            else r.GpuMode = "?";

            // CPU load
            long idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                long dIdle = idle - lastIdle, dTotal = (kernel - lastKernel) + (user - lastUser);
                if (lastKernel != 0 && dTotal > 0)
                    r.CpuLoad = (int)Math.Round(100.0 * (dTotal - dIdle) / dTotal);
                lastIdle = idle; lastKernel = kernel; lastUser = user;
            }

            // RAM
            var m = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(m))
            {
                r.RamPercent = (int)m.dwMemoryLoad;
                r.RamTotalGb = m.ullTotalPhys / 1073741824.0;
                r.RamUsedGb = (m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0;
            }

            // Power
            try
            {
                var ps = SystemInformation.PowerStatus;
                r.OnAC = ps.PowerLineStatus != PowerLineStatus.Offline;
                if (ps.BatteryLifePercent >= 0 && ps.BatteryLifePercent <= 1)
                    r.BatteryPercent = (int)Math.Round(ps.BatteryLifePercent * 100);
            }
            catch { }

            // How long since you last touched keyboard/mouse
            var li = new LASTINPUTINFO();
            li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (GetLastInputInfo(ref li))
                r.IdleSeconds = ((uint)Environment.TickCount - li.dwTime) / 1000;

            return r;
        }

        // Firmware reports fan speed in hundreds of RPM.
        static int FanRpm(int raw)
        {
            if (raw == int.MinValue || raw < 0 || raw > 150) return -1;
            return raw * 100;
        }

        // -------- slower, occasional checks --------

        // "Radeon 780M Graphics = 32.0.x | NVIDIA GeForce RTX 4060 Laptop GPU = 32.0.15.x"
        public static string GraphicsDrivers()
        {
            try
            {
                var parts = new List<string>();
                using (var s = new ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController"))
                    foreach (ManagementObject o in s.Get())
                        parts.Add(o["Name"] + " = " + o["DriverVersion"]);
                parts.Sort();
                return string.Join(" | ", parts.ToArray());
            }
            catch { return ""; }
        }

        // Battery wear: full-charge capacity vs. design capacity. Returns -1 if Windows won't say.
        public static int BatteryHealthPercent()
        {
            try
            {
                long full = 0, design = 0;
                using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                    foreach (ManagementObject o in s.Get()) full = Convert.ToInt64(o["FullChargedCapacity"]);
                using (var s = new ManagementObjectSearcher(@"root\wmi", "SELECT DesignedCapacity FROM BatteryStaticData"))
                    foreach (ManagementObject o in s.Get()) design = Convert.ToInt64(o["DesignedCapacity"]);
                if (full > 0 && design > 0) return (int)Math.Round(100.0 * full / design);
            }
            catch { }
            return -1;
        }

        // CPU time used by each process, for the "busy while you were away" check.
        public static Dictionary<int, KeyValuePair<string, double>> ProcessCpuSnapshot()
        {
            var d = new Dictionary<int, KeyValuePair<string, double>>();
            foreach (var p in Process.GetProcesses())
            {
                try { d[p.Id] = new KeyValuePair<string, double>(p.ProcessName, p.TotalProcessorTime.TotalMilliseconds); }
                catch { }
                finally { p.Dispose(); }
            }
            return d;
        }

        public static string TopMemoryApps(int n)
        {
            var list = new List<KeyValuePair<string, long>>();
            foreach (var p in Process.GetProcesses())
            {
                try { list.Add(new KeyValuePair<string, long>(p.ProcessName, p.WorkingSet64)); }
                catch { }
                finally { p.Dispose(); }
            }
            // Group by name so 30 Brave/Discord helper processes count as one app
            var grouped = list.GroupBy(x => x.Key)
                              .Select(g => new KeyValuePair<string, long>(g.Key, g.Sum(x => x.Value)))
                              .OrderByDescending(x => x.Value).Take(n)
                              .Select(x => string.Format("{0} ({1:0.0} GB)", x.Key, x.Value / 1073741824.0));
            return string.Join(", ", grouped.ToArray());
        }

        public void Dispose() { acpi.Dispose(); }
    }
}
