using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Media;

namespace CoreGlow
{
    // Colour themes, picked automatically from Windows (Settings > Personalization > Colors).
    // Each colour level has two colours: rings/bars are a gradient from the 1st to the 2nd,
    // text uses the 1st.
    public class Theme
    {
        // One colour scale for everything that fills up (temperature ring in °C, RAM/VRAM bars
        // and usage in %): below 50 blue, 50-64 green, 65-74 yellow, 75-84 orange, 85+ red.
        public static readonly double[] ColorLevels = { 50, 65, 75, 85 };
        public static readonly string[] LevelKeys = { "cool", "good", "mid", "warm", "hot" };

        public static string LevelKey(double? value)
        {
            if (!value.HasValue) return "none";
            for (int i = 0; i < ColorLevels.Length; i++)
                if (value.Value < ColorLevels[i]) return LevelKeys[i];
            return LevelKeys[LevelKeys.Length - 1];
        }

        // Ping (ms) has its own scale, lower is better: below 50 green, 50-99 yellow, 100-149 orange,
        // 150+ or no reply red.
        public static readonly double[] PingLevels = { 50, 100, 150 };

        public static string PingKey(double? ms, bool has)
        {
            if (!has) return "none";
            if (!ms.HasValue) return "hot";
            if (ms.Value < PingLevels[0]) return "good";
            if (ms.Value < PingLevels[1]) return "mid";
            if (ms.Value < PingLevels[2]) return "warm";
            return "hot";
        }

        public string Name;
        public Dictionary<string, Color[]> Levels;
        public Color Label, Muted, Note, CardTop, CardBottom, CardBorder, Sheen, Shadow, Track, TrackBare, Halo, Knob;
        public Color MenuBg, MenuFg, MenuBorder, MenuHover;
        public byte InnerGlow;                                   // alpha of the glow inside the ring
        public double ShadowOpacity, GlowOpacity;

        public Color Level(string key) { return Levels[key][0]; }

        public static readonly Theme Dark = new Theme
        {
            Name = "dark",
            Levels = new Dictionary<string, Color[]>
            {
                { "cool", Pair("#38bdf8", "#818cf8") }, { "good", Pair("#34d399", "#22d3ee") },
                { "mid", Pair("#facc15", "#f59e0b") }, { "warm", Pair("#fb923c", "#f97316") },
                { "hot", Pair("#fb7185", "#ef4444") }, { "none", Pair("#6b7280", "#6b7280") },
            },
            Label = C("#d5dae6"), Muted = C("#7c849a"), Note = C("#fbbf24"),
            CardTop = C("#1e2235"), CardBottom = C("#0d0f18"), CardBorder = C("#ffffff", 22), Sheen = C("#ffffff", 14),
            Shadow = C("#000000"), ShadowOpacity = 0.55,
            Track = C("#ffffff", 22), TrackBare = C("#ffffff", 70), Halo = C("#000000", 200),
            Knob = C("#ffffff"), InnerGlow = 40, GlowOpacity = 0.55,
            MenuBg = C("#1b1e29"), MenuFg = C("#e5e7eb"), MenuBorder = C("#333847"), MenuHover = C("#2d3344"),
        };

        public static readonly Theme Light = new Theme
        {
            Name = "light",
            Levels = new Dictionary<string, Color[]>
            {
                { "cool", Pair("#0284c7", "#6366f1") }, { "good", Pair("#059669", "#0891b2") },
                { "mid", Pair("#ca8a04", "#eab308") }, { "warm", Pair("#ea580c", "#f97316") },
                { "hot", Pair("#e11d48", "#dc2626") }, { "none", Pair("#9ca3af", "#9ca3af") },
            },
            Label = C("#1e293b"), Muted = C("#8a93a6"), Note = C("#b45309"),
            CardTop = C("#ffffff"), CardBottom = C("#eef1f7"), CardBorder = C("#0f172a", 22), Sheen = C("#ffffff", 0),
            Shadow = C("#0f172a"), ShadowOpacity = 0.22,
            Track = C("#0f172a", 18), TrackBare = C("#0f172a", 55), Halo = C("#ffffff", 230),
            Knob = C("#ffffff"), InnerGlow = 28, GlowOpacity = 0.35,
            MenuBg = C("#f6f7fa"), MenuFg = C("#1f2330"), MenuBorder = C("#d4d7df"), MenuHover = C("#e3e6ee"),
        };

