using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CoreGlow
{
    public enum Period { Day, Week, Month, Year }

    // One column of the chart.
    public class Bucket
    {
        public DateTime Start, End;
        public string Label, Title;
        public HourRec Total = new HourRec();
    }

    // Splitting a period into chart columns. Pure (see SelfTest).
    public static class Periods
    {
        static readonly string[] DayNames = { "CN", "T2", "T3", "T4", "T5", "T6", "T7" };
        static readonly string[] DayLong = { "Chủ nhật", "Thứ Hai", "Thứ Ba", "Thứ Tư", "Thứ Năm", "Thứ Sáu", "Thứ Bảy" };

        /// Start of the period that contains t (weeks start on Monday).
        public static DateTime StartOf(Period p, DateTime t)
        {
            switch (p)
            {
                case Period.Day: return t.Date;
                case Period.Week: return t.Date.AddDays(-(((int)t.DayOfWeek + 6) % 7));
                case Period.Month: return new DateTime(t.Year, t.Month, 1);
                default: return new DateTime(t.Year, 1, 1);
            }
        }

        public static DateTime Next(Period p, DateTime start, int step)
        {
            switch (p)
            {
                case Period.Day: return start.AddDays(step);
                case Period.Week: return start.AddDays(7 * step);
                case Period.Month: return start.AddMonths(step);
                default: return start.AddYears(step);
            }
        }

        public static string Name(Period p, DateTime start)
        {
            switch (p)
            {
                case Period.Day: return DayLong[(int)start.DayOfWeek] + ", " + start.ToString("dd/MM/yyyy");
                case Period.Week:
                    var end = start.AddDays(6);
                    return start.ToString("dd/MM") + " – " + end.ToString("dd/MM/yyyy");
                case Period.Month: return "Tháng " + start.Month + "/" + start.Year;
                default: return "Năm " + start.Year;
            }
        }

        public static string BucketWord(Period p)
        {
            return p == Period.Day ? "giờ" : p == Period.Year ? "tháng" : "ngày";
        }

        public static List<Bucket> Split(Period p, DateTime start, IEnumerable<HourRec> hours)
        {
            var list = new List<Bucket>();
            var end = Next(p, start, 1);
            for (var b = start; b < end; )
            {
                var n = p == Period.Day ? b.AddHours(1) : p == Period.Year ? b.AddMonths(1) : b.AddDays(1);
                var k = new Bucket { Start = b, End = n };
                switch (p)
                {
                    case Period.Day:
                        k.Label = b.Hour.ToString();
                        k.Title = b.ToString("HH:00") + " – " + (b.Hour == 23 ? "24:00" : n.ToString("HH:00"));
                        break;
                    case Period.Week:
                        k.Label = DayNames[(int)b.DayOfWeek];
                        k.Title = DayLong[(int)b.DayOfWeek] + ", " + b.ToString("dd/MM");
                        break;
                    case Period.Month:
                        k.Label = b.Day.ToString();
                        k.Title = DayLong[(int)b.DayOfWeek] + ", " + b.ToString("dd/MM");
                        break;
                    default:
                        k.Label = "T" + b.Month;
                        k.Title = "Tháng " + b.Month + "/" + b.Year;
                        break;
                }
                list.Add(k);
                b = n;
            }
            foreach (var h in hours)
            {
                var k = list.FirstOrDefault(x => h.Hour >= x.Start && h.Hour < x.End);
                if (k != null) k.Total.Merge(h);
            }
            return list;
        }

        /// Day / month charts: only the stretch that was used, plus 1 empty column on each side,
        /// at least minShown columns (so a single hour does not become one huge bar). Empty = unchanged.
        public static List<Bucket> Trim(List<Bucket> all, int pad = 1, int minShown = 6)
        {
            int first = all.FindIndex(b => b.Total.Secs > 0), last = all.FindLastIndex(b => b.Total.Secs > 0);
            if (first < 0) return all;
            int lo = Math.Max(0, first - pad), hi = Math.Min(all.Count - 1, last + pad);
            while (hi - lo + 1 < Math.Min(minShown, all.Count))
            {
                if (hi < all.Count - 1) hi++;
                if (hi - lo + 1 < minShown && lo > 0) lo--;
            }
            return all.GetRange(lo, hi - lo + 1);
        }

        public static string Duration(double secs)
        {
            int m = (int)Math.Round(secs / 60);
            if (m < 60) return m + " phút";
            return (m / 60) + " giờ" + (m % 60 > 0 ? " " + (m % 60) + " phút" : "");
        }
    }

    // Right click > "Chi tiết…": electricity and usage by day / week / month / year.
    public class DetailWindow : Window
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly FontFamily Display = new FontFamily("Segoe UI Variable Display, Segoe UI");

        readonly Recorder recorder;
        readonly AppStore apps;
        readonly string forcedTheme;
        readonly DispatcherTimer timer;
        Theme t;
        Period period = Period.Day;
        DateTime start = Periods.StartOf(Period.Day, DateTime.Now);

        readonly Grid root = new Grid();
        readonly StackPanel tabs = new StackPanel { Orientation = Orientation.Horizontal };
        readonly TextBlock periodName = new TextBlock();
        Border prevBtn, nextBtn, nowBtn;
        readonly Grid tiles = new Grid();
        readonly BarChart chart = new BarChart();
        readonly TextBlock chartTitle = new TextBlock();
        readonly Grid partsTable = new Grid(), statsTable = new Grid();
        readonly List<Border> panels = new List<Border>();
        readonly AppList appList = new AppList();
        readonly TextBlock appsScope = new TextBlock();
        Border clearSel;
        List<Bucket> shown = new List<Bucket>();
        DateTime? selStart;                                    // chart column picked for the app list
        DateTime selEnd;
        string selTitle;

        // Window colours (the card theme's colours plus a page background).
        Color Page { get { return t.Name == "light" ? C("#eef1f6") : C("#0f1118"); } }
        Color Panel { get { return t.Name == "light" ? C("#ffffff") : C("#191c28"); } }
        Color PanelBorder { get { return t.Name == "light" ? Color.FromArgb(26, 15, 23, 42) : Color.FromArgb(20, 255, 255, 255); } }
        Color Hover { get { return t.MenuHover; } }
        Color Accent { get { return t.Level("cool"); } }

        public DetailWindow(Recorder recorder, AppStore apps, string forcedTheme)
        {
            this.recorder = recorder;
            this.apps = apps;
            this.forcedTheme = forcedTheme;
            Title = "CoreGlow – Chi tiết";
            Width = Math.Max(1000, Math.Min(1220, SystemParameters.WorkArea.Width - 40)); MinWidth = 1000; MinHeight = 700;
            Height = Math.Max(MinHeight, Math.Min(860, SystemParameters.WorkArea.Height - 40));
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            try
            {
                using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(Program.ExePath))
                    Icon = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty,
                        System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            }
            catch { }

            Build();
            t = null;
            SyncTheme();
            Refresh();

            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timer.Tick += (s, e) => { SyncTheme(); Refresh(); };
            timer.Start();
            Closed += (s, e) => timer.Stop();
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { if (selStart.HasValue) Select(-1); else Close(); }
                else if (e.Key == Key.Left) Go(-1);
                else if (e.Key == Key.Right) Go(1);
            };
            SourceInitialized += (s, e) => Win.DarkTitleBar(new WindowInteropHelper(this).Handle, t.Name != "light");
        }

        /// --snapshot: draw the window into a PNG without showing anything on screen (testing).
        public static void SaveSnapshot(Recorder rec, AppStore apps, string theme, Period p, int hover, int select, string file)
        {
            var w = new DetailWindow(rec, apps, theme);
            w.timer.Stop();
            w.period = p;
            w.start = Periods.StartOf(p, DateTime.Now);
            w.Refresh();
            if (select >= 0) w.Select(select);
            w.chart.SetHoverForTest(hover);
            var content = (FrameworkElement)w.Content;
            w.Content = null;
            var host = new Border { Background = w.Background, Child = content };
            TextElement.SetForeground(host, w.Foreground);
            TextElement.SetFontFamily(host, w.FontFamily);
            TextElement.SetFontSize(host, w.FontSize);
            var size = new Size(w.Width, w.Height - 32);
            host.Measure(size);
            host.Arrange(new Rect(size));
            host.UpdateLayout();
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(host);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using (var f = System.IO.File.Create(file)) enc.Save(f);
        }

        // ---- layout ----------------------------------------------------------------------

        void Build()
        {
            root.Margin = new Thickness(20, 16, 20, 20);
            foreach (var h in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
                root.RowDefinitions.Add(new RowDefinition { Height = h });
            root.ColumnDefinitions.Add(new ColumnDefinition());
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
            Content = root;

            // toolbar: period tabs | < name > | now
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 14), LastChildFill = false };
            foreach (var p in new[] { Period.Day, Period.Week, Period.Month, Period.Year })
            {
                var pp = p;
                tabs.Children.Add(Pill(new[] { "Ngày", "Tuần", "Tháng", "Năm" }[(int)p], () => SetPeriod(pp)));
            }
            DockPanel.SetDock(tabs, Dock.Left);
            bar.Children.Add(tabs);
            var nav = new StackPanel { Orientation = Orientation.Horizontal };
            nowBtn = Pill("Hiện tại", () => { start = Periods.StartOf(period, DateTime.Now); selStart = null; Refresh(); });
            nowBtn.Margin = new Thickness(0, 0, 12, 0);
            prevBtn = Pill("", () => Go(-1));
            nextBtn = Pill("", () => Go(1));
            foreach (var b in new[] { prevBtn, nextBtn })
            {
                b.Width = 34;
                b.Padding = new Thickness(0, 8, 0, 8);
                ((TextBlock)b.Child).FontFamily = new FontFamily("Segoe MDL2 Assets");
                ((TextBlock)b.Child).FontSize = 11;
            }
            periodName.FontSize = 15;
            periodName.FontWeight = FontWeights.SemiBold;
            periodName.VerticalAlignment = VerticalAlignment.Center;
            periodName.TextAlignment = TextAlignment.Center;
            periodName.MinWidth = 210;
            nav.Children.Add(nowBtn);
            nav.Children.Add(prevBtn);
            nav.Children.Add(periodName);
            nav.Children.Add(nextBtn);
            DockPanel.SetDock(nav, Dock.Right);
            bar.Children.Add(nav);
            Grid.SetColumnSpan(bar, 3);
            root.Children.Add(bar);

            // summary tiles
            for (int i = 0; i < 4; i++)
            {
                tiles.ColumnDefinitions.Add(new ColumnDefinition());
            }
            tiles.Margin = new Thickness(0, 0, 0, 12);
            Grid.SetRow(tiles, 1);
            Grid.SetColumnSpan(tiles, 3);
            root.Children.Add(tiles);

            // one chart: per column electricity cost + CPU / GPU load (bars), CPU / GPU temperature (lines)
            var chartBox = new DockPanel();
            chartTitle.FontWeight = FontWeights.SemiBold;
            chartTitle.Margin = new Thickness(0, 0, 0, 6);
            DockPanel.SetDock(chartTitle, Dock.Top);
            chartBox.Children.Add(chartTitle);
            chartBox.Children.Add(chart);
            var chartPanel = PanelOf(chartBox);
            chartPanel.Margin = new Thickness(0, 0, 0, 12);
            Grid.SetRow(chartPanel, 2);
            root.Children.Add(chartPanel);

            // tables
            var bottom = new Grid();
            bottom.ColumnDefinitions.Add(new ColumnDefinition());
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            bottom.ColumnDefinitions.Add(new ColumnDefinition());
            var left = PanelOf(partsTable);
            var right = PanelOf(statsTable);
            Grid.SetColumn(right, 2);
            bottom.Children.Add(left);
            bottom.Children.Add(right);
            Grid.SetRow(bottom, 3);
            root.Children.Add(bottom);

            // apps: the heaviest programs of the period (or of the picked chart column)
            var appsBox = new DockPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = false };
            var appsTitle = new TextBlock { Text = "Ứng dụng", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(appsTitle, Dock.Left);
            head.Children.Add(appsTitle);
            var scope = new StackPanel { Orientation = Orientation.Horizontal };
            appsScope.FontSize = 12;
            appsScope.VerticalAlignment = VerticalAlignment.Center;
            clearSel = Pill("\uE711", () => Select(-1));
            clearSel.Padding = new Thickness(6, 4, 6, 4);
            clearSel.Margin = new Thickness(4, 0, 0, 0);
            ((TextBlock)clearSel.Child).FontFamily = new FontFamily("Segoe MDL2 Assets");
            ((TextBlock)clearSel.Child).FontSize = 9;
            scope.Children.Add(appsScope);
            scope.Children.Add(clearSel);
            DockPanel.SetDock(scope, Dock.Right);
            head.Children.Add(scope);
            DockPanel.SetDock(head, Dock.Top);
            appsBox.Children.Add(head);
            appsBox.Children.Add(appList);
            var appsPanel = PanelOf(appsBox);
            Grid.SetRow(appsPanel, 2);
            Grid.SetRowSpan(appsPanel, 2);
            Grid.SetColumn(appsPanel, 2);
            root.Children.Add(appsPanel);
            chart.ColumnClick = i => Select(i == chart.Selected ? -1 : i);
        }

        /// Pick a chart column for the app list (-1 = the whole period).
        void Select(int i)
        {
            if (i < 0 || i >= shown.Count) selStart = null;
            else
            {
                selStart = shown[i].Start;
                selEnd = shown[i].End;
                selTitle = shown[i].Title;
            }
            chart.SetSelected(selStart.HasValue ? i : -1);
            FillApps();
        }

        void FillApps()
        {
            var end = Periods.Next(period, start, 1);
            var data = apps == null ? null : apps.Range(selStart ?? start, selStart.HasValue ? selEnd : end);
            var colors = ((AppMetric[])Enum.GetValues(typeof(AppMetric))).Select(m => chart.MetricColor(m)).ToArray();
            appList.Show(AppUsage.Table(data, Environment.ProcessorCount), colors);
            appsScope.Text = selStart.HasValue ? selTitle : "";
            appsScope.Foreground = new SolidColorBrush(t.Muted);
            clearSel.Visibility = selStart.HasValue ? Visibility.Visible : Visibility.Collapsed;
            ((TextBlock)clearSel.Child).Foreground = new SolidColorBrush(t.Muted);
        }

        void StylePill(Border b, bool sel)
        {
            b.Tag = sel ? "on" : null;
            b.Background = sel ? new SolidColorBrush(Accent) : Brushes.Transparent;
            ((TextBlock)b.Child).Foreground = new SolidColorBrush(sel ? (t.Name == "light" ? Colors.White : C("#0b1020")) : t.Label);
            ((TextBlock)b.Child).FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal;
        }

        Border PanelOf(UIElement child)
        {
            var b = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Padding = new Thickness(16, 12, 16, 12), Child = child };
            panels.Add(b);
            return b;
        }

        // A flat rounded button (Border + text) that follows the theme.
        Border Pill(string text, Action click)
        {
            var tb = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            var b = new Border
            {
                Child = tb, CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 6, 14, 7),
                Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent,
            };
            b.MouseEnter += (s, e) => { if (b.IsEnabled && b.Tag == null) b.Background = new SolidColorBrush(Hover); };
            b.MouseLeave += (s, e) => { if (b.Tag == null) b.Background = Brushes.Transparent; };
            b.MouseLeftButtonUp += (s, e) => { if (b.IsEnabled) click(); };
            return b;
        }

        void SetPeriod(Period p)
        {
            // keep looking at the same moment: the day you were on -> its week / month / year
            var focus = period == p ? DateTime.Now : (start <= DateTime.Now && DateTime.Now < Periods.Next(period, start, 1) ? DateTime.Now : start);
            period = p;
            start = Periods.StartOf(p, focus);
            selStart = null;
            Refresh();
        }

        void Go(int step)
        {
            var s = Periods.Next(period, start, step);
            if (s > DateTime.Now) return;
            start = s;
            selStart = null;
            Refresh();
        }

        void SyncTheme()
        {
            bool light = forcedTheme == "light" || (forcedTheme == null && Win.PrefersLightTheme());
            var want = light ? Theme.Light : Theme.Dark;
            if (want == t) return;
            t = want;
            Background = new SolidColorBrush(Page);
            Foreground = new SolidColorBrush(t.Label);
            foreach (var p in panels)
            {
                p.Background = new SolidColorBrush(Panel);
                p.BorderBrush = new SolidColorBrush(PanelBorder);
            }
            chart.SetTheme(t, Panel);
            appList.SetTheme(t);
            var h = new WindowInteropHelper(this).Handle;
            if (h != IntPtr.Zero) Win.DarkTitleBar(h, !light);
        }

        // ---- data --------------------------------------------------------------------------

        void Refresh()
        {
            var end = Periods.Next(period, start, 1);
            var hours = recorder.Range(start, end);
            var buckets = Periods.Split(period, start, hours);
            var total = new HourRec();
            foreach (var h in hours) total.Merge(h);

            for (int i = 0; i < tabs.Children.Count; i++)
                StylePill((Border)tabs.Children[i], i == (int)period);
            periodName.Text = Periods.Name(period, start);
            bool isNow = start <= DateTime.Now && DateTime.Now < end;
            SetEnabled(nextBtn, end <= DateTime.Now);
            SetEnabled(nowBtn, !isNow);

            FillTiles(total, isNow);
            string word = Periods.BucketWord(period);
            chartTitle.Text = "Điện, tải và nhiệt độ CPU/GPU theo " + word;
            shown = period == Period.Day || period == Period.Month ? Periods.Trim(buckets) : buckets;
            chart.Show(shown, period, isNow ? DateTime.Now : (DateTime?)null);
            int sel = selStart.HasValue ? shown.FindIndex(b => b.Start == selStart.Value) : -1;
            if (sel < 0) selStart = null;
            chart.SetSelected(sel);
            FillParts(total);
            FillStats(total);
            FillApps();
        }

        void SetEnabled(Border b, bool on)
        {
            b.IsEnabled = on;
            b.Opacity = on ? 1 : 0.35;
            if (!on && b.Tag == null) b.Background = Brushes.Transparent;
            ((TextBlock)b.Child).Foreground = new SolidColorBrush(t.Label);
        }

        void FillTiles(HourRec total, bool isNow)
        {
            tiles.Children.Clear();
            var live = recorder.Last;
            Tile(0, "Tiền điện", FmtMoney.Vnd(total.Cost), "");
            Tile(1, "Điện năng", FmtMoney.Energy(total.Wh), "");
            Tile(2, "Thời gian bật", total.Secs > 0 ? Periods.Duration(total.Secs) : "—", "");
            string avg = total.AvgW.HasValue ? "TB " + W(total.AvgW.Value) + " · cao nhất " + W(total.MaxW) : "";
            if (isNow && live != null) Tile(3, "Đang dùng", W(live.Wall), avg);
            else Tile(3, "Công suất TB", total.AvgW.HasValue ? W(total.AvgW.Value) : "—", total.AvgW.HasValue ? "cao nhất " + W(total.MaxW) : "");
        }

        void Tile(int col, string label, string value, string sub)
        {
            var s = new StackPanel();
            s.Children.Add(new TextBlock { Text = label, Foreground = new SolidColorBrush(t.Muted), FontSize = 12 });
            s.Children.Add(new TextBlock
            {
                Text = value, FontFamily = Display, FontSize = 24, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(t.Label), Margin = new Thickness(0, 2, 0, 0),
            });
            if (sub != "")
                s.Children.Add(new TextBlock { Text = sub, Foreground = new SolidColorBrush(t.Muted), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
            var p = PanelOf(s);
            p.Background = new SolidColorBrush(Panel);
            p.BorderBrush = new SolidColorBrush(PanelBorder);
            p.Margin = new Thickness(col == 0 ? 0 : 6, 0, col == 3 ? 0 : 6, 0);
            panels.Remove(p);                                    // rebuilt on every refresh
            Grid.SetColumn(p, col);
            tiles.Children.Add(p);
        }

        void FillParts(HourRec total)
        {
            var rows = new List<string[]>
            {
                new[] { "Phần", "Điện năng", "Tiền", "%" },
            };
            Action<string, double> add = (name, wh) => rows.Add(new[]
            {
                name, FmtMoney.Energy(wh), FmtMoney.Vnd(Power.Cost(wh)),
                total.Wh > 0 ? Math.Round(100 * wh / total.Wh).ToString(Inv) + "%" : "—",
            });
            add("CPU", total.WhCpu);
            add("Card màn hình", total.WhGpu);
            add("Main, RAM, SSD, quạt, nguồn", total.WhRest);
            add("Màn hình", total.WhMon);
            Table(partsTable, "Điện năng theo phần", rows, new[] { 2.2, 1, 1, 0.6 });
        }

        void FillStats(HourRec r)
        {
            var rows = new List<string[]>
            {
                new[] { "Chỉ số", "Trung bình", "Cao nhất" },
                Row("CPU tải", r.CpuLoad, "0", "%"),
                Row("CPU nhiệt", r.CpuTemp, "0", "°C"),
                Row("GPU tải", r.GpuLoad, "0", "%"),
                Row("GPU nhiệt", r.GpuTemp, "0", "°C"),
                Row("RAM", r.Ram, "0.0", " GB"),
                Row("VRAM", r.Vram, "0.0", " GB"),
                Row("Ping 1.1.1.1", r.Ping, "0", " ms"),
                new[] { "SSD đọc", r.DiskRead.N > 0 ? Fmt.Rate(r.DiskRead.Avg) : "—", r.DiskRead.N > 0 ? Fmt.Rate(r.DiskRead.Peak) : "—" },
                new[] { "SSD ghi", r.DiskWrite.N > 0 ? Fmt.Rate(r.DiskWrite.Avg) : "—", r.DiskWrite.N > 0 ? Fmt.Rate(r.DiskWrite.Peak) : "—" },
                new[] { "Mất gói", r.LostPct.HasValue ? r.LostPct.Value.ToString("0.0", Inv).Replace('.', ',') + "%" : "—", "" },
            };
            Table(statsTable, "Hiệu năng", rows, new[] { 1.4, 1, 1 });
        }

        static string[] Row(string name, Stat s, string fmt, string unit)
        {
            Func<double?, string> f = v => v.HasValue ? v.Value.ToString(fmt, Inv).Replace('.', ',') + unit : "—";
            return new[] { name, f(s.Avg), f(s.Peak) };
        }

        void Table(Grid g, string title, List<string[]> rows, double[] widths)
        {
            g.Children.Clear();
            g.RowDefinitions.Clear();
            g.ColumnDefinitions.Clear();
            foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var head = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
            Grid.SetColumnSpan(head, widths.Length);
            g.Children.Add(head);
            for (int i = 0; i < rows.Count; i++)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int j = 0; j < rows[i].Length; j++)
                {
                    var tb = new TextBlock
                    {
                        Text = rows[i][j], Margin = new Thickness(0, 2, 0, 2),
                        Foreground = new SolidColorBrush(i == 0 ? t.Muted : t.Label),
                        FontSize = i == 0 ? 11.5 : 13,
                        TextAlignment = j == 0 ? TextAlignment.Left : TextAlignment.Right,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    };
                    if (j > 0 && i > 0) tb.FontFeatures();
                    Grid.SetRow(tb, i + 1);
                    Grid.SetColumn(tb, j);
                    g.Children.Add(tb);
                }
            }
        }

        static string W(double w) { return Math.Round(w).ToString(Inv) + " W"; }

        static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }
    }

    static class TextBlockExt
    {
        /// Tabular figures so numbers line up in columns.
        public static void FontFeatures(this TextBlock tb)
        {
            System.Windows.Documents.Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        }
    }

    // One chart for the whole period. Each column = 3 bars: electricity cost (right axis, đ),
    // CPU load and GPU load (left axis, %); CPU / GPU temperature are lines on the left axis (°C).
    // Colours (validated, palette slots 4 / 1 / 6): yellow = electricity, blue = CPU, green = GPU;
    // a device keeps its hue, bars = load, lines = temperature. Hover = column details.
    public class BarChart : FrameworkElement
    {
        const double AxisL = 44, AxisR = 50, AxisH = 22, Top = 34, Radius = 3;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly Typeface Face = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        static readonly Typeface Bold = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        List<Bucket> buckets = new List<Bucket>();
        Period period;
        DateTime? now;
        Theme t;
        Color panel;
        int hover = -1, selected = -1;
        public Action<int> ColumnClick;                          // column index, -1 = outside the columns

        bool Light { get { return t.Name == "light"; } }
        Color PowerColor { get { return C(Light ? "#f2a600" : "#d28e05"); } }
        Color CpuColor { get { return C(Light ? "#257de0" : "#338ced"); } }
        Color GpuColor { get { return C(Light ? "#008a17" : "#0aac23"); } }

        /// App list bars: CPU / GPU keep their chart colours; RAM violet, disk orange, network aqua.
        public Color MetricColor(AppMetric m)
        {
            switch (m)
            {
                case AppMetric.Cpu: return CpuColor;
                case AppMetric.Gpu: return GpuColor;
                case AppMetric.Ram: return C(Light ? "#6a4ce2" : "#9887ef");
                case AppMetric.Disk: return C(Light ? "#f47230" : "#e76624");
                default: return C(Light ? "#00b894" : "#00a888");
            }
        }

        public int Selected { get { return selected; } }

        public void SetSelected(int i)
        {
            if (i == selected) return;
            selected = i;
            InvalidateVisual();
        }

        public BarChart()
        {
            MinHeight = 220;
            MouseMove += (s, e) => SetHover(HitTest(e.GetPosition(this)));
            MouseLeave += (s, e) => SetHover(-1);
            MouseLeftButtonUp += (s, e) =>
            {
                var cb = ColumnClick;
                if (cb != null) cb(HitTest(e.GetPosition(this)));
            };
        }

        public void SetTheme(Theme theme, Color panelColor) { t = theme; panel = panelColor; InvalidateVisual(); }

        public void Show(List<Bucket> b, Period p, DateTime? current)
        {
            buckets = b;
            period = p;
            now = current;
            InvalidateVisual();
        }

        void SetHover(int i)
        {
            if (i == hover) return;
            hover = i;
            Cursor = i >= 0 ? Cursors.Hand : null;
            InvalidateVisual();
        }

        public void SetHoverForTest(int i) { SetHover(i); }

        Rect Plot { get { return new Rect(AxisL, Top, Math.Max(10, ActualWidth - AxisL - AxisR), Math.Max(10, ActualHeight - Top - AxisH)); } }
        double Slot { get { return buckets.Count == 0 ? 0 : Plot.Width / buckets.Count; } }

        int HitTest(Point p)
        {
            var plot = Plot;
            if (buckets.Count == 0 || p.X < plot.Left || p.X >= plot.Right || p.Y < plot.Top - 4 || p.Y > plot.Bottom + AxisH) return -1;
            int i = (int)((p.X - plot.Left) / Slot);
            return i >= 0 && i < buckets.Count && buckets[i].Total.Secs > 0 ? i : -1;
        }

        /// Round axis maximum: 1, 2, 2.5, 5 x 10^n above the largest value.
        public static double NiceMax(double v)
        {
            if (v <= 0) return 1000;
            double p = Math.Pow(10, Math.Floor(Math.Log10(v)));
            foreach (var m in new[] { 1, 2, 2.5, 5, 10 })
                if (m * p >= v) return m * p;
            return 10 * p;
        }

        double MaxCost { get { return NiceMax(buckets.Count == 0 ? 0 : buckets.Max(b => b.Total.Cost)); } }

        static double Y(Rect plot, double fraction) { return plot.Bottom - plot.Height * Math.Max(0, Math.Min(1, fraction)); }

        protected override void OnRender(DrawingContext dc)
        {
            if (t == null) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));   // hit-testable
            var plot = Plot;
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double max = MaxCost;
            var muted = new SolidColorBrush(t.Muted);
            var label = new SolidColorBrush(t.Label);
            var grid = new Pen(new SolidColorBrush(t.Track), 1);

            Legend(dc, plot, ppd, label);

            // shared quarter gridlines: left = 0-100 (% and °C), right = đ
            for (int i = 0; i <= 4; i++)
            {
                double y = Math.Round(plot.Bottom - plot.Height * i / 4) + 0.5;
                if (i > 0) dc.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
                var l = Text((25 * i).ToString(Inv), 11, muted, Face, ppd);
                dc.DrawText(l, new Point(plot.Left - 8 - l.Width, y - l.Height / 2));
                var r = Text(FmtMoney.VndShort(max * i / 4), 11, muted, Face, ppd);
                dc.DrawText(r, new Point(plot.Right + 8, y - r.Height / 2));
            }
            var ul = Text("% · °C", 11, muted, Bold, ppd);
            dc.DrawText(ul, new Point(plot.Left - 8 - ul.Width, plot.Top - 22));
            var ur = Text("tiền (đ)", 11, muted, Bold, ppd);
            dc.DrawText(ur, new Point(Math.Min(plot.Right + 8, ActualWidth - ur.Width), plot.Top - 22));
            dc.DrawLine(new Pen(new SolidColorBrush(t.Muted) { Opacity = 0.5 }, 1),
                new Point(plot.Left, Math.Round(plot.Bottom) + 0.5), new Point(plot.Right, Math.Round(plot.Bottom) + 0.5));

            if (buckets.Count == 0) return;
            double slot = Slot;
            double gap = slot >= 24 ? 2 : 1;
            double bw = Math.Max(2, Math.Min(26, (slot * 0.8 - 2 * gap) / 3));
            if (selected >= 0 && selected < buckets.Count)
                dc.DrawRectangle(new SolidColorBrush(Theme.WithAlpha(t.Track, (byte)Math.Min(255, t.Track.A * 2))), null,
                    new Rect(plot.Left + slot * selected, plot.Top, slot, plot.Height));
            if (hover >= 0 && hover != selected)
                dc.DrawRectangle(new SolidColorBrush(Theme.WithAlpha(t.Track, (byte)Math.Min(255, t.Track.A * 3 / 2))), null,
                    new Rect(plot.Left + slot * hover, plot.Top, slot, plot.Height));
            int focus = hover >= 0 ? hover : selected;

            int every = ChartAxis.Every(period, slot, Text("00", 11, muted, Face, ppd).Width + 10);
            for (int i = 0; i < buckets.Count; i++)
            {
                var b = buckets[i];
                double cx = plot.Left + slot * (i + 0.5);
                double x0 = cx - (3 * bw + 2 * gap) / 2;
                byte alpha = (byte)(focus >= 0 && focus != i ? 90 : 255);
                if (b.Total.Secs > 0)
                {
                    Bar(dc, x0, bw, plot, b.Total.Cost / max, PowerColor, alpha);
                    Bar(dc, x0 + bw + gap, bw, plot, (b.Total.CpuLoad.Avg ?? 0) / 100, CpuColor, alpha);
                    Bar(dc, x0 + 2 * (bw + gap), bw, plot, (b.Total.GpuLoad.Avg ?? 0) / 100, GpuColor, alpha);
                }
                bool current = now.HasValue && now.Value >= b.Start && now.Value < b.End;
                bool picked = i == hover || i == selected;
                if (ChartAxis.ShowLabel(i, buckets.Count, every) || current || picked)
                {
                    var lb = Text(b.Label, 11, current || picked ? label : muted, current || i == selected ? Bold : Face, ppd);
                    dc.DrawText(lb, new Point(cx - lb.Width / 2, plot.Bottom + 5));
                }
            }

            TempLine(dc, plot, b => b.Total.CpuTemp, CpuColor);
            TempLine(dc, plot, b => b.Total.GpuTemp, GpuColor);
            if (hover >= 0) Tooltip(dc, plot, hover, ppd);
        }

        void Bar(DrawingContext dc, double x, double w, Rect plot, double fraction, Color c, byte alpha)
        {
            double h = plot.Height * Math.Max(0, Math.Min(1, fraction));
            if (h < 0.5) return;
            var r = new Rect(x, plot.Bottom - h, w, h);
            dc.DrawGeometry(new SolidColorBrush(Theme.WithAlpha(c, alpha)), null, TopRounded(r, Math.Min(Radius, Math.Min(w / 2, h))));
        }

        // Temperature: surface-coloured halo under a 2 px line, dots with a surface ring, so it reads over the bars.
        void TempLine(DrawingContext dc, Rect plot, Func<Bucket, Stat> pick, Color color)
        {
            var g = new StreamGeometry();
            var dots = new List<Point>();
            using (var ctx = g.Open())
            {
                bool open = false;
                for (int i = 0; i < buckets.Count; i++)
                {
                    var avg = pick(buckets[i]).Avg;
                    if (!avg.HasValue) { open = false; continue; }               // PC off: break the line
                    var p = new Point(plot.Left + Slot * (i + 0.5), Y(plot, avg.Value / 100));
                    if (!open) ctx.BeginFigure(p, false, false);
                    else ctx.LineTo(p, true, true);
                    open = true;
                    dots.Add(p);
                }
            }
            g.Freeze();
            var halo = new Pen(new SolidColorBrush(panel), 5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            var pen = new Pen(new SolidColorBrush(color), 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            dc.DrawGeometry(null, halo, g);
            dc.DrawGeometry(null, pen, g);
            var ring = new Pen(new SolidColorBrush(panel), 2);
            var fill = new SolidColorBrush(color);
            double r = Slot < 20 ? 3 : 4;
            foreach (var p in dots) dc.DrawEllipse(fill, ring, p, r, r);
        }

        // Legend row: swatch = bar, line + dot = temperature; text stays in the text colour.
        void Legend(DrawingContext dc, Rect plot, double ppd, Brush label)
        {
            double x = plot.Left, y = 0;
            var items = new[]
            {
                new { Text = "Tiền điện", Color = PowerColor, Line = false },
                new { Text = "Tải CPU", Color = CpuColor, Line = false },
                new { Text = "Tải GPU", Color = GpuColor, Line = false },
                new { Text = "Nhiệt CPU", Color = CpuColor, Line = true },
                new { Text = "Nhiệt GPU", Color = GpuColor, Line = true },
            };
            foreach (var it in items)
            {
                var ft = Text(it.Text, 12, label, Face, ppd);
                double cy = y + ft.Height / 2;
                var brush = new SolidColorBrush(it.Color);
                if (it.Line)
                {
                    dc.DrawLine(new Pen(brush, 2), new Point(x, cy), new Point(x + 16, cy));
                    dc.DrawEllipse(brush, new Pen(new SolidColorBrush(panel), 2), new Point(x + 8, cy), 4, 4);
                    x += 22;
                }
                else
                {
                    dc.DrawRoundedRectangle(brush, null, new Rect(x, cy - 5, 10, 10), 2, 2);
                    x += 16;
                }
                dc.DrawText(ft, new Point(x, y));
                x += ft.Width + 18;
            }
        }

        void Tooltip(DrawingContext dc, Rect plot, int i, double ppd)
        {
            var b = buckets[i].Total;
            Func<double?, string> pct = v => v.HasValue ? Math.Round(v.Value).ToString(Inv) + "%" : "—";
            Func<double?, string> deg = v => v.HasValue ? Math.Round(v.Value).ToString(Inv) + "°C" : "—";
            var rows = new[]
            {
                new { Key = "Tiền điện", Val = FmtMoney.Vnd(b.Cost) + " · " + FmtMoney.Energy(b.Wh), Color = (Color?)PowerColor, Line = false },
                new { Key = "Tải CPU", Val = pct(b.CpuLoad.Avg), Color = (Color?)CpuColor, Line = false },
                new { Key = "Tải GPU", Val = pct(b.GpuLoad.Avg), Color = (Color?)GpuColor, Line = false },
                new { Key = "Nhiệt CPU", Val = deg(b.CpuTemp.Avg) + " (max " + deg(b.CpuTemp.Peak) + ")", Color = (Color?)CpuColor, Line = true },
                new { Key = "Nhiệt GPU", Val = deg(b.GpuTemp.Avg) + " (max " + deg(b.GpuTemp.Peak) + ")", Color = (Color?)GpuColor, Line = true },
                new { Key = "Máy bật", Val = Periods.Duration(b.Secs), Color = (Color?)null, Line = false },
            };
            var fg = new SolidColorBrush(t.MenuFg);
            var muted = new SolidColorBrush(t.Muted);
            var title = Text(buckets[i].Title, 12, fg, Bold, ppd);
            var keys = rows.Select(r => Text(r.Key, 12, muted, Face, ppd)).ToList();
            var vals = rows.Select(r => Text(r.Val, 12, fg, Bold, ppd)).ToList();
            double pad = 10, lh = 18, sw = 16;
            double w = Math.Max(title.Width, sw + keys.Max(k => k.Width) + 16 + vals.Max(v => v.Width)) + 2 * pad;
            double h = pad * 2 + 20 + lh * rows.Length;
            double cx = plot.Left + Slot * (i + 0.5);
            double x = cx + Slot / 2 + 8;
            if (x + w > ActualWidth) x = cx - Slot / 2 - 8 - w;
            double y = Math.Max(0, Math.Min(plot.Top, ActualHeight - h));
            dc.DrawRoundedRectangle(new SolidColorBrush(t.MenuBg), new Pen(new SolidColorBrush(t.MenuBorder), 1), new Rect(x, y, w, h), 8, 8);
            dc.DrawText(title, new Point(x + pad, y + pad));
            for (int k = 0; k < rows.Length; k++)
            {
                double ly = y + pad + 22 + lh * k, cy = ly + keys[k].Height / 2;
                if (rows[k].Color.HasValue)
                {
                    var br = new SolidColorBrush(rows[k].Color.Value);
                    if (rows[k].Line) { dc.DrawLine(new Pen(br, 2), new Point(x + pad, cy), new Point(x + pad + 10, cy)); dc.DrawEllipse(br, null, new Point(x + pad + 5, cy), 3, 3); }
                    else dc.DrawRoundedRectangle(br, null, new Rect(x + pad, cy - 5, 10, 10), 2, 2);
                }
                dc.DrawText(keys[k], new Point(x + pad + sw, ly));
                dc.DrawText(vals[k], new Point(x + w - pad - vals[k].Width, ly));
            }
        }

        static Geometry TopRounded(Rect r, double rad)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(r.Left, r.Bottom), true, true);
                ctx.LineTo(new Point(r.Left, r.Top + rad), false, false);
                ctx.ArcTo(new Point(r.Left + rad, r.Top), new Size(rad, rad), 0, false, SweepDirection.Clockwise, false, false);
                ctx.LineTo(new Point(r.Right - rad, r.Top), false, false);
                ctx.ArcTo(new Point(r.Right, r.Top + rad), new Size(rad, rad), 0, false, SweepDirection.Clockwise, false, false);
                ctx.LineTo(new Point(r.Right, r.Bottom), false, false);
            }
            g.Freeze();
            return g;
        }

        static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }

        static FormattedText Text(string s, double size, Brush b, Typeface f, double ppd)
        {
            return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size, b, ppd);
        }
    }
}

