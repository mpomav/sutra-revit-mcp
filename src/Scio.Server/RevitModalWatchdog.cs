using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Scio.Server
{
    public sealed class ModalDialogInfo
    {
        public int Pid { get; set; }
        public string ModalTitle { get; set; } = string.Empty;
        public string MainWindowTitle { get; set; } = string.Empty;
        public string WindowClass { get; set; } = string.Empty;
    }

    /// <summary>
    /// Detects when a target Autodesk Revit process is blocked on a Win32 modal dialog
    /// so Scio.Server can fail fast with 'revit_busy_modal' instead of hanging until timeout.
    /// </summary>
    public static class RevitModalWatchdog
    {
        /// <summary>Optional test hook overriding Win32 modal window detection.</summary>
        public static Func<int, ModalDialogInfo?>? ProbeOverride { get; set; }

        /// <summary>Initial delay before polling for modal dialogs (default 5000 ms).</summary>
        public static int InitialDelayMs { get; set; } = ResolveEnvInt("SCIO_MODAL_WATCHDOG_MS", 5000, min: 100, max: 60000);

        /// <summary>Polling interval while waiting for a Revit IPC reply (default 1500 ms).</summary>
        public static int PollIntervalMs { get; set; } = 1500;

        /// <summary>Consecutive positive detections required before declaring revit_busy_modal (default 2).</summary>
        public static int RequiredConsecutiveHits { get; set; } = 2;

        public static int? TryExtractPidFromPipeName(string? pipeName)
        {
            if (string.IsNullOrWhiteSpace(pipeName)) return null;
            int lastDash = pipeName!.LastIndexOf('-');
            if (lastDash < 0 || lastDash >= pipeName.Length - 1) return null;
            return int.TryParse(pipeName.Substring(lastDash + 1), out int pid) && pid > 0 ? pid : (int?)null;
        }

        public static ModalDialogInfo? DetectBlockingModal(int pid)
        {
            if (pid <= 0) return null;
            if (ProbeOverride != null) return ProbeOverride(pid);
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;

            try
            {
                IntPtr mainHwnd;
                string mainTitle;
                using (var proc = Process.GetProcessById(pid))
                {
                    if (proc.HasExited) return null;
                    mainHwnd = proc.MainWindowHandle;
                    mainTitle = proc.MainWindowTitle ?? string.Empty;
                }

                if (mainHwnd == IntPtr.Zero) return null;

                // In Win32, a modal dialog disables its owner (Revit's main window).
                bool mainDisabled = !IsWindowEnabled(mainHwnd);
                if (!mainDisabled) return null;

                IntPtr foundHwnd = IntPtr.Zero;
                string foundTitle = string.Empty;
                string foundClass = string.Empty;

                EnumWindows((hwnd, _) =>
                {
                    if (hwnd == mainHwnd) return true;
                    if (!IsWindowVisible(hwnd)) return true;

                    GetWindowThreadProcessId(hwnd, out uint winPid);
                    if ((int)winPid != pid) return true;

                    IntPtr owner = GetWindow(hwnd, GW_OWNER);
                    string cls = GetWindowClassName(hwnd);
                    string title = GetWindowTitle(hwnd);

                    bool isDialogClass = string.Equals(cls, "#32770", StringComparison.OrdinalIgnoreCase);
                    bool isOwnedByMain = owner == mainHwnd;

                    if (isDialogClass || (isOwnedByMain && IsWindowEnabled(hwnd)))
                    {
                        foundHwnd = hwnd;
                        foundTitle = title;
                        foundClass = cls;
                        return false; // stop enumeration
                    }

                    // Fallback: any other visible enabled window with a title in the same PID
                    if (foundHwnd == IntPtr.Zero && IsWindowEnabled(hwnd) && !string.IsNullOrWhiteSpace(title))
                    {
                        foundHwnd = hwnd;
                        foundTitle = title;
                        foundClass = cls;
                    }
                    return true;
                }, IntPtr.Zero);

                return new ModalDialogInfo
                {
                    Pid = pid,
                    ModalTitle = string.IsNullOrWhiteSpace(foundTitle) ? "<untitled modal dialog>" : foundTitle,
                    MainWindowTitle = mainTitle,
                    WindowClass = foundClass
                };
            }
            catch
            {
                return null;
            }
        }

        private static int ResolveEnvInt(string envName, int fallback, int min, int max)
        {
            string? raw = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out int parsed))
            {
                if (parsed < min) return min;
                if (parsed > max) return max;
                return parsed;
            }
            return fallback;
        }

        private const uint GW_OWNER = 4;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        private static string GetWindowTitle(IntPtr hwnd)
        {
            var sb = new StringBuilder(512);
            int len = GetWindowText(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString().Trim() : string.Empty;
        }

        private static string GetWindowClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString().Trim() : string.Empty;
        }
    }
}
