using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;

namespace CoreGlow
{
    // Running average / max of one value.
    public class Stat
    {
        public double Sum, Max;
        public long N;

        public void Add(double? v)
        {
            if (!v.HasValue || double.IsNaN(v.Value)) return;
            Max = N == 0 ? v.Value : Math.Max(Max, v.Value);
            Sum += v.Value;
            N++;
        }

        public void Merge(Stat o)
        {
            if (o.N == 0) return;
            Max = N == 0 ? o.Max : Math.Max(Max, o.Max);
            Sum += o.Sum;
            N += o.N;
        }

        public double? Avg { get { return N > 0 ? (double?)(Sum / N) : null; } }
        public double? Peak { get { return N > 0 ? (double?)Max : null; } }
    }

    // One hour (or, merged, any longer period) of history.
    public class HourRec
    {
        public DateTime Hour;
        public double Secs, Wh, WhCpu, WhGpu, WhRest, WhMon, MaxW;
        public long PingLost;
        public readonly Stat CpuLoad = new Stat(), CpuTemp = new Stat(), GpuLoad = new Stat(), GpuTemp = new Stat(),
                             Ram = new Stat(), Vram = new Stat(), Ping = new Stat(), DiskRead = new Stat(), DiskWrite = new Stat();

        public static readonly string[] StatNames =
            { "cpu_load", "cpu_temp", "gpu_load", "gpu_temp", "ram", "vram", "ping", "disk_read", "disk_write" };
        Stat[] Stats { get { return new[] { CpuLoad, CpuTemp, GpuLoad, GpuTemp, Ram, Vram, Ping, DiskRead, DiskWrite }; } }

        public double Cost { get { return Power.Cost(Wh); } }
        public double? AvgW { get { return Secs > 0 ? (double?)(Wh * 3600 / Secs) : null; } }
        public double? LostPct
        {
            get { long n = Ping.N + PingLost; return n > 0 ? (double?)(100.0 * PingLost / n) : null; }
        }

        public void Merge(HourRec o)
        {
            Secs += o.Secs; Wh += o.Wh; WhCpu += o.WhCpu; WhGpu += o.WhGpu; WhRest += o.WhRest; WhMon += o.WhMon;
            MaxW = Math.Max(MaxW, o.MaxW);
            PingLost += o.PingLost;
            var a = Stats; var b = o.Stats;
            for (int i = 0; i < a.Length; i++) a[i].Merge(b[i]);
        }

        // ---- CSV: one line per hour, columns found by name -------------------------------

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string TimeFormat = "yyyy-MM-dd HH:mm";

        public static string CsvHeader()
        {
            var cols = new List<string> { "hour", "secs", "wh", "wh_cpu", "wh_gpu", "wh_rest", "wh_mon", "max_w", "ping_lost" };
            foreach (var n in StatNames) { cols.Add(n + "_avg"); cols.Add(n + "_max"); cols.Add(n + "_n"); }
            return string.Join(",", cols);
        }

        public string ToCsv()
        {
            var v = new List<string>
            {
                Hour.ToString(TimeFormat, Inv), F(Secs), F(Wh), F(WhCpu), F(WhGpu), F(WhRest), F(WhMon), F(MaxW),
                PingLost.ToString(Inv),
            };
            foreach (var s in Stats)
            {
                v.Add(s.N > 0 ? F(s.Sum / s.N) : "");
                v.Add(s.N > 0 ? F(s.Max) : "");
                v.Add(s.N.ToString(Inv));
            }
            return string.Join(",", v);
        }

        static string F(double d) { return Math.Round(d, 3).ToString("0.###", Inv); }

        /// null when the line is unusable.
        public static HourRec FromCsv(string[] header, string line)
        {
            var parts = line.Split(',');
            Func<string, string> get = name =>
            {
                int i = Array.IndexOf(header, name);
                return i >= 0 && i < parts.Length ? parts[i] : "";
            };
            DateTime hour;
            if (!DateTime.TryParseExact(get("hour"), TimeFormat, Inv, DateTimeStyles.None, out hour)) return null;
            var r = new HourRec { Hour = hour };
            r.Secs = D(get("secs")); r.Wh = D(get("wh")); r.WhCpu = D(get("wh_cpu")); r.WhGpu = D(get("wh_gpu"));
            r.WhRest = D(get("wh_rest")); r.WhMon = D(get("wh_mon")); r.MaxW = D(get("max_w"));
            r.PingLost = (long)D(get("ping_lost"));
            var stats = r.Stats;
            for (int i = 0; i < StatNames.Length; i++)
            {
                long n = (long)D(get(StatNames[i] + "_n"));
                if (n <= 0) continue;
                stats[i].N = n;
                stats[i].Sum = D(get(StatNames[i] + "_avg")) * n;
                stats[i].Max = D(get(StatNames[i] + "_max"));
            }
            return r;
        }

