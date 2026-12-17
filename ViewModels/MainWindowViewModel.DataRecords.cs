using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Controls;
using LineChart.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的历史数据、超限统计与 Excel 筛选导出分区（partial）
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 数据文件列表（仅包含表头合规且能解析出数据的 CSV）
        public ObservableCollection<CsvRecordItem> CsvRecords { get; } = new();

        public bool HasCsvRecords => CsvRecords.Count > 0;

        [ObservableProperty]
        private CsvRecordItem? _selectedCsvRecord;

        [ObservableProperty]
        private bool _isCsvReplaying;

        [ObservableProperty]
        private string _replayFileName = "";

        public string ActiveReplayFilePath { get; private set; } = "";

        // ========== #9 超限统计（与实时/回放视图联动） ==========

        [ObservableProperty]
        private int _statTotalCount;

        [ObservableProperty]
        private int _statOkCount;

        [ObservableProperty]
        private int _statNgCount;

        [ObservableProperty]
        private string _statPassRateText = "--";

        public ObservableCollection<ExceedPointDisplay> ExceedPoints { get; } = new();

        public bool HasExceedPoints => ExceedPoints.Count > 0;

        // ========== #9 Excel 筛选导出 ==========

        public List<string> ExportModes { get; } = new()
        {
            "双表(全部+仅超标)",
            "仅全部数据",
            "仅超标(NG)"
        };

        [ObservableProperty]
        private string _selectedExportMode = "双表(全部+仅超标)";

        [ObservableProperty]
        private bool _isExporting;

        [ObservableProperty]
        private string _exportStatusText = "";

        [ObservableProperty]
        private string _lastExportedFilePath = "";

        partial void OnLastExportedFilePathChanged(string value)
        {
            OnPropertyChanged(nameof(HasExportedFile));
        }

        public bool HasExportedFile => !string.IsNullOrWhiteSpace(LastExportedFilePath) && File.Exists(LastExportedFilePath);

        // 请求 MainWindow 加载/退出回放及导出 Excel（ViewModel 不直接持有图表控件）
        public event Action<CsvRecordItem>? ReplayRequested;
        public event Action? ReplayCloseRequested;
        public event Func<string, CsvRecordItem?, Task>? ExportExcelRequested;

        private int _scanVersion;

        /// <summary>
        /// 异步刷新数据文件列表（后台线程扫描 + 指纹缓存，切页零卡顿）
        /// </summary>
        [RelayCommand]
        private async Task RefreshCsvRecordsAsync()
        {
            int version = ++_scanVersion;
            var files = await Task.Run(() => CSVApi.ScanDataFiles());
            if (version != _scanVersion) return;

            string playing = ReplayFileName;

            CsvRecords.Clear();
            foreach (var file in files)
            {
                var item = new CsvRecordItem(file);
                item.IsReplayActive = IsCsvReplaying && item.FileName == playing;
                CsvRecords.Add(item);
            }

            if (!IsCsvReplaying)
            {
                StatusMessage = CsvRecords.Count > 0
                    ? $"数据文件 {CsvRecords.Count} 个"
                    : $"{DataDirectory} 下暂无数据文件";
            }

            OnPropertyChanged(nameof(HasCsvRecords));
        }

        [RelayCommand]
        private void LoadCsvRecord(CsvRecordItem? item)
        {
            if (item == null) return;
            SelectedCsvRecord = item;
            ReplayRequested?.Invoke(item);
        }

        [RelayCommand]
        private void CloseCsvReplay()
        {
            ReplayCloseRequested?.Invoke();
        }

        public void OnReplayStarted(CsvRecordItem item)
        {
            IsCsvReplaying = true;
            ReplayFileName = item.FileName;
            ActiveReplayFilePath = item.Info.FilePath;

            foreach (var record in CsvRecords)
            {
                record.IsReplayActive = ReferenceEquals(record, item);
            }

            StatusMessage = $"[回放] {item.FileName}（{item.Info.PointCount} 点，工单 {item.WorkOrder}）";
        }

        public void OnReplayStopped()
        {
            IsCsvReplaying = false;
            ReplayFileName = "";
            ActiveReplayFilePath = "";

            foreach (var record in CsvRecords)
            {
                record.IsReplayActive = false;
            }
        }

        /// <summary>
        /// 同步更新超限统计面板（总数 / OK / NG / 合格率 / 超限点与所在米数明细）
        /// </summary>
        public void UpdateExceedStats(MyLiveChart.ChartStatisticsSnapshot snapshot)
        {
            StatTotalCount = snapshot.TotalCount;
            StatOkCount = snapshot.OkCount;
            StatNgCount = snapshot.NgCount;
            StatPassRateText = snapshot.TotalCount > 0 ? $"{snapshot.PassRate:F1}%" : "--";

            // 仅刷新最新 200 条超限点进 UI 列表，避免上万个 NG 点撑卡界面布局
            ExceedPoints.Clear();
            int start = Math.Max(0, snapshot.ExceedPoints.Count - 200);
            for (int i = snapshot.ExceedPoints.Count - 1; i >= start; i--)
            {
                var p = snapshot.ExceedPoints[i];
                ExceedPoints.Add(new ExceedPointDisplay(p));
            }
            OnPropertyChanged(nameof(HasExceedPoints));
        }

        [RelayCommand]
        private async Task ExportExcelAsync()
        {
            if (!AuthService.Can(Permission.ViewData))
            {
                StatusMessage = "权限提示：请先登录后再导出 Excel";
                ExportStatusText = "请先登录后再导出";
                return;
            }

            if (IsExporting || ExportExcelRequested == null) return;
            IsExporting = true;
            ExportStatusText = "正在生成 Excel...";
            try
            {
                await ExportExcelRequested.Invoke(SelectedExportMode, SelectedCsvRecord);
            }
            finally
            {
                IsExporting = false;
                OnPropertyChanged(nameof(HasExportedFile));
            }
        }

        [RelayCommand]
        private void OpenLastExportedExcel()
        {
            if (!HasExportedFile) return;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = LastExportedFilePath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                StatusMessage = $"打开导出文件失败: {ex.Message}";
            }
        }
    }

    public sealed class ExceedPointDisplay
    {
        public ExceedPointDisplay(MyLiveChart.ExceedPointRecord record)
        {
            Title = $"第{record.Index}点 · {record.Direction}";
            Detail = $"米数 {record.MeterTotal:F3} · 实测 {record.Value:F3} · {record.Time:HH:mm:ss}";
        }

        public string Title { get; }
        public string Detail { get; }
    }

    /// <summary>
    /// 「查看数据」页的单个文件行
    /// </summary>
    public partial class CsvRecordItem : ObservableObject
    {
        public CSVApi.CsvRecordInfo Info { get; }

        public CsvRecordItem(CSVApi.CsvRecordInfo info)
        {
            Info = info;
        }

        public string FileName => Info.FileName;

        public string WorkOrder => string.IsNullOrWhiteSpace(Info.WorkOrder) ? "—" : Info.WorkOrder;

        public string OperatorName => string.IsNullOrWhiteSpace(Info.OperatorName) ? "—" : Info.OperatorName;

        public string Summary
        {
            get
            {
                string state = Info.IsLocked ? "被占用"
                             : Info.IsCorrupted ? "无有效数据"
                             : $"{Info.PointCount} 点";
                return $"{WorkOrder} · {OperatorName} · {state} · {Info.LastWriteTime:MM-dd HH:mm}";
            }
        }

        [ObservableProperty]
        private bool _isReplayActive;
    }
}
