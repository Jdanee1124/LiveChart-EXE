using System;
using System.Runtime.InteropServices;

namespace LineChart.Services
{
    /// <summary>
    /// 单应用模式（Kiosk）系统按键屏蔽服务
    /// 核心职责：在工控机现场把软件钉在主屏幕时，拦截会切出软件的系统快捷键，
    /// 包括 Win 键、Alt+Tab、Alt+Esc、Ctrl+Esc、Alt+F4、Alt+Space。
    /// 通过 Windows 底层低级键盘钩子（WH_KEYBOARD_LL）实现，仅在 Windows 下生效。
    /// 预留紧急退出组合 Ctrl+Alt+Shift+Q，防止现场被彻底锁死。
    /// </summary>
    public static class KioskService
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYUP = 0x0105;

        private const int VK_TAB = 0x09;
        private const int VK_ESCAPE = 0x1B;
        private const int VK_SPACE = 0x20;
        private const int VK_SHIFT = 0x10;
        private const int VK_CONTROL = 0x11;
        private const int VK_MENU = 0x12;
        private const int VK_F4 = 0x73;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;
        private const int VK_Q = 0x51;

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        // 钩子句柄与委托引用：委托必须用静态字段长期持有，否则会被 GC 回收导致钩子回调崩溃
        private static IntPtr _hookHandle = IntPtr.Zero;
        private static LowLevelKeyboardProc? _hookProc;

        /// <summary>
        /// 当前键盘钩子是否已生效
        /// </summary>
        public static bool IsActive => _hookHandle != IntPtr.Zero;

        /// <summary>
        /// 现场紧急退出组合被按下时触发（Ctrl+Alt+Shift+Q），由界面层负责退出单应用模式
        /// </summary>
        public static event Action? EmergencyExitRequested;

        /// <summary>
        /// 安装键盘钩子，开始屏蔽系统切换快捷键
        /// </summary>
        public static void Enable()
        {
            if (!OperatingSystem.IsWindows() || IsActive) return;

            _hookProc = HookCallback;
            _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);

            if (_hookHandle == IntPtr.Zero)
            {
                LogService.Error($"单应用模式：键盘钩子安装失败（系统错误码 {Marshal.GetLastWin32Error()}）");
            }
            else
            {
                LogService.Info("单应用模式：已屏蔽 Win 键、Alt+Tab、Alt+Esc、Ctrl+Esc、Alt+F4 等系统按键");
            }
        }

        /// <summary>
        /// 卸载键盘钩子，恢复正常系统按键
        /// </summary>
        public static void Disable()
        {
            if (_hookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
                LogService.Info("单应用模式：系统按键屏蔽已解除");
            }
            _hookProc = null;
        }

        /// <summary>
        /// 查询某个虚拟键当前是否被按住
        /// </summary>
        private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        /// <summary>
        /// 低级键盘钩子回调：返回 1 表示吞掉该按键，返回 CallNextHookEx 表示放行
        /// </summary>
        private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int vk = (int)info.vkCode;
                int msg = (int)wParam;
                bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;

                // 紧急退出组合：Ctrl+Alt+Shift+Q（允许现场维护人员退出单应用模式）
                if (isKeyDown && vk == VK_Q && IsDown(VK_CONTROL) && IsDown(VK_MENU) && IsDown(VK_SHIFT))
                {
                    EmergencyExitRequested?.Invoke();
                    return (IntPtr)1;
                }

                bool shouldBlock =
                    vk == VK_LWIN || vk == VK_RWIN ||                                  // Win 键及所有 Win 组合键
                    (vk == VK_TAB && IsDown(VK_MENU)) ||                               // Alt+Tab 任务切换
                    (vk == VK_ESCAPE && (IsDown(VK_MENU) || IsDown(VK_CONTROL))) ||    // Alt+Esc / Ctrl+Esc 开始菜单
                    (vk == VK_F4 && IsDown(VK_MENU)) ||                                // Alt+F4 关闭窗口
                    (vk == VK_SPACE && IsDown(VK_MENU));                               // Alt+Space 系统菜单

                if (shouldBlock)
                {
                    return (IntPtr)1;
                }
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
    }
}
