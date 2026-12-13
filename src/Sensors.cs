using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace CoreGlow
{
    public class SensorInfo
    {
        public string Type, Name;       // Type: "Load", "Temperature", "SmallData", ...
        public double? Value;
        public SensorInfo(string type, string name, double? value) { Type = type; Name = name; Value = value; }
    }

    public class HardwareInfo
    {
        public string Type, Name;       // Type: "Cpu", "GpuNvidia", "GpuAmd", "GpuIntel", ...
        public List<SensorInfo> Sensors = new List<SensorInfo>();
        public HardwareInfo(string type, string name) { Type = type; Name = name; }
    }

    // Picks the four numbers out of whatever LHM reports. Pure functions (see SelfTest).
    // Run "CoreGlow.exe --sensors" to see the names your machine reports.
    public static class Picker
    {
        public const string CpuLoadName = "CPU Total";
        public static readonly string[] CpuTempNames = { "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core (Tctl)", "Core Max" };
        const string CpuTempExclude = "Distance";          // "Core #1 Distance to TjMax" is not a temperature
        public const string GpuLoadName = "GPU Core";
        public const string GpuTempName = "GPU Core";
        public static readonly string[] VramUsedNames = { "GPU Memory Used", "D3D Dedicated Memory Used" };   // MB
        public const string VramTotalName = "GPU Memory Total";
        static readonly string[] DiscreteGpus = { "GpuNvidia", "GpuAmd" };
        static readonly string[] IntegratedGpus = { "GpuIntel" };

        static double? Find(List<SensorInfo> s, string type, string name)
        {
            var hit = s.FirstOrDefault(x => x.Type == type && x.Name == name && x.Value.HasValue);
            return hit == null ? null : hit.Value;
        }

        static List<double> Values(List<SensorInfo> s, string type, string exclude)
        {
            return s.Where(x => x.Type == type && x.Value.HasValue && (exclude == null || !x.Name.Contains(exclude)))
                    .Select(x => x.Value.Value).ToList();
        }

        public static void PickCpu(List<HardwareInfo> hw, out string name, out double? load, out double? temp)
        {
            name = null; load = null; temp = null;
            var cpu = hw.FirstOrDefault(h => h.Type == "Cpu");
            if (cpu == null) return;
            name = cpu.Name;
            load = Find(cpu.Sensors, "Load", CpuLoadName);
            foreach (var n in CpuTempNames)
            {
                temp = Find(cpu.Sensors, "Temperature", n);
                if (temp.HasValue) break;
            }
            if (!temp.HasValue)
            {
                var temps = Values(cpu.Sensors, "Temperature", CpuTempExclude);
                if (temps.Count > 0) temp = temps.Max();
            }
        }

        public static HardwareInfo SelectGpu(List<HardwareInfo> hw)
        {
            return hw.FirstOrDefault(h => DiscreteGpus.Contains(h.Type))
                ?? hw.FirstOrDefault(h => IntegratedGpus.Contains(h.Type));
        }

        public static void PickGpu(List<HardwareInfo> hw, out string name, out double? load, out double? temp)
        {
            name = null; load = null; temp = null;
            var gpu = SelectGpu(hw);
            if (gpu == null) return;
            name = gpu.Name;
            load = Find(gpu.Sensors, "Load", GpuLoadName);
            if (!load.HasValue)
            {
                var loads = Values(gpu.Sensors, "Load", null);
                if (loads.Count > 0) load = loads.Max();
            }
            temp = Find(gpu.Sensors, "Temperature", GpuTempName);
            if (!temp.HasValue)
            {
                var temps = Values(gpu.Sensors, "Temperature", null);
                if (temps.Count > 0) temp = temps[0];
            }
        }

        public static readonly string[] CpuPowerNames = { "CPU Package" };
        public static readonly string[] GpuPowerNames = { "GPU Package", "GPU Board Power", "GPU Power" };

        static double? First(HardwareInfo h, string type, string[] names)
        {
            if (h == null) return null;
            foreach (var n in names)
            {
                var v = Find(h.Sensors, type, n);
                if (v.HasValue) return v;
            }
            return null;
        }

        /// Watts from the CPU package and the GPU board (null = not reported).
        public static void PickPower(List<HardwareInfo> hw, out double? cpuW, out double? gpuW)
        {
            cpuW = First(hw.FirstOrDefault(h => h.Type == "Cpu"), "Power", CpuPowerNames);
            gpuW = First(SelectGpu(hw), "Power", GpuPowerNames);
        }

        /// Mainboard fan headers (RPM), 0-1 of Power.FanMaxRpm: "CPU Fan" / "Pump Fan" = CPU cooler,
        /// the "System Fan" headers = case fans. Headers reading 0 RPM have nothing plugged in.
        public static void PickFans(List<HardwareInfo> hw, out double? cooler, out double? caseFans)
        {
            var c = new List<double>();
            var s = new List<double>();
            foreach (var h in hw.Where(h => h.Type == "SuperIO" || h.Type == "EmbeddedController"))
                foreach (var x in h.Sensors.Where(x => x.Type == "Fan" && x.Value.HasValue && x.Value.Value > 100))
                {
                    double f = Math.Min(1, x.Value.Value / Power.FanMaxRpm);
                    if (x.Name.StartsWith("CPU", StringComparison.OrdinalIgnoreCase) ||
                        x.Name.StartsWith("Pump", StringComparison.OrdinalIgnoreCase)) c.Add(f);
                    else s.Add(f);
                }
            cooler = c.Count > 0 ? (double?)c.Average() : null;
            caseFans = s.Count > 0 ? (double?)s.Average() : null;
        }

        public static void PickVram(List<HardwareInfo> hw, out double? usedGb, out double? totalGb)
        {
            usedGb = null; totalGb = null;
            var gpu = SelectGpu(hw);
            if (gpu == null) return;
            foreach (var n in VramUsedNames)
            {
                var v = Find(gpu.Sensors, "SmallData", n);
                if (v.HasValue) { usedGb = v.Value / 1024; break; }
            }
            var t = Find(gpu.Sensors, "SmallData", VramTotalName);
            if (t.HasValue) totalGb = t.Value / 1024;
        }
    }

    public class Snapshot
    {
        public double? CpuLoad, CpuTemp, GpuLoad, GpuTemp, RamUsed, RamTotal, VramUsed, VramTotal;
        public double? CpuPower, GpuPower, FanCooler, FanCase, DiskActive;
        public double? DiskRead, DiskWrite;                       // MB/s, all disks
        public string Note = "";                                  // yellow line at the bottom of the card
        public Snapshot Clone() { return (Snapshot)MemberwiseClone(); }
    }

    // LibreHardwareMonitor access. Kept in its own class so LibreHardwareMonitorLib.dll is only
    // loaded when first used (a missing DLL then becomes a normal, catchable exception).
    static class Lhm
    {
        /// all = also mainboard, memory, storage, PSU... (only for --sensors).
        public static object Open(bool all = false)
        {
            var c = new LibreHardwareMonitor.Hardware.Computer();
            c.IsCpuEnabled = true;
            c.IsGpuEnabled = true;
            c.IsMotherboardEnabled = true;                    // fan speeds
            if (all)
            {
                c.IsMemoryEnabled = true;
                c.IsStorageEnabled = true;
                c.IsPsuEnabled = true;
                c.IsControllerEnabled = true;
            }
            c.Open();
            return c;
        }

        public static void Close(object computer)
        {
            ((LibreHardwareMonitor.Hardware.Computer)computer).Close();
        }

        public static List<HardwareInfo> Read(object computer)
        {
            var result = new List<HardwareInfo>();
            foreach (var hw in ((LibreHardwareMonitor.Hardware.Computer)computer).Hardware)
                Visit(hw, result);
            return result;
        }

        static void Visit(LibreHardwareMonitor.Hardware.IHardware hw, List<HardwareInfo> result)
        {
            hw.Update();
            var info = new HardwareInfo(hw.HardwareType.ToString(), hw.Name);
            foreach (var s in hw.Sensors)
            {
                float? v = s.Value;
                info.Sensors.Add(new SensorInfo(s.SensorType.ToString(), s.Name, v.HasValue ? (double?)v.Value : null));
            }
            result.Add(info);
            foreach (var sub in hw.SubHardware) Visit(sub, result);
        }
    }

    // Background thread: reads every second, UI only takes snapshots (never touches .NET sensor
    // objects from the UI thread).
    public class SensorReader
    {
        public const string NoteNoAdmin = "Chạy không có quyền Admin: không đọc được nhiệt độ CPU";
        public const string NoteLhmFail = "Không nạp được LibreHardwareMonitor";
        public const string NoteSensorErr = "Lỗi đọc cảm biến (xem widget.log)";

        readonly bool demo, isAdmin;
        readonly object gate = new object();
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Thread thread;
        Snapshot data = new Snapshot();
        object computer;
        string lhmNote = "", lastError;
        PerformanceCounter cpuCounter, diskIdle, diskRead, diskWrite;
        public Action<Snapshot> OnSample;                        // called on this thread with every reading

        public SensorReader(bool demo, bool isAdmin)
        {
            this.demo = demo;
            this.isAdmin = isAdmin;
            thread = new Thread(Run) { IsBackground = true, Name = "sensors" };
        }

        public void Start() { thread.Start(); }

        public void Stop()
        {
            stop.Set();
            thread.Join(3000);
        }

        public Snapshot GetSnapshot()
        {
            lock (gate) return data.Clone();
        }

        void Publish(Snapshot s)
        {
            lock (gate) data = s;
            var cb = OnSample;
            if (cb == null) return;
            try { cb(s); }
            catch (Exception ex) { Log.Error("Sample handler failed", ex); }
        }

        void Run()
        {
            try
            {
                if (demo)
                {
                    var sw = Stopwatch.StartNew();
                    do Publish(DemoTick(sw.Elapsed.TotalSeconds));
                    while (!stop.WaitOne(1000));
                    return;
                }
                Init();
                do Tick();
                while (!stop.WaitOne(1000));
            }
            catch (Exception ex)
            {
                Log.Error("Sensor thread crashed", ex);
            }
            finally
            {
                if (computer != null)
                {
                    try { Lhm.Close(computer); }
                    catch (Exception ex) { Log.Error("computer.Close() failed", ex); }
                }
            }
        }

        static Snapshot DemoTick(double t)
        {
            return new Snapshot
            {
                CpuTemp = 58 + 22 * Math.Sin(t / 7), CpuLoad = 45 + 40 * Math.Sin(t / 3),
                GpuTemp = 62 + 24 * Math.Sin(t / 9 + 2), GpuLoad = 50 + 45 * Math.Sin(t / 4 + 1),
                RamUsed = 11 + 3 * Math.Sin(t / 11), RamTotal = 15.8,
                VramUsed = 5 + 2.6 * Math.Sin(t / 6), VramTotal = 8,
                CpuPower = 40 + 60 * Math.Max(0, Math.Sin(t / 3)), GpuPower = 60 + 140 * Math.Max(0, Math.Sin(t / 4 + 1)),
                FanCooler = 0.5 + 0.3 * Math.Sin(t / 7), FanCase = 0.6 + 0.2 * Math.Sin(t / 9), DiskActive = 10 + 10 * Math.Sin(t),
                DiskRead = Math.Max(0, 180 * Math.Sin(t / 5)), DiskWrite = Math.Max(0, 6 * Math.Sin(t / 2)),
            };
        }

        void Init()
        {
            try
            {
                diskIdle = new PerformanceCounter("PhysicalDisk", "% Idle Time", "_Total");
                diskRead = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
                diskWrite = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
                diskIdle.NextValue(); diskRead.NextValue(); diskWrite.NextValue();
            }
            catch (Exception ex) { Log.Error("Disk counters unavailable", ex); }
            try
            {
                computer = Lhm.Open();
                Log.Info("LibreHardwareMonitor loaded (admin=" + isAdmin + ")");
            }
            catch (Exception ex)
            {
                Log.Error("Cannot load LibreHardwareMonitor", ex);
                string reason = ex.GetType().Name;
                if (ex is FileNotFoundException) reason = "thiếu DLL trong lib\\";
                lhmNote = NoteLhmFail + ": " + reason;
                try { cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpuCounter.NextValue(); }
                catch (Exception ex2) { Log.Error("CPU counter unavailable", ex2); }
            }
        }

        void Tick()
        {
            var s = new Snapshot();
            string error = null;
            if (computer != null)
            {
                try
                {
                    var hw = Lhm.Read(computer);
                    string name;                                  // names are only printed by --sensors
                    Picker.PickCpu(hw, out name, out s.CpuLoad, out s.CpuTemp);
                    Picker.PickGpu(hw, out name, out s.GpuLoad, out s.GpuTemp);
                    Picker.PickVram(hw, out s.VramUsed, out s.VramTotal);
                    Picker.PickPower(hw, out s.CpuPower, out s.GpuPower);
                    Picker.PickFans(hw, out s.FanCooler, out s.FanCase);
                }
                catch (Exception ex)
                {
                    error = ex.ToString();
                }
            }
            if (error != null && error != lastError) Log.Error("Sensor read failed: " + error, null);   // log once per distinct error
            lastError = error;

            if (!s.CpuLoad.HasValue && cpuCounter != null)
            {
                try { s.CpuLoad = cpuCounter.NextValue(); } catch { }
            }
            double total, used;
            if (Win.GetMemory(out total, out used)) { s.RamTotal = total; s.RamUsed = used; }
            if (diskIdle != null)
            {
                try { s.DiskActive = Math.Max(0, Math.Min(100, 100 - diskIdle.NextValue())); } catch { }
            }
            const double MB = 1024 * 1024;
            if (diskRead != null)
            {
                try { s.DiskRead = Math.Max(0, diskRead.NextValue() / MB); s.DiskWrite = Math.Max(0, diskWrite.NextValue() / MB); } catch { }
            }

            if (lhmNote != "") s.Note = lhmNote;
            else if (error != null) s.Note = NoteSensorErr;
            else if (!isAdmin) s.Note = NoteNoAdmin;
            Publish(s);
        }
    }

    static class SensorDump
    {
        public static int Run()
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;   // "6.9", not "6,9"
            // Everything printed also goes to %APPDATA%\CoreGlow\sensors.txt.
            var copy = new StringWriter();
            var console = Console.Out;
            Console.SetOut(new Tee(console, copy));
            try { return Dump(); }
            finally
            {
                Console.SetOut(console);
                try { File.WriteAllText(Path.Combine(Program.DataDir, "sensors.txt"), copy.ToString()); } catch { }
            }
        }

        class Tee : TextWriter
        {
            readonly TextWriter a, b;
            public Tee(TextWriter a, TextWriter b) { this.a = a; this.b = b; }
            public override System.Text.Encoding Encoding { get { return a.Encoding; } }
            public override void Write(char c) { a.Write(c); b.Write(c); }
            public override void Write(string s) { a.Write(s); b.Write(s); }
            public override void WriteLine(string s) { a.WriteLine(s); b.WriteLine(s); }
        }

        static int Dump()
        {
            object computer;
            try { computer = Lhm.Open(true); }
            catch (Exception ex)
            {
                Console.WriteLine("Không nạp được LibreHardwareMonitor:");
                Console.WriteLine(ex);
                return 1;
            }
            try
            {
                var hw = Lhm.Read(computer);
                foreach (var h in hw)
                {
                    Console.WriteLine();
                    Console.WriteLine("[" + h.Type + "] " + h.Name);
                    foreach (var s in h.Sensors)
                        Console.WriteLine(string.Format("    {0,-14} {1,-32} {2}", s.Type, s.Name,
                            s.Value.HasValue ? s.Value.Value.ToString("0.0") : "None"));
                }
                string name; double? load, temp, used, total;
                Console.WriteLine();
                Console.WriteLine("--- Widget sẽ dùng ---");
                Picker.PickCpu(hw, out name, out load, out temp);
                Console.WriteLine("CPU: name={0} load={1} temp={2}", name, load, temp);
                Picker.PickGpu(hw, out name, out load, out temp);
                Console.WriteLine("GPU: name={0} load={1} temp={2}", name, load, temp);
                Picker.PickVram(hw, out used, out total);
                Console.WriteLine("VRAM: used_gb={0:0.00} total_gb={1:0.00}", used, total);
                double? cpuW, gpuW, cooler, caseFans;
                Picker.PickPower(hw, out cpuW, out gpuW);
                Picker.PickFans(hw, out cooler, out caseFans);
                Console.WriteLine("Power: cpu_w={0:0.0} gpu_w={1:0.0}  fans: cooler={2:0.00} case={3:0.00}", cpuW, gpuW, cooler, caseFans);
                if (!Win.IsAdmin())
                {
                    Console.WriteLine();
                    Console.WriteLine("(Chưa chạy Admin: nhiệt độ CPU sẽ là None)");
                }
            }
            finally
            {
                Lhm.Close(computer);
            }
            return 0;
        }
    }
}
