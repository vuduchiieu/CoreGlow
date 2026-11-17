// CoreGlowSetup.exe - installs CoreGlow (the app files are embedded as payload.zip by build.bat).
// C# 5 / WPF on .NET Framework 4.8, built with the compiler that ships with Windows.
//
// Installs to %ProgramFiles%\CoreGlow, installs the PawnIO driver, adds Start Menu (+ optional
// Desktop) shortcuts, registers in Settings > Apps (uninstall = CoreGlow.exe --uninstall),
// optionally enables "start with Windows" and launches the app. Running it again updates in place
// (settings in %APPDATA%\CoreGlow are kept).

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyTitle("CoreGlow Setup")]
[assembly: AssemblyProduct("CoreGlow")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]

namespace CoreGlowSetup
{
    static class Program
    {
        [STAThread]
        static int Main()
        {
            var app = new Application();
            app.DispatcherUnhandledException += (s, e) =>
            {
                MessageBox.Show(e.Exception.Message, "CoreGlow", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            return app.Run(new SetupWindow());
        }
    }

    // ---- the actual work (no UI) ---------------------------------------------------------

    static class Installer
    {
        public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\CoreGlow";
        public const string ShortcutName = "CoreGlow.lnk";
        public static readonly string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CoreGlow");
        public static string AppExe { get { return Path.Combine(InstallDir, "CoreGlow.exe"); } }

        public static bool IsInstalled() { return File.Exists(AppExe); }

        /// Same rule as the app: PawnIO's uninstall entry + its folder (the driver service can
        /// outlive an uninstall until reboot, so it is not a reliable sign).
        public static bool PawnIOInstalled()
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"))
                {
                    if (k == null) return false;
                    string dir = k.GetValue("InstallLocation") as string;
                    return string.IsNullOrEmpty(dir) || Directory.Exists(dir);
                }
            }
            catch { return false; }
        }

        /// Close a running CoreGlow so its files can be replaced.
        public static void StopRunningApp()
        {
            foreach (var p in Process.GetProcessesByName("CoreGlow"))
            {
                try { p.Kill(); p.WaitForExit(5000); } catch { }
            }
            Thread.Sleep(300);
        }

        /// Unpack the embedded payload.zip into InstallDir. Returns the bytes written.
        public static long Extract(Action<double> progress)
        {
            long total = 0;
            string root = Path.GetFullPath(InstallDir).TrimEnd('\\') + "\\";
            Directory.CreateDirectory(root);
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
            {
                var files = zip.Entries.Where(e => e.Name != "").ToList();
                for (int i = 0; i < files.Count; i++)
                {
                    var e = files[i];
                    string dest = Path.GetFullPath(Path.Combine(root, e.FullName.Replace('/', '\\')));
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Bad path in payload: " + e.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    using (var input = e.Open())
                    using (var output = File.Create(dest))
                        input.CopyTo(output);
                    total += e.Length;
                    progress((i + 1) / (double)files.Count);
                }
            }
            return total;
        }

        /// Runs the bundled PawnIO installer silently. Returns its exit code (0 / 3010 = ok).
        public static int InstallPawnIO()
        {
            string setup = Path.Combine(InstallDir, "redist", "PawnIO_setup.exe");
            var psi = new ProcessStartInfo(setup, "-install -silent")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(setup),
            };
            using (var p = Process.Start(psi))
            {
                if (!p.WaitForExit(180000)) return -1;
                return p.ExitCode;
            }
        }

