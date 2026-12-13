// CoreGlow - CPU/GPU temperature + usage, RAM/VRAM on a small always-on-top card.
// C# 5 / WPF on .NET Framework 4.8 (built into Windows 10/11). Build with build.bat.
//
//   CoreGlow.exe             normal (asks for Admin via UAC to read CPU temperature)
//   CoreGlow.exe --demo      fake data (ping too), no Admin / sensors needed
//   CoreGlow.exe --sensors   print every hardware sensor, then exit
//   CoreGlow.exe --selftest  run the built-in logic tests, then exit
//   --theme light|dark       force a theme (testing)
//   --detail                 also open the "Chi tiết" window (testing)
//   CoreGlow.exe --apps      measure apps for 10 s into %APPDATA%\CoreGlow\apps.txt (testing)

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: AssemblyTitle("CoreGlow")]
[assembly: AssemblyProduct("CoreGlow")]
[assembly: AssemblyVersion("2.0.0.0")]
[assembly: AssemblyFileVersion("2.0.0.0")]

namespace CoreGlow
{
    static class Program
    {
        public static readonly string ExePath = Assembly.GetExecutingAssembly().Location;
        public static readonly string AppDir = Path.GetDirectoryName(ExePath);
        public static readonly string LibDir = Path.Combine(AppDir, "lib");
        // %APPDATA%\CoreGlow (COREGLOW_DATA overrides it, for testing without touching the real config)
        public static readonly string DataDir = Environment.GetEnvironmentVariable("COREGLOW_DATA") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CoreGlow");

        public static bool OpenDetail;
        const string MutexName = "CoreGlow_SingleInstance";
        const string DemoMutexName = "CoreGlow_SingleInstance_Demo";

        [STAThread]
        static int Main(string[] args)
        {
            var opts = new HashSet<string>(args.Select(a => a.ToLowerInvariant()));
            Log.Init(Path.Combine(DataDir, "coreglow.log"));
            AppDomain.CurrentDomain.AssemblyResolve += ResolveFromLib;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
            Win.UnblockFiles(LibDir);

            if (opts.Contains("--selftest"))
            {
                Win.AttachOrAllocConsole();
                Log.Init(null);                         // its deliberate bad-config case must not hit the real log
                return SelfTest.Run();
            }

            // Used by the installer / "Apps" in Windows Settings.
            if (opts.Contains("--autostart-on") || opts.Contains("--autostart-off"))
            {
                string err;
                bool on = opts.Contains("--autostart-on");
                if (!on && !Autostart.IsEnabled()) return 0;
                return Autostart.Set(on, out err) ? 0 : 1;
            }
            if (opts.Contains("--uninstall"))
            {
                if (!Win.IsAdmin() && !opts.Contains("--elevated"))
                    return Win.RelaunchElevated("--uninstall") ? 0 : 1;
                return Uninstaller.Run();
            }

            if (opts.Contains("--sensors"))
            {
                if (!Win.IsAdmin() && !opts.Contains("--elevated") && Win.RelaunchElevated("--sensors"))
                    return 0;
                bool ownConsole = Win.AttachOrAllocConsole();
                int rc = SensorDump.Run();
                if (ownConsole)
                {
                    Console.WriteLine();
                    Console.WriteLine("Nhấn Enter để thoát...");
                    Console.ReadLine();
                }
                return rc;
            }

            if (opts.Contains("--apps"))
            {
                if (!Win.IsAdmin() && !opts.Contains("--elevated") && Win.RelaunchElevated("--apps"))
                    return 0;
                return AppDump.Run();
            }

            if (opts.Contains("--snapshot"))                // --snapshot <folder>: PNGs of the detail window, demo data
            {
                string dir = args.SkipWhile(a => a.ToLowerInvariant() != "--snapshot").Skip(1).FirstOrDefault() ?? ".";
                Directory.CreateDirectory(dir);
                var rec = new Recorder(Path.Combine(dir, "history"), new PingMonitor(true), true);
                var store = new AppStore(Path.Combine(dir, "history"), true, rec);
                foreach (var theme in new[] { "dark", "light" })
                {
                    DetailWindow.SaveSnapshot(rec, store, theme, Period.Day, -1, 2, Path.Combine(dir, "detail_day_" + theme + ".png"));
                    DetailWindow.SaveSnapshot(rec, store, theme, Period.Month, 3, -1, Path.Combine(dir, "detail_month_" + theme + ".png"));
                }
                DetailWindow.SaveSnapshot(rec, store, "dark", Period.Year, 4, -1, Path.Combine(dir, "detail_year_dark.png"));
                DetailWindow.SaveSnapshot(rec, store, "light", Period.Week, 2, 4, Path.Combine(dir, "detail_week_light.png"));
                DetailWindow.SaveSnapshot(rec, store, "dark", Period.Week, -1, -1, Path.Combine(dir, "detail_week_dark.png"));
                return 0;
            }

            bool demo = opts.Contains("--demo");
            OpenDetail = opts.Contains("--detail");
            string forcedTheme = null;
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i].ToLowerInvariant() == "--theme") forcedTheme = args[i + 1].ToLowerInvariant();