        static double D(string s)
        {
            double d;
            return double.TryParse(s, NumberStyles.Float, Inv, out d) ? d : 0;
        }
    }

    // Records every reading into hourly totals; one CSV per month in %APPDATA%\CoreGlow\history.
    // The card's "this month" cost is simply the current month's file, so it starts at 0 on the 1st.
    public class Recorder
    {
        const double SaveEverySeconds = 60, MaxStepSeconds = 5, MonitorRefreshSeconds = 30;

        readonly string dir;
        readonly bool demo;
        readonly PingMonitor ping;
        readonly object gate = new object();
        readonly Dictionary<DateTime, List<HourRec>> pastMonths = new Dictionary<DateTime, List<HourRec>>();
        Dictionary<DateTime, HourRec> cur = new Dictionary<DateTime, HourRec>();
        DateTime curMonth, lastSample, lastSave, lastMonitors;
        bool dirty;
        PowerBreakdown last;

        // Machine facts (read once / every 30 s on the sensor thread).
        int ramSticks = Power.RamSticksDefault;
        bool ddr5;
        List<string> monitors = new List<string>();

        public Recorder(string dir, PingMonitor ping, bool demo)
        {
            this.dir = dir;
            this.ping = ping;
            this.demo = demo;
            var now = DateTime.Now;
            curMonth = new DateTime(now.Year, now.Month, 1);
            if (demo) FillDemo(now);
            else foreach (var r in LoadMonth(curMonth)) cur[r.Hour] = r;
            lastSave = now;
        }

        bool inited;

        void Init()
        {
            if (demo) { monitors = new List<string> { "VA27AQ", "240V5" }; return; }
            Machine.Memory(ref ramSticks, ref ddr5);
            Log.Info(string.Format("Power model: {0} RAM sticks, ddr5={1}", ramSticks, ddr5));
        }

        /// Latest estimate (watts by part), null before the first reading.
        public PowerBreakdown Last { get { lock (gate) return last; } }

        public double MonthWh()
        {
            lock (gate) return cur.Values.Sum(r => r.Wh);
        }

        /// Hours in [from, to), oldest first.
        public List<HourRec> Range(DateTime from, DateTime to)
        {
            var result = new List<HourRec>();
            lock (gate)
            {
                for (var m = new DateTime(from.Year, from.Month, 1); m < to; m = m.AddMonths(1))
                {
                    IEnumerable<HourRec> src;
                    if (m == curMonth) src = cur.Values.Select(Copy);
                    else
                    {
                        List<HourRec> list;
                        if (!pastMonths.TryGetValue(m, out list)) pastMonths[m] = list = demo ? new List<HourRec>() : LoadMonth(m);
                        src = list;
                    }
                    result.AddRange(src.Where(r => r.Hour >= from && r.Hour < to));
                }
            }
            return result.OrderBy(r => r.Hour).ToList();
        }

        static HourRec Copy(HourRec r)
        {
            var c = new HourRec { Hour = r.Hour };
            c.Merge(r);
            return c;
        }

