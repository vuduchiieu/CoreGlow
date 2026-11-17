// CoreGlow - CPU/GPU temperature + usage, RAM/VRAM on a small always-on-top card.
// C# 5 / WPF on .NET Framework 4.8 (built into Windows 10/11). Build with build.bat.
//
//   CoreGlow.exe             normal (asks for Admin via UAC to read CPU temperature)
//   CoreGlow.exe --demo      fake data, no Admin / sensors needed
//   CoreGlow.exe --sensors   print every hardware sensor, then exit
//   CoreGlow.exe --selftest  run the built-in logic tests, then exit
//   --theme light|dark       force a theme (testing)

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

        const string MutexName = "CoreGlow_SingleInstance";
        const string DemoMutexName = "CoreGlow_SingleInstance_Demo";

        [STAThread]
        static int Main(string[] args)
        {
            var opts = new HashSet<string>(args.Select(a => a.ToLowerInvariant()));
            string migrated = opts.Contains("--selftest") || opts.Contains("--sensors") ? null : MigrateOldData();
            Log.Init(Path.Combine(DataDir, "coreglow.log"));
            if (migrated != null) Log.Info(migrated);
            AppDomain.CurrentDomain.AssemblyResolve += ResolveFromLib;
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("Unhandled exception", e.ExceptionObject as Exception);
            Win.UnblockFiles(LibDir);

            if (opts.Contains("--selftest"))
            {
                Win.AttachOrAllocConsole();
                Log.Init(null);                         // its deliberate bad-config case must not hit the real log
                return SelfTest.Run();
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

            bool demo = opts.Contains("--demo");
            string forcedTheme = null;
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i].ToLowerInvariant() == "--theme") forcedTheme = args[i + 1].ToLowerInvariant();

            Mutex mutex;
            // --restart: started by the widget itself (after installing PawnIO); wait for the old one to exit
            if (!TryAcquire(demo ? DemoMutexName : MutexName, out mutex) &&
                !(opts.Contains("--restart") && WaitAcquire(MutexName, out mutex)))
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

            Log.Info(string.Format("Start (demo={0} admin={1} version={2})", demo, admin,
                Assembly.GetExecutingAssembly().GetName().Version));
            var reader = new SensorReader(demo, admin);
            reader.Start();
            var cfg = Config.Load(Path.Combine(DataDir, "config.json"));
            int exitCode = 0;
            try
            {
                // A small transparent (layered) window is cheaper to draw on the CPU than on the
                // GPU, which would have to copy every frame back for Windows to composite it.
                // COREGLOW_RENDER=gpu switches back (for comparison).
                if (Environment.GetEnvironmentVariable("COREGLOW_RENDER") != "gpu")
                    System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                app.DispatcherUnhandledException += (s, e) =>
                {
                    Log.Error("UI exception", e.Exception);
                    e.Handled = true;                   // never crash on a paint/menu error
                };
                var window = new WidgetWindow(reader, cfg, forcedTheme, admin, demo);
                exitCode = app.Run(window);
            }
            finally
            {
                reader.Stop();
                cfg.Save();
                Release(mutex);
                Log.Info("Exit");
            }
            return exitCode;
        }

        // Before the rename the app kept its settings in %APPDATA%\PCWidget: carry the config
        // (position, size, options) over once, then remove the old folder.
        static string MigrateOldData()
        {
            if (Environment.GetEnvironmentVariable("COREGLOW_DATA") != null) return null;
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCWidget");
            try
            {
                string oldConfig = Path.Combine(old, "config.json");
                string newConfig = Path.Combine(DataDir, "config.json");
                // (DataDir itself may already exist, e.g. created by a --selftest run)
                if (!File.Exists(oldConfig) || File.Exists(newConfig)) return null;
                Directory.CreateDirectory(DataDir);
                File.Copy(oldConfig, newConfig);
                Directory.Delete(old, true);
                return "Moved settings from " + old;
            }
            catch (Exception ex)
            {
                return "Could not move settings from " + old + ": " + ex.Message;
            }
        }

        static bool WaitAcquire(string name, out Mutex mutex)
        {
            for (int i = 0; i < 40; i++)
            {
                Thread.Sleep(250);
                if (TryAcquire(name, out mutex)) return true;
            }
            mutex = null;
            return false;
        }

        /// Start a fresh copy (same rights as this one) and let it take over once this one exits.
        public static void Restart()
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ExePath, "--restart")
                {
                    UseShellExecute = false,
                    WorkingDirectory = AppDir,
                });
            }
            catch (Exception ex) { Log.Error("Restart failed", ex); }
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
