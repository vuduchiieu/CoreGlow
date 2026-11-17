using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace CoreGlow
{
    // "CoreGlow.exe --uninstall" (what Settings > Apps > Uninstall runs). Undoes what
    // CoreGlowSetup.exe did. The PawnIO driver is left installed: other tools may use it.
    static class Uninstaller
    {
        public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\CoreGlow";
        public const string ShortcutName = "CoreGlow.lnk";

        public static int Run()
        {
            if (!Dialog.Ask("Gỡ CoreGlow khỏi máy?",
                            "App, shortcut và thiết lập sẽ bị xoá. Driver PawnIO được giữ lại.",
                            "Gỡ cài đặt", "Huỷ", danger: true))
                return 1;
            Log.Info("Uninstall");

            int self = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("CoreGlow"))
            {
                if (p.Id == self) continue;
                try { p.Kill(); p.WaitForExit(5000); } catch { }
            }

            string err;
            if (Autostart.IsEnabled()) Autostart.Set(false, out err);

            foreach (var dir in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.DesktopDirectory,
                                        Environment.SpecialFolder.CommonDesktopDirectory })
                TryDelete(Path.Combine(Environment.GetFolderPath(dir), ShortcutName));

            string installDir = null;
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey))
                    if (k != null) installDir = k.GetValue("InstallLocation") as string;
                Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
            }
            catch (Exception ex) { Log.Error("Removing uninstall entry failed", ex); }

            Log.Init(null);                                   // the log lives in the folder removed below
            try { if (Directory.Exists(Program.DataDir)) Directory.Delete(Program.DataDir, true); } catch { }

            Dialog.Info("Đã gỡ CoreGlow.", null);

            // Folders still in use by this process (the exe itself, possibly the data folder) are removed
            // by cmd a moment after we exit. The program folder only when this copy is the installed one
            // (never a dev build).
            string rm = "rmdir /s /q \"" + Program.DataDir.TrimEnd('\\') + "\"";
            if (installDir != null &&
                string.Equals(installDir.TrimEnd('\\'), Program.AppDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                rm += " & rmdir /s /q \"" + installDir.TrimEnd('\\') + "\"";
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 > nul & " + rm)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            });
            return 0;
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
