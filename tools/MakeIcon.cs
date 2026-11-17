// Draws the CoreGlow icon (neon 270° gradient ring on a transparent background, like the widget) and
// writes assets\CoreGlow.ico with PNG images at every Windows icon size.
//
//   tools\make_icon.bat      (compiles this with the C# compiler that ships with Windows and runs it)
//
// Small sizes get a thicker ring so the icon still reads at 16 px on the taskbar.

using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

static class MakeIcon
{
    static readonly int[] Sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
    static readonly Color C1 = Hex("#22d3ee"), C2 = Hex("#818cf8"), C3 = Hex("#c084fc");   // cyan -> indigo -> violet
    const double StartDeg = 225, Sweep = 270, Fill = 0.78;                                  // ring opens at the bottom

    class Layer : FrameworkElement
    {
        public Action<DrawingContext> Paint;
        protected override void OnRender(DrawingContext dc) { Paint(dc); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        string outIco = args.Length > 0 ? args[0] : "assets\\CoreGlow.ico";
        string previewDir = args.Length > 1 ? args[1] : null;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outIco)));
        var images = new List<byte[]>();
        foreach (int size in Sizes)
        {
            byte[] png = Render(size);
            images.Add(png);
            if (previewDir != null)
            {
                Directory.CreateDirectory(previewDir);
                File.WriteAllBytes(Path.Combine(previewDir, "icon_" + size + ".png"), png);
            }
        }
        WriteIco(outIco, images);
        Console.WriteLine("Wrote " + outIco);
        return 0;
    }

    static byte[] Render(int size)
    {
        double k = size / 256.0;                       // design is drawn in a 256 x 256 box
        bool tiny = size <= 24, small = size <= 32;
        double ringW = size <= 16 ? 52 : small ? 44 : size <= 48 ? 38 : 34;
        double r = tiny ? 88 : 92;
        var center = new Point(128, 140);              // a bit low: the ring is open at the bottom

        // No background tile (like Windows' own app icons): just the glowing ring on transparency.
        var grid = new Grid { Width = size, Height = size };
        var halo = new Layer { Paint = dc =>
        {
            dc.PushTransform(new ScaleTransform(k, k));
            dc.DrawGeometry(null, RoundPen(RingBrush(center, r + ringW), ringW * 1.1), Arc(center, r, StartDeg, Sweep * Fill));
            dc.Pop();
        } };
        halo.Effect = new BlurEffect { Radius = Math.Max(1.5, 20 * k), KernelType = KernelType.Gaussian };
        halo.Opacity = small ? 0.35 : 0.6;
        var ring = new Layer { Paint = dc =>
        {
            dc.PushTransform(new ScaleTransform(k, k));
            // neutral grey track for the unfilled part: visible on light and dark desktops
            dc.DrawGeometry(null, RoundPen(new SolidColorBrush(Color.FromArgb((byte)(small ? 140 : 115), 128, 136, 156)), ringW),
                            Arc(center, r, StartDeg, Sweep));
            dc.DrawGeometry(null, RoundPen(RingBrush(center, r + ringW), ringW), Arc(center, r, StartDeg, Sweep * Fill));
            // bright tip
            double a = (StartDeg - Sweep * Fill) * Math.PI / 180;
            var tip = new Point(center.X + r * Math.Cos(a), center.Y - r * Math.Sin(a));
            double dot = ringW * (small ? 0.30 : 0.32);
            dc.DrawEllipse(Brushes.White, null, tip, dot, dot);
            dc.Pop();
        } };
        if (!tiny) grid.Children.Add(halo);           // a blur only muddies the 16-24 px sizes
        grid.Children.Add(ring);
        grid.Measure(new Size(size, size));
        grid.Arrange(new Rect(0, 0, size, size));

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(grid);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using (var ms = new MemoryStream())
        {
            enc.Save(ms);
            return ms.ToArray();
        }
    }

    static Pen RoundPen(Brush b, double w)
    {
        return new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
    }

    static Point Polar(Point c, double r, double deg)
    {
        double a = deg * Math.PI / 180;
        return new Point(c.X + r * Math.Cos(a), c.Y - r * Math.Sin(a));
    }

    static Geometry Arc(Point c, double r, double startDeg, double sweepDeg)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(Polar(c, r, startDeg), false, false);
            ctx.ArcTo(Polar(c, r, startDeg - sweepDeg), new Size(r, r), 0, sweepDeg > 180, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    // Colour by angle along the arc (WPF has no conical gradient), as a brush over the ring box.
    static Brush RingBrush(Point c, double ext)
    {
        const int N = 256;
        var px = new int[N * N];
        for (int j = 0; j < N; j++)
            for (int i = 0; i < N; i++)
            {
                double x = ((i + 0.5) / N * 2 - 1) * ext, y = (1 - (j + 0.5) / N * 2) * ext;
                double deg = Math.Atan2(y, x) * 180 / Math.PI;
                double d = ((StartDeg - deg) % 360 + 360) % 360;
                double f = d <= Sweep * Fill ? d / (Sweep * Fill) : (d <= Sweep ? 1 : 1 - (d - Sweep) / (360 - Sweep));
                Color col = f < 0.5 ? Lerp(C1, C2, f * 2) : Lerp(C2, C3, (f - 0.5) * 2);
                px[j * N + i] = (255 << 24) | (col.R << 16) | (col.G << 8) | col.B;
            }
        var bmp = new WriteableBitmap(N, N, 96, 96, PixelFormats.Bgra32, null);
        bmp.WritePixels(new Int32Rect(0, 0, N, N), px, N * 4, 0);
        bmp.Freeze();
        var brush = new ImageBrush(bmp)
        {
            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(c.X - ext, c.Y - ext, 2 * ext, 2 * ext),
            Stretch = Stretch.Fill,
        };
        brush.Freeze();
        return brush;
    }

    static Color Lerp(Color a, Color b, double t)
    {
        return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }

    static Color Hex(string s) { return (Color)ColorConverter.ConvertFromString(s); }

    // ICO file: header, one directory entry per image, then the PNG data (supported since Vista).
    static void WriteIco(string path, List<byte[]> pngs)
    {
        using (var fs = File.Create(path))
        using (var w = new BinaryWriter(fs))
        {
            w.Write((short)0);
            w.Write((short)1);
            w.Write((short)pngs.Count);
            int offset = 6 + 16 * pngs.Count;
            for (int i = 0; i < pngs.Count; i++)
            {
                int s = Sizes[i];
                w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)(s >= 256 ? 0 : s));
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((short)1);
                w.Write((short)32);
                w.Write(pngs[i].Length);
                w.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var p in pngs) w.Write(p);
        }
    }
}
