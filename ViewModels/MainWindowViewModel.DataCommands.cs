using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的数据命令分区（partial）
    /// 负责查看当日 CSV 与打开数据存储目录。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 当前数据（CSV/导出/方案）存储目录，供界面与菜单统一展示
        public string DataDirectory => CSVApi.SaveDirectory;

        /// <summary>
        /// 📊 查看数据命令：自动寻找当前工单对应的 CSV 文件，并调用 Windows 默认程序（如 Excel）打开
        /// </summary>
        [RelayCommand]
        public void ViewData()
        {
            if (!AuthService.Can(Permission.ViewData))
            {
                StatusMessage = "权限提示：请先登录后再打开数据文件";
                return;
            }

            try
            {
                // 计算获取当前工单对应的 CSV 文件路径（同工单跨天仍定位到原文件）
                string csvPath = CSVApi.GetDailyCsvPath(ChartTitle);
                if (System.IO.File.Exists(csvPath))
                {
                    // 启动外部关联进程打开该文件
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = csvPath,
                        UseShellExecute = true // 使用操作系统的文件类型关联
                    });
                    StatusMessage = $"[查看数据] 已打开工单记录: {System.IO.Path.GetFileName(csvPath)}";
                    LogService.Info($"查看工单数据：{csvPath}");
                }
                else
                {
                    StatusMessage = $"[暂无数据] 尚未产生该工单数据文件: {System.IO.Path.GetFileName(csvPath)}";
                    LogService.Warn($"查看工单数据：文件尚不存在 {csvPath}");
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"打开数据文件失败: {ex.Message}";
                LogService.Error($"打开数据文件失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 📂 打开目录命令：在 Windows 资源管理器中打开当前数据存盘文件夹
        /// </summary>
        [RelayCommand]
        public void OpenFolder()
        {
            try
            {
                string path = DataDirectory;
                if (!System.IO.Directory.Exists(path))
                {
                    System.IO.Directory.CreateDirectory(path);
                }
                // 调用系统 explorer.exe 浏览该文件夹
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{path}\"",
                    UseShellExecute = true
                });
                StatusMessage = $"已打开数据目录：{path}";
                LogService.Info($"打开数据存储目录：{path}");
            }
            catch (Exception ex)
            {
                StatusMessage = $"打开数据目录失败: {ex.Message}";
                LogService.Error($"打开数据存储目录失败: {ex.Message}");
            }
        }
    }
}