            Mutex mutex;
            if (!TryAcquire(demo ? DemoMutexName : MutexName, out mutex))
            {
                Log.Info("Another instance is running, exit");
                return 0;
            }

            bool admin = Win.IsAdmin();
            if (!demo && !admin && !opts.Contains("--elevated"))
            {
                Release(mutex);                         // let the elevated copy take the mutex
                if (Win.RelaunchElevated("")) return 0;
                Log.Warn("UAC declined, running without Admin");
                if (!TryAcquire(MutexName, out mutex)) return 0;
            }

            // CPU temperatures need the PawnIO driver: the app only runs once it is installed.
            if (!demo && !EnsurePawnIO())
            {
                Release(mutex);
                return 0;
            }

            Log.Info(string.Format("Start (demo={0} admin={1} version={2})", demo, admin,
                Assembly.GetExecutingAssembly().GetName().Version));
            var reader = new SensorReader(demo, admin);
            var cfg = Config.Load(Path.Combine(DataDir, "config.json"));
            var ping = new PingMonitor(demo);
            var recorder = new Recorder(Path.Combine(DataDir, "history"), ping, demo);
            reader.OnSample = recorder.Add;
            var apps = new AppStore(Path.Combine(DataDir, "history"), demo, demo ? recorder : null);
            var appMonitor = demo ? null : new AppMonitor(apps);
            ping.Start();
            reader.Start();
            if (appMonitor != null) appMonitor.Start();
            int exitCode = 0;
            try
            {
                // A small transparent (layered) window is cheaper to draw on the CPU than on the
                // GPU, which would have to copy every frame back for Windows to composite it.
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                app.DispatcherUnhandledException += (s, e) =>
                {
                    Log.Error("UI exception", e.Exception);
                    e.Handled = true;                   // never crash on a paint/menu error
                };
                var window = new WidgetWindow(reader, ping, recorder, apps, cfg, forcedTheme, admin, demo);
                exitCode = app.Run(window);
            }
            finally
            {
                reader.Stop();
                ping.Stop();
                if (appMonitor != null) appMonitor.Stop();
                apps.Flush();
                recorder.Flush();
                cfg.Save();
                Release(mutex);
                Log.Info("Exit");
            }
            return exitCode;
        }

        /// True when PawnIO is (now) installed. Otherwise asks; No / cancelled UAC / failed setup
        /// means the app does not start (asked again next launch).
        static bool EnsurePawnIO()
        {
            if (PawnIO.IsInstalled()) return true;
            if (!PawnIO.HasSetup)
            {
                Log.Warn("PawnIO missing and redist\\PawnIO_setup.exe not found: running without CPU temperature");
                return true;
            }
            if (!Dialog.Ask("Cần cài driver PawnIO để đọc nhiệt độ CPU", null, "Cài đặt", "Thoát"))
            {
                Log.Info("PawnIO install declined, exit");
                return false;
            }
            string err;
            if (PawnIO.Install(out err)) return true;
            Log.Warn("PawnIO install failed, exit: " + err);
            return false;
        }

        static bool TryAcquire(string name, out Mutex mutex)
        {
            mutex = null;
            try
            {
                bool created;
                mutex = new Mutex(true, name, out created);
                if (created) return true;
                mutex.Dispose();
                mutex = null;
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;                           // owned by an elevated instance
            }
        }

        static void Release(Mutex m)
        {
            if (m == null) return;
            try { m.ReleaseMutex(); } catch (ApplicationException) { }
            m.Dispose();
        }

        // LHM and its dependencies live in lib\; load them by simple name (ignores version
        // mismatches between the DLLs shipped together in the LHM zip).
        static Assembly ResolveFromLib(object sender, ResolveEventArgs e)
        {
            string name = new AssemblyName(e.Name).Name;
            if (name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) return null;
            string path = Path.Combine(LibDir, name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
    }

    static class Log
    {
        static readonly object Gate = new object();
        static string path;
        const long MaxBytes = 1000000;

        public static void Init(string file)
        {
            path = file;                                // null = logging off
            if (file == null) return;
            try { Directory.CreateDirectory(Path.GetDirectoryName(file)); } catch { }
        }

        public static void Info(string msg) { Write("INFO", msg); }
        public static void Warn(string msg) { Write("WARNING", msg); }

        public static void Error(string msg, Exception ex)
        {
            Write("ERROR", ex == null ? msg : msg + Environment.NewLine + ex);
        }

        static void Write(string level, string msg)
        {
            if (path == null) return;
            lock (Gate)
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string old = path + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    File.AppendAllText(path, string.Format("{0:yyyy-MM-dd HH:mm:ss,fff} {1} {2}{3}",
                        DateTime.Now, level, msg, Environment.NewLine));
                }
                catch { }
            }
        }
    }
}