        /// One reading (sensor thread, about once a second).
        public void Add(Snapshot s)
        {
            var now = DateTime.Now;
            if (!inited) { inited = true; Init(); }
            if (!demo && (now - lastMonitors).TotalSeconds >= MonitorRefreshSeconds)
            {
                var found = Machine.Monitors();
                if (found.Count == 0)                             // WMI failed: one unknown model per screen
                    found = Enumerable.Repeat("", System.Windows.Forms.Screen.AllScreens.Length).ToList();
                monitors = found;
                lastMonitors = now;
            }
            bool hasPing;
            double? pingMs = ping.Latest(out hasPing);
            var input = new PowerInput
            {
                CpuW = s.CpuPower, GpuW = s.GpuPower, CpuLoad = s.CpuLoad, GpuLoad = s.GpuLoad, CpuTemp = s.CpuTemp,
                FanCooler = s.FanCooler, FanCase = s.FanCase, DiskActive = s.DiskActive,
                RamSticks = ramSticks, Ddr5 = ddr5, DisplaysOn = Displays.On,
                Monitors = monitors.Count, MonitorsW = monitors.Sum(m => Power.MonitorWatts(m)),
            };
            var b = Power.Estimate(input);

            lock (gate)
            {
                double dt = lastSample == DateTime.MinValue ? 1 : (now - lastSample).TotalSeconds;
                if (dt <= 0 || dt > MaxStepSeconds) dt = 1;      // after sleep / clock change: count one tick
                lastSample = now;
                last = b;

                var month = new DateTime(now.Year, now.Month, 1);
                if (month != curMonth) SwitchMonth(month);
                var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
                HourRec r;
                if (!cur.TryGetValue(hour, out r)) cur[hour] = r = new HourRec { Hour = hour };
                AddSample(r, s, b, dt, pingMs, hasPing);
                dirty = true;
                if ((now - lastSave).TotalSeconds >= SaveEverySeconds) SaveLocked(now);
            }
        }

        public static void AddSample(HourRec r, Snapshot s, PowerBreakdown b, double dt, double? pingMs, bool hasPing)
        {
            double h = dt / 3600;
            r.Secs += dt;
            r.Wh += b.Wall * h;
            r.WhCpu += b.Cpu * h;
            r.WhGpu += b.Gpu * h;
            r.WhRest += b.Rest * h;
            r.WhMon += b.Monitors * h;
            r.MaxW = Math.Max(r.MaxW, b.Wall);
            r.CpuLoad.Add(s.CpuLoad.HasValue ? (double?)Fmt.Clamp(s.CpuLoad.Value) : null);
            r.CpuTemp.Add(s.CpuTemp);
            r.GpuLoad.Add(s.GpuLoad.HasValue ? (double?)Fmt.Clamp(s.GpuLoad.Value) : null);
            r.GpuTemp.Add(s.GpuTemp);
            r.Ram.Add(s.RamUsed);
            r.Vram.Add(s.VramUsed);
            r.DiskRead.Add(s.DiskRead);
            r.DiskWrite.Add(s.DiskWrite);
            if (hasPing)
            {
                if (pingMs.HasValue) r.Ping.Add(pingMs);
                else r.PingLost++;
            }
        }

        public void Flush()
        {
            lock (gate) SaveLocked(DateTime.Now);
        }

        void SwitchMonth(DateTime month)
        {
            SaveLocked(DateTime.Now);
            if (!demo) pastMonths[curMonth] = cur.Values.OrderBy(r => r.Hour).ToList();
            curMonth = month;
            cur = new Dictionary<DateTime, HourRec>();
            if (!demo) foreach (var r in LoadMonth(month)) cur[r.Hour] = r;
            pastMonths.Remove(month);
        }

        string MonthPath(DateTime m) { return Path.Combine(dir, m.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".csv"); }

        void SaveLocked(DateTime now)
        {
            lastSave = now;
            if (demo || !dirty) return;
            try
            {
                Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                sb.AppendLine(HourRec.CsvHeader());
                foreach (var r in cur.Values.OrderBy(x => x.Hour)) sb.AppendLine(r.ToCsv());
                string path = MonthPath(curMonth), tmp = path + ".tmp";
                File.WriteAllText(tmp, sb.ToString());
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
                dirty = false;
            }
            catch (Exception ex)
            {
                Log.Error("Cannot save history", ex);
            }
        }

        List<HourRec> LoadMonth(DateTime m)
        {
            return Load(MonthPath(m));
        }