namespace CoreGlow
{
    static class ChartAxis
    {
        /// Show every n-th x label so they do not collide (1, 2, 3 for hours, 1, 2, 5 for days).
        public static int Every(Period p, double slot, double labelW)
        {
            int every = Math.Max(1, (int)Math.Ceiling(labelW / Math.Max(1, slot)));
            if (p == Period.Month && every > 1) every = every <= 2 ? 2 : 5;
            if (p == Period.Day && every > 1) every = every <= 2 ? 2 : 3;
            return every;
        }

        public static bool ShowLabel(int i, int count, int every)
        {
            return i % every == 0;
        }
    }

}

namespace CoreGlow
{
    // Apps chart: one row per app (heaviest overall first), five columns CPU / GPU / RAM / disk /
    // network, each cell = value + thin bar relative to the heaviest app of that column.
    public class AppList : FrameworkElement
    {
        const double HeadH = 26, RowH = 50, BarH = 4, Gutter = 8;
        static readonly string[] Heads = { "CPU", "GPU", "RAM", "Ổ cứng", "Mạng" };
        static readonly Typeface Face = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        static readonly Typeface Bold = new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        List<AppTableRow> rows = new List<AppTableRow>();
        Color[] colors = new Color[5];
        Theme t;

        public AppList()
        {
            MinHeight = 120;
            ClipToBounds = true;
        }

