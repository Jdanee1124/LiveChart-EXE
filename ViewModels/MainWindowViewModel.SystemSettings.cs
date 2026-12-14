using Avalonia;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;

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

        // 视图菜单「深色」勾选状态
        public bool IsDarkTheme => ThemeName == "Dark";

        // 视图菜单「浅色」勾选状态
        public bool IsLightTheme => ThemeName == "Light";

        // 单应用模式开关变化时触发（MainWindow 负责真正全屏锁定/解除）
        public event Action<bool>? OnKioskModeChangedRequested;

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
