using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的图表视图分区（partial）
    /// 负责参数面板开合、视口复位、清空、跟随/聚焦切换与截图请求。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 顶部右侧参数配置折叠抽屉面板是否展开（默认展开，启动后直接显示参数配置）
        [ObservableProperty]
        private bool _isSettingsOpen = true;

        // 回调给 View 界面层（MainWindow）的图表操作事件通道
        public event Action? OnResetViewRequested;          // 点击复位视角时触发
        public event Action? OnClearDataRequested;          // 点击清空数据时触发

        // 图表“微观聚焦”开关当前状态（与 MyLiveChart.IsAutoYScale 双向同步，供菜单勾选态使用）
        [ObservableProperty]
        private bool _isAutoYScale = true;

        // 图表“自动跟随最新数据”开关当前状态（与 MyLiveChart.IsFollowing 双向同步，供菜单勾选态使用）
        [ObservableProperty]
        private bool _isFollowing = true;

        /// <summary>
        /// 展开或收起“⚙️ 参数配置”抽屉面板
        /// </summary>
        [RelayCommand]
        public void ToggleSettings()
        {
            IsSettingsOpen = !IsSettingsOpen;
            LogService.Info($"参数配置面板已{(IsSettingsOpen ? "展开" : "收起")}");
        }

        /// <summary>
        /// 复位视角命令：将缩放倍率和位置还原
        /// </summary>
        [RelayCommand]
        public void ResetView()
        {
            OnResetViewRequested?.Invoke();
        }

        /// <summary>
        /// 清空图表命令：只发出请求，由界面层弹出二次确认框，确认后才真正清空
        /// </summary>
        [RelayCommand]
        public void ClearData()
        {
            if (!AuthService.Can(Permission.ClearChart))
            {
                StatusMessage = "权限提示：请先登录（操作员或管理员）后再清空图表";
                return;
            }
            OnClearDataRequested?.Invoke();
        }

        /// <summary>
        /// 清空成功后的指标栏复位（由界面层在用户确认清空后调用）
        /// </summary>
        public void ResetMetrics()
        {
            LatestValueText = "--";
            AverageValueText = "--";
            TotalPoints = 0;
        }

        /// <summary>
        /// 视图菜单：切换图表的“微观聚焦 / 固定量程”模式
        /// </summary>
        [RelayCommand]
        public void ToggleAutoY()
        {
            IsAutoYScale = !IsAutoYScale;
        }

        /// <summary>
        /// 视图菜单：切换图表的“自动跟随最新数据”状态
        /// </summary>
        [RelayCommand]
        public void ToggleFollow()
        {
            IsFollowing = !IsFollowing;
        }
    }
}
