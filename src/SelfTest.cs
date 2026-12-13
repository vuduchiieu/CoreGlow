using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
            PowerModel();
            History();
            PeriodSplit();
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
            Check(Theme.PingKey(12, true) == "good" && Theme.PingKey(49.9, true) == "good" &&
                  Theme.PingKey(50, true) == "mid" && Theme.PingKey(100, true) == "warm" &&
                  Theme.PingKey(150, true) == "hot", "ping levels");
            Check(Theme.PingKey(null, true) == "hot" && Theme.PingKey(null, false) == "none", "ping lost / waiting");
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
            Check(Fmt.Ping(23.4, true) == "23" && Fmt.Ping(1500, true) == "999+", "ping text");
            Check(Fmt.Ping(null, true) == "×" && Fmt.Ping(null, false) == "--", "ping text missing");
        }

        static bool Near(double a, double b, double tol = 1e-6) { return Math.Abs(a - b) <= tol; }

        static void PowerModel()
        {
            Check(Near(Power.PsuEfficiency(375), 0.91) && Near(Power.PsuEfficiency(750), 0.88) &&
                  Near(Power.PsuEfficiency(5000), 0.88), "psu curve points");
            Check(Near(Power.PsuEfficiency(112.5), 0.865), "psu curve interpolates (15% load)");
            Check(Power.PsuEfficiency(40) < Power.PsuEfficiency(150), "psu worse at light load");

            var idle = Power.Estimate(new PowerInput { CpuW = 20, GpuW = 25, CpuLoad = 5, CpuTemp = 40, FanCooler = 0.4, FanCase = 0.5,
                                                       DiskActive = 0, Monitors = 2, MonitorsW = 42 });
            var game = Power.Estimate(new PowerInput { CpuW = 90, GpuW = 210, CpuLoad = 60, CpuTemp = 75, FanCooler = 0.9, FanCase = 0.8,
                                                       DiskActive = 30, Monitors = 2, MonitorsW = 42 });
            Check(Near(idle.Board, 17) && Near(game.Board, 24), "board = base + VRM loss");
            Check(idle.Ram < game.Ram && Near(idle.Ram, 2 * 2.1), "ram follows cpu load (ddr4)");
            Check(idle.Fans < game.Fans && game.Fans < 20, "fans follow speed");
            Check(idle.Rest > 25 && idle.Rest < 50 && game.Rest > 45 && game.Rest < 90, "rest of case in range");
            Check(Near(game.Wall, game.Dc + game.PsuLoss + 42) && game.PsuLoss > 0, "wall = dc + psu loss + monitors");
            var off = Power.Estimate(new PowerInput { CpuW = 20, GpuW = 25, Monitors = 2, MonitorsW = 42, DisplaysOn = false });
            Check(Near(off.Monitors, 1), "monitors off");
            var noSensor = Power.Estimate(new PowerInput { CpuLoad = 50, GpuLoad = 50 });
            Check(noSensor.CpuEstimated && noSensor.GpuEstimated && noSensor.Cpu > 0, "missing power sensors are estimated");
            Check(Near(Power.FanFracFromTemp(40), 0.35) && Near(Power.FanFracFromTemp(90), 1), "fan from temp");
            Check(Power.MonitorWatts("VA27AQ") == 25 && Power.MonitorWatts("PHL 240V5") == 17 &&
                  Power.MonitorWatts("") == Power.MonitorDefaultW, "monitor table");

            Check(Near(Power.Cost(1000), 4000), "4000 d per kWh");
            Check(FmtMoney.Vnd(125437) == "125.400 đ" && FmtMoney.Vnd(850.4) == "850 đ" && FmtMoney.Vnd(0) == "0 đ", "vnd text");
            Check(FmtMoney.VndShort(12500) == "13k" && FmtMoney.VndShort(2500) == "2,5k" && FmtMoney.VndShort(1500000) == "1,5tr", "vnd short");
            Check(FmtMoney.Energy(850) == "850 Wh" && FmtMoney.Energy(12345) == "12,35 kWh", "energy text");
            Check(Fmt.Rate(0.42) == "0,4 MB/s" && Fmt.Rate(12.34) == "12,3 MB/s" && Fmt.Rate(512.4) == "512 MB/s" &&
                  Fmt.Rate(3100) == "3,0 GB/s" && Fmt.Rate(null) == "-- MB/s", "disk rate text");

            var hw = new List<HardwareInfo>
            {
                H("Cpu", "i5", S("Power", "CPU Package", 34.1), S("Power", "CPU Cores", 32)),
                H("GpuNvidia", "3070", S("Power", "GPU Package", 50)),
                H("SuperIO", "NCT6687D", S("Fan", "CPU Fan", 900), S("Fan", "Pump Fan", 900), S("Fan", "System Fan #1", 1260),
                  S("Fan", "System Fan #2", 0), S("Control", "System Fan #1", 65)),
            };
            double? cpuW, gpuW, cooler, caseFans;
            Picker.PickPower(hw, out cpuW, out gpuW);
            Check(cpuW == 34.1 && gpuW == 50, "power sensors");
            Picker.PickFans(hw, out cooler, out caseFans);
            Check(Near(cooler.Value, 0.5) && Near(caseFans.Value, 0.7), "fan groups skip empty headers");
            Picker.PickFans(new List<HardwareInfo>(), out cooler, out caseFans);
            Check(cooler == null && caseFans == null, "no fans");
        }

        static void History()
        {
            var r = new HourRec { Hour = new DateTime(2026, 12, 6, 14, 0, 0) };
            var s = new Snapshot { CpuLoad = 120, CpuTemp = 60, GpuLoad = 50, RamUsed = 10 };
            var b = new PowerBreakdown { Cpu = 50, Gpu = 100, Board = 20, Ram = 4, Ssd = 1, Fans = 10, PsuLoss = 20, Monitors = 42 };
            for (int i = 0; i < 3600; i++) Recorder.AddSample(r, s, b, 1, i % 100 == 0 ? (double?)null : 20 + i % 3, true);
            Check(Near(r.Wh, 247, 1e-6) && Near(r.WhRest, 55, 1e-6) && Near(r.WhMon, 42, 1e-6) && Near(r.MaxW, 247), "hour energy");
            Check(r.CpuLoad.Max == 100 && r.CpuTemp.Avg == 60 && r.GpuTemp.N == 0, "hour stats");
            Check(r.DiskRead.N == 0, "no disk reading recorded as none");
            Check(r.PingLost == 36 && Near(r.LostPct.Value, 1), "ping loss");
            Check(Near(r.Cost, 988), "hour cost");

            var back = HourRec.FromCsv(HourRec.CsvHeader().Split(','), r.ToCsv());
            Check(back != null && back.Hour == r.Hour && Near(back.Wh, r.Wh, 0.001) && back.Ping.N == r.Ping.N &&
                  Near(back.Ping.Avg.Value, r.Ping.Avg.Value, 0.001) && back.GpuTemp.N == 0, "csv round trip");
            Check(HourRec.FromCsv(new[] { "hour" }, "garbage") == null, "bad csv line");
            var old = HourRec.FromCsv(new[] { "hour", "wh" }, "2026-01-02 03:00,12.5");
            Check(old != null && Near(old.Wh, 12.5) && old.Ping.N == 0, "csv with fewer columns");

            var m = new HourRec();
            m.Merge(r);
            m.Merge(r);
            Check(Near(m.Wh, 494, 1e-6) && Near(m.Secs, 7200) && m.Ping.N == 2 * r.Ping.N && Near(m.CpuTemp.Avg.Value, 60), "merge");

            string path = Path.Combine(Path.GetTempPath(), "coreglow_selftest_" + Guid.NewGuid().ToString("N") + ".csv");
            try
            {
                File.WriteAllText(path, HourRec.CsvHeader() + "\n" + r.ToCsv() + "\n\nnot,a,row\n");
                var list = Recorder.Load(path);
                Check(list.Count == 1 && Near(list[0].Wh, r.Wh, 0.001), "load month file");
            }
            finally { try { File.Delete(path); } catch { } }
        }

        static void PeriodSplit()
        {
            var sat = new DateTime(2026, 12, 5, 15, 30, 0);
            Check(Periods.StartOf(Period.Week, sat) == new DateTime(2026, 11, 30), "week starts monday");
            Check(Periods.StartOf(Period.Week, new DateTime(2026, 12, 6)) == new DateTime(2026, 11, 30), "sunday is end of week");
            Check(Periods.StartOf(Period.Month, sat) == new DateTime(2026, 12, 1) && Periods.StartOf(Period.Year, sat) == new DateTime(2026, 1, 1), "month/year start");
            var hours = new List<HourRec>
            {
                new HourRec { Hour = new DateTime(2026, 12, 5, 15, 0, 0), Wh = 100, Secs = 3600 },
                new HourRec { Hour = new DateTime(2026, 12, 5, 16, 0, 0), Wh = 50, Secs = 1800 },
                new HourRec { Hour = new DateTime(2026, 12, 7, 1, 0, 0), Wh = 10, Secs = 600 },
            };
            var day = Periods.Split(Period.Day, new DateTime(2026, 12, 5), hours);
            Check(day.Count == 24 && Near(day[15].Total.Wh, 100) && Near(day[16].Total.Wh, 50) && day[23].Title == "23:00 – 24:00", "day buckets");
            var week = Periods.Split(Period.Week, new DateTime(2026, 11, 30), hours);
            Check(week.Count == 7 && week[0].Label == "T2" && week[6].Label == "CN" && Near(week[5].Total.Wh, 150) && Near(week.Sum(x => x.Total.Wh), 150), "week buckets");
            var month = Periods.Split(Period.Month, new DateTime(2026, 12, 1), hours);
            Check(month.Count == 31 && Near(month[6].Total.Wh, 10), "month buckets");
            Check(Periods.Split(Period.Month, new DateTime(2027, 2, 1), hours).Count == 28, "february");
            var year = Periods.Split(Period.Year, new DateTime(2026, 1, 1), hours);
            Check(year.Count == 12 && year[11].Label == "T12" && Near(year[11].Total.Wh, 160), "year buckets");
            Func<int[], List<Bucket>> mk = used =>
            {
                var l = Periods.Split(Period.Day, new DateTime(2026, 12, 5), new List<HourRec>());
                foreach (int u in used) l[u].Total.Secs = 60;
                return l;
            };
            var tr = Periods.Trim(mk(new[] { 14, 15, 16 }));
            Check(tr.Count == 6 && tr[0].Label == "13" && tr[5].Label == "18", "trim pads to 6 columns");
            tr = Periods.Trim(mk(new[] { 8, 9, 20 }));
            Check(tr.Count == 15 && tr[0].Label == "7" && tr[14].Label == "21", "trim keeps the gap between used hours");
            tr = Periods.Trim(mk(new[] { 23 }));
            Check(tr.Count == 6 && tr[0].Label == "18" && tr[5].Label == "23", "trim at the end of the day");
            tr = Periods.Trim(mk(new[] { 0 }));
            Check(tr.Count == 6 && tr[0].Label == "0", "trim at the start of the day");
            Check(Periods.Trim(mk(new int[0])).Count == 24, "nothing used: full day");
            Check(Periods.Duration(90) == "2 phút" && Periods.Duration(3600) == "1 giờ" && Periods.Duration(5460) == "1 giờ 31 phút", "duration text");
            Check(BarChart.NiceMax(830) == 1000 && BarChart.NiceMax(2100) == 2500 && BarChart.NiceMax(0) == 1000, "axis max");
        }

        static void ConfigRoundTrip()
        {
            string path = Path.Combine(Path.GetTempPath(), "coreglow_selftest_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var c = Config.Load(path);
                Check(c.Scale == 1.0 && c.ShowBg && !c.Locked && c.Px == null, "config defaults");
                c.Px = -304; c.Py = 24; c.Scale = 1.5; c.Locked = true; c.ShowBg = false;
                c.Save();
                var d = Config.Load(path);
                Check(d.Px == -304 && d.Py == 24 && d.Scale == 1.5 && d.Locked && !d.ShowBg,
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
