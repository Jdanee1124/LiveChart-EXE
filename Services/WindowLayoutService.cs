using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace LineChart.Services
{
    /// <summary>
    /// Windows 窗口分屏布局服务
    /// 核心职责：唤起外部程序/文件夹/文档后，找到新弹出的窗口，
    /// 让它与本程序各占屏幕（工作区）左右一半，实现工控现场“一半看参考、一半看波形”。
    /// 仅在 Windows 下生效，其他平台静默跳过。
    /// </summary>
    public static class WindowLayoutService
    {
        private const uint SPI_GETWORKAREA = 0x0030;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const int SW_RESTORE = 9;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        // 唤起动作发生前的窗口快照：用于对比识别“新弹出的那个窗口”
        private static HashSet<IntPtr> _baselineWindows = new();

        // 唤起动作发生前的前台窗口：用于识别“已有程序被切到前台”的情况
        private static IntPtr _baselineForeground = IntPtr.Zero;

        /// <summary>
        /// 在真正启动外部目标之前调用，记录当前已存在的窗口与前台窗口。
        /// </summary>
        public static void BeginTracking()
        {
            if (!OperatingSystem.IsWindows()) return;
            _baselineWindows = EnumerateWindows(Environment.ProcessId);
            _baselineForeground = GetForegroundWindow();
        }

        /// <summary>
        /// 等待并返回唤起动作对应的目标窗口。
        /// exe 目标只认该进程自己的窗口；文件夹目标只认 explorer 窗口；
        /// 文档/网址才使用“新窗口 + 前台变化”的通用识别，避免误抓无关窗口。
        /// </summary>
        public static async Task<IntPtr> WaitForNewWindowAsync(TimeSpan timeout, string? exePath = null, string? expectedProcessName = null)
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;

            DateTime startedAt = DateTime.UtcNow;
            DateTime deadline = startedAt + timeout;

            // 严格模式 1：exe 目标 —— 只认该进程自己的窗口（兼容单实例程序复用已有窗口）
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                string processName = Path.GetFileNameWithoutExtension(exePath);
                while (DateTime.UtcNow < deadline)
                {
                    IntPtr window = FindMainWindowByProcessName(processName);
                    if (window != IntPtr.Zero)
                    {
                        // 稍等再取一次，避开启动瞬间一闪而过的临时窗口
                        await Task.Delay(300);
                        IntPtr again = FindMainWindowByProcessName(processName);
                        return again != IntPtr.Zero ? again : window;
                    }

                    await Task.Delay(200);
                }
                return IntPtr.Zero;
            }

            // 严格模式 2：文件夹目标 —— 只认 explorer 新开的窗口或切到前台的 explorer 窗口
            if (!string.IsNullOrWhiteSpace(expectedProcessName))
            {
                while (DateTime.UtcNow < deadline)
                {
                    IntPtr window = FindNewWindowByProcessName(expectedProcessName);
                    if (window != IntPtr.Zero)
                    {
                        await Task.Delay(300);
                        return window;
                    }

                    IntPtr foreground = GetForegroundWindow();
                    if (foreground != IntPtr.Zero && foreground != _baselineForeground && IsUsableWindow(foreground))
                    {
                        GetWindowThreadProcessId(foreground, out uint pid);
                        if (GetProcessIds(expectedProcessName).Contains(pid))
                        {
                            return foreground;
                        }
                    }

                    await Task.Delay(200);
                }
                return IntPtr.Zero;
            }

            // 通用模式（文档 / 网址）：先找新窗口，再以“前台变化”兜底
            IntPtr newCandidate = IntPtr.Zero;
            DateTime newCandidateAt = DateTime.MinValue;
            IntPtr foregroundCandidate = IntPtr.Zero;

            while (DateTime.UtcNow < deadline)
            {
                IntPtr bestNew = IntPtr.Zero;
                long bestArea = 0;

                foreach (IntPtr handle in EnumerateWindows(Environment.ProcessId))
                {
                    if (_baselineWindows.Contains(handle)) continue;

                    GetWindowRect(handle, out RECT rect);
                    long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        bestNew = handle;
                    }
                }

                if (bestNew != IntPtr.Zero)
                {
                    // 新窗口需要稳定 500ms 再采用，避免把一闪而过的启动画面当主窗口
                    if (bestNew != newCandidate)
                    {
                        newCandidate = bestNew;
                        newCandidateAt = DateTime.UtcNow;
                    }
                    else if ((DateTime.UtcNow - newCandidateAt).TotalMilliseconds >= 500)
                    {
                        return newCandidate;
                    }
                }
                else
                {
                    newCandidate = IntPtr.Zero;
                }

                // 记录前台切换：部分文档程序会复用已有窗口
                IntPtr foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero && foreground != _baselineForeground && IsUsableWindow(foreground))
                {
                    GetWindowThreadProcessId(foreground, out uint pid);
                    if (pid != (uint)Environment.ProcessId)
                    {
                        foregroundCandidate = foreground;
                    }
                }

                if (newCandidate == IntPtr.Zero &&
                    foregroundCandidate != IntPtr.Zero &&
                    (DateTime.UtcNow - startedAt).TotalSeconds >= 1.5)
                {
                    return foregroundCandidate;
                }

                await Task.Delay(200);
            }

            return newCandidate != IntPtr.Zero ? newCandidate : foregroundCandidate;
        }

        /// <summary>
        /// 判断指定进程名是否已经在运行
        /// </summary>
        public static bool IsProcessRunning(string processName)
        {
            return !string.IsNullOrWhiteSpace(processName) && GetProcessIds(processName).Count > 0;
        }

        /// <summary>
        /// 尝试把已经在运行的程序的窗口切到前台（不启动新实例）
        /// </summary>
        /// <returns>找到并激活了窗口返回 true</returns>
        public static bool TryActivateExistingProcess(string processName)
        {
            if (!OperatingSystem.IsWindows()) return false;

            IntPtr window = FindMainWindowByProcessName(processName);
            if (window == IntPtr.Zero) return false;

            // 最小化/被压扁的窗口先还原，再切到前台
            ShowWindow(window, SW_RESTORE);
            SetForegroundWindow(window);
            return true;
        }

        /// <summary>
        /// 将本程序放到左半屏、目标窗口放到右半屏（各占 50% 工作区）。
        /// </summary>
        public static bool ArrangeSideBySide(IntPtr appWindow, IntPtr targetWindow)
        {
            if (!OperatingSystem.IsWindows()) return false;
            if (appWindow == IntPtr.Zero || targetWindow == IntPtr.Zero) return false;

            RECT work = default;
            if (!SystemParametersInfo(SPI_GETWORKAREA, 0, ref work, 0))
            {
                LogService.Warn("唤起分屏：读取屏幕工作区失败，已跳过");
                return false;
            }

            // 目标窗口若最小化，先还原再排布
            ShowWindow(targetWindow, SW_RESTORE);

            LogService.Info($"唤起分屏：正在排列窗口「{GetWindowTitle(targetWindow)}」");

            int totalWidth = work.Right - work.Left;
            int totalHeight = work.Bottom - work.Top;
            int leftWidth = totalWidth / 2;

            // 左半屏：本程序
            bool appOk = SetWindowPos(appWindow, IntPtr.Zero, work.Left, work.Top,
                leftWidth, totalHeight, SWP_NOZORDER | SWP_SHOWWINDOW);

            // 右半屏：被唤起的页面
            bool targetOk = SetWindowPos(targetWindow, IntPtr.Zero, work.Left + leftWidth, work.Top,
                totalWidth - leftWidth, totalHeight, SWP_NOZORDER | SWP_SHOWWINDOW);

            return appOk && targetOk;
        }

        /// <summary>
        /// 获取指定进程名对应的全部进程 ID
        /// </summary>
        private static HashSet<uint> GetProcessIds(string processName)
        {
            var ids = new HashSet<uint>();
            try
            {
                foreach (Process process in Process.GetProcessesByName(processName))
                {
                    ids.Add((uint)process.Id);
                }
            }
            catch
            {
                // 进程列表读取失败时返回已收集的部分
            }
            return ids;
        }

        /// <summary>
        /// 按进程名查找该进程的主窗口。
        /// 优先使用系统认定的主窗口句柄（即使它当前被最小化/压缩成 0 尺寸，排布时会恢复），
        /// 找不到时再枚举该进程所有可见有标题窗口取面积最大的一个。
        /// </summary>
        private static IntPtr FindMainWindowByProcessName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName)) return IntPtr.Zero;

            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                return IntPtr.Zero;
            }

            // 1. 系统认定的主窗口优先（对最小化到托盘的软件最可靠）
            foreach (Process process in processes)
            {
                IntPtr handle = process.MainWindowHandle;
                if (handle == IntPtr.Zero) continue;
                if (!IsWindowVisible(handle)) continue;
                if (GetWindowTextLength(handle) <= 0) continue;

                return handle;
            }

            // 2. 枚举该进程下所有可见有标题窗口，取面积最大的
            var processIds = new HashSet<uint>();
            foreach (Process process in processes)
            {
                processIds.Add((uint)process.Id);
            }
            if (processIds.Count == 0) return IntPtr.Zero;

            IntPtr best = IntPtr.Zero;
            long bestArea = 0;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                if (GetWindowTextLength(hWnd) <= 0) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!processIds.Contains(pid)) return true;

                GetWindowRect(hWnd, out RECT rect);
                long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area > bestArea)
                {
                    bestArea = area;
                    best = hWnd;
                }
                return true;
            }, IntPtr.Zero);

            return best;
        }

        /// <summary>
        /// 在指定进程名下查找“唤起前不存在”的新窗口（用于资源管理器等复用进程的情况）
        /// </summary>
        private static IntPtr FindNewWindowByProcessName(string processName)
        {
            HashSet<uint> processIds = GetProcessIds(processName);
            if (processIds.Count == 0) return IntPtr.Zero;

            IntPtr best = IntPtr.Zero;
            long bestArea = 0;

            EnumWindows((hWnd, _) =>
            {
                if (_baselineWindows.Contains(hWnd)) return true;
                if (!IsUsableWindow(hWnd)) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!processIds.Contains(pid)) return true;

                GetWindowRect(hWnd, out RECT rect);
                long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area > bestArea)
                {
                    bestArea = area;
                    best = hWnd;
                }
                return true;
            }, IntPtr.Zero);

            return best;
        }

        /// <summary>
        /// 读取窗口标题，用于日志记录“到底分的是哪个窗口”
        /// </summary>
        private static string GetWindowTitle(IntPtr hWnd)
        {
            var buffer = new StringBuilder(256);
            GetWindowText(hWnd, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        /// <summary>
        /// 枚举所有“可见、有标题、尺寸正常、且不属于本程序”的顶层窗口
        /// </summary>
        private static HashSet<IntPtr> EnumerateWindows(int ownProcessId)
        {
            var windows = new HashSet<IntPtr>();

            EnumWindows((hWnd, _) =>
            {
                if (!IsUsableWindow(hWnd)) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == (uint)ownProcessId) return true;

                windows.Add(hWnd);
                return true;
            }, IntPtr.Zero);

            return windows;
        }

        /// <summary>
        /// 判断窗口是否值得参与分屏（可见、有标题、不是细小浮窗）
        /// </summary>
        private static bool IsUsableWindow(IntPtr hWnd)
        {
            if (!IsWindowVisible(hWnd)) return false;
            if (GetWindowTextLength(hWnd) <= 0) return false;

            if (!GetWindowRect(hWnd, out RECT rect)) return false;
            return rect.Right - rect.Left >= 200 && rect.Bottom - rect.Top >= 120;
        }
    }
}
