using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace CoreGlow
{
    // CoreGlow-styled message box (rounded card, Windows light/dark, gradient title) used instead
    // of the plain Win32 MessageBox. Works before the WPF Application exists.
    public class Dialog : Window
    {
        bool result;

        /// Two buttons; true when the primary one was clicked.
        public static bool Ask(string title, string message, string primary, string secondary, bool danger = false)
        {
            var d = new Dialog(title, message, primary, secondary, danger);
            d.ShowDialog();
            return d.result;
        }

        public static void Info(string title, string message, string button = "Đóng")
        {
            new Dialog(title, message, button, null, false).ShowDialog();
        }

        Dialog(string title, string message, string primary, string secondary, bool danger)
        {
            bool light = Win.PrefersLightTheme();
            Color bg = light ? C("#ffffff") : C("#1b1e2b"), bg2 = light ? C("#f1f3f8") : C("#12141d");
            Color fg = light ? C("#1e293b") : C("#e5e7eb"), muted = light ? C("#5b6275") : C("#9aa2b5");
            Color border = light ? Color.FromArgb(30, 15, 23, 42) : Color.FromArgb(34, 255, 255, 255);

            Title = "CoreGlow";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true;
            ShowInTaskbar = true;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 13.5;
            TrySetIconFromExe();

            var stack = new StackPanel();
            var brand = new TextBlock
            {
                Text = "CoreGlow", FontSize = 13, FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                Foreground = new LinearGradientBrush(C("#38bdf8"), C("#818cf8"), 0), Margin = new Thickness(0, 0, 0, 10),
            };
            stack.Children.Add(brand);
            stack.Children.Add(new TextBlock
            {
                Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(fg),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, message == null ? 18 : 6),
            });
            if (message != null)
                stack.Children.Add(new TextBlock
                {
                    Text = message, Foreground = new SolidColorBrush(muted), TextWrapping = TextWrapping.Wrap,
                    LineHeight = 20, Margin = new Thickness(0, 0, 0, 20),
                });

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            if (secondary != null)
            {
                var no = MakeButton(secondary, light ? C("#e7eaf0") : C("#2a2f40"), light ? C("#d9dde6") : C("#343a50"), fg, false);
                no.Click += (s, e) => { result = false; Close(); };
                no.IsCancel = true;
                buttons.Children.Add(no);
            }
            Color accent = danger ? C("#e11d48") : C("#3b82f6"), accentHover = danger ? C("#be123c") : C("#2563eb");
            var yes = MakeButton(primary, accent, accentHover, Colors.White, true);
            yes.Click += (s, e) => { result = true; Close(); };
            yes.IsDefault = true;
            if (secondary == null) yes.IsCancel = true;
            buttons.Children.Add(yes);
            stack.Children.Add(buttons);

            var card = new Border
            {
                Width = 400, Padding = new Thickness(26, 20, 22, 20), CornerRadius = new CornerRadius(14),
                Background = new LinearGradientBrush(bg, bg2, 90), BorderBrush = new SolidColorBrush(border),
                BorderThickness = new Thickness(1), Margin = new Thickness(24), Child = stack,
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Direction = 270, Opacity = light ? 0.22 : 0.5 },
            };
            card.MouseLeftButtonDown += (s, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
            Content = card;
        }

        // The window icon (taskbar) = the icon embedded in CoreGlow.exe.
        void TrySetIconFromExe()
        {
            try
            {
                using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(Program.ExePath))
                    Icon = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            }
            catch { }
        }

        static Button MakeButton(string text, Color bg, Color hover, Color fg, bool bold)
        {
            string xaml =
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
                "<Border x:Name='B' CornerRadius='7' Padding='18,8' Background='" + Hex(bg) + "'>" +
                "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
                "<ControlTemplate.Triggers>" +
                "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='" + Hex(hover) + "'/></Trigger>" +
                "</ControlTemplate.Triggers></ControlTemplate>";
            return new Button
            {
                Content = text, Foreground = new SolidColorBrush(fg), Cursor = Cursors.Hand, MinWidth = 96,
                Template = (ControlTemplate)XamlReader.Parse(xaml), Margin = new Thickness(10, 0, 0, 0),
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            };
        }

        static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }
        static string Hex(Color c) { return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B); }
    }
}
