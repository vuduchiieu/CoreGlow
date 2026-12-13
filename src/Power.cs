using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CoreGlow
{
    // What goes into one power estimate (one per second).
    public class PowerInput
    {
        public double? CpuW, GpuW;                // measured package / board power
        public double? CpuLoad, GpuLoad, CpuTemp;
        public double? FanCooler, FanCase;        // 0-1 of full speed: CPU cooler fans, case fans (null = unknown)
        public double? DiskActive;                // % of time the SSD is busy
        public int RamSticks = Power.RamSticksDefault;
        public bool Ddr5;
        public double MonitorsW;                  // connected monitors while lit
        public bool DisplaysOn = true;
        public int Monitors;
    }

    // Watts at the wall, split by part. Cpu/Gpu/Board/Ram/Ssd/Fans are DC (inside the case).
    public class PowerBreakdown
    {
        public double Cpu, Gpu, Board, Ram, Ssd, Fans, PsuLoss, Monitors;
        public bool CpuEstimated, GpuEstimated;
        public double Dc { get { return Cpu + Gpu + Board + Ram + Ssd + Fans; } }
        public double Rest { get { return Board + Ram + Ssd + Fans + PsuLoss; } }   // case minus CPU/GPU
        public double Wall { get { return Dc + PsuLoss + Monitors; } }
    }

    // Power model for this PC: CPU and GPU are measured, the rest is estimated from live load.
    // Numbers are for i5-14400F / RTX 3070 / 2x DDR4 / 1 NVMe / 4 LED fans + 2 cooler fans /
    // Cooler Master 750 W 80 Plus Gold on 220 V / ASUS VA27AQ + Philips 240V5.
    public static class Power
    {
        public const double PricePerKwh = 4000;           // đ per kWh, fixed

        // Mainboard: chipset etc. + CPU VRM losses (the measured CPU power is after the VRM).
        public const double BoardBaseW = 15, VrmLoss = 0.10;
        // RAM per stick: idle -> full memory traffic (follows CPU load).
        public const int RamSticksDefault = 2;
        public const double Ddr4IdleW = 2.0, Ddr4PeakW = 4.0, Ddr5IdleW = 2.5, Ddr5PeakW = 5.0;
        // NVMe SSD: idle -> busy all the time.
        public const double SsdIdleW = 1.0, SsdPeakW = 5.5;
        // Fans: motor power grows with the cube of speed; the 4 case fans also have LEDs.
        public const int CoolerFans = 2, CaseFans = 4, LedFans = 4;
        public const double FanMinW = 0.25, FanSpanW = 1.6, FanLedW = 1.2, FanMaxRpm = 1800;
        // PSU 750 W 80 Plus Gold at 230 V: efficiency by load (fraction of 750 W).
        public const double PsuRatedW = 750;
        static readonly double[,] PsuCurve =
        {
            { 0.00, 0.60 }, { 0.02, 0.66 }, { 0.05, 0.76 }, { 0.10, 0.84 },
            { 0.20, 0.89 }, { 0.50, 0.91 }, { 1.00, 0.88 },
        };
        // Monitors (own power plugs, not through the PSU): watts while lit, by model name.
        public const double MonitorDefaultW = 20, MonitorOffW = 0.5;
        static readonly Dictionary<string, double> MonitorW = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            { "VA27AQ", 25 },                              // ASUS 27" 2K
            { "240V5", 17 },                               // Philips 24" Full HD
        };

        public static double MonitorWatts(string model)
        {
            if (string.IsNullOrEmpty(model)) return MonitorDefaultW;
            foreach (var kv in MonitorW)
                if (model.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0) return kv.Value;
            return MonitorDefaultW;
        }

        public static double PsuEfficiency(double dcW)
        {
            double f = Math.Max(0, dcW / PsuRatedW);
            int n = PsuCurve.GetLength(0);
            if (f >= PsuCurve[n - 1, 0]) return PsuCurve[n - 1, 1];
            for (int i = 1; i < n; i++)
                if (f <= PsuCurve[i, 0])
                {
                    double x0 = PsuCurve[i - 1, 0], x1 = PsuCurve[i, 0];
                    double y0 = PsuCurve[i - 1, 1], y1 = PsuCurve[i, 1];
                    return y0 + (y1 - y0) * (f - x0) / (x1 - x0);
                }
            return PsuCurve[n - 1, 1];
        }

        /// Fan speed 0-1 when the board reports no fan: fans follow the CPU temperature.
        public static double FanFracFromTemp(double? cpuTemp)
        {
            if (!cpuTemp.HasValue) return 0.5;
            return 0.35 + 0.65 * Clamp01((cpuTemp.Value - 40) / 40);
        }

        public static PowerBreakdown Estimate(PowerInput i)
        {
            var b = new PowerBreakdown();
            double cpuLoad = Clamp01((i.CpuLoad ?? 0) / 100), gpuLoad = Clamp01((i.GpuLoad ?? 0) / 100);

            b.CpuEstimated = !i.CpuW.HasValue;
            b.Cpu = i.CpuW ?? 10 + 100 * cpuLoad;          // no sensor: rough guess from load
            b.GpuEstimated = !i.GpuW.HasValue;
            b.Gpu = i.GpuW ?? 15 + 200 * gpuLoad;

            b.Board = BoardBaseW + VrmLoss * b.Cpu;
            double idle = i.Ddr5 ? Ddr5IdleW : Ddr4IdleW, peak = i.Ddr5 ? Ddr5PeakW : Ddr4PeakW;
            b.Ram = Math.Max(1, i.RamSticks) * (idle + (peak - idle) * cpuLoad);
            b.Ssd = SsdIdleW + (SsdPeakW - SsdIdleW) * Clamp01((i.DiskActive ?? 0) / 100);
            double fromTemp = FanFracFromTemp(i.CpuTemp);
            double cooler = i.FanCooler ?? i.FanCase ?? fromTemp, caseFan = i.FanCase ?? i.FanCooler ?? fromTemp;
            b.Fans = CoolerFans * FanW(cooler) + CaseFans * FanW(caseFan) + LedFans * FanLedW;

            double dc = b.Dc;
            b.PsuLoss = dc / PsuEfficiency(dc) - dc;
            b.Monitors = i.DisplaysOn ? i.MonitorsW : i.Monitors * MonitorOffW;
            return b;
        }

        static double FanW(double frac) { frac = Clamp01(frac); return FanMinW + FanSpanW * frac * frac * frac; }

        public static double Cost(double wh) { return wh / 1000 * PricePerKwh; }

        static double Clamp01(double v) { return Math.Max(0, Math.Min(1, v)); }
    }

    public static class FmtMoney
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// "125.400 đ" (rounded to 100 đ above 10.000 đ).
        public static string Vnd(double v)
        {
            double r = v >= 10000 ? Math.Round(v / 100) * 100 : Math.Round(v);
            return r.ToString("#,0", Inv).Replace(',', '.') + " đ";
        }

        /// "125k" / "1,2tr" for chart axes.
        public static string VndShort(double v)
        {
            if (v >= 1000000) return (v / 1000000).ToString(v >= 10000000 ? "0" : "0.#", Inv).Replace('.', ',') + "tr";
            if (v >= 1000) return (v / 1000).ToString(v >= 10000 ? "0" : "0.#", Inv).Replace('.', ',') + "k";
            return Math.Round(v).ToString(Inv);
        }

        /// "12,35 kWh" / "850 Wh".
        public static string Energy(double wh)
        {
            if (wh < 1000) return Math.Round(wh).ToString(Inv) + " Wh";
            return (wh / 1000).ToString(wh >= 100000 ? "0.0" : "0.00", Inv).Replace('.', ',') + " kWh";
        }
    }
}
