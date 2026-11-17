using System;
using System.Collections.Generic;
using System.IO;

namespace CoreGlow
{
    // "CoreGlow.exe --selftest": checks the pure logic (sensor picking, colours, formatting,
    // config) with fake data, so changes can be verified without real sensors.
    static class SelfTest
    {
        static int failures;

        public static int Run()
        {
            SensorPicking();
            Colours();
            Formatting();
            ConfigRoundTrip();
            Console.WriteLine(failures == 0 ? "selftest: all ok" : "selftest: " + failures + " FAILED");
            return failures == 0 ? 0 : 1;
        }

        static void Check(bool ok, string what)
        {
            if (ok) return;
            failures++;
            Console.WriteLine("FAIL: " + what);
        }

        static HardwareInfo H(string type, string name, params SensorInfo[] sensors)
        {
            var h = new HardwareInfo(type, name);
            h.Sensors.AddRange(sensors);
            return h;
        }

        static SensorInfo S(string type, string name, double? v) { return new SensorInfo(type, name, v); }

        static void SensorPicking()
        {
            string name; double? load, temp, used, total;
            var intel = H("Cpu", "i7", S("Load", "CPU Core #1", 10), S("Load", "CPU Total", 23.4),
                          S("Temperature", "Core #1 Distance to TjMax", 90), S("Temperature", "Core Max", 60),
                          S("Temperature", "CPU Package", 61));
            Picker.PickCpu(new List<HardwareInfo> { intel }, out name, out load, out temp);
            Check(name == "i7" && load == 23.4 && temp == 61, "intel cpu");

            var amd = H("Cpu", "R7", S("Load", "CPU Total", 5), S("Temperature", "Core (Tctl/Tdie)", 55),
                        S("Temperature", "CCD1 (Tdie)", 50));
            Picker.PickCpu(new List<HardwareInfo> { amd }, out name, out load, out temp);
            Check(temp == 55, "amd cpu temp");

            var odd = H("Cpu", "X", S("Temperature", "Core #1 Distance to TjMax", 90), S("Temperature", "Foo", 40),
                        S("Temperature", "Bar", 45));
            Picker.PickCpu(new List<HardwareInfo> { odd }, out name, out load, out temp);
            Check(load == null && temp == 45, "cpu temp fallback skips distance-to-TjMax");

            var noPawnIO = H("Cpu", "X", S("Load", "CPU Total", 5), S("Temperature", "CPU Package", null));
            Picker.PickCpu(new List<HardwareInfo> { noPawnIO }, out name, out load, out temp);
            Check(load == 5 && temp == null, "cpu without PawnIO");

            Picker.PickCpu(new List<HardwareInfo>(), out name, out load, out temp);
            Check(name == null && load == null && temp == null, "no cpu");

            var igpu = H("GpuIntel", "UHD", S("Load", "D3D 3D", 3));
            var nv = H("GpuNvidia", "RTX 3070", S("Temperature", "GPU Core", 48), S("Temperature", "GPU Hot Spot", 58),
                       S("Load", "GPU Core", 12), S("Load", "GPU Memory", 40),
                       S("SmallData", "D3D Dedicated Memory Used", 1057.4), S("SmallData", "GPU Memory Total", 8192),
                       S("SmallData", "GPU Memory Used", 1224));
            Picker.PickGpu(new List<HardwareInfo> { igpu, nv }, out name, out load, out temp);
            Check(name == "RTX 3070" && load == 12 && temp == 48, "discrete gpu preferred");
            Picker.PickGpu(new List<HardwareInfo> { igpu }, out name, out load, out temp);
            Check(name == "UHD" && load == 3 && temp == null, "integrated gpu fallback");

            var amdg = H("GpuAmd", "RX", S("Load", "GPU Memory", 40), S("Load", "D3D 3D", 70),
                         S("Temperature", "GPU Hot Spot", 60), S("Temperature", "GPU Memory", 50),
                         S("SmallData", "D3D Dedicated Memory Used", 2048));
            Picker.PickGpu(new List<HardwareInfo> { amdg }, out name, out load, out temp);
            Check(load == 70 && temp == 60, "amd gpu fallbacks");

            Picker.PickVram(new List<HardwareInfo> { igpu, nv }, out used, out total);
            Check(Math.Abs(used.Value - 1224 / 1024.0) < 1e-9 && total == 8, "vram nvidia");
            Picker.PickVram(new List<HardwareInfo> { amdg }, out used, out total);
            Check(used == 2 && total == null, "vram d3d fallback");
        }

        static void Colours()
        {
            var cases = new Dictionary<double, string>
            {
                { 0, "cool" }, { 49.9, "cool" }, { 50, "good" }, { 64.9, "good" }, { 65, "mid" },
                { 74.9, "mid" }, { 75, "warm" }, { 84.9, "warm" }, { 85, "hot" }, { 120, "hot" },
            };
            foreach (var c in cases)
                Check(Theme.LevelKey(c.Key) == c.Value, "level " + c.Key);
            Check(Theme.LevelKey(null) == "none", "level none");
            foreach (var th in new[] { Theme.Dark, Theme.Light })
                foreach (var k in new[] { "cool", "good", "mid", "warm", "hot", "none" })
                    Check(th.Levels.ContainsKey(k), th.Name + " has " + k);
        }

        static void Formatting()
        {
            Check(Fmt.MemText(14.23, 31.8) == "14.2/32 GB", "mem text");
            Check(Fmt.MemText(1.195, 8.0) == "1.2/8 GB", "vram text");
            Check(Fmt.MemText(null, 8) == "--" && Fmt.MemText(2.0, null) == "2.0 GB", "mem text missing");
            Check(Fmt.MemPercent(4, 8) == 50 && Fmt.MemPercent(1, null) == null, "mem percent");
            Check(Fmt.TempFill(65) == 65 && Fmt.TempFill(130) == 100 && Fmt.TempFill(null) == 0, "temp fill");
            Check(Fmt.Temp(64.6) == "65°" && Fmt.Temp(null) == "--", "temp text");
            Check(Fmt.Pct(23.4) == "23%" && Fmt.Pct(null) == "--%", "pct text");
        }

        static void ConfigRoundTrip()
        {
            string path = Path.Combine(Path.GetTempPath(), "coreglow_selftest_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var c = Config.Load(path);
                Check(c.Scale == 1.0 && c.ShowBg && !c.Locked && c.Px == null, "config defaults");
                c.Px = -304; c.Py = 24; c.Scale = 1.5; c.Locked = true; c.ShowBg = false; c.PawnIOAsked = true;
                c.Save();
                var d = Config.Load(path);
                Check(d.Px == -304 && d.Py == 24 && d.Scale == 1.5 && d.Locked && !d.ShowBg && d.PawnIOAsked,
                      "config round trip");
                File.WriteAllText(path, "{ not json");
                var e = Config.Load(path);
                Check(e.Scale == 1.0 && e.ShowBg, "broken config falls back to defaults");
                File.WriteAllText(path, "{\"scale\": 99, \"px\": \"x\"}");
                var f = Config.Load(path);
                Check(f.Scale == Config.ScaleMax && f.Px == null, "config clamps / ignores bad values");
            }
            finally
            {
                try { File.Delete(path); } catch { }
            }
        }
    }
}
