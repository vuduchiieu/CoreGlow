using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace CoreGlow
{
    // Small Windows helpers: admin/UAC, console, memory, theme, window styles.
    static class Win
    {
        public static bool IsAdmin()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /// Start an elevated copy. True if UAC was accepted (caller should exit).
        public static bool RelaunchElevated(string args)
        {
            try
            {
                var psi = new ProcessStartInfo(Program.ExePath, (args + " --elevated").Trim())
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Program.AppDir,
                };
                Process.Start(psi);
                return true;
            }
            catch (Win32Exception ex)
            {
                Log.Warn("Elevation failed: " + ex.Message);     // 1223 = user said No
                return false;
            }
        }

        // Drop the "downloaded from the internet" mark; .NET refuses to load blocked DLLs.
        public static void UnblockFiles(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir, "*.dll"))
                    DeleteFile(f + ":Zone.Identifier");
            }
            catch { }
        }

        /// Attach to the parent console (cmd/PowerShell) or open a new one.
        /// Returns true when a new console window was created.
        public static bool AttachOrAllocConsole()
        {
            bool own = false;
            if (!AttachConsole(-1))
            {
                AllocConsole();
                own = true;
            }
            try
            {
                var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
                Console.SetOut(stdout);
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch { }
            if (!own) Console.WriteLine();
            return own;
        }

        public static bool GetMemory(out double totalGb, out double usedGb)
        {
            var m = new MEMORYSTATUSEX();
            m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            if (!GlobalMemoryStatusEx(ref m))
            {
                totalGb = usedGb = 0;
                return false;
            }
            const double GiB = 1024.0 * 1024 * 1024;
            totalGb = m.ullTotalPhys / GiB;
            usedGb = (m.ullTotalPhys - m.ullAvailPhys) / GiB;
            return true;
        }

        /// True when Windows apps use the light theme.
        public static bool PrefersLightTheme()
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

        // No taskbar button and no Alt+Tab entry.
        public static void MakeToolWindow(IntPtr hwnd)
        {
            const int GWL_EXSTYLE = -20, WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, (ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW);
        }

        public static RECT GetRect(IntPtr hwnd)
        {
            RECT r;
            GetWindowRect(hwnd, out r);
            return r;
        }

        public static void MoveTo(IntPtr hwnd, int x, int y)
        {
            const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
            SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        public static double DpiScale(IntPtr hwnd)
        {
            try { return GetDpiForWindow(hwnd) / 96.0; }
            catch { return 1.0; }
        }

        // Screens on/off: GUID_CONSOLE_DISPLAY_STATE arrives as WM_POWERBROADCAST /
        // PBT_POWERSETTINGCHANGE (data: 0 = off, 1 = on, 2 = dimmed).
        static Guid ConsoleDisplayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");

        public static void WatchDisplayState(IntPtr hwnd)
        {
            try { RegisterPowerSettingNotification(hwnd, ref ConsoleDisplayState, 0); }
            catch (Exception ex) { Log.Error("Cannot watch display state", ex); }
        }

        /// null = not a display state message; otherwise true when the screens are on.
        public static bool? DisplayStateChange(int msg, IntPtr wParam, IntPtr lParam)
        {
            const int WM_POWERBROADCAST = 0x218, PBT_POWERSETTINGCHANGE = 0x8013;
            if (msg != WM_POWERBROADCAST || wParam.ToInt64() != PBT_POWERSETTINGCHANGE || lParam == IntPtr.Zero) return null;
            var g = (Guid)Marshal.PtrToStructure(lParam, typeof(Guid));
            if (g != ConsoleDisplayState) return null;
            return Marshal.ReadInt32(lParam, 20) != 0;
        }

        /// Dark title bar for normal windows (Windows 10 20H1+ / 11).
        public static void DarkTitleBar(IntPtr hwnd, bool dark)
        {
            try
            {
                int on = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, 20, ref on, 4);
            }
            catch { }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                         ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool DeleteFile(string path);
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] static extern bool AllocConsole();
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid g, int flags);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    }

    // PawnIO: the kernel driver LibreHardwareMonitor needs to read CPU temperatures (Intel and AMD).
    // A driver has to be installed into Windows; the official installer ships in redist\ and runs
    // silently when the user agrees.
    static class PawnIO
    {
        public static string SetupPath { get { return Path.Combine(Program.AppDir, "redist", "PawnIO_setup.exe"); } }
        public static bool HasSetup { get { return File.Exists(SetupPath); } }

        /// Installed = PawnIO's own uninstall entry exists and its folder is there (that is where
        /// LibreHardwareMonitor finds it). The driver service alone is not enough: uninstalling
        /// PawnIO can leave the service registered until the next reboot.
        public static bool IsInstalled()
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

        /// Runs the bundled installer silently (asks for Admin itself if needed). Blocks until done.
        public static bool Install(out string error)
        {
            error = "";
            try
            {
                var psi = new ProcessStartInfo(SetupPath, "-install -silent")
                {
                    UseShellExecute = true,
                    Verb = Win.IsAdmin() ? "" : "runas",
                    WorkingDirectory = Path.GetDirectoryName(SetupPath),
                };
                using (var p = Process.Start(psi))
                {
                    if (!p.WaitForExit(180000))
                    {
                        error = "Bộ cài PawnIO chạy quá lâu.";
                        return false;
                    }
                    int rc = p.ExitCode;                  // 0 = ok, 3010 = ok but wants a reboot
                    Log.Info("PawnIO setup exit code " + rc);
                    if ((rc == 0 || rc == 3010) && IsInstalled()) return true;
                    error = "Bộ cài PawnIO trả về mã " + rc + ".";
                    return false;
                }
            }
            catch (Win32Exception ex)
            {
                error = ex.NativeErrorCode == 1223 ? "Đã huỷ ở hộp thoại UAC." : ex.Message;
                Log.Warn("PawnIO setup failed: " + ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                Log.Error("PawnIO setup failed", ex);
                error = ex.Message;
                return false;
            }
        }
    }

    // "Khởi động cùng Windows": a Task Scheduler task with highest privileges at logon, so no
    // UAC prompt each time. Created with PowerShell because schtasks /Create sets a 72 h
    // execution time limit that would kill the widget after a few days.
    static class Autostart
    {
        const string TaskName = "CoreGlow";

        public static bool IsEnabled() { return TaskExists(TaskName); }

        static bool TaskExists(string name)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", "/Query /TN " + name)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using (var p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    return p.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                Log.Error("schtasks query failed", ex);
                return false;
            }
        }

        /// The program the existing task starts (to fix tasks left by an older version).
        public static string TaskExecutable()
        {
            string output, error;
            int rc = PowerShell("(Get-ScheduledTask -TaskName '" + TaskName + "' -ErrorAction Stop).Actions[0].Execute",
                                out output, out error);
            return rc == 0 ? output.Trim() : null;
        }

        public static bool Set(bool enable, out string error)
        {
            string script;
            if (enable)
            {
                script =
                    "$a = New-ScheduledTaskAction -Execute " + Q(Program.ExePath) + " -WorkingDirectory " + Q(Program.AppDir) + "; " +
                    "$t = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME; $t.Delay = 'PT10S'; " +
                    "$p = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest; " +
                    "$s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) " +
                    "-AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable; " +
                    "Register-ScheduledTask -TaskName " + Q(TaskName) + " -Action $a -Trigger $t " +
                    "-Principal $p -Settings $s -Force -ErrorAction Stop | Out-Null";
            }
            else
            {
                script = "Unregister-ScheduledTask -TaskName " + Q(TaskName) + " -Confirm:$false -ErrorAction Stop";
            }
            string output;
            int rc = PowerShell(script, out output, out error);
            if (rc != 0)
            {
                Log.Warn("Autostart " + (enable ? "enable" : "disable") + " failed: " + error);
                if (string.IsNullOrWhiteSpace(error)) error = output;
                return false;
            }
            Log.Info("Autostart " + (enable ? "enabled" : "disabled"));
            return true;
        }

        static string Q(string s) { return "'" + s.Replace("'", "''") + "'"; }

        static int PowerShell(string script, out string output, out string error)
        {
            output = error = "";
            try
            {
                string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using (var p = Process.Start(psi))
                {
                    var errTask = p.StandardError.ReadToEndAsync();
                    output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(60000);
                    error = errTask.Result.Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Log.Error("PowerShell failed", ex);
                error = ex.Message;
                return -1;
            }
        }
    }
}
