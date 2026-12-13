using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace CoreGlow
{
    // A layer that draws itself with a callback (one per visual effect).
    class Layer : FrameworkElement
    {
        public Action<DrawingContext> Paint;
        protected override void OnRender(DrawingContext dc) { if (Paint != null) Paint(dc); }
    }

    public class WidgetWindow : Window
    {
        // Layout in logical px before scaling (the "Cỡ" menu / mouse wheel scale everything).
        const double BaseW = 260, BaseH = 182, NoteH = 16, CardRadius = 18;
        const double CostLineY = 138, SsdRowY = 150, CostRowY = 169;   // SSD speed row, electricity cost row
        const double ShadowMargin = 16;                       // room for the drop shadow (background on)
        const double RingR = 40, RingW = 8, RingCy = 60;
        const double Sweep = 270, StartDeg = 90 + Sweep / 2;  // ring opens at the bottom
        const double MemRowY = 106, MemBarW = 100, MemBarH = 5;
        const double ScreenMargin = 24, ScaleStep = 0.1;
        const double EaseSeconds = 0.12;                      // smoothing of rings/bars
        const double FrameSeconds = 1.0 / 30;                 // animation frame rate cap
        const double SettleDelta = 0.25;                      // stop animating when this close (of 100)
        const double SnapBelow = 1.5;                         // smaller changes are not animated
        static readonly int[] SizeChoices = { 80, 100, 125, 150, 200 };
        static readonly FontFamily Font = new FontFamily("Segoe UI Variable Display, Segoe UI");

        readonly SensorReader reader;
        readonly PingMonitor ping;
        readonly Recorder recorder;
        readonly AppStore apps;
        DetailWindow detail;
        readonly Config cfg;
        readonly string forcedTheme;
        readonly bool admin, demo;
        Theme t;
        Snapshot data = new Snapshot();
        double? pingMs;
        bool pingHas;
        double monthCost;

        readonly Grid root = new Grid();
        readonly ScaleTransform scaleTf = new ScaleTransform(1, 1);
        readonly Layer card = new Layer(), glow = new Layer(), gauges = new Layer();
        readonly DispatcherTimer tick, saveTimer;
        IntPtr hwnd;
        bool positioned;

        // Animated values (0-100): CPU ring, GPU ring, RAM bar, VRAM bar.
        readonly double[] cur = new double[4], goal = new double[4];
        bool animating;
        TimeSpan lastFrame;

        readonly Dictionary<string, ImageBrush> ringBrushes = new Dictionary<string, ImageBrush>();
        readonly Dictionary<string, ResourceDictionary> menuStyles = new Dictionary<string, ResourceDictionary>();

        public WidgetWindow(SensorReader reader, PingMonitor ping, Recorder recorder, AppStore apps, Config cfg, string forcedTheme, bool admin, bool demo)
        {
            this.reader = reader;
            this.ping = ping;
            this.recorder = recorder;
            this.apps = apps;
            this.cfg = cfg;
            this.forcedTheme = forcedTheme;
            this.admin = admin;
            this.demo = demo;

            Title = "CoreGlow";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;                                     // real position is set once the HWND exists
            Top = -32000;

            root.LayoutTransform = scaleTf;
            root.Children.Add(card);
            root.Children.Add(glow);
            root.Children.Add(gauges);
            TextOptions.SetTextFormattingMode(root, TextFormattingMode.Ideal);
            Content = root;

            card.Paint = PaintCard;
            card.CacheMode = new BitmapCache();               // card + shadow change rarely: keep as a bitmap
            glow.Paint = PaintGlow;
            gauges.Paint = PaintGauges;
            glow.IsHitTestVisible = false;                    // glow = soft wide strokes (cheaper than a blur effect)
            gauges.IsHitTestVisible = false;

            SyncTheme(true);

            tick = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
            tick.Tick += (s, e) => Refresh();
            saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            saveTimer.Tick += (s, e) => { saveTimer.Stop(); SavePos(); };

            SourceInitialized += (s, e) =>
            {
                hwnd = new WindowInteropHelper(this).Handle;
                Win.MakeToolWindow(hwnd);
                Win.WatchDisplayState(hwnd);                  // screens off -> monitors stop counting
                HwndSource.FromHwnd(hwnd).AddHook(WndProc);
            };
            Loaded += (s, e) => Refresh();
            // Position only after WPF has shown the window (it re-applies Left/Top until then).
            ContentRendered += (s, e) =>
            {
                Place();
                tick.Start();
                if (admin && !demo) FixAutostartInBackground();
                if (Program.OpenDetail) ShowDetail();
            };
            LocationChanged += (s, e) => { if (positioned) { saveTimer.Stop(); saveTimer.Start(); } };
            MouseLeftButtonDown += OnLeftDown;
            MouseRightButtonUp += (s, e) => { ShowMenu(); e.Handled = true; };
            MouseWheel += (s, e) => SetScale(cfg.Scale + (e.Delta > 0 ? ScaleStep : -ScaleStep));
            Closing += (s, e) =>
            {
                tick.Stop();
                SavePos();
                if (detail != null) detail.Close();
            };
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            bool? on = Win.DisplayStateChange(msg, w, l);
            if (on.HasValue) Displays.On = on.Value;
            return IntPtr.Zero;
        }

        void ShowDetail()
        {
            if (detail == null)
            {
                detail = new DetailWindow(recorder, apps, forcedTheme);
                detail.Closed += (s, e) => detail = null;
                detail.Show();
            }
            if (detail.WindowState == WindowState.Minimized) detail.WindowState = WindowState.Normal;
            detail.Activate();
        }

        // ---- data ------------------------------------------------------------------

        void Refresh()
        {
            bool hadNote = data.Note != "";
            data = reader.GetSnapshot();
            pingMs = ping.Latest(out pingHas);
            monthCost = Power.Cost(recorder.MonthWh());
            SyncTheme(false);
            if (hadNote != (data.Note != "")) ApplyLayout();

            goal[0] = Fmt.TempFill(data.CpuTemp);
            goal[1] = Fmt.TempFill(data.GpuTemp);
            goal[2] = Fmt.MemPercent(data.RamUsed, data.RamTotal) ?? 0;
            goal[3] = Fmt.MemPercent(data.VramUsed, data.VramTotal) ?? 0;
            // Small changes (a degree or two) just snap; only real jumps get the smooth slide.
            bool bigChange = false;
            for (int i = 0; i < goal.Length; i++) bigChange |= Math.Abs(goal[i] - cur[i]) >= SnapBelow;
            if (bigChange) StartAnimation();
            else if (!animating)
            {
                Array.Copy(goal, cur, goal.Length);
                glow.InvalidateVisual();
            }

            gauges.InvalidateVisual();
        }

        void StartAnimation()
        {
            if (animating) return;
            animating = true;
            lastFrame = TimeSpan.Zero;
            CompositionTarget.Rendering += OnFrame;
        }

        // Ease rings/bars toward their new values; runs only while something is moving.
        void OnFrame(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (lastFrame == TimeSpan.Zero) { lastFrame = now; return; }
            double dt = (now - lastFrame).TotalSeconds;
            if (dt < FrameSeconds) return;
            lastFrame = now;
            double k = 1 - Math.Exp(-dt / EaseSeconds);
            bool done = true;
            for (int i = 0; i < cur.Length; i++)
            {
                cur[i] += (goal[i] - cur[i]) * k;
                if (Math.Abs(goal[i] - cur[i]) < SettleDelta) cur[i] = goal[i];
                else done = false;
            }
            glow.InvalidateVisual();
            gauges.InvalidateVisual();
            if (done)
            {
                CompositionTarget.Rendering -= OnFrame;
                animating = false;
            }
        }

        void SyncTheme(bool force)
        {
            bool light = forcedTheme == "light" || (forcedTheme == null && Win.PrefersLightTheme());
            var want = light ? Theme.Light : Theme.Dark;
            if (!force && want == t) return;
            t = want;
            glow.Opacity = t.GlowOpacity;
            ApplyLayout();
        }

        // ---- geometry / position -----------------------------------------------------

        double Pad { get { return cfg.ShowBg ? ShadowMargin : 0; } }   // shadow room around the card
        double CardH { get { return BaseH + (data.Note != "" ? NoteH : 0); } }
        bool Bare { get { return !cfg.ShowBg; } }

        void ApplyLayout()
        {
            root.Width = BaseW + 2 * Pad;
            root.Height = CardH + 2 * Pad;
            scaleTf.ScaleX = scaleTf.ScaleY = cfg.Scale;
            card.Effect = Bare ? null : new DropShadowEffect
            {
                Color = t.Shadow, BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = t.ShadowOpacity,
            };

            card.InvalidateVisual();
            glow.InvalidateVisual();
            gauges.InvalidateVisual();
        }

        void Place()
        {
            var screens = Forms.Screen.AllScreens;
            if (cfg.Px.HasValue && cfg.Py.HasValue &&
                screens.Any(sc => sc.WorkingArea.Contains(cfg.Px.Value + 20, cfg.Py.Value + 20)))
            {
                Win.MoveTo(hwnd, cfg.Px.Value, cfg.Py.Value);
                positioned = true;
                return;
            }
            // First run (or the saved monitor is gone): top-right of the secondary monitor.
            var target = screens.FirstOrDefault(sc => !sc.Primary) ?? Forms.Screen.PrimaryScreen;
            var wa = target.WorkingArea;
            Win.MoveTo(hwnd, wa.Left, wa.Top);                 // lets WPF switch to that monitor's DPI
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var r = Win.GetRect(hwnd);
                int m = (int)Math.Round(ScreenMargin * Win.DpiScale(hwnd));
                Win.MoveTo(hwnd, wa.Right - (r.Right - r.Left) - m, wa.Top + m);
                positioned = true;
                SavePos();
            }));
        }

        void SavePos()
        {
            if (hwnd == IntPtr.Zero || !positioned) return;
            var r = Win.GetRect(hwnd);
            cfg.Px = r.Left;
            cfg.Py = r.Top;
            cfg.Save();
        }

        void SetScale(double scale)
        {
            scale = Math.Round(Math.Max(Config.ScaleMin, Math.Min(Config.ScaleMax, scale)), 2);
            if (Math.Abs(scale - cfg.Scale) < 0.001) return;
            cfg.Scale = scale;
            ApplyLayout();
            cfg.Save();
        }

        void SetShowBg(bool on)
        {
            if (on == cfg.ShowBg) return;
            // keep the gauges in place while the shadow margin appears / disappears
            int shift = (int)Math.Round(ShadowMargin * cfg.Scale * Win.DpiScale(hwnd)) * (on ? -1 : 1);
            var r = Win.GetRect(hwnd);
            cfg.ShowBg = on;
            ApplyLayout();
            UpdateLayout();
            Win.MoveTo(hwnd, r.Left + shift, r.Top + shift);
            SavePos();
        }

        // ---- input -----------------------------------------------------------------

        void OnLeftDown(object sender, MouseButtonEventArgs e)
        {
            if (cfg.Locked || e.ButtonState != MouseButtonState.Pressed) return;
            try { DragMove(); }                               // Windows moves it: smooth across DPIs
            catch (InvalidOperationException) { }
            SavePos();
        }

        void ShowMenu()
        {
            var menu = new ContextMenu();
            var res = MenuStyles();
            menu.Resources = res;
            menu.Style = (Style)res["Menu"];

            menu.Items.Add(Item("Chi tiết…", false, ShowDetail));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Khoá vị trí", cfg.Locked, () => { cfg.Locked = !cfg.Locked; cfg.Save(); }));
            menu.Items.Add(Item("Hiện nền", cfg.ShowBg, () => SetShowBg(!cfg.ShowBg)));
            var size = new MenuItem { Header = "Cỡ" };
            foreach (int v in SizeChoices)
                size.Items.Add(Item(v + "%", (int)Math.Round(cfg.Scale * 100) == v, () => SetScale(v / 100.0)));
            menu.Items.Add(size);
            menu.Items.Add(new Separator());
            bool auto = Autostart.IsEnabled();
            menu.Items.Add(Item("Khởi động cùng Windows", auto, () => SetAutostart(!auto)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Thoát", false, Close));

            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
        }

        static MenuItem Item(string header, bool check, Action click)
        {
            var mi = new MenuItem { Header = header, IsChecked = check };
            mi.Click += (s, e) => click();
            return mi;
        }

        void SetAutostart(bool on)
        {
            string err;
            if (Autostart.Set(on, out err)) return;
            string hint = Win.IsAdmin() ? "" : "\n\nCần chạy widget với quyền Admin.";
            Dialog.Info("Không " + (on ? "bật" : "tắt") + " được tự khởi động", err + hint);
        }

        // A task left by an older version (or an old folder location) points at another program:
        // re-register it for this exe so "start with Windows" keeps working.
        void FixAutostartInBackground()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!Autostart.IsEnabled()) return;
                    string exe = Autostart.TaskExecutable();
                    if (exe == null || string.Equals(exe.Trim('"'), Program.ExePath, StringComparison.OrdinalIgnoreCase)) return;
                    string err;
                    if (Autostart.Set(true, out err)) Log.Info("Autostart task now starts " + Program.ExePath);
                }
                catch (Exception ex) { Log.Error("Autostart check failed", ex); }
            });
        }

        ResourceDictionary MenuStyles()
        {
            ResourceDictionary res;
            if (menuStyles.TryGetValue(t.Name, out res)) return res;
            string xaml = MenuXaml.Replace("{BG}", Hex(t.MenuBg)).Replace("{FG}", Hex(t.MenuFg))
                                  .Replace("{BORDER}", Hex(t.MenuBorder)).Replace("{HOVER}", Hex(t.MenuHover));
            res = (ResourceDictionary)XamlReader.Parse(xaml);
            menuStyles[t.Name] = res;
            return res;
        }

        static string Hex(Color c) { return string.Format("#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B); }

        const string MenuXaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style x:Key='Menu' TargetType='ContextMenu'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='SnapsToDevicePixels' Value='True'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='ContextMenu'>
          <Border Background='{BG}' BorderBrush='{BORDER}' BorderThickness='1' CornerRadius='8' Padding='4'>
            <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style x:Key='{x:Static MenuItem.SeparatorStyleKey}' TargetType='Separator'>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='Separator'>
          <Border Height='1' Margin='8,4' Background='{BORDER}'/>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
  <Style TargetType='MenuItem'>
    <Setter Property='OverridesDefaultStyle' Value='True'/>
    <Setter Property='Foreground' Value='{FG}'/>
    <Setter Property='FontFamily' Value='Segoe UI'/>
    <Setter Property='FontSize' Value='13'/>
    <Setter Property='Template'>
      <Setter.Value>
        <ControlTemplate TargetType='MenuItem'>
          <Grid>
            <Border x:Name='Bd' Background='Transparent' CornerRadius='5' Padding='6,6,8,6'>
              <Grid>
                <Grid.ColumnDefinitions>
                  <ColumnDefinition Width='24'/>
                  <ColumnDefinition Width='*'/>
                  <ColumnDefinition Width='20'/>
                </Grid.ColumnDefinitions>
                <TextBlock x:Name='Check' Text='&#xE73E;' FontFamily='Segoe MDL2 Assets' FontSize='11'
                           VerticalAlignment='Center' HorizontalAlignment='Center' Visibility='Hidden'/>
                <ContentPresenter Grid.Column='1' ContentSource='Header' RecognizesAccessKey='True'
                                  VerticalAlignment='Center' Margin='0,0,12,0'/>
                <TextBlock x:Name='Arrow' Grid.Column='2' Text='&#xE76C;' FontFamily='Segoe MDL2 Assets'
                           FontSize='9' VerticalAlignment='Center' HorizontalAlignment='Right' Visibility='Collapsed'/>
              </Grid>
            </Border>
            <Popup Placement='Right' HorizontalOffset='4' VerticalOffset='-5' AllowsTransparency='True'
                   Focusable='False' PopupAnimation='Fade'
                   IsOpen='{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}'>
              <Border Background='{BG}' BorderBrush='{BORDER}' BorderThickness='1' CornerRadius='8' Padding='4' MinWidth='96'>
                <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
              </Border>
            </Popup>
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property='IsHighlighted' Value='True'>
              <Setter TargetName='Bd' Property='Background' Value='{HOVER}'/>
            </Trigger>
            <Trigger Property='IsChecked' Value='True'>
              <Setter TargetName='Check' Property='Visibility' Value='Visible'/>
            </Trigger>
            <Trigger Property='Role' Value='SubmenuHeader'>
              <Setter TargetName='Arrow' Property='Visibility' Value='Visible'/>
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>
</ResourceDictionary>";

        // ---- painting ----------------------------------------------------------------

        void PaintCard(DrawingContext dc)
        {
            dc.PushTransform(new TranslateTransform(Pad, Pad));
            var rect = new Rect(0, 0, BaseW, CardH);
            if (Bare)
            {
                // invisible, but Windows only sends clicks to pixels that aren't fully transparent
                dc.DrawRoundedRectangle(B(Color.FromArgb(2, 0, 0, 0)), null, rect, CardRadius, CardRadius);
            }
            else
            {
                var bg = new LinearGradientBrush(t.CardTop, t.CardBottom, 90);
                dc.DrawRoundedRectangle(bg, null, rect, CardRadius, CardRadius);
                if (t.Sheen.A > 0)
                {
                    var sheen = new LinearGradientBrush(t.Sheen, Theme.WithAlpha(t.Sheen, 0), new Point(0, 0), new Point(0, 0.5));
                    dc.DrawRoundedRectangle(sheen, null, rect, CardRadius, CardRadius);
                }
                var inner = new Rect(0.5, 0.5, BaseW - 1, CardH - 1);
                dc.DrawRoundedRectangle(null, new Pen(B(t.CardBorder), 1), inner, CardRadius, CardRadius);
            }
            dc.Pop();
        }

        // Blurred copy of the coloured parts = neon glow.
        void PaintGlow(DrawingContext dc)
        {
            dc.PushTransform(new TranslateTransform(Pad, Pad));
            GlowArc(dc, BaseW * 0.25, data.CpuTemp, cur[0]);
            GlowArc(dc, BaseW * 0.75, data.GpuTemp, cur[1]);
            GlowBar(dc, BaseW * 0.25, Fmt.MemPercent(data.RamUsed, data.RamTotal), cur[2]);
            GlowBar(dc, BaseW * 0.75, Fmt.MemPercent(data.VramUsed, data.VramTotal), cur[3]);
            dc.Pop();
        }

        // Glow halo: the same shape stroked wider and fainter a few times.
        static readonly double[] GlowGrow = { 3, 7, 12 };
        static readonly double[] GlowAlpha = { 0.45, 0.22, 0.09 };

        void GlowArc(DrawingContext dc, double cx, double? temp, double fill)
        {
            if (fill < 0.05) return;
            var arc = Arc(cx, RingCy, RingR, StartDeg, Math.Max(2, Sweep * fill / 100));
            var brush = RingBrush(Theme.LevelKey(temp), cx);
            for (int i = 0; i < GlowGrow.Length; i++)
            {
                dc.PushOpacity(GlowAlpha[i]);
                dc.DrawGeometry(null, RoundPen(brush, RingW + GlowGrow[i]), arc);
                dc.Pop();
            }
        }

        void GlowBar(DrawingContext dc, double cx, double? pct, double fill)
        {
            if (fill < 0.05) return;
            var bar = BarRect(cx);
            var brush = BarBrush(Theme.LevelKey(pct), bar);
            var f = new Rect(bar.X, bar.Y, Math.Max(MemBarH, MemBarW * fill / 100), MemBarH);
            for (int i = 0; i < GlowGrow.Length; i++)
            {
                double g = GlowGrow[i] / 2;
                dc.PushOpacity(GlowAlpha[i]);
                dc.DrawRoundedRectangle(brush, null, Rect.Inflate(f, g, g), MemBarH / 2 + g, MemBarH / 2 + g);
                dc.Pop();
            }
        }

        void PaintGauges(DrawingContext dc)
        {
            dc.PushTransform(new TranslateTransform(Pad, Pad));
            Gauge(dc, BaseW * 0.25, "CPU", data.CpuTemp, data.CpuLoad, cur[0]);
            Gauge(dc, BaseW * 0.75, "GPU", data.GpuTemp, data.GpuLoad, cur[1]);
            MemBar(dc, BaseW * 0.25, "RAM", data.RamUsed, data.RamTotal, cur[2]);
            MemBar(dc, BaseW * 0.75, "VRAM", data.VramUsed, data.VramTotal, cur[3]);
            PingColumn(dc, BaseW / 2);
            SsdRow(dc);
            CostRow(dc);
            if (data.Note != "")
            {
                var ft = Text(data.Note, 10, FontWeights.Normal, t.Note);
                ft.MaxTextWidth = BaseW - 24;
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;
                Draw(dc, ft, new Point((BaseW - ft.Width) / 2, BaseH + 2 - ft.Height / 2));
            }
            dc.Pop();
        }

        /// Ring = temperature (0-100 °C), centre = temperature + usage %, gap = label.
        void Gauge(DrawingContext dc, double cx, string label, double? temp, double? load, double fill)
        {
            double cy = RingCy;
            string tKey = Theme.LevelKey(temp);
            string uKey = Theme.LevelKey(load.HasValue ? (double?)Fmt.Clamp(load.Value) : null);

            if (temp.HasValue)                                 // soft glow inside the ring
            {
                var c = t.Level(tKey);
                var rg = new RadialGradientBrush(Theme.WithAlpha(c, t.InnerGlow), Theme.WithAlpha(c, 0));
                double r = RingR - RingW / 2;
                dc.DrawEllipse(rg, null, new Point(cx, cy), r, r);
            }

            var full = Arc(cx, cy, RingR, StartDeg, Sweep);
            if (Bare) dc.DrawGeometry(null, RoundPen(B(t.Halo), RingW + 3), full);      // outline over games
            dc.DrawGeometry(null, RoundPen(B(Bare ? t.TrackBare : t.Track), RingW), full);
            if (fill >= 0.05)
            {
                double sweep = Math.Max(2, Sweep * fill / 100);
                dc.DrawGeometry(null, RoundPen(RingBrush(tKey, cx), RingW), Arc(cx, cy, RingR, StartDeg, sweep));
                var tip = Polar(cx, cy, RingR, StartDeg - sweep);
                dc.DrawEllipse(B(t.Knob), null, tip, RingW / 2 - 1.2, RingW / 2 - 1.2);
            }

            CenterText(dc, Fmt.Temp(temp), 28, FontWeights.Bold, t.Level(tKey), cx, cy - 6);
            CenterText(dc, Fmt.Pct(load), 11, FontWeights.SemiBold, t.Level(uKey), cx, cy + 16);
            CenterText(dc, Spaced(label), 10, FontWeights.Bold, t.Label, cx, cy + RingR - 1);
        }

        /// Small column in the gap between the two rings: "PING", round trip, "ms".
        void PingColumn(DrawingContext dc, double cx)
        {
            string key = Theme.PingKey(pingMs, pingHas);
            CenterText(dc, Spaced("PING"), 8, FontWeights.Bold, t.Muted, cx, RingCy - 15);
            CenterText(dc, Fmt.Ping(pingMs, pingHas), 15, FontWeights.Bold, t.Level(key), cx, RingCy + 1);
            CenterText(dc, "ms", 9, FontWeights.SemiBold, t.Muted, cx, RingCy + 15);
        }

        /// SSD read / write speed (all disks).
        void SsdRow(DrawingContext dc)
        {
            double left = BaseW * 0.25 - MemBarW / 2, right = BaseW * 0.75 + MemBarW / 2;
            var name = Text(Spaced("SSD"), 9, FontWeights.Bold, t.Muted);
            Draw(dc, name, new Point(left, SsdRowY - name.Height / 2));
            var parts = new[]
            {
                Text("Đọc ", 10, FontWeights.Normal, t.Muted), Text(Fmt.Rate(data.DiskRead), 11, FontWeights.SemiBold, t.Label),
                Text("   Ghi ", 10, FontWeights.Normal, t.Muted), Text(Fmt.Rate(data.DiskWrite), 11, FontWeights.SemiBold, t.Label),
            };
            double x = right - parts.Sum(p => p.WidthIncludingTrailingWhitespace);
            foreach (var p in parts)
            {
                Draw(dc, p, new Point(x, SsdRowY + 4 - p.Baseline));   // shared baseline
                x += p.WidthIncludingTrailingWhitespace;
            }
        }

        /// Bottom row: electricity cost so far this month (resets on the 1st).
        void CostRow(DrawingContext dc)
        {
            double left = BaseW * 0.25 - MemBarW / 2, right = BaseW * 0.75 + MemBarW / 2;
            if (!Bare) dc.DrawRectangle(B(t.Track), null, new Rect(left, CostLineY, right - left, 1));
            var name = Text(Spaced("ĐIỆN T" + DateTime.Now.Month), 9, FontWeights.Bold, t.Muted);
            Draw(dc, name, new Point(left, CostRowY - name.Height / 2));
            var amount = Text(FmtMoney.Vnd(monthCost), 12, FontWeights.SemiBold, t.Label);
            Draw(dc, amount, new Point(right - amount.Width, CostRowY - amount.Height / 2));
        }

        void MemBar(DrawingContext dc, double cx, string label, double? used, double? total, double fill)
        {
            var bar = BarRect(cx);
            double rowY = MemRowY + 7;
            var name = Text(Spaced(label), 9, FontWeights.Bold, t.Muted);
            Draw(dc, name, new Point(bar.Left, rowY - name.Height / 2));
            var amount = Text(Fmt.MemText(used, total), 10, FontWeights.SemiBold, t.Label);
            Draw(dc, amount, new Point(bar.Right - amount.Width, rowY - amount.Height / 2));

            double r = MemBarH / 2;
            if (Bare) dc.DrawRoundedRectangle(B(t.Halo), null, Rect.Inflate(bar, 1.5, 1.5), r + 1.5, r + 1.5);
            dc.DrawRoundedRectangle(B(Bare ? t.TrackBare : t.Track), null, bar, r, r);
            if (fill >= 0.05)
            {
                var f = new Rect(bar.X, bar.Y, Math.Max(MemBarH, MemBarW * fill / 100), MemBarH);
                dc.DrawRoundedRectangle(BarBrush(Theme.LevelKey(Fmt.MemPercent(used, total)), bar), null, f, r, r);
            }
        }

        static Rect BarRect(double cx) { return new Rect(cx - MemBarW / 2, MemRowY + 18, MemBarW, MemBarH); }

        Brush BarBrush(string key, Rect bar)
        {
            var c = t.Levels[key];
            return new LinearGradientBrush(c[0], c[1], new Point(bar.Left, 0), new Point(bar.Right, 0))
            {
                MappingMode = BrushMappingMode.Absolute,
            };
        }

        static Pen RoundPen(Brush b, double w)
        {
            return new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        }

        // Angles in degrees, counter-clockwise from 3 o'clock (y up); arcs run clockwise on screen.
        static Point Polar(double cx, double cy, double r, double deg)
        {
            double a = deg * Math.PI / 180;
            return new Point(cx + r * Math.Cos(a), cy - r * Math.Sin(a));
        }

        static Geometry Arc(double cx, double cy, double r, double startDeg, double sweepDeg)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(Polar(cx, cy, r, startDeg), false, false);
                ctx.ArcTo(Polar(cx, cy, r, startDeg - sweepDeg), new Size(r, r), 0, sweepDeg > 180,
                          SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }

        // WPF has no conical gradient: paint one into a bitmap (colour by angle along the arc)
        // and use it as the pen brush. Cached per theme / level / ring position.
        ImageBrush RingBrush(string key, double cx)
        {
            string id = t.Name + key + cx;
            ImageBrush brush;
            if (ringBrushes.TryGetValue(id, out brush)) return brush;
            const int N = 192;
            double ext = RingR + RingW;
            Color c1 = t.Levels[key][0], c2 = t.Levels[key][1];
            var px = new int[N * N];
            for (int j = 0; j < N; j++)
                for (int i = 0; i < N; i++)
                {
                    double x = ((i + 0.5) / N * 2 - 1) * ext, y = (1 - (j + 0.5) / N * 2) * ext;
                    double deg = Math.Atan2(y, x) * 180 / Math.PI;
                    double d = ((StartDeg - deg) % 360 + 360) % 360;          // clockwise distance from the start
                    double f = d <= Sweep ? d / Sweep : 1 - (d - Sweep) / (360 - Sweep);
                    var c = Theme.Lerp(c1, c2, f);
                    px[j * N + i] = (255 << 24) | (c.R << 16) | (c.G << 8) | c.B;
                }
            var bmp = new WriteableBitmap(N, N, 96, 96, PixelFormats.Bgra32, null);
            bmp.WritePixels(new Int32Rect(0, 0, N, N), px, N * 4, 0);
            bmp.Freeze();
            brush = new ImageBrush(bmp)
            {
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(cx - ext, RingCy - ext, 2 * ext, 2 * ext),
                Stretch = Stretch.Fill,
            };
            brush.Freeze();
            ringBrushes[id] = brush;
            return brush;
        }

        // Frozen brushes / typefaces are reused instead of being created on every frame.
        readonly Dictionary<Color, SolidColorBrush> brushes = new Dictionary<Color, SolidColorBrush>();
        readonly Dictionary<FontWeight, Typeface> faces = new Dictionary<FontWeight, Typeface>();

        SolidColorBrush B(Color c)
        {
            SolidColorBrush b;
            if (!brushes.TryGetValue(c, out b))
            {
                b = new SolidColorBrush(c);
                b.Freeze();
                brushes[c] = b;
            }
            return b;
        }

        Typeface Face(FontWeight w)
        {
            Typeface f;
            if (!faces.TryGetValue(w, out f)) faces[w] = f = new Typeface(Font, FontStyles.Normal, w, FontStretches.Normal);
            return f;
        }

        FormattedText Text(string s, double size, FontWeight weight, Color color)
        {
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                Face(weight), size, B(color), ppd);
        }

        void CenterText(DrawingContext dc, string s, double size, FontWeight weight, Color color, double cx, double cy)
        {
            var ft = Text(s, size, weight, color);
            Draw(dc, ft, new Point(cx - ft.Width / 2, cy - ft.Height / 2));
        }

        // Without background, text gets a crisp outline (like game overlays) so it reads on any picture.
        void Draw(DrawingContext dc, FormattedText ft, Point origin)
        {
            if (!Bare)
            {
                dc.DrawText(ft, origin);
                return;
            }
            var g = ft.BuildGeometry(origin);
            dc.DrawGeometry(null, new Pen(B(t.Halo), 2.6) { LineJoin = PenLineJoin.Round }, g);
            dc.DrawText(ft, origin);
        }

        // FormattedText has no letter spacing: put thin spaces between the letters.
        static string Spaced(string s) { return string.Join(" ", s.ToCharArray()); }
    }
}