        public static List<HourRec> Load(string path)
        {
            var list = new List<HourRec>();
            try
            {
                if (!File.Exists(path)) return list;
                var lines = File.ReadAllLines(path);
                if (lines.Length == 0) return list;
                var header = lines[0].Split(',');
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].Trim() == "") continue;
                    var r = HourRec.FromCsv(header, lines[i]);
                    if (r != null) list.Add(r);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Cannot read history " + path, ex);
            }
            return list;
        }

        // --demo: about 13 months of made-up evenings and weekends, never written to disk.
        void FillDemo(DateTime now)
        {
            var rnd = new Random(7);
            var start = new DateTime(now.Year - 1, now.Month, 1);
            for (var h = start; h < new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0); h = h.AddHours(1))
            {
                bool weekend = h.DayOfWeek == DayOfWeek.Saturday || h.DayOfWeek == DayOfWeek.Sunday;
                bool on = (h.Hour >= 19 && h.Hour <= 23) || (weekend && h.Hour >= 9) || (h.Hour >= 8 && h.Hour < 18 && rnd.NextDouble() < 0.3);
                if (!on || rnd.NextDouble() < 0.12) continue;
                bool game = rnd.NextDouble() < (h.Hour >= 20 ? 0.6 : 0.25);
                var r = new HourRec { Hour = h };
                var s = new Snapshot();
                for (int i = 0; i < 60; i++)
                {
                    double g = game ? 0.7 + 0.3 * rnd.NextDouble() : 0.1 * rnd.NextDouble();
                    s.CpuLoad = (game ? 45 : 8) + 25 * rnd.NextDouble();
                    s.CpuTemp = (game ? 62 : 40) + 12 * rnd.NextDouble();
                    s.GpuLoad = g * 100;
                    s.GpuTemp = 38 + 32 * g + 4 * rnd.NextDouble();
                    s.RamUsed = (game ? 14 : 9) + 3 * rnd.NextDouble();
                    s.VramUsed = (game ? 6 : 1.5) + rnd.NextDouble();
                    s.DiskRead = rnd.NextDouble() < 0.1 ? 300 * rnd.NextDouble() : 2 * rnd.NextDouble();
                    s.DiskWrite = rnd.NextDouble() < 0.05 ? 150 * rnd.NextDouble() : rnd.NextDouble();
                    var b = Power.Estimate(new PowerInput
                    {
                        CpuW = 20 + s.CpuLoad.Value * 1.1, GpuW = 25 + 190 * g, CpuLoad = s.CpuLoad, CpuTemp = s.CpuTemp,
                        Monitors = 2, MonitorsW = 42,
                    });
                    double? p = rnd.NextDouble() < 0.01 ? null : (double?)(18 + 15 * rnd.NextDouble() * rnd.NextDouble());
                    AddSample(r, s, b, 60, p, true);
                }
                var m = new DateTime(h.Year, h.Month, 1);
                if (m == curMonth) cur[h] = r;
                else
                {
                    List<HourRec> list;
                    if (!pastMonths.TryGetValue(m, out list)) pastMonths[m] = list = new List<HourRec>();
                    list.Add(r);
                }
            }
        }
    }

    // Whether Windows has the screens on (set by the widget from power notifications).
    public static class Displays
    {
        public static volatile bool On = true;
    }

    // Hardware facts from WMI.
    static class Machine
    {
        /// Number of RAM sticks and whether they are DDR5 (SMBIOS memory type 34/35).
        public static void Memory(ref int sticks, ref bool ddr5)
        {
            try
            {
                using (var q = new ManagementObjectSearcher("SELECT SMBIOSMemoryType FROM Win32_PhysicalMemory"))
                {
                    int n = 0;
                    bool five = false;
                    foreach (ManagementObject o in q.Get())
                    {
                        n++;
                        object t = o["SMBIOSMemoryType"];
                        if (t != null && (Convert.ToInt32(t) == 34 || Convert.ToInt32(t) == 35)) five = true;
                    }
                    if (n > 0) { sticks = n; ddr5 = five; }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Cannot read RAM info", ex);
            }
        }

        /// Model names of the connected monitors ("VA27AQ", "PHL 240V5", ...).
        public static List<string> Monitors()
        {
            var list = new List<string>();
            try
            {
                using (var q = new ManagementObjectSearcher(@"root\wmi", "SELECT UserFriendlyName, Active FROM WmiMonitorID"))
                    foreach (ManagementObject o in q.Get())
                    {
                        if (o["Active"] is bool && !(bool)o["Active"]) continue;
                        var chars = o["UserFriendlyName"] as ushort[];
                        string name = chars == null ? "" : new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray());
                        list.Add(name.Trim());
                    }
            }
            catch (Exception ex)
            {
                Log.Error("Cannot list monitors", ex);
            }
            return list;
        }
    }
}
