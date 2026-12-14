using Avalonia;
using LineChart.Services;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace LineChart
{
    /// <summary>
    /// 应用程序启动的物理总入口类
    /// 类似于 C/C++ 中的 main 函数，或者工业控制器上电后的首行引导程序（Bootloader）。
    /// </summary>
    internal sealed class Program
    {
        // 跨进程系统级互斥体唯一标识符（前缀 Global\ 确保工控机多用户或远程桌面会话下全局唯一）
        private const string AppMutexName = "Global\\SHXJ_LineChart_SingleInstance_Mutex_2026";

        #region Windows 原生窗口激活 API（仅在 Windows 下启用，保障跨平台安全）
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_RESTORE = 9; // 还原最小化窗口的标准指令码
        #endregion

        /// <summary>
        /// [STAThread] 特性：单线程单元（Single-Threaded Apartment）。
        /// 工业与Windows桌面底层规则：所有的桌面UI控件、文件选择对话框、系统剪贴板，
        /// 都必须运行在被标记为 STA 的同一个主线程上，否则弹窗或调用系统底层组件时会直接崩溃报错。
        /// </summary>
        [STAThread]
        public static void Main(string[] args)
        {
            // ========== 日志系统初始化（必须最先启动，才能记录后续所有启动流程） ==========
            LogService.Initialize();

            // 全局兜底：任何未被捕获的线程级异常，都写入运行日志，避免现场“闪退无痕迹”
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                LogService.Error($"未捕获异常: {(e.ExceptionObject as Exception)?.Message ?? e.ExceptionObject?.ToString()}");

            // 全局兜底：后台 Task 中未观察的异常同样记录在案
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                LogService.Error($"后台任务未观察异常: {e.Exception.Message}");
                e.SetObserved();
            };

            // ========== 工业级防多开（单实例运行保护机制） ==========
            // 工业上位机防多开四大核心价值：
            // 1. 串口独占保护：防止第二个实例因抢占 COM 串口报 Access Denied；
            // 2. TCP 端口防冲突：防止 TCP 服务端因端口 3000 重复绑定而崩溃；
            // 3. CSV 存盘防锁死：杜绝两个进程同时写入同一个当日数据文件引发死锁；
            // 4. 工控机资源保护：防止现场操作工无意识连续狂点 EXE 图标撑爆工控机内存。
            using var mutex = new Mutex(true, AppMutexName, out bool isNewInstance);

            if (!isNewInstance)
            {
                // 若互斥体已被持有，说明已有实例正在运行！
                // 将后台正在运行的上位机窗口唤醒并置于顶层，然后静默退出当前多开进程
                LogService.Warn("检测到重复启动，已唤醒已有实例，本次启动自动退出");
                ActivateExistingWindow();
                return;
            }

            try
            {
                LogService.Info("主界面开始启动");
                // 1. 调用 BuildAvaloniaApp() 初始化跨平台渲染引擎
                // 2. StartWithClassicDesktopLifetime(args) 开启经典桌面生命周期（负责创建主窗口、监听退出事件、处理托盘与命令行参数）
                BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            }
            finally
            {
                LogService.Info("软件已退出");
                // 软件正常关闭退出时，显式释放系统互斥体锁
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                    // 进程销毁时由操作系统兜底回收，静默保护
                }
            }
        }

        /// <summary>
        /// 唤醒并激活已在运行的上位机窗口至最前端
        /// </summary>
        private static void ActivateExistingWindow()
        {
            if (!OperatingSystem.IsWindows()) return;

            try
            {
                var currentProcess = Process.GetCurrentProcess();
                var processes = Process.GetProcessesByName(currentProcess.ProcessName);

                foreach (var process in processes)
                {
                    // 匹配已有非自身的同名进程实例
                    if (process.Id != currentProcess.Id && process.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(process.MainWindowHandle, SW_RESTORE);
                        SetForegroundWindow(process.MainWindowHandle);
                        break;
                    }
                }
            }
            catch
            {
                // 避免权限不足时抛出未捕获异常
            }
        }

        /// <summary>
        /// 配置并组装 Avalonia 跨平台 UI 引擎的大管家方法
        /// 这里就像组装工控机：先配好显卡驱动、字库、调试日志管道，然后再加载具体业务软件。
        /// </summary>
        public static AppBuilder BuildAvaloniaApp()
            => AppBuilder.Configure<App>()      // 指定 App 类为全局应用程序的定义（加载样式、全局资源）
                .UsePlatformDetect()            // 自动侦测当前操作系统平台（在 Windows 下自动选用 Direct3D/Win32/Skia，在 Linux 下自动选用 X11）
                .WithInterFont()                // 注入默认的 Inter 现代矢量字体，保证高分辨率工控屏上文字清晰不发糊
                .LogToTrace();                  // 将 UI 底层发生的警告和致命异常输出到 Visual Studio 的输出/跟踪窗口，方便程序员排查
    }
}