        static Color C(string hex, byte alpha = 255)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            c.A = alpha;
            return c;
        }

        static Color[] Pair(string a, string b) { return new[] { C(a), C(b) }; }

        public static Color Lerp(Color a, Color b, double t)
        {
            return Color.FromArgb((byte)(a.A + (b.A - a.A) * t), (byte)(a.R + (b.R - a.R) * t),
                                  (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }

        public static Color WithAlpha(Color c, byte a) { c.A = a; return c; }
    }

    public static class Fmt
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// "11.2/16 GB"; total is rounded (15.8 GiB of RAM reads as 16).
        public static string MemText(double? usedGb, double? totalGb)
        {
            if (!usedGb.HasValue) return "--";
            if (!totalGb.HasValue) return usedGb.Value.ToString("0.0", Inv) + " GB";
            return usedGb.Value.ToString("0.0", Inv) + "/" + Math.Round(totalGb.Value).ToString(Inv) + " GB";
        }

        public static double? MemPercent(double? usedGb, double? totalGb)
        {
            if (!usedGb.HasValue || !totalGb.HasValue || totalGb.Value <= 0) return null;
            return Clamp(usedGb.Value / totalGb.Value * 100);
        }

        public const double RingTempMax = 100;                  // °C at which the temperature ring is full

        /// How full the temperature ring is: 0-RingTempMax °C maps to 0-100 %.
        public static double TempFill(double? temp)
        {
            return temp.HasValue ? Clamp(temp.Value / RingTempMax * 100) : 0;
        }


        public static string Temp(double? t) { return t.HasValue ? Math.Round(t.Value).ToString(Inv) + "°" : "--"; }
        public static string Pct(double? p) { return p.HasValue ? Math.Round(Clamp(p.Value)).ToString(Inv) + "%" : "--%"; }

        /// "23" (ms), "999+" when huge, "×" for no reply, "--" before the first answer.
        public static string Ping(double? ms, bool has)
        {
            if (!has) return "--";
            if (!ms.HasValue) return "×";
            return ms.Value > 999 ? "999+" : Math.Round(ms.Value).ToString(Inv);
        }

        /// Disk speed: "0,4" / "12,3" / "123" MB/s, "1,2 GB/s" above 1000 MB/s.
        public static string Rate(double? mb)
        {
            if (!mb.HasValue) return "-- MB/s";
            double v = mb.Value;
            if (v >= 1000) return (v / 1024).ToString("0.0", Inv).Replace('.', ',') + " GB/s";
            return v.ToString(v >= 100 ? "0" : "0.0", Inv).Replace('.', ',') + " MB/s";
        }

        /// Amount of data: "850 KB", "4,2 MB", "312 MB", "1,2 GB", "35 GB", "1,4 TB".
        public static string Bytes(double b)
        {
            const double K = 1024;
            if (b < K * K) return Math.Round(Math.Max(0, b) / K).ToString(Inv) + " KB";
            double v = b / (K * K);
            string unit = " MB";
            if (v >= 999.5) { v /= K; unit = " GB"; }
            if (v >= 999.5) { v /= K; unit = " TB"; }
            return v.ToString(v >= 9.95 ? "0" : "0.0", Inv).Replace('.', ',') + unit;
        }

        public static double Clamp(double v) { return Math.Max(0, Math.Min(100, v)); }
    }
}
