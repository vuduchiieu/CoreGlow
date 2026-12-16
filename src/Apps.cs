// Per-app usage: which programs used the CPU, GPU, RAM, disk and network, kept per hour.
//
// Every 10 s (AppMonitor thread):
//   CPU, RAM, disk  one NtQuerySystemInformation call for every process: CPU time, private working
//                   set and, with Admin, the kernel's per-process disk byte counters (without Admin:
//                   all file I/O of the process)
//   GPU             "GPU Engine" performance counters: running time per process and engine; a
//                   process counts its busiest engine (like Task Manager)
//   network         a real-time ETW session on Microsoft-Windows-Kernel-Network: TCP / UDP bytes
//                   per process, loopback ignored (needs Admin)
// Processes are grouped by program, named by the exe's description ("Google Chrome" for all
// chrome.exe). Storage: history\apps-YYYY-MM.csv gets one block per hour (all processes "#" plus
// the heaviest apps of each metric), appended when the hour ends; the running hour is kept in
// history\apps-now.csv, rewritten every 5 minutes (a few KB).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CoreGlow
{
    public enum AppMetric { Cpu, Gpu, Ram, Disk, Net }

    // One app's usage over some time.
    public class AppStat
    {
        public double Secs;                 // seconds the app was running (for "#": seconds measured)
        public double Cpu, Gpu;             // CPU seconds (all cores), GPU seconds (busiest engine)
        public double Ram, RamMax;          // GB x seconds (private working set), highest GB
        public double DiskR, DiskW, NetR, NetS;   // bytes

        public void Merge(AppStat o)
        {
            Secs += o.Secs; Cpu += o.Cpu; Gpu += o.Gpu; Ram += o.Ram; RamMax = Math.Max(RamMax, o.RamMax);
            DiskR += o.DiskR; DiskW += o.DiskW; NetR += o.NetR; NetS += o.NetS;
        }

        public AppStat Copy()
        {
            var c = new AppStat();
            c.Merge(this);
            return c;
        }

        public double Raw(AppMetric m)
        {
            switch (m)
            {
                case AppMetric.Cpu: return Cpu;
                case AppMetric.Gpu: return Gpu;
                case AppMetric.Ram: return Ram;
                case AppMetric.Disk: return DiskR + DiskW;
                default: return NetR + NetS;
            }
        }
    }

    public class AppRow
    {
        public string Name;
        public double Value, Fraction;      // display value, bar length (1 = heaviest app)
        public bool Other;                  // "Khác"
    }

    // One line of the apps chart: a value and bar length (1 = heaviest app) per metric.
    public class AppTableRow
    {
        public string Name;
        public double Score;                // sum of the app's shares of every metric
        public double DiskR, DiskW;         // bytes (Value[Disk] = both)
        public readonly double[] Value = new double[5], Fraction = new double[5];
    }

    // Pure helpers (see SelfTest).
    public static class AppUsage
    {
        public const string Total = "#";                    // all processes together
        public const string SystemName = "Hệ thống";
        public const string OtherName = "Khác";
        public const int Keep = 8;                          // apps stored per hour and metric

        /// What the list shows: CPU = % of all cores, GPU = %, RAM = average GB, both over the
        /// measured time (so an app's share adds up to the chart's load); disk / network = bytes.
        public static double Value(AppStat a, AppMetric m, double secs, int cores)
        {
            switch (m)
            {
                case AppMetric.Cpu: return secs > 0 ? 100 * a.Cpu / (secs * Math.Max(1, cores)) : 0;
                case AppMetric.Gpu: return secs > 0 ? Math.Min(100, 100 * a.Gpu / secs) : 0;
                case AppMetric.Ram: return secs > 0 ? a.Ram / secs : 0;
                default: return a.Raw(m);
            }
        }

        /// Every app with a value, heaviest first; total = all processes.
        public static List<AppRow> Rank(Dictionary<string, AppStat> apps, AppMetric m, int cores, out double total)
        {
            total = 0;
            AppStat all;
            if (apps == null || !apps.TryGetValue(Total, out all) || all.Secs <= 0) return new List<AppRow>();
            double secs = all.Secs;
            total = Value(all, m, secs, cores);
            if (m == AppMetric.Gpu) total = 100 * all.Gpu / secs;   // not capped: the sum of the apps
            return apps.Where(kv => kv.Key != Total)
                       .Select(kv => new AppRow { Name = kv.Key, Value = Value(kv.Value, m, secs, cores) })
                       .Where(r => r.Value > 0)
                       .OrderByDescending(r => r.Value).ThenBy(r => r.Name, StringComparer.Ordinal)
                       .ToList();
        }

        /// Every app, heaviest overall first (its shares of all CPU, GPU, RAM, disk and network
        /// added up), with the display value of each metric.
        public static List<AppTableRow> Table(Dictionary<string, AppStat> apps, int cores)
        {
            var rows = new List<AppTableRow>();
            AppStat all;
            if (apps == null || !apps.TryGetValue(Total, out all) || all.Secs <= 0) return rows;
            var metrics = (AppMetric[])Enum.GetValues(typeof(AppMetric));
            foreach (var kv in apps)
            {
                if (kv.Key == Total) continue;
                var r = new AppTableRow { Name = kv.Key, DiskR = kv.Value.DiskR, DiskW = kv.Value.DiskW };
                foreach (var m in metrics)
                {
                    r.Value[(int)m] = Value(kv.Value, m, all.Secs, cores);
                    double whole = all.Raw(m);
                    if (whole > 0) r.Score += Math.Min(1, kv.Value.Raw(m) / whole);
                }
                if (r.Score > 0) rows.Add(r);
            }
            rows = rows.OrderByDescending(r => r.Score).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
            foreach (var m in metrics)
            {
                int k = (int)m;
                double max = rows.Count == 0 ? 0 : rows.Max(r => r.Value[k]);
                foreach (var r in rows) r.Fraction[k] = max > 0 ? r.Value[k] / max : 0;
            }
            return rows;
        }

        /// The rows that fit in `room` lines: the heaviest apps, then "Khác" for the rest when it
        /// is worth a line. Bars are relative to the heaviest app.
        public static List<AppRow> Fold(List<AppRow> ranked, double total, int room)
        {
            var rows = new List<AppRow>();
            if (ranked.Count == 0 || room <= 0) return rows;
            int n = Math.Min(ranked.Count, room);
            double rest = total - ranked.Take(n).Sum(r => r.Value);
            if (rest > ranked[0].Value * 0.01 && n == room && n > 1)
            {
                n--;
                rest = total - ranked.Take(n).Sum(r => r.Value);
            }
            rows.AddRange(ranked.Take(n).Select(r => new AppRow { Name = r.Name, Value = r.Value }));
            if (rest > ranked[0].Value * 0.01 && rows.Count < room)
                rows.Add(new AppRow { Name = OtherName, Value = rest, Other = true });
            double max = ranked[0].Value;
            foreach (var r in rows) r.Fraction = max > 0 ? Math.Min(1, r.Value / max) : 0;
            return rows;
        }

        /// What is stored for an hour: "#" and, for each metric, the Keep heaviest apps.
        public static Dictionary<string, AppStat> Compact(Dictionary<string, AppStat> apps, int keep)
        {
            var names = new HashSet<string>();
            foreach (AppMetric m in Enum.GetValues(typeof(AppMetric)))
                foreach (var kv in apps.Where(kv => kv.Key != Total && kv.Value.Raw(m) > 0)
                                       .OrderByDescending(kv => kv.Value.Raw(m)).Take(keep))
                    names.Add(kv.Key);
            var result = new Dictionary<string, AppStat>();
            foreach (var kv in apps)
                if (kv.Key == Total || names.Contains(kv.Key)) result[kv.Key] = kv.Value.Copy();
            return result;
        }

        /// Text for the list: "31%" / "4,5%" / "<0,1%", "2,1 GB" / "850 MB", bytes as Fmt.Bytes.
        public static string Format(AppMetric m, double v)
        {
            switch (m)
            {
                case AppMetric.Cpu:
                case AppMetric.Gpu:
                    if (v >= 9.95) return Math.Round(v).ToString(Inv) + "%";
                    if (v >= 0.05) return Comma(v.ToString("0.0", Inv)) + "%";
                    return "<0,1%";
                case AppMetric.Ram:
                    if (v >= 1) return Comma(v.ToString("0.0", Inv)) + " GB";
                    return Math.Max(1, Math.Round(v * 1024)).ToString(Inv) + " MB";
                default:
                    return Fmt.Bytes(v);
            }
        }

        /// Disk cell: "9,5 GB/0,4 GB" (read / written).
        public static string ReadWrite(double read, double written)
        {
            return Fmt.Bytes(read) + "/" + Fmt.Bytes(written);
        }

        static string Comma(string s) { return s.Replace('.', ','); }

        /// A name safe for one CSV field: no commas, quotes or line breaks, at most 60 characters.
        public static string CleanName(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(c == ',' || c == '"' || char.IsControl(c) ? ' ' : c);
            string r = string.Join(" ", sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            return r.Length > 60 ? r.Substring(0, 60).TrimEnd() : r;
        }

        /// "pid_8516_luid_0x00000000_0x0000def0_phys_0_eng_2_engtype_videodecode"
        ///   -> pid 8516, engine "0x00000000_0x0000def0 videodecode" (engines of one type are added up).
        public static bool ParseGpuInstance(string name, out int pid, out string engine)
        {
            pid = 0; engine = null;
            if (name == null || !name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return false;
            int e = name.IndexOf('_', 4);
            if (e < 0 || !int.TryParse(name.Substring(4, e - 4), NumberStyles.None, Inv, out pid)) return false;
            int l = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
            int ph = name.IndexOf("_phys", StringComparison.OrdinalIgnoreCase);
            int t = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
            if (l < 0 || ph < l || t < 0) return false;
            engine = name.Substring(l + 5, ph - l - 5) + " " + name.Substring(t + 8).ToLowerInvariant();
            return true;
        }

        // ---- CSV: one line per app and hour, columns found by name --------------------------

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string TimeFormat = "yyyy-MM-dd HH:mm";
        public const string CsvHeader = "hour,app,secs,cpu,gpu,ram,ram_max,disk_r,disk_w,net_r,net_s";

        public static string ToCsv(DateTime hour, string app, AppStat a)
        {
            return string.Join(",", new[]
            {
                hour.ToString(TimeFormat, Inv), app, F(a.Secs), F(a.Cpu), F(a.Gpu), F(a.Ram), F(a.RamMax),
                F(a.DiskR), F(a.DiskW), F(a.NetR), F(a.NetS),
            });
        }

        static string F(double d) { return Math.Round(d, 3).ToString("0.###", Inv); }

        public static bool FromCsv(string[] header, string line, out DateTime hour, out string app, out AppStat a)
        {
            app = null; a = null;
            var parts = line.Split(',');
            Func<string, string> get = n =>
            {
                int i = Array.IndexOf(header, n);
                return i >= 0 && i < parts.Length ? parts[i] : "";
            };
            if (!DateTime.TryParseExact(get("hour"), TimeFormat, Inv, DateTimeStyles.None, out hour)) return false;
            app = get("app");
            if (app == "") return false;
            a = new AppStat
            {
                Secs = D(get("secs")), Cpu = D(get("cpu")), Gpu = D(get("gpu")), Ram = D(get("ram")), RamMax = D(get("ram_max")),
                DiskR = D(get("disk_r")), DiskW = D(get("disk_w")), NetR = D(get("net_r")), NetS = D(get("net_s")),
            };
            return true;
        }

        static double D(string s)
        {
            double d;
            return double.TryParse(s, NumberStyles.Float, Inv, out d) ? d : 0;
        }

        public static void Add(Dictionary<string, AppStat> into, string app, AppStat a)
        {
            AppStat have;
            if (into.TryGetValue(app, out have)) have.Merge(a);
            else into[app] = a.Copy();
        }

        /// Hour blocks of a CSV file (lines of the same hour are added up).
        public static Dictionary<DateTime, Dictionary<string, AppStat>> Load(string path)
        {
            var result = new Dictionary<DateTime, Dictionary<string, AppStat>>();
            try
            {
                if (!File.Exists(path)) return result;
                string[] header = null;
                foreach (var line in File.ReadAllLines(path))
                {
                    if (line.Trim() == "") continue;
                    if (line.StartsWith("hour,", StringComparison.Ordinal)) { header = line.Split(','); continue; }
                    if (header == null) continue;
                    DateTime hour; string app; AppStat a;
                    if (!FromCsv(header, line, out hour, out app, out a)) continue;
                    Dictionary<string, AppStat> h;
                    if (!result.TryGetValue(hour, out h)) result[hour] = h = new Dictionary<string, AppStat>();
                    Add(h, app, a);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Cannot read app history " + path, ex);
            }
            return result;
        }

        public static string Block(DateTime hour, Dictionary<string, AppStat> apps)
        {
            var sb = new StringBuilder();
            foreach (var kv in apps.OrderBy(kv => kv.Key == Total ? 0 : 1).ThenByDescending(kv => kv.Value.Cpu))
                sb.Append(ToCsv(hour, kv.Key, kv.Value)).Append("\r\n");
            return sb.ToString();
        }
    }

    // Hourly per-app history: past hours from the monthly files, the running hour in memory.
    public class AppStore
    {
        const double NowSaveSeconds = 300;

        readonly string dir;
        readonly bool demo;
        readonly object gate = new object();
        DateTime curHour = DateTime.MinValue, lastNowSave = DateTime.Now;
        Dictionary<string, AppStat> cur = new Dictionary<string, AppStat>();

        class Month
        {
            public long Length = -1;
            public DateTime Written;
            public Dictionary<DateTime, Dictionary<string, AppStat>> Hours = new Dictionary<DateTime, Dictionary<string, AppStat>>();
        }
        readonly Dictionary<DateTime, Month> months = new Dictionary<DateTime, Month>();

        /// demoSource: --demo / --snapshot make up apps for the hours the (demo) recorder has.
        public AppStore(string dir, bool demo, Recorder demoSource)
        {
            this.dir = dir;
            this.demo = demo;
            if (demo) FillDemo(demoSource);
            else { AppIcons.Init(Path.Combine(dir, "app-paths.txt")); Recover(); }
        }

        string MonthPath(DateTime m) { return Path.Combine(dir, "apps-" + m.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".csv"); }
        string NowPath { get { return Path.Combine(dir, "apps-now.csv"); } }

        // The running hour of the last session: continue it, or file it under its month.
        void Recover()
        {
            try
            {
                if (!File.Exists(NowPath)) return;
                var now = DateTime.Now;
                var hourNow = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
                bool keep = false;
                foreach (var kv in AppUsage.Load(NowPath))
                {
                    if (kv.Key == hourNow) { curHour = kv.Key; cur = kv.Value; keep = true; }
                    else Append(kv.Key, kv.Value);
                }
                if (!keep) File.Delete(NowPath);
            }
            catch (Exception ex)
            {
                Log.Error("Cannot recover apps-now.csv", ex);
            }
        }

        /// Usage of the last few seconds (AppMonitor thread).
        public void Add(DateTime now, Dictionary<string, AppStat> usage)
        {
            if (demo) return;
            lock (gate)
            {
                var hour = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0);
                if (hour != curHour)
                {
                    if (cur.Count > 0) Append(curHour, cur);
                    DeleteNow();
                    cur = new Dictionary<string, AppStat>();
                    curHour = hour;
                }
                foreach (var kv in usage) AppUsage.Add(cur, kv.Key, kv.Value);
                if ((now - lastNowSave).TotalSeconds >= NowSaveSeconds) SaveNow(now);
            }
        }

        public void Flush()
        {
            if (demo) return;
            lock (gate)
            {
                if (cur.Count > 0) Append(curHour, cur);
                cur = new Dictionary<string, AppStat>();
                curHour = DateTime.MinValue;
                DeleteNow();
            }
        }

        /// Every app's usage in [from, to).
        public Dictionary<string, AppStat> Range(DateTime from, DateTime to)
        {
            var result = new Dictionary<string, AppStat>();
            lock (gate)
            {
                for (var m = new DateTime(from.Year, from.Month, 1); m < to; m = m.AddMonths(1))
                    foreach (var h in MonthHours(m))
                        if (h.Key >= from && h.Key < to)
                            foreach (var kv in h.Value) AppUsage.Add(result, kv.Key, kv.Value);
                if (cur.Count > 0 && curHour >= from && curHour < to)
                    foreach (var kv in cur) AppUsage.Add(result, kv.Key, kv.Value);
            }
            return result;
        }

        Dictionary<DateTime, Dictionary<string, AppStat>> MonthHours(DateTime m)
        {
            Month month;
            if (!months.TryGetValue(m, out month)) months[m] = month = new Month();
            if (demo) return month.Hours;
            var fi = new FileInfo(MonthPath(m));
            long len = fi.Exists ? fi.Length : 0;
            DateTime written = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue;
            if (len != month.Length || written != month.Written)
            {
                month.Hours = AppUsage.Load(fi.FullName);
                month.Length = len;
                month.Written = written;
            }
            return month.Hours;
        }

        void Append(DateTime hour, Dictionary<string, AppStat> apps)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string path = MonthPath(new DateTime(hour.Year, hour.Month, 1));
                string text = AppUsage.Block(hour, AppUsage.Compact(apps, AppUsage.Keep));
                if (!File.Exists(path)) text = AppUsage.CsvHeader + "\r\n" + text;
                File.AppendAllText(path, text);
            }
            catch (Exception ex)
            {
                Log.Error("Cannot save app history", ex);
            }
        }

        void SaveNow(DateTime now)
        {
            lastNowSave = now;
            if (cur.Count == 0) return;
            try
            {
                Directory.CreateDirectory(dir);
                string tmp = NowPath + ".tmp";
                File.WriteAllText(tmp, AppUsage.CsvHeader + "\r\n" + AppUsage.Block(curHour, AppUsage.Compact(cur, AppUsage.Keep)));
                if (File.Exists(NowPath)) File.Replace(tmp, NowPath, null);
                else File.Move(tmp, NowPath);
            }
            catch (Exception ex)
            {
                Log.Error("Cannot save apps-now.csv", ex);
            }
        }

        void DeleteNow()
        {
            try { if (File.Exists(NowPath)) File.Delete(NowPath); }
            catch (Exception ex) { Log.Error("Cannot delete apps-now.csv", ex); }
        }

        // --demo: believable apps for every hour the demo recorder made up.
        void FillDemo(Recorder rec)
        {
            if (rec == null) return;
            var now = DateTime.Now;
            int cores = Environment.ProcessorCount;
            foreach (var h in rec.Range(now.AddMonths(-14), now.AddHours(1)))
            {
                var m = new DateTime(h.Hour.Year, h.Hour.Month, 1);
                Month month;
                if (!months.TryGetValue(m, out month)) months[m] = month = new Month();
                month.Hours[h.Hour] = DemoHour(h, cores);
            }
        }

        static Dictionary<string, AppStat> DemoHour(HourRec h, int cores)
        {
            var rnd = new Random(h.Hour.GetHashCode());
            bool game = (h.GpuLoad.Avg ?? 0) > 45;
            double secs = h.Secs;
            double cpu = (h.CpuLoad.Avg ?? 10) / 100 * secs * cores;
            double gpu = (h.GpuLoad.Avg ?? 5) / 100 * secs;
            double ram = (h.Ram.Avg ?? 9) * secs;
            double disk = ((h.DiskRead.Avg ?? 1) + (h.DiskWrite.Avg ?? 0.5)) * secs * 1048576;
            // name, cpu, gpu, ram, disk, net MB per hour
            var apps = game
                ? new[]
                {
                    new object[] { "League of Legends (TM) Client", 0.52, 0.86, 0.22, 0.10, 45.0 },
                    new object[] { "Google Chrome", 0.11, 0.03, 0.20, 0.18, 260.0 },
                    new object[] { "Discord", 0.07, 0.02, 0.06, 0.04, 70.0 },
                    new object[] { "Riot Client", 0.05, 0.01, 0.07, 0.12, 20.0 },
                    new object[] { "Desktop Window Manager", 0.04, 0.05, 0.02, 0.0, 0.0 },
                    new object[] { AppUsage.SystemName, 0.05, 0.01, 0.12, 0.30, 4.0 },
                    new object[] { "Windows Explorer", 0.02, 0.0, 0.03, 0.05, 0.0 },
                    new object[] { "Antimalware Service Executable", 0.03, 0.0, 0.03, 0.08, 1.0 },
                    new object[] { "CoreGlow", 0.01, 0.0, 0.01, 0.0, 0.1 },
                    new object[] { "Host Process for Windows Services", 0.03, 0.0, 0.08, 0.05, 6.0 },
                }
                : new[]
                {
                    new object[] { "Google Chrome", 0.34, 0.35, 0.30, 0.25, 900.0 },
                    new object[] { "Visual Studio Code", 0.12, 0.05, 0.10, 0.10, 8.0 },
                    new object[] { "Claude", 0.10, 0.08, 0.08, 0.06, 35.0 },
                    new object[] { "Discord", 0.06, 0.04, 0.06, 0.03, 40.0 },
                    new object[] { "Desktop Window Manager", 0.05, 0.28, 0.02, 0.0, 0.0 },
                    new object[] { AppUsage.SystemName, 0.07, 0.02, 0.12, 0.28, 5.0 },
                    new object[] { "Windows Explorer", 0.04, 0.02, 0.03, 0.07, 0.0 },
                    new object[] { "Antimalware Service Executable", 0.05, 0.0, 0.03, 0.10, 1.0 },
                    new object[] { "CoreGlow", 0.01, 0.0, 0.01, 0.0, 0.1 },
                    new object[] { "Host Process for Windows Services", 0.04, 0.0, 0.08, 0.05, 6.0 },
                    new object[] { "Spotify", 0.03, 0.01, 0.05, 0.02, 60.0 },
                };
            var result = new Dictionary<string, AppStat>();
            var total = new AppStat { Secs = secs };
            foreach (var a in apps)
            {
                Func<int, double> j = i => (double)a[i] * (0.7 + 0.6 * rnd.NextDouble());
                var s = new AppStat
                {
                    Secs = secs, Cpu = cpu * j(1), Gpu = gpu * j(2), Ram = ram * j(3),
                    DiskR = disk * j(4) * 0.7, DiskW = disk * j(4) * 0.3,
                    NetR = (double)a[5] * 1048576 * secs / 3600 * (0.5 + rnd.NextDouble()),
                };
                s.NetS = s.NetR * 0.08;
                s.RamMax = s.Ram / Math.Max(1, secs) * 1.2;
                result[(string)a[0]] = s;
                total.Merge(s);
            }
            total.Secs = secs;
            total.Cpu = Math.Max(total.Cpu, cpu);
            total.Ram = Math.Max(total.Ram, ram);
            total.DiskR *= 1.1; total.DiskW *= 1.1; total.NetR *= 1.05; total.NetS *= 1.05;
            result[AppUsage.Total] = total;
            return result;
        }
    }

    // Samples every process every 10 s and hands the usage since the last sample to the store.
    public class AppMonitor
    {
        const int PeriodMs = 10000;
        const double GB = 1024.0 * 1024 * 1024;

        readonly AppStore store;
        readonly Thread thread;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly ProcReader procs = new ProcReader();
        readonly AppNames names = new AppNames();
        GpuSampler gpu;
        NetTrace net;
        Dictionary<int, Proc> prev;
        Dictionary<int, string> prevNames = new Dictionary<int, string>();
        DateTime prevTime;
        long prevUtc;
        bool reported;
        string lastError;

        public AppMonitor(AppStore store)
        {
            this.store = store;
            thread = new Thread(Run) { IsBackground = true, Name = "apps", Priority = ThreadPriority.BelowNormal };
        }

        public void Start() { thread.Start(); }

        public void Stop()
        {
            stop.Set();
            if (thread.IsAlive) thread.Join(5000);
            StopSources();
        }

        public void StartSources()
        {
            net = NetTrace.TryStart();
            gpu = GpuSampler.TryCreate();
        }

        public void StopSources()
        {
            var n = net;
            net = null;
            if (n != null) n.Stop();
        }

        void Run()
        {
            try
            {
                StartSources();
                do
                {
                    string error = null;
                    try
                    {
                        var d = Step();
                        if (d != null) store.Add(DateTime.Now, d);
                    }
                    catch (Exception ex) { error = ex.ToString(); }
                    if (error != null && error != lastError) Log.Error("App sample failed: " + error, null);
                    lastError = error;
                }
                while (!stop.WaitOne(PeriodMs));
            }
            catch (Exception ex)
            {
                Log.Error("App monitor crashed", ex);
            }
        }

        public string Sources
        {
            get
            {
                return string.Format("disk={0} gpu={1} net={2}", procs.Mode,
                    gpu == null ? "off" : gpu.Engines + " engines", net == null ? "off" : net.Events + " events");
            }
        }

        /// Usage since the previous call, by app ("#" = everything); null on the first call.
        public Dictionary<string, AppStat> Step()
        {
            var now = DateTime.Now;
            long utc = DateTime.UtcNow.ToFileTimeUtc();
            var list = procs.Read();
            var gpuNow = gpu != null ? gpu.Read() : null;
            var netNow = net != null ? net.Harvest() : null;
            var cur = new Dictionary<int, Proc>();
            foreach (var p in list) cur[p.Pid] = p;
            if (prev == null)
            {
                prev = cur;
                prevTime = now;
                prevUtc = utc;
                return null;
            }
            double dt = (now - prevTime).TotalSeconds;
            if (dt <= 0 || dt > PeriodMs / 1000.0 * 6) dt = PeriodMs / 1000.0;       // after sleep: one period

            var usage = new Dictionary<string, AppStat>();
            var total = new AppStat { Secs = dt };
            var pidNames = new Dictionary<int, string>();
            var ramNow = new Dictionary<string, double>();
            foreach (var p in cur.Values)
            {
                if (p.Pid == 0) continue;                                            // idle
                string name = names.Of(p);
                pidNames[p.Pid] = name;
                var a = Get(usage, name);
                Proc o;
                bool same = prev.TryGetValue(p.Pid, out o) && o.Create == p.Create;
                bool started = !same && p.Create >= prevUtc;                         // count it from its start
                if (same || started)
                {
                    a.Cpu += Math.Max(0, p.Cpu - (same ? o.Cpu : 0)) / 1e7;
                    a.DiskR += Math.Max(0, p.DiskR - (same ? o.DiskR : 0));
                    a.DiskW += Math.Max(0, p.DiskW - (same ? o.DiskW : 0));
                }
                double gb = p.PrivWs / GB;
                a.Ram += gb * dt;
                double r;
                ramNow.TryGetValue(name, out r);
                ramNow[name] = r + gb;
            }
            foreach (var kv in ramNow)
            {
                usage[kv.Key].Secs = dt;
                usage[kv.Key].RamMax = kv.Value;
            }
            Func<int, string> nameOf = pid =>
            {
                string n;
                if (pidNames.TryGetValue(pid, out n) || prevNames.TryGetValue(pid, out n)) return n;
                return null;
            };
            if (gpuNow != null)
                foreach (var kv in gpuNow)
                {
                    string n = nameOf(kv.Key);
                    if (n != null) Get(usage, n).Gpu += kv.Value;
                    else total.Gpu += kv.Value;
                }
            if (netNow != null)
                foreach (var kv in netNow)
                {
                    string n = nameOf(kv.Key);
                    var a = n != null ? Get(usage, n) : total;
                    a.NetR += kv.Value[0];
                    a.NetS += kv.Value[1];
                }
            foreach (var a in usage.Values)
            {
                total.Cpu += a.Cpu; total.Gpu += a.Gpu; total.Ram += a.Ram; total.RamMax += a.RamMax;
                total.DiskR += a.DiskR; total.DiskW += a.DiskW; total.NetR += a.NetR; total.NetS += a.NetS;
            }
            usage[AppUsage.Total] = total;

            names.Keep(cur.Keys);
            prev = cur;
            prevNames = pidNames;
            prevTime = now;
            prevUtc = utc;
            if (!reported)
            {
                reported = true;
                Log.Info(string.Format("Apps: {0} processes, {1} apps, {2}", cur.Count, usage.Count - 1, Sources));
            }
            return usage;
        }

        static AppStat Get(Dictionary<string, AppStat> d, string name)
        {
            AppStat a;
            if (!d.TryGetValue(name, out a)) d[name] = a = new AppStat();
            return a;
        }
    }

    // ---- sources -----------------------------------------------------------------------------

    class Proc
    {
        public int Pid;
        public long Create, Cpu, PrivWs, DiskR, DiskW;      // FILETIME UTC, 100 ns, bytes
        public string Image;
    }

    // Every process in one NtQuerySystemInformation call (no handle per process, sees protected
    // processes too). SYSTEM_PROCESS_INFORMATION, 64-bit layout.
    class ProcReader
    {
        const int SystemProcessInformation = 5, SystemFullProcessInformation = 148;
        const int StatusLengthMismatch = unchecked((int)0xC0000004);
        IntPtr buf = IntPtr.Zero;
        int size = 1 << 20;
        bool full = true;                                   // with Admin: kernel disk counters

        [DllImport("ntdll.dll")]
        static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);

        public string Mode { get { return full ? "disk" : "io"; } }

        public List<Proc> Read()
        {
            if (full)
            {
                string why;
                var l = Query(SystemFullProcessInformation, out why);
                if (l != null) return l;
                full = false;
                Log.Info("Per-app disk: " + why + ", using I/O counters");
            }
            string err;
            var r = Query(SystemProcessInformation, out err);
            if (r == null) throw new InvalidOperationException("process list: " + err);
            return r;
        }

        List<Proc> Query(int cls, out string why)
        {
            why = null;
            if (IntPtr.Size != 8) { why = "32-bit"; return null; }
            int st, ret;
            while (true)
            {
                if (buf == IntPtr.Zero) buf = Marshal.AllocHGlobal(size);
                st = NtQuerySystemInformation(cls, buf, size, out ret);
                if (st != StatusLengthMismatch) break;
                Marshal.FreeHGlobal(buf);
                buf = IntPtr.Zero;
                size = Math.Max(size * 2, ret + 65536);
            }
            if (st != 0) { why = "status 0x" + st.ToString("X8"); return null; }

            bool ext = cls == SystemFullProcessInformation;
            int threadSize = ext ? 136 : 80;                // SYSTEM_(EXTENDED_)THREAD_INFORMATION
            var list = new List<Proc>();
            int off = 0;
            while (true)
            {
                IntPtr p = buf + off;
                int next = Marshal.ReadInt32(p, 0), threads = Marshal.ReadInt32(p, 4);
                int len = next != 0 ? next : ret - off;
                var x = new Proc
                {
                    PrivWs = Marshal.ReadInt64(p, 8),
                    Create = Marshal.ReadInt64(p, 32),
                    Cpu = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                    Pid = (int)Marshal.ReadInt64(p, 80),
                };
                int nameLen = (ushort)Marshal.ReadInt16(p, 56);
                IntPtr namePtr = Marshal.ReadIntPtr(p, 64);
                x.Image = namePtr == IntPtr.Zero ? "" : Marshal.PtrToStringUni(namePtr, nameLen / 2);
                if (threads > 0 && 256 + 48 <= len && Marshal.ReadInt64(p, 256 + 40) != x.Pid)
                {
                    why = "unexpected layout";
                    return null;
                }
                if (ext)
                {
                    int e = 256 + threads * threadSize;     // SYSTEM_PROCESS_INFORMATION_EXTENSION
                    if (e + 16 > len) { why = "unexpected layout"; return null; }
                    x.DiskR = Marshal.ReadInt64(p, e);
                    x.DiskW = Marshal.ReadInt64(p, e + 8);
                }
                else
                {
                    x.DiskR = Marshal.ReadInt64(p, 232);    // ReadTransferCount
                    x.DiskW = Marshal.ReadInt64(p, 240);    // WriteTransferCount
                }
                list.Add(x);
                if (next == 0) break;
                off += next;
            }
            return list;
        }
    }

    // Program name of a process: the exe's description, else the exe name.
    // Which exe an app name came from (for its icon): the first path seen for each name, kept in
    // history\app-paths.txt ("name<TAB>path" per line) so older hours get icons too.
    public static class AppIcons
    {
        static readonly object gate = new object();
        static Dictionary<string, string> paths;
        static string file;

        public static void Init(string path) { lock (gate) file = path; }

        static void LoadLocked()
        {
            if (paths != null) return;
            paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (file == null || !File.Exists(file)) return;
                foreach (var line in File.ReadAllLines(file))
                {
                    int tab = line.IndexOf('\t');
                    if (tab > 0 && !paths.ContainsKey(line.Substring(0, tab))) paths[line.Substring(0, tab)] = line.Substring(tab + 1);
                }
            }
            catch (Exception ex) { Log.Error("Cannot read " + file, ex); }
        }

        public static void Remember(string name, string path)
        {
            if (name == AppUsage.SystemName || name == AppUsage.OtherName) return;
            lock (gate)
            {
                LoadLocked();
                if (paths.ContainsKey(name)) return;
                paths[name] = path;
                if (file == null) return;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.AppendAllText(file, name + "\t" + path + "\r\n");
                }
                catch (Exception ex) { Log.Error("Cannot write " + file, ex); }
            }
        }

        /// null when the app was never seen running.
        public static string PathOf(string name)
        {
            lock (gate)
            {
                LoadLocked();
                string p;
                return paths.TryGetValue(name, out p) ? p : null;
            }
        }
    }

    class AppNames
    {
        static readonly HashSet<string> SystemImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "System", "Registry", "Memory Compression", "Secure System" };
        readonly Dictionary<int, KeyValuePair<long, string>> byPid = new Dictionary<int, KeyValuePair<long, string>>();
        readonly Dictionary<string, string> byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        public string Of(Proc p)
        {
            KeyValuePair<long, string> known;
            if (byPid.TryGetValue(p.Pid, out known) && known.Key == p.Create) return known.Value;
            string name = Resolve(p);
            byPid[p.Pid] = new KeyValuePair<long, string>(p.Create, name);
            return name;
        }

        public void Keep(IEnumerable<int> pids)
        {
            var alive = new HashSet<int>(pids);
            foreach (var pid in byPid.Keys.Where(k => !alive.Contains(k)).ToList()) byPid.Remove(pid);
        }

        string Resolve(Proc p)
        {
            if (p.Pid == 4 || SystemImages.Contains(p.Image)) return AppUsage.SystemName;
            string exe = AppUsage.CleanName(Path.GetFileNameWithoutExtension(p.Image));
            string path = ImagePath(p.Pid);
            if (path == null) return exe != "" ? exe : AppUsage.OtherName;
            string name;
            if (!byPath.TryGetValue(path, out name))
            {
                try { name = AppUsage.CleanName(FileVersionInfo.GetVersionInfo(path).FileDescription); }
                catch { name = ""; }
                if (name == "") name = exe != "" ? exe : AppUsage.CleanName(Path.GetFileNameWithoutExtension(path));
                if (byPath.Count > 2000) byPath.Clear();
                byPath[path] = name;
                AppIcons.Remember(name, path);
            }
            return name;
        }

        static string ImagePath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);     // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int n = sb.Capacity;
                return QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString(0, n) : null;
            }
            finally { CloseHandle(h); }
        }
    }

    // GPU time per process from the "GPU Engine" performance counters (100 ns units).
    class GpuSampler
    {
        readonly PerformanceCounterCategory cat = new PerformanceCounterCategory("GPU Engine");
        Dictionary<string, long> prev;
        public int Engines;

        public static GpuSampler TryCreate()
        {
            try
            {
                if (!PerformanceCounterCategory.Exists("GPU Engine")) { Log.Warn("Per-app GPU: no GPU Engine counters"); return null; }
                var g = new GpuSampler();
                g.Read();
                return g;
            }
            catch (Exception ex)
            {
                Log.Error("Per-app GPU unavailable", ex);
                return null;
            }
        }

        /// GPU seconds per process since the previous call (its busiest engine type).
        public Dictionary<int, double> Read()
        {
            var result = new Dictionary<int, double>();
            var data = cat.ReadCategory();
            var rt = data["running time"];
            var now = new Dictionary<string, long>();
            var perEngine = new Dictionary<int, Dictionary<string, long>>();
            if (rt != null)
                foreach (InstanceData d in rt.Values)
                {
                    now[d.InstanceName] = d.RawValue;
                    long old;
                    if (prev == null || !prev.TryGetValue(d.InstanceName, out old)) continue;
                    long delta = d.RawValue - old;
                    int pid; string engine;
                    if (delta <= 0 || !AppUsage.ParseGpuInstance(d.InstanceName, out pid, out engine)) continue;
                    Dictionary<string, long> e;
                    if (!perEngine.TryGetValue(pid, out e)) perEngine[pid] = e = new Dictionary<string, long>();
                    long have;
                    e.TryGetValue(engine, out have);
                    e[engine] = have + delta;
                }
            prev = now;
            Engines = now.Count;
            foreach (var kv in perEngine) result[kv.Key] = kv.Value.Values.Max() / 1e7;
            return result;
        }
    }

    // Network bytes per process: real-time ETW session on Microsoft-Windows-Kernel-Network.
    // Event ids: TCP send/receive 10/11 (IPv4) 26/27 (IPv6), UDP 42/43 (IPv4) 58/59 (IPv6);
    // payload starts with PID (uint32), size (uint32), destination address, source address.
    class NetTrace
    {
        const string SessionName = "CoreGlow-Net";
        static readonly Guid Provider = new Guid("7DD42A49-5329-4832-8DFD-43D979153A88");
        const int PropsSize = 120, LogFileSize = 448;          // EVENT_TRACE_PROPERTIES, EVENT_TRACE_LOGFILEW (x64)
        static readonly long InvalidTrace = -1;

        delegate void RecordCallback(IntPtr record);

        readonly object gate = new object();
        Dictionary<int, long[]> bytes = new Dictionary<int, long[]>();
        long session, trace = InvalidTrace;
        RecordCallback callback;                                 // kept alive while ETW calls it
        IntPtr logfile, loggerName;
        Thread thread;
        volatile bool stopping;
        public long Events;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int StartTraceW(out long handle, string name, IntPtr props);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int ControlTraceW(long handle, string name, IntPtr props, int code);
        [DllImport("advapi32.dll")]
        static extern int EnableTraceEx2(long handle, ref Guid provider, int control, byte level, long any, long all, int timeout, IntPtr param);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern long OpenTraceW(IntPtr logfile);
        [DllImport("advapi32.dll")]
        static extern int ProcessTrace(long[] handles, int count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern int CloseTrace(long handle);

        public static NetTrace TryStart()
        {
            var n = new NetTrace();
            string err;
            try { err = n.Start(); }
            catch (Exception ex) { err = ex.Message; }
            if (err == null) return n;
            Log.Warn("Per-app network unavailable: " + err);
            n.Stop();
            return null;
        }

        string Start()
        {
            if (IntPtr.Size != 8) return "32-bit";
            int rc = StartSession();
            if (rc == 183)                                          // left over from a crash: restart it
            {
                StopSession();
                rc = StartSession();
            }
            if (rc != 0) return "StartTrace " + rc;
            var g = Provider;
            rc = EnableTraceEx2(session, ref g, 1, 5, 0x30, 0, 0, IntPtr.Zero);   // IPv4 | IPv6
            if (rc != 0) return "EnableTraceEx2 " + rc;

            logfile = Marshal.AllocHGlobal(LogFileSize);
            Marshal.Copy(new byte[LogFileSize], 0, logfile, LogFileSize);
            loggerName = Marshal.StringToHGlobalUni(SessionName);
            Marshal.WriteIntPtr(logfile, 8, loggerName);                           // LoggerName
            Marshal.WriteInt32(logfile, 28, 0x100 | 0x10000000);                  // real time | EVENT_RECORD
            callback = OnEvent;
            Marshal.WriteIntPtr(logfile, 424, Marshal.GetFunctionPointerForDelegate(callback));
            trace = OpenTraceW(logfile);
            if (trace == InvalidTrace) return "OpenTrace " + Marshal.GetLastWin32Error();
            thread = new Thread(() =>
            {
                int r = ProcessTrace(new[] { trace }, 1, IntPtr.Zero, IntPtr.Zero);
                if (r != 0 && !stopping) Log.Warn("Per-app network: ProcessTrace ended " + r);
            }) { IsBackground = true, Name = "net-etw" };
            thread.Start();
            Log.Info("Per-app network: ETW session started");
            return null;
        }

        int StartSession()
        {
            IntPtr p = Props();
            try { return StartTraceW(out session, SessionName, p); }
            finally { Marshal.FreeHGlobal(p); }
        }

        static void StopSession()
        {
            IntPtr p = Props();
            try { ControlTraceW(0, SessionName, p, 1); }           // EVENT_TRACE_CONTROL_STOP
            finally { Marshal.FreeHGlobal(p); }
        }

        static IntPtr Props()
        {
            int size = PropsSize + 2 * 1024;
            IntPtr p = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, p, size);
            Marshal.WriteInt32(p, 0, size);                         // Wnode.BufferSize
            Marshal.WriteInt32(p, 40, 1);                           // Wnode.ClientContext: QPC
            Marshal.WriteInt32(p, 44, 0x00020000);                  // WNODE_FLAG_TRACED_GUID
            Marshal.WriteInt32(p, 64, 0x100);                       // LogFileMode: real time
            Marshal.WriteInt32(p, 68, 1);                           // FlushTimer: 1 s
            Marshal.WriteInt32(p, 116, PropsSize);                  // LoggerNameOffset
            return p;
        }

        public void Stop()
        {
            stopping = true;
            if (session != 0) { StopSession(); session = 0; }
            bool ended = thread == null || thread.Join(5000);
            if (trace != InvalidTrace) { CloseTrace(trace); trace = InvalidTrace; }
            if (!ended) return;                                     // ETW may still read them: leak instead
            if (logfile != IntPtr.Zero) { Marshal.FreeHGlobal(logfile); logfile = IntPtr.Zero; }
            if (loggerName != IntPtr.Zero) { Marshal.FreeHGlobal(loggerName); loggerName = IntPtr.Zero; }
        }

        /// Bytes per process since the last call: [received, sent].
        public Dictionary<int, long[]> Harvest()
        {
            lock (gate)
            {
                var r = bytes;
                bytes = new Dictionary<int, long[]>();
                return r;
            }
        }

        // EVENT_RECORD (x64): EventHeader.EventDescriptor.Id at 40, UserDataLength at 86, UserData at 96.
        void OnEvent(IntPtr rec)
        {
            try
            {
                int id = (ushort)Marshal.ReadInt16(rec, 40);
                bool send, v6;
                switch (id)
                {
                    case 10: case 42: send = true; v6 = false; break;
                    case 11: case 43: send = false; v6 = false; break;
                    case 26: case 58: send = true; v6 = true; break;
                    case 27: case 59: send = false; v6 = true; break;
                    default: return;
                }
                int len = (ushort)Marshal.ReadInt16(rec, 86);
                if (len < (v6 ? 40 : 16)) return;
                IntPtr data = Marshal.ReadIntPtr(rec, 96);
                if (data == IntPtr.Zero || Loopback(data, v6)) return;
                int pid = Marshal.ReadInt32(data, 0);
                long size = (uint)Marshal.ReadInt32(data, 4);
                lock (gate)
                {
                    Events++;
                    long[] b;
                    if (!bytes.TryGetValue(pid, out b)) bytes[pid] = b = new long[2];
                    b[send ? 1 : 0] += size;
                }
            }
            catch { }
        }

        static bool Loopback(IntPtr data, bool v6)
        {
            if (!v6) return Marshal.ReadByte(data, 8) == 127 || Marshal.ReadByte(data, 12) == 127;
            for (int a = 8; a <= 24; a += 16)
            {
                bool one = Marshal.ReadByte(data, a + 15) == 1;
                for (int i = 0; i < 15 && one; i++) one = Marshal.ReadByte(data, a + i) == 0;
                if (one) return true;
            }
            return false;
        }
    }
}

namespace CoreGlow
{
    // "CoreGlow.exe --apps": two samples 10 s apart, top apps of every metric into apps.txt.
    static class AppDump
    {
        public static int Run()
        {
            var sb = new StringBuilder();
            var m = new AppMonitor(null);
            try
            {
                m.StartSources();
                m.Step();
                Thread.Sleep(10000);
                var d = m.Step();
                sb.AppendLine("admin=" + Win.IsAdmin() + " cores=" + Environment.ProcessorCount + " " + m.Sources);
                foreach (AppMetric metric in Enum.GetValues(typeof(AppMetric)))
                {
                    double total;
                    var rows = AppUsage.Fold(AppUsage.Rank(d, metric, Environment.ProcessorCount, out total), total, 10);
                    sb.AppendLine();
                    sb.AppendLine(metric + "  (all: " + AppUsage.Format(metric, total) + ")");
                    foreach (var r in rows) sb.AppendLine(string.Format("  {0,-44} {1}", r.Name, AppUsage.Format(metric, r.Value)));
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine(ex.ToString());
            }
            finally
            {
                m.StopSources();
            }
            try { File.WriteAllText(Path.Combine(Program.DataDir, "apps.txt"), sb.ToString()); } catch { }
            return 0;
        }
    }
}
