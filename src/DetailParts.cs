// Drawn pieces of the "Chi tiết" window: stat tiles with a sparkline, the meter grid and app icons.
// Each one draws itself (OnRender) in the window's theme.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CoreGlow
{
    static class Draw
    {
        public static readonly Typeface Face = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        public static readonly Typeface Semi = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        public static readonly Typeface Big = new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        public static FormattedText Text(Visual v, string s, double size, Color c, Typeface f, double maxW = 0)
        {
            var ft = new FormattedText(s ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size,
                new SolidColorBrush(c), VisualTreeHelper.GetDpi(v).PixelsPerDip);
            if (maxW > 0)
            {
                ft.MaxTextWidth = maxW;
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;
            }
            return ft;
        }

        /// Bar with fully rounded ends (meters).
        public static void Pill(DrawingContext dc, Brush b, Rect r)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            double rad = Math.Min(r.Height / 2, r.Width / 2);
            dc.DrawRoundedRectangle(b, null, r, rad, rad);
        }

        public static Brush Gradient(Color[] pair)
        {
            return new LinearGradientBrush(pair[0], pair[1], new Point(0, 0), new Point(1, 0));
        }
    }

    // KPI tile: label (+ change vs the previous period on the right), value, one muted line, and a
    // sparkline of the period's columns (current column in full colour).
    public class StatTile : FrameworkElement
    {
        public string Label = "", Value = "—", Sub = "", DeltaWord = "";
        public double? Delta;                // % change vs the previous period
        public bool? UpIsBad;                // null = neither direction is good or bad
        public double[] Spark = new double[0];
        public int SparkNow = -1;
        public Color Accent = Colors.Gray;
        Theme t;

        public StatTile() { Height = 100; }

        public void SetTheme(Theme theme) { t = theme; InvalidateVisual(); }

        protected override void OnRender(DrawingContext dc)
        {
            if (t == null) return;
            double w = ActualWidth;
            dc.DrawText(Draw.Text(this, Label, 12, t.Muted, Draw.Face, w * 0.55), new Point(0, 0));

            if (Delta.HasValue)
            {
                double d = Delta.Value;
                bool flat = Math.Abs(d) < 0.5;
                string pct = flat ? "0%" : Math.Min(999, Math.Round(Math.Abs(d))).ToString(CultureInfo.InvariantCulture) + "%";
                var word = Draw.Text(this, DeltaWord, 11.5, t.Muted, Draw.Face);
                var num = Draw.Text(this, pct, 11.5, t.Label, Draw.Semi);
                Color arrowColor = flat || !UpIsBad.HasValue ? t.Muted : (d > 0) == UpIsBad.Value ? t.Level("hot") : t.Level("good");
                var arrow = Draw.Text(this, flat ? "=" : d > 0 ? "▲" : "▼", 9, arrowColor, Draw.Face);
                double x = w - word.Width;
                dc.DrawText(word, new Point(x, 1));
                x -= num.Width + 4;
                dc.DrawText(num, new Point(x, 1));
                x -= arrow.Width + 3;
                dc.DrawText(arrow, new Point(x, 3));
            }

            dc.DrawText(Draw.Text(this, Value, 26, t.Label, Draw.Big, w), new Point(0, 16));
            if (Sub != "") dc.DrawText(Draw.Text(this, Sub, 11.5, t.Muted, Draw.Face, w), new Point(0, 52));

            // sparkline: one thin column per chart column
            int n = Spark.Length;
            double max = n == 0 ? 0 : Spark.Max();
            double top = 74, h = ActualHeight - top;
            if (n == 0 || max <= 0) return;
            double gap = n > 16 ? 1.5 : 3;
            double bw = Math.Max(1, (w - gap * (n - 1)) / n);
            var dim = new SolidColorBrush(Theme.WithAlpha(Accent, (byte)(t.Name == "light" ? 75 : 90)));
            var now = new SolidColorBrush(Accent);
            var track = new SolidColorBrush(t.Track);
            for (int i = 0; i < n; i++)
            {
                double x = i * (bw + gap);
                double bh = Spark[i] <= 0 ? 0 : Math.Max(2, h * Spark[i] / max);
                if (bh <= 0) { dc.DrawRectangle(track, null, new Rect(x, top + h - 1, bw, 1)); continue; }
                double r = Math.Min(2, bw / 2);
                dc.DrawRoundedRectangle(i == SparkNow ? now : dim, null, new Rect(x, top + h - bh, bw, bh), r, r);
            }
        }
    }

    public class Meter
    {
        public string Name;
        public double? Avg, Max;
        public double Scale = 100;            // value of a full bar
        public Func<double?, string> Format;
        public Func<double?, string> Level;   // colour level key of a value
    }

    // Meter grid: per meter a name, a bar (average, with a tick at the highest value), the average
    // and the highest. Meters fill the columns top to bottom.
    public class MeterList : FrameworkElement
    {
        const double HeadH = 20, RowH = 30, NameW = 78, AvgW = 62, MaxW = 62, BarH = 8, ColGap = 36;
        public int Columns = 2;
        List<Meter> meters = new List<Meter>();
        Theme t;

        public MeterList() { Height = HeadH + 3 * RowH; }

        public void SetTheme(Theme theme) { t = theme; InvalidateVisual(); }

        public void Show(List<Meter> m)
        {
            meters = m;
            Height = HeadH + Math.Ceiling(m.Count / (double)Columns) * RowH - 6;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (t == null) return;
            int perCol = (int)Math.Ceiling(meters.Count / (double)Columns);
            double cw = (ActualWidth - ColGap * (Columns - 1)) / Columns;
            var track = new SolidColorBrush(t.Track);
            var tick = new SolidColorBrush(Theme.WithAlpha(t.Label, 160));
            for (int c = 0; c < Columns; c++)
            {
                double x0 = c * (cw + ColGap), right = x0 + cw;
                var avgHead = Draw.Text(this, "TB", 11, t.Muted, Draw.Face);
                var maxHead = Draw.Text(this, "Cao nhất", 11, t.Muted, Draw.Face);
                dc.DrawText(avgHead, new Point(right - MaxW - avgHead.Width, 0));
                dc.DrawText(maxHead, new Point(right - maxHead.Width, 0));
                for (int k = 0; k < perCol; k++)
                {
                    int i = c * perCol + k;
                    if (i >= meters.Count) break;
                    var m = meters[i];
                    double y = HeadH + k * RowH;
                    var name = Draw.Text(this, m.Name, 13, t.Label, Draw.Face, NameW - 8);
                    double cy = y + name.Height / 2;
                    dc.DrawText(name, new Point(x0, y));
                    var bar = new Rect(x0 + NameW, cy - BarH / 2, Math.Max(10, cw - NameW - AvgW - MaxW - 4), BarH);
                    Draw.Pill(dc, track, bar);
                    if (m.Avg.HasValue && m.Avg.Value > 0)
                    {
                        double f = Math.Min(1, m.Avg.Value / m.Scale);
                        Draw.Pill(dc, Draw.Gradient(t.Levels[m.Level(m.Avg)]), new Rect(bar.Left, bar.Top, Math.Max(BarH, bar.Width * f), BarH));
                    }
                    if (m.Max.HasValue && m.Max.Value > 0)
                    {
                        double x = bar.Left + bar.Width * Math.Min(1, m.Max.Value / m.Scale);
                        dc.DrawRoundedRectangle(tick, null, new Rect(Math.Min(bar.Right - 2, Math.Max(bar.Left, x - 1)), cy - 7, 2, 14), 1, 1);
                    }
                    var avg = Draw.Text(this, m.Format(m.Avg), 13, t.Label, Draw.Semi);
                    var max = Draw.Text(this, m.Format(m.Max), 12, t.Muted, Draw.Face);
                    dc.DrawText(avg, new Point(right - MaxW - avg.Width, y));
                    dc.DrawText(max, new Point(right - max.Width, y + 1));
                }
            }
        }
    }

    // App icons from the exe each app name came from; a letter badge when there is none.
    static class AppIconCache
    {
        static readonly Dictionary<string, ImageSource> cache = new Dictionary<string, ImageSource>();
        static readonly Typeface Glyphs = new Typeface(new FontFamily("Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        public static ImageSource Of(string name)
        {
            ImageSource img;
            if (cache.TryGetValue(name, out img)) return img;
            img = null;
            string path = AppIcons.PathOf(name);
            if (path != null)
            {
                try
                {
                    using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(path))
                    {
                        var bmp = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        bmp.Freeze();
                        img = bmp;
                    }
                }
                catch { }
            }
            cache[name] = img;
            return img;
        }

        /// Icon (or letter badge) in a size x size box at (x, y).
        public static void Paint(DrawingContext dc, Visual v, Theme t, string name, double x, double y, double size)
        {
            var img = Of(name);
            if (img != null) { dc.DrawImage(img, new Rect(x, y, size, size)); return; }
            var bg = new SolidColorBrush(t.Name == "light" ? Color.FromRgb(0xe6, 0xe9, 0xf0) : Color.FromRgb(0x2a, 0x2f, 0x42));
            dc.DrawRoundedRectangle(bg, null, new Rect(x, y, size, size), 6, 6);
            bool glyph = name == AppUsage.SystemName || name == AppUsage.OtherName || name == "";
            string letter = name == AppUsage.SystemName ? "" : glyph ? "" : name.Substring(0, 1).ToUpperInvariant();
            var ft = Draw.Text(v, letter, glyph ? 11 : 12, t.Muted, glyph ? Glyphs : Draw.Semi);
            dc.DrawText(ft, new Point(x + (size - ft.Width) / 2, y + (size - ft.Height) / 2));
        }
    }
}