        public static void CreateShortcut(string folder)
        {
            Directory.CreateDirectory(folder);
            // WScript.Shell through late binding (no extra references needed).
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(shellType);
            object lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                                                new object[] { Path.Combine(folder, ShortcutName) });
            var t = lnk.GetType();
            t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { AppExe });
            t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { InstallDir });
            t.InvokeMember("Description", BindingFlags.SetProperty, null, lnk,
                           new object[] { "Nhiệt độ và tải CPU/GPU, RAM/VRAM" });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
        }

        public static void DeleteShortcut(string folder)
        {
            try { File.Delete(Path.Combine(folder, ShortcutName)); } catch { }
        }

        /// Settings > Apps entry; "Uninstall" runs CoreGlow.exe --uninstall.
        public static void RegisterUninstall(long bytes)
        {
            string version = FileVersionInfo.GetVersionInfo(AppExe).FileVersion ?? "2.0.0.0";
            using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "CoreGlow");
                k.SetValue("DisplayVersion", version);
                k.SetValue("Publisher", "CoreGlow");
                k.SetValue("DisplayIcon", AppExe);
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", "\"" + AppExe + "\" --uninstall");
                k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
            }
        }

        /// Run the installed app (inherits the installer's Admin rights).
        public static int RunApp(string args, bool wait)
        {
            var psi = new ProcessStartInfo(AppExe, args) { UseShellExecute = false, WorkingDirectory = InstallDir };
            using (var p = Process.Start(psi))
            {
                if (!wait) return 0;
                p.WaitForExit(60000);
                return p.ExitCode;
            }
        }
    }

    // ---- the window ------------------------------------------------------------------------

    class SetupWindow : Window
    {
        readonly bool light = PrefersLight();
        readonly CheckBox cbDesktop, cbAutostart, cbLaunch;
        readonly ProgressBar bar;
        readonly TextBlock status;
        readonly Button primary, cancel;
        bool busy, finished;

        Color Bg { get { return light ? C("#f6f7fa") : C("#14161f"); } }
        Color Fg { get { return light ? C("#1e293b") : C("#e5e7eb"); } }
        Color Muted { get { return light ? C("#6b7387") : C("#8b93a7"); } }
        static readonly Color Accent = C("#3b82f6");

        public SetupWindow()
        {
            bool update = Installer.IsInstalled();
            Title = update ? "Cập nhật CoreGlow" : "Cài đặt CoreGlow";
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico"))
                    Icon = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            catch { }                                           // no icon is not worth failing over
            Width = 470;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Bg);
            Foreground = new SolidColorBrush(Fg);
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;

            var root = new StackPanel { Margin = new Thickness(30, 24, 30, 22) };
            var name = new TextBlock
            {
                Text = "CoreGlow", FontSize = 30, FontWeight = FontWeights.Bold,
                FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                Foreground = new LinearGradientBrush(C("#38bdf8"), C("#818cf8"), 0),
            };
            root.Children.Add(name);
            root.Children.Add(Note("Nhiệt độ và tải CPU/GPU, RAM/VRAM luôn nằm trên màn hình", 0, 18));

            root.Children.Add(Note((update ? "Cập nhật tại: " : "Cài vào: ") + Installer.InstallDir, 0, 12));
            // PawnIO is required: always ticked, can't be unticked (looks normal, just ignores clicks)
            var cbPawnIO = Check(Installer.PawnIOInstalled()
                ? "Driver PawnIO để đọc nhiệt độ CPU (đã có trên máy)"
                : "Cài driver PawnIO để đọc nhiệt độ CPU (bắt buộc)", true);
            cbPawnIO.IsHitTestVisible = false;
            cbPawnIO.Focusable = false;
            root.Children.Add(cbPawnIO);
            cbDesktop = Check("Tạo shortcut ngoài Desktop", true);
            cbAutostart = Check("Khởi động cùng Windows", true);
            cbLaunch = Check("Mở CoreGlow sau khi cài", true);
            root.Children.Add(cbDesktop);
            root.Children.Add(cbAutostart);
            root.Children.Add(cbLaunch);
            root.Children.Add(new Border { Height = 6 });

            bar = new ProgressBar
            {
                Height = 6, Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed,
                Foreground = new SolidColorBrush(Accent), Background = new SolidColorBrush(light ? C("#e2e5ec") : C("#262a38")),
                BorderThickness = new Thickness(0), Margin = new Thickness(0, 4, 0, 8),
            };
            root.Children.Add(bar);
            status = new TextBlock { Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            root.Children.Add(status);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            cancel = MakeButton("Huỷ", false);
            primary = MakeButton(update ? "Cập nhật" : "Cài đặt", true);
            cancel.Click += (s, e) => Close();
            primary.Click += (s, e) => { if (finished) Close(); else StartInstall(); };
            buttons.Children.Add(cancel);
            buttons.Children.Add(primary);
            root.Children.Add(buttons);

            Content = root;
            Closing += (s, e) => { if (busy) e.Cancel = true; };   // never stop half-way
        }

        void StartInstall()
        {
            busy = true;
            primary.IsEnabled = cancel.IsEnabled = false;
            cbDesktop.IsEnabled = cbAutostart.IsEnabled = cbLaunch.IsEnabled = false;
            bar.Visibility = Visibility.Visible;
            bool desktop = cbDesktop.IsChecked == true, autostart = cbAutostart.IsChecked == true,
                 launch = cbLaunch.IsChecked == true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                string result;
                bool ok = false, pawnOk = true;
                try
                {
                    Say("Đóng CoreGlow đang chạy...", 0.02);
                    Installer.StopRunningApp();

                    Say("Chép file...", 0.05);
                    long bytes = Installer.Extract(p => Say("Chép file...", 0.05 + p * 0.55));

                    if (!Installer.PawnIOInstalled())
                    {
                        Say("Cài driver PawnIO...", 0.65);
                        int rc = Installer.InstallPawnIO();
                        pawnOk = (rc == 0 || rc == 3010) && Installer.PawnIOInstalled();
                    }

                    Say("Tạo shortcut...", 0.85);
                    Installer.CreateShortcut(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
                    string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    if (desktop) Installer.CreateShortcut(desk);
                    else Installer.DeleteShortcut(desk);
                    Installer.RegisterUninstall(bytes);

                    Say("Thiết lập khởi động...", 0.93);
                    Installer.RunApp(autostart ? "--autostart-on" : "--autostart-off", true);

                    ok = true;
                    result = pawnOk ? "Đã cài xong CoreGlow."
                                    : "Đã cài CoreGlow, nhưng chưa cài được driver PawnIO. Khi mở, CoreGlow sẽ hỏi cài lại.";
                    if (launch && pawnOk) Installer.RunApp("", false);
                }
                catch (Exception ex)
                {
                    result = "Lỗi: " + ex.Message;
                }
                Dispatcher.BeginInvoke(new Action(() => Finish(ok, result)));
            });
        }

        void Say(string text, double progress)
        {
            Dispatcher.BeginInvoke(new Action(() => { status.Text = text; bar.Value = progress; }));
        }

        void Finish(bool ok, string message)
        {
            busy = false;
            status.Text = message;
            status.Foreground = new SolidColorBrush(ok ? Fg : C("#ef4444"));
            bar.Value = ok ? 1 : bar.Value;
            if (ok)
            {
                finished = true;
                primary.Content = "Xong";
                primary.IsEnabled = true;
                cancel.Visibility = Visibility.Collapsed;
            }
            else
            {
                primary.Content = "Thử lại";
                primary.IsEnabled = cancel.IsEnabled = true;
            }
        }

        // ---- small UI helpers ----

        TextBlock Note(string text, double top, double bottom)
        {
            return new TextBlock
            {
                Text = text, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, top, 0, bottom),
            };
        }

        CheckBox Check(string text, bool on)
        {
            return new CheckBox
            {
                Content = text, IsChecked = on, Foreground = new SolidColorBrush(Fg),
                Margin = new Thickness(0, 0, 0, 8), VerticalContentAlignment = VerticalAlignment.Center,
            };
        }

        Button MakeButton(string text, bool isPrimary)
        {
            Color bg = isPrimary ? Accent : (light ? C("#e2e5ec") : C("#262a38"));
            Color hover = isPrimary ? C("#2563eb") : (light ? C("#d4d8e1") : C("#30354a"));
            Color fg = isPrimary ? Colors.White : Fg;
            string xaml =
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='Button'>" +
                "<Border x:Name='B' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' CornerRadius='6' Padding='20,7' Background='" + Hex(bg) + "'>" +
                "<ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>" +
                "<ControlTemplate.Triggers>" +
                "<Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Background' Value='" + Hex(hover) + "'/></Trigger>" +
                "<Trigger Property='IsEnabled' Value='False'><Setter TargetName='B' Property='Opacity' Value='0.5'/></Trigger>" +
                "</ControlTemplate.Triggers></ControlTemplate>";
            return new Button
            {
                Content = text, Foreground = new SolidColorBrush(fg), Cursor = System.Windows.Input.Cursors.Hand,
                Template = (ControlTemplate)XamlReader.Parse(xaml), Margin = new Thickness(10, 0, 0, 0),
                FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal, MinWidth = 90,
            };
        }

        static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }
        static string Hex(Color c) { return string.Format("#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B); }

        static bool PrefersLight()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v != 0;
                }
            }
            catch { return false; }
        }
    }
}
