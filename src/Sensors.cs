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
        public string CpuName = "", GpuName = "", Note = "";
        public Snapshot Clone() { return (Snapshot)MemberwiseClone(); }
    }

    // LibreHardwareMonitor access. Kept in its own class so LibreHardwareMonitorLib.dll is only
    // loaded when first used (a missing DLL then becomes a normal, catchable exception).
    static class Lhm
    {
        public static object Open()
        {
            var c = new LibreHardwareMonitor.Hardware.Computer();
            c.IsCpuEnabled = true;
            c.IsGpuEnabled = true;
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
        public const string NoteNoPawnIO = "Chưa cài PawnIO: chuột phải → Cài PawnIO";
        public const string NoteLhmFail = "Không nạp được LibreHardwareMonitor";
        public const string NoteSensorErr = "Lỗi đọc cảm biến (xem widget.log)";

        readonly bool demo, isAdmin;
        readonly object gate = new object();
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Thread thread;
        Snapshot data = new Snapshot();
        object computer;
        string lhmNote = "", lastError;
        int cpuTempMisses;
        PerformanceCounter cpuCounter;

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
                CpuName = "Demo CPU", GpuName = "Demo GPU",
                CpuTemp = 58 + 22 * Math.Sin(t / 7), CpuLoad = 45 + 40 * Math.Sin(t / 3),
                GpuTemp = 62 + 24 * Math.Sin(t / 9 + 2), GpuLoad = 50 + 45 * Math.Sin(t / 4 + 1),
                RamUsed = 11 + 3 * Math.Sin(t / 11), RamTotal = 15.8,
                VramUsed = 5 + 2.6 * Math.Sin(t / 6), VramTotal = 8,
            };
        }

        void Init()
        {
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
                    string cpuName, gpuName;
                    double? a, b, c, d;
                    Picker.PickCpu(hw, out cpuName, out a, out b);
                    s.CpuName = cpuName ?? ""; s.CpuLoad = a; s.CpuTemp = b;
                    Picker.PickGpu(hw, out gpuName, out a, out b);
                    s.GpuName = gpuName ?? ""; s.GpuLoad = a; s.GpuTemp = b;
                    Picker.PickVram(hw, out c, out d);
                    s.VramUsed = c; s.VramTotal = d;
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

            cpuTempMisses = s.CpuTemp.HasValue ? 0 : cpuTempMisses + 1;
            if (lhmNote != "") s.Note = lhmNote;
            else if (error != null) s.Note = NoteSensorErr;
            else if (!isAdmin) s.Note = NoteNoAdmin;
            else if (cpuTempMisses >= 3) s.Note = NoteNoPawnIO;
            Publish(s);
        }
    }

    static class SensorDump
    {
        public static int Run()
        {
            Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;   // "6.9", not "6,9"
            object computer;
            try { computer = Lhm.Open(); }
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