        public void SetTheme(Theme theme) { t = theme; InvalidateVisual(); }

        public void Show(List<AppTableRow> r, Color[] c)
        {
            rows = r;
            colors = c;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (t == null) return;
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double w = ActualWidth;
            var label = new SolidColorBrush(t.Label);
            var muted = new SolidColorBrush(t.Muted);
            var track = new SolidColorBrush(t.Track);
            double cell = (w - Gutter * (Heads.Length - 1)) / Heads.Length;
            Func<int, double> cx = k => k * (cell + Gutter);

            // column heads: colour swatch + name (the legend)
            for (int k = 0; k < Heads.Length; k++)
            {
                var ft = Text(Heads[k], 11.5, label, Bold, ppd, cell - 12);
                dc.DrawRoundedRectangle(new SolidColorBrush(colors[k]), null, new Rect(cx(k), ft.Height / 2 - 4, 8, 8), 2, 2);
                dc.DrawText(ft, new Point(cx(k) + 12, 0));
            }
            dc.DrawLine(new Pen(track, 1), new Point(0, HeadH - 6.5), new Point(w, HeadH - 6.5));
            if (rows.Count == 0)
            {
                dc.DrawText(Text("—", 13, muted, Face, ppd, w), new Point(0, HeadH));
                return;
            }

            int fit = Math.Max(1, (int)((ActualHeight - HeadH + 8) / RowH));
            for (int i = 0; i < Math.Min(fit, rows.Count); i++)
            {
                var r = rows[i];
                double y = HeadH + i * RowH;
                dc.DrawText(Text(r.Name, 13, label, Face, ppd, w), new Point(0, y));
                for (int k = 0; k < Heads.Length; k++)
                {
                    double x = cx(k);
                    bool zero = r.Value[k] <= 0;
                    var v = Text(zero ? "–" : AppUsage.Format((AppMetric)k, r.Value[k]), 11.5, zero ? muted : label, Face, ppd, cell);
                    dc.DrawText(v, new Point(x, y + 19));
                    double by = y + 36;
                    dc.DrawRoundedRectangle(track, null, new Rect(x, by, cell, BarH), BarH / 2, BarH / 2);
                    if (!zero)
                        dc.DrawRoundedRectangle(new SolidColorBrush(colors[k]), null,
                            new Rect(x, by, Math.Min(cell, Math.Max(BarH, cell * r.Fraction[k])), BarH), BarH / 2, BarH / 2);
                }
            }
        }

        static FormattedText Text(string s, double size, Brush b, Typeface f, double ppd, double maxW)
        {
            var ft = new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size, b, ppd);
            ft.MaxTextWidth = Math.Max(1, maxW);
            ft.MaxLineCount = 1;
            ft.Trimming = TextTrimming.CharacterEllipsis;
            return ft;
        }
    }
}
