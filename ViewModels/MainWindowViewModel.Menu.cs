using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 左侧参数面板的主导航页面标识
    /// </summary>
    public enum MainNavPage
    {
        Login,
        Comm,
        CommContent,
        ChartParams,
        DataRecords,
        Tools
    }

    /// <summary>
    /// 主界面 ViewModel 的菜单与页面导航分区（partial）
    /// 负责左侧导航状态、菜单动态文案/可执行状态，以及菜单快捷入口命令。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // ========== 左侧导航统一状态（菜单与左侧导航共用同一来源） ==========

        [ObservableProperty]
        private MainNavPage _selectedNavPage = MainNavPage.Comm;

        public bool IsLoginPageSelected
        {
            get => SelectedNavPage == MainNavPage.Login;
            set { if (value) SelectedNavPage = MainNavPage.Login; }
        }

        public bool IsCommPageSelected
        {
            get => SelectedNavPage == MainNavPage.Comm;
            set { if (value) SelectedNavPage = MainNavPage.Comm; }
        }

        public bool IsCommContentPageSelected
        {
            get => SelectedNavPage == MainNavPage.CommContent;
            set { if (value) SelectedNavPage = MainNavPage.CommContent; }
        }

        public bool IsChartParamsPageSelected
        {
            get => SelectedNavPage == MainNavPage.ChartParams;
            set { if (value) SelectedNavPage = MainNavPage.ChartParams; }
        }

        public bool IsDataPageSelected
        {
            get => SelectedNavPage == MainNavPage.DataRecords;
            set { if (value) SelectedNavPage = MainNavPage.DataRecords; }
        }

        public bool IsToolsPageSelected
        {
            get => SelectedNavPage == MainNavPage.Tools;
            set { if (value) SelectedNavPage = MainNavPage.Tools; }
        }

        partial void OnSelectedNavPageChanged(MainNavPage value)
        {
            OnPropertyChanged(nameof(IsLoginPageSelected));
            OnPropertyChanged(nameof(IsCommPageSelected));
            OnPropertyChanged(nameof(IsCommContentPageSelected));
            OnPropertyChanged(nameof(IsChartParamsPageSelected));
            OnPropertyChanged(nameof(IsDataPageSelected));
            OnPropertyChanged(nameof(IsToolsPageSelected));

            // 与原来左侧导航切到“查看数据”一致：进入该页时自动扫描磁盘数据文件
            if (value == MainNavPage.DataRecords)
            {
                RefreshCsvRecordsCommand.Execute(null);
            }
        }

        // ========== 菜单动态文案与可执行状态 ==========

        public string CommMenuActionText
        {
            get
            {
                if (IsNoneMode) return "通讯未启用";
                return IsCommActive ? "停止通讯" : "启动通讯";
            }
        }

        public string PlcMenuActionText
        {
            get
            {
                if (!IsPlcEnabled) return "PLC 未启用";
                return IsPlcConnected ? "断开 PLC" : "连接 PLC";
            }
        }

        public string AccountMenuHeader => $"账户：{OperatorDisplay}";

        public string AccountLoginMenuText => IsLoggedIn ? "切换账号…" : "登录…";

        public bool HasWakePath => !string.IsNullOrWhiteSpace(WakePath);

        public bool CanLaunchWake => AuthService.Can(Permission.LaunchExternal) && HasWakePath;

        public bool CanSendVision => AuthService.Can(Permission.ToggleComm) && IsCommActive;

        public bool CanOperatePlcContent => AuthService.Can(Permission.ToggleComm) && IsPlcConnected;

        public bool CanTogglePlcPolling => IsPlcPolling || (AuthService.Can(Permission.ToggleComm) && IsPlcConnected);

        public bool CanTogglePlcAndAuth => IsPlcEnabled && AuthService.Can(Permission.EditCommunication);

        public bool CanExportExcel => AuthService.Can(Permission.ViewData) && !IsExporting;

        /// <summary>
        /// 登录/权限变化后统一刷新菜单里依赖身份与权限的状态
        /// </summary>
        private void NotifyMenuAuthProperties()
        {
            OnPropertyChanged(nameof(AccountMenuHeader));
            OnPropertyChanged(nameof(AccountLoginMenuText));
            OnPropertyChanged(nameof(CanLaunchWake));
            OnPropertyChanged(nameof(CanSendVision));
            OnPropertyChanged(nameof(CanOperatePlcContent));
            OnPropertyChanged(nameof(CanTogglePlcPolling));
            OnPropertyChanged(nameof(CanTogglePlcAndAuth));
            OnPropertyChanged(nameof(CanExportExcel));
        }

        partial void OnIsCommActiveChanged(bool value)
        {
            OnPropertyChanged(nameof(CommMenuActionText));
            OnPropertyChanged(nameof(CanSendVision));
        }

        partial void OnIsPlcConnectedChanged(bool value)
        {
            OnPropertyChanged(nameof(PlcMenuActionText));
            OnPropertyChanged(nameof(CanOperatePlcContent));
            OnPropertyChanged(nameof(CanTogglePlcPolling));
        }

        partial void OnWakePathChanged(string value)
        {
            OnPropertyChanged(nameof(HasWakePath));
            OnPropertyChanged(nameof(CanLaunchWake));
        }

        partial void OnIsExportingChanged(bool value)
        {
            OnPropertyChanged(nameof(CanExportExcel));
        }

        // ========== 页面导航命令（菜单 → 左侧参数面板对应页面/子页签） ==========

        [RelayCommand]
        private void GoToCommConnection()
        {
            IsPlcTabSelected = false;
            IsSettingsOpen = true;
            SelectedNavPage = MainNavPage.Comm;
        }

        [RelayCommand]
        private void GoToPlcConnection()
        {
            IsPlcTabSelected = true;
            IsSettingsOpen = true;
            SelectedNavPage = MainNavPage.Comm;
        }

        [RelayCommand]
        private void GoToCommContent()
        {
            IsPlcContentTabSelected = false;
            IsSettingsOpen = true;
            SelectedNavPage = MainNavPage.CommContent;
        }

        [RelayCommand]
        private void GoToPlcContent()
        {
            IsPlcContentTabSelected = true;
            IsSettingsOpen = true;
            SelectedNavPage = MainNavPage.CommContent;
        }

        [RelayCommand]
        private void GoToDataPage()
        {
            IsSettingsOpen = true;
            if (SelectedNavPage == MainNavPage.DataRecords)
            {
                RefreshCsvRecordsCommand.Execute(null);
                return;
            }
            SelectedNavPage = MainNavPage.DataRecords;
        }

        [RelayCommand]
        private void GoToToolsPage()
        {
            IsSettingsOpen = true;
            SelectedNavPage = MainNavPage.Tools;
        }

        [RelayCommand]
        private void GoToAccountManage()
        {
            OpenLoginPage();
        }

        // ========== 文件/帮助/数据菜单补充命令 ==========

        /// <summary>
        /// 文件菜单：打开方案存储目录（不存在则创建）
        /// </summary>
        [RelayCommand]
        private void OpenSchemeFolder()
        {
            try
            {
                string path = SchemeService.SchemeDirectory;
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true
                });
                StatusMessage = $"已打开方案目录：{path}";
                LogService.Info($"打开方案目录：{path}");
            }
            catch (Exception ex)
            {
                StatusMessage = $"打开方案目录失败：{ex.Message}";
                LogService.Error($"打开方案目录失败: {ex.Message}");
            }
        }

        // 三个导出模式菜单共用的执行入口：同步下拉框选择后调用原有导出逻辑
        private async Task ExportWithModeAsync(string mode)
        {
            SelectedExportMode = mode;
            await ExportExcelAsync();
        }

        [RelayCommand]
        private Task ExportAllWithNgAsync() => ExportWithModeAsync("双表(全部+仅超标)");

        [RelayCommand]
        private Task ExportAllOnlyAsync() => ExportWithModeAsync("仅全部数据");

        [RelayCommand]
        private Task ExportNgOnlyAsync() => ExportWithModeAsync("仅超标(NG)");

        /// <summary>
        /// 帮助菜单：打开项目使用说明 README.md
        /// </summary>
        [RelayCommand]
        private void OpenReadme()
        {
            try
            {
                string? readme = FindReadmeFile();
                if (readme == null)
                {
                    StatusMessage = "未找到使用说明 README.md";
                    LogService.Warn("打开使用说明失败：未找到 README.md");
                    return;
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = readme,
                    UseShellExecute = true
                });
                StatusMessage = $"已打开使用说明：{readme}";
            }
            catch (Exception ex)
            {
                StatusMessage = $"打开使用说明失败：{ex.Message}";
                LogService.Error($"打开使用说明失败: {ex.Message}");
            }
        }

        private static string? FindReadmeFile()
        {
            string? dir = AppContext.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrWhiteSpace(dir); i++)
            {
                string candidate = Path.Combine(dir, "README.md");
                if (File.Exists(candidate)) return candidate;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        /// <summary>
        /// 帮助菜单：打开运行日志所在目录
        /// </summary>
        [RelayCommand]
        private void OpenLogDirectory()
        {
            try
            {
                string path = LogService.LogDirectory;
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true
                });
                StatusMessage = $"已打开日志目录：{path}";
                LogService.Info($"打开日志目录：{path}");
            }
            catch (Exception ex)
            {
                StatusMessage = $"打开日志目录失败：{ex.Message}";
                LogService.Error($"打开日志目录失败：{ex.Message}");
            }
        }
    }
}
