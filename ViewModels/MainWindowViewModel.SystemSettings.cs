using Avalonia;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.Diagnostics;
using System.IO;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的系统设置分区（partial）
    /// 负责深/浅色主题、单应用模式（Kiosk）与运行日志查看。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 当前界面主题名称："Dark" 深色 / "Light" 浅色（切换后立即生效并写入 config.json）
        [ObservableProperty]
        private string _themeName = "Dark";

        // 单应用模式（Kiosk）：开启后窗口全屏置顶占据主屏，并屏蔽系统切换按键
        [ObservableProperty]
        private bool _isKioskMode = false;

        // 启动即封屏：每次软件启动时自动开启单应用封屏
        [ObservableProperty]
        private bool _kioskOnStartup = false;

        // 工具「唤起」的目标路径：文件夹 / exe / 文档 / http(s) 网址均可
        [ObservableProperty]
        private string _wakePath = "";

        // 是否随本程序启动自动唤起目标（由工具页开关控制）
        [ObservableProperty]
        private bool _wakeOnStartup = false;

        // 唤起执行结果提示：直接显示在工具页卡片内，未执行时保持空白不占视觉
        [ObservableProperty]
        private string _wakeStatusText = "";

        // 视图菜单「深色」勾选状态
        public bool IsDarkTheme => ThemeName == "Dark";

        // 视图菜单「浅色」勾选状态
        public bool IsLightTheme => ThemeName == "Light";

        // 单应用模式开关变化时触发（MainWindow 负责真正全屏锁定/解除）
        public event Action<bool>? OnKioskModeChangedRequested;

        // 唤起外部目标成功后触发（携带目标路径，MainWindow 负责查找新窗口并做左右分屏）
        public event Action<string>? OnWakeTargetLaunched;

        /// <summary>
        /// 主题名称变化时：立即切换全局主题变体，并刷新两个菜单勾选状态
        /// </summary>
        partial void OnThemeNameChanged(string value)
        {
            ApplyTheme(value);
            OnPropertyChanged(nameof(IsDarkTheme));
            OnPropertyChanged(nameof(IsLightTheme));
        }

        /// <summary>
        /// 单应用模式变化时：通知界面层执行全屏锁定 / 解除锁定，并记录日志
        /// </summary>
        partial void OnIsKioskModeChanged(bool value)
        {
            OnKioskModeChangedRequested?.Invoke(value);

            StatusMessage = value
                ? "单应用模式已开启：全屏占据主屏并屏蔽系统按键（退出组合 Ctrl+Alt+Shift+Q）"
                : "单应用模式已关闭：窗口与系统按键恢复正常";

            if (!_isInitializing)
            {
                LogService.Info(value ? "单应用模式：已开启" : "单应用模式：已关闭");
            }
        }

        /// <summary>
        /// 工具菜单 / 工具参数页：切换单应用模式
        /// </summary>
        [RelayCommand]
        public void ToggleKioskMode()
        {
            if (!AuthService.Can(Permission.ToggleKiosk))
            {
                StatusMessage = "权限提示：仅管理员可切换单应用封屏模式";
                return;
            }
            IsKioskMode = !IsKioskMode;
        }

        /// <summary>
        /// 应用指定的界面主题（"Dark" 深色 / "Light" 浅色）
        /// 通过 Avalonia 全局主题变体驱动所有 DynamicResource 颜色资源实时切换
        /// </summary>
        private void ApplyTheme(string themeName)
        {
            if (Application.Current == null) return;

            var variant = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase)
                ? ThemeVariant.Light
                : ThemeVariant.Dark;

            if (Application.Current.RequestedThemeVariant == variant) return;

            Application.Current.RequestedThemeVariant = variant;

            // 初始化阶段还原主题时不写日志，避免开机产生伪操作记录
            if (!_isInitializing)
            {
                LogService.Info($"界面主题切换为：{(variant == ThemeVariant.Light ? "浅色" : "深色")}");
            }
        }

        /// <summary>
        /// 工具菜单 / 工具页「打开」：按填写的路径唤起目标
        /// 文件夹走资源管理器，文件交给系统默认关联程序，http(s) 走默认浏览器。
        /// </summary>
        [RelayCommand]
        public void LaunchWakeTarget()
        {
            if (!AuthService.Can(Permission.LaunchExternal))
            {
                WakeStatusText = "请先登录后再执行唤起操作";
                StatusMessage = "权限提示：请先登录后再执行外部程序唤起";
                return;
            }

            ExecuteWakeTarget();
        }

        /// <summary>
        /// 随程序开机自动唤起（跳过人工操作鉴权，执行已保存配置）
        /// </summary>
        public void LaunchWakeTargetOnStartup()
        {
            ExecuteWakeTarget();
        }

        private void ExecuteWakeTarget()
        {
            // 去掉首尾空白与用户可能粘贴进来的引号
            string raw = (WakePath ?? "").Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(raw))
            {
                WakeStatusText = "请先填写要打开的路径";
                StatusMessage = "唤起失败：请先填写要打开的路径";
                LogService.Warn("唤起目标为空，已忽略");
                return;
            }

            // 支持 %USERPROFILE% 等环境变量写法
            string target = Environment.ExpandEnvironmentVariables(raw);

            // 记录启动前的窗口快照，用于稍后识别被唤起的那个新窗口
            WindowLayoutService.BeginTracking();

            try
            {
                // 唯一实例保护：exe 目标已在运行时，只把已有窗口切到前台，绝不再启动第二个实例
                if (File.Exists(target) &&
                    string.Equals(Path.GetExtension(target), ".exe", StringComparison.OrdinalIgnoreCase))
                {
                    string processName = Path.GetFileNameWithoutExtension(target);
                    if (WindowLayoutService.IsProcessRunning(processName))
                    {
                        bool activated = WindowLayoutService.TryActivateExistingProcess(processName);

                        string message = activated
                            ? $"程序已在运行，已切换显示：{target}"
                            : $"程序已在运行（暂未找到窗口），未重复启动：{target}";

                        WakeStatusText = message;
                        StatusMessage = message;
                        LogService.Info($"唤起：{message}");

                        // 复用已有窗口时同样走分屏，让窗口落到半屏位置
                        OnWakeTargetLaunched?.Invoke(target);
                        return;
                    }
                }

                if (Directory.Exists(target))
                {
                    // 文件夹：直接 ShellExecute 打开。
                    // 不能写成 explorer.exe "C:\"，尾随反斜杠会把后面的引号转义掉，导致打不开。
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = target,
                        UseShellExecute = true
                    });
                }
                else if (File.Exists(target))
                {
                    // 文件（exe、pdf、txt、图片等）：交给 Windows 默认关联程序
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = target,
                        WorkingDirectory = Path.GetDirectoryName(target) ?? "",
                        UseShellExecute = true
                    });
                }
                else if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
                         (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    // 网址：交给默认浏览器
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = target,
                        UseShellExecute = true
                    });
                }
                else
                {
                    WakeStatusText = $"路径不存在：{target}";
                    StatusMessage = $"唤起失败：路径不存在 {target}";
                    LogService.Warn($"唤起失败：路径不存在 {target}");
                    return;
                }

                WakeStatusText = $"已唤起：{target}";
                StatusMessage = $"已唤起：{target}";
                LogService.Info($"唤起目标：{target}");

                // 通知界面层：尝试把目标窗口与本程序左右各占一半
                OnWakeTargetLaunched?.Invoke(target);
            }
            catch (Exception ex)
            {
                WakeStatusText = $"唤起失败：{ex.Message}";
                StatusMessage = $"唤起失败：{ex.Message}";
                LogService.Error($"唤起目标异常 [{target}]: {ex.Message}");
            }
        }

        /// <summary>
        /// 视图菜单：切换为深色主题
        /// </summary>
        [RelayCommand]
        public void SetDarkTheme()
        {
            ThemeName = "Dark";
        }

        /// <summary>
        /// 视图菜单：切换为浅色主题
        /// </summary>
        [RelayCommand]
        public void SetLightTheme()
        {
            ThemeName = "Light";
        }

        /// <summary>
        /// 帮助菜单：用记事本打开运行日志
        /// </summary>
        [RelayCommand]
        public void OpenLog()
        {
            bool ok = LogService.OpenLogFile();
            StatusMessage = ok
                ? $"已用记事本打开运行日志：{LogService.LogFilePath}"
                : $"打开日志失败，请手动前往 {LogService.LogDirectory}";
            if (!ok)
            {
                LogService.Error($"打开日志文件失败: {LogService.LogFilePath}");
            }
        }
    }
}
