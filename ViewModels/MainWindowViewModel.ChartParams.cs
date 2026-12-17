using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 图表绘参“保存并确认”前的完整修改方案快照。
    /// 界面层据此弹出保护确认框，确认后原样交回 ViewModel 应用，避免确认期间重复计算或值漂移。
    /// </summary>
    public sealed record ChartParamsSavePlan
    {
        public bool HasChanges { get; init; }
        public bool TitleChanged { get; init; }
        public bool YUnitChanged { get; init; }
        public bool YRangeMaxChanged { get; init; }
        public bool UpperLimitChanged { get; init; }
        public bool StandardValueChanged { get; init; }
        public bool LowerLimitChanged { get; init; }
        public bool ThresholdGroupChanged { get; init; }
        public bool LimitAutoSendRelevantChanged { get; init; }

        public string ChartTitle { get; init; } = "";
        public string YUnit { get; init; } = "";
        public double YRangeMax { get; init; }
        public double UpperLimit { get; init; }
        public double StandardValue { get; init; }
        public double LowerLimit { get; init; }

        public string OldChartTitle { get; init; } = "";
        public string OldYUnit { get; init; } = "";
        public double OldYRangeMax { get; init; }
        public double OldUpperLimit { get; init; }
        public double OldStandardValue { get; init; }
        public double OldLowerLimit { get; init; }

        public string CsvPath { get; init; } = "";
        public bool CsvFileExists { get; init; }
        public string ConfirmationMessage { get; init; } = "";
    }

    /// <summary>
    /// 主界面 ViewModel 的“图表绘参”编辑与保存保护分区（partial）。
    /// 输入框只修改草稿，不直接触碰图表/CSV/配置；必须点击保存并通过校验与二次确认后才整体生效。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // ========== 页面草稿字段（与生效属性隔离） ==========
        [ObservableProperty]
        private string _chartTitleDraft = "网线";

        [ObservableProperty]
        private string _yUnitDraft = "mm";

        [ObservableProperty]
        private string _yRangeMaxDraft = "300";

        [ObservableProperty]
        private string _upperLimitDraft = "250";

        [ObservableProperty]
        private string _standardValueDraft = "150";

        [ObservableProperty]
        private string _lowerLimitDraft = "50";

        // ========== 页面状态与提示 ==========

        // 已通过「保存」弹出确认框但尚未确认的修改方案
        private ChartParamsSavePlan? _pendingChartParamsPlan;

        // 应用图表绘参批次时暂缓逐字段触发自动下发，整批应用完成后只下发一次
        private bool _isApplyingChartParams;

        // 界面层订阅：显示保存保护确认框
        public event Action? OnSaveChartParamsRequested;

        public ChartParamsSavePlan? PendingChartParamsPlan => _pendingChartParamsPlan;

        // ========== 草稿差异与权限状态 ==========

        private bool IsTitleDraftChanged()
            => !string.Equals((ChartTitleDraft ?? "").Trim(), (ChartTitle ?? "").Trim(), StringComparison.Ordinal);

        private bool IsThresholdDraftChanged()
            => !string.Equals((YUnitDraft ?? "").Trim(), (YUnit ?? "").Trim(), StringComparison.Ordinal)
               || IsNumericDraftChanged(YRangeMaxDraft, YRangeMax)
               || IsNumericDraftChanged(UpperLimitDraft, UpperLimit)
               || IsNumericDraftChanged(StandardValueDraft, StandardValue)
               || IsNumericDraftChanged(LowerLimitDraft, LowerLimit);

        public bool HasChartParamsChanges => IsTitleDraftChanged() || IsThresholdDraftChanged();

        public bool CanResetChartParams => HasChartParamsChanges;

        public bool CanSaveChartParams
        {
            get
            {
                bool titleChanged = IsTitleDraftChanged();
                bool thresholdChanged = IsThresholdDraftChanged();
                if (!titleChanged && !thresholdChanged) return false;
                if (titleChanged && !AuthService.Can(Permission.EditWorkOrder)) return false;
                if (thresholdChanged && !AuthService.Can(Permission.EditThreshold)) return false;
                return true;
            }
        }

        private void NotifyChartParamsComputedChanged()
        {
            OnPropertyChanged(nameof(HasChartParamsChanges));
            OnPropertyChanged(nameof(CanResetChartParams));
            OnPropertyChanged(nameof(CanSaveChartParams));
        }

        // ========== 草稿变化通知 ==========

        partial void OnChartTitleDraftChanged(string value) => OnChartParamsDraftChanged();
        partial void OnYUnitDraftChanged(string value) => OnChartParamsDraftChanged();
        partial void OnYRangeMaxDraftChanged(string value) => OnChartParamsDraftChanged();
        partial void OnUpperLimitDraftChanged(string value) => OnChartParamsDraftChanged();
        partial void OnStandardValueDraftChanged(string value) => OnChartParamsDraftChanged();
        partial void OnLowerLimitDraftChanged(string value) => OnChartParamsDraftChanged();

        private void OnChartParamsDraftChanged()
        {
            _pendingChartParamsPlan = null;
            NotifyChartParamsComputedChanged();
        }

        // ========== 生效属性变化时同步草稿（方案切换/新建/外部更新） ==========

        partial void OnChartTitleChanged(string value)
        {
            ChartTitleDraft = value ?? "";
            NotifyChartParamsComputedChanged();
        }

        partial void OnYUnitChanged(string value)
        {
            YUnitDraft = value ?? "";
            NotifyChartParamsComputedChanged();
        }

        partial void OnYRangeMaxChanged(double value)
        {
            YRangeMaxDraft = FormatChartParamNumber(value);
            NotifyChartParamsComputedChanged();
        }

        partial void OnUpperLimitChanged(double value)
        {
            UpperLimitDraft = FormatChartParamNumber(value);
            NotifyChartParamsComputedChanged();
        }

        partial void OnStandardValueChanged(double value)
        {
            StandardValueDraft = FormatChartParamNumber(value);
            NotifyChartParamsComputedChanged();
        }

        partial void OnLowerLimitChanged(double value)
        {
            LowerLimitDraft = FormatChartParamNumber(value);
            NotifyChartParamsComputedChanged();
        }

        /// <summary>
        /// 把输入框草稿重置为当前已生效参数（不改动生效值）。
        /// </summary>
        private void SyncChartParamsDrafts()
        {
            ChartTitleDraft = ChartTitle ?? "";
            YUnitDraft = YUnit ?? "";
            YRangeMaxDraft = FormatChartParamNumber(YRangeMax);
            UpperLimitDraft = FormatChartParamNumber(UpperLimit);
            StandardValueDraft = FormatChartParamNumber(StandardValue);
            LowerLimitDraft = FormatChartParamNumber(LowerLimit);
            NotifyChartParamsComputedChanged();
        }

        /// <summary>
        /// 方案参数整体应用（启动/新建/切换方案）后，草稿同步为新方案的已生效值。
        /// </summary>
        private void ResetChartParamsDraftState()
        {
            _pendingChartParamsPlan = null;
            SyncChartParamsDrafts();
            NotifyChartParamsComputedChanged();
        }

        // ========== 保存 / 取消命令 ==========

        /// <summary>
        /// 图表绘参页「保存」：先做权限与数值校验，再请求界面层弹出保护确认框；此时尚未应用。
        /// </summary>
        [RelayCommand]
        private void SaveChartParams()
        {
            if (_pendingChartParamsPlan != null) return;

            if (!TryBuildChartParamsSavePlan(out ChartParamsSavePlan plan, out string error))
            {
                StatusMessage = $"图表绘参保存已拦截：{error}";
                LogService.Warn($"图表绘参保存校验失败：{error}");
                return;
            }

            if (!plan.HasChanges)
            {
                StatusMessage = "图表绘参未修改，无需保存";
                return;
            }

            _pendingChartParamsPlan = plan;
            OnSaveChartParamsRequested?.Invoke();
        }

        /// <summary>
        /// 图表绘参页「取消」：丢弃输入框草稿，恢复为当前已生效参数。
        /// </summary>
        [RelayCommand]
        private void ResetChartParams()
        {
            _pendingChartParamsPlan = null;
            SyncChartParamsDrafts();
            StatusMessage = "已取消图表绘参修改，当前生效参数保持不变";
            LogService.Info("图表绘参：已取消未保存修改");
            NotifyChartParamsComputedChanged();
        }

        /// <summary>
        /// 界面层取消保存确认：不应用任何修改，保留输入框内容便于继续修改或点击取消。
        /// </summary>
        public void CancelPendingChartParamsSave()
        {
            if (_pendingChartParamsPlan == null) return;
            _pendingChartParamsPlan = null;
            StatusMessage = "已取消保存图表绘参，当前生效参数保持不变";
            LogService.Info("图表绘参：用户取消保存确认");
        }

        /// <summary>
        /// 界面层确认保存后应用整批图表绘参修改。
        /// </summary>
        public bool ApplyChartParams(ChartParamsSavePlan plan, out string error)
        {
            error = "";
            if (plan == null || !ReferenceEquals(_pendingChartParamsPlan, plan))
            {
                return FailApply("待确认的图表绘参修改已失效，请重新点击【保存】", out error);
            }

            _pendingChartParamsPlan = null;

            // 防止确认框打开期间参数被方案切换等其他操作改写
            if (!string.Equals((ChartTitle ?? "").Trim(), plan.OldChartTitle, StringComparison.Ordinal)
                || !string.Equals((YUnit ?? "").Trim(), plan.OldYUnit, StringComparison.Ordinal)
                || YRangeMax != plan.OldYRangeMax
                || UpperLimit != plan.OldUpperLimit
                || StandardValue != plan.OldStandardValue
                || LowerLimit != plan.OldLowerLimit)
            {
                ResetChartParamsDraftState();
                return FailApply("确认保存期间参数已被其他操作修改，请重新点击【保存】", out error);
            }

            if (plan.TitleChanged && !AuthService.Can(Permission.EditWorkOrder))
            {
                return FailApply("当前账号无修改工单号权限，保存已拦截", out error);
            }
            if (plan.ThresholdGroupChanged && !AuthService.Can(Permission.EditThreshold))
            {
                return FailApply("当前账号无修改图表阈值/量程权限，保存已拦截", out error);
            }

            _isApplyingChartParams = true;
            try
            {
                if (plan.TitleChanged)
                {
                    ChartTitle = plan.ChartTitle;
                }
                if (plan.YUnitChanged)
                {
                    YUnit = plan.YUnit;
                }
                if (plan.YRangeMaxChanged)
                {
                    YRangeMax = plan.YRangeMax;
                }
                if (plan.UpperLimitChanged)
                {
                    UpperLimit = plan.UpperLimit;
                }
                if (plan.StandardValueChanged)
                {
                    StandardValue = plan.StandardValue;
                }
                if (plan.LowerLimitChanged)
                {
                    LowerLimit = plan.LowerLimit;
                }
            }
            finally
            {
                _isApplyingChartParams = false;
            }

            // 整批参数已全部生效，统一写一次配置（避免逐字段各写一次）
            SaveCurrentConfig();

            SyncChartParamsDrafts();
            NotifyChartParamsComputedChanged();

            if (plan.TitleChanged)
            {
                StatusMessage = plan.CsvFileExists
                    ? $"图表绘参已保存：工单号[{plan.ChartTitle}]，后续数据继续写入已有文件 {Path.GetFileName(plan.CsvPath)}"
                    : $"图表绘参已保存：工单号[{plan.ChartTitle}]，后续数据将写入新文件 {Path.GetFileName(plan.CsvPath)}";
                LogService.Info($"图表绘参保存：工单号[{plan.OldChartTitle}] -> [{plan.ChartTitle}]，CSV={plan.CsvPath}（{(plan.CsvFileExists ? "续写已有" : "将新建")}）");
            }
            else
            {
                StatusMessage = "图表绘参已保存并应用到图表";
                LogService.Info($"图表绘参保存：单位[{plan.YUnit}] 量程[{plan.YRangeMax}] 上限[{plan.UpperLimit}] 标准[{plan.StandardValue}] 下限[{plan.LowerLimit}]");
            }

            if (plan.LimitAutoSendRelevantChanged && AutoSendLimitsOnChange && IsCommActive)
            {
                LogService.Info("图表绘参保存：阈值变更自动下发已开启，自动下发新的上下限");
                _ = SendVisionLimitsAsync();
            }

            return true;
        }

        private bool FailApply(string message, out string error)
        {
            error = message;
            StatusMessage = $"图表绘参保存失败：{message}";
            LogService.Warn($"图表绘参保存被拦截：{message}");
            return false;
        }

        // ========== 校验与确认文案生成 ==========

        private static string FormatChartParamNumber(double value)
            => value.ToString("G15", CultureInfo.InvariantCulture);

        private static bool TryParseChartParamNumber(string? text, out double value)
        {
            string trimmed = (text ?? "").Trim();
            value = 0;
            if (string.IsNullOrWhiteSpace(trimmed)) return false;

            bool parsed = double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                          || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
            if (!parsed || !double.IsFinite(value))
            {
                value = 0;
                return false;
            }
            return true;
        }

        private static bool IsNumericDraftChanged(string? draft, double current)
        {
            if (TryParseChartParamNumber(draft, out double parsed))
            {
                return parsed != current;
            }
            // 空值或非法输入也算待处理修改，允许点击保存查看明确校验提示
            return true;
        }

        private bool TryBuildChartParamsSavePlan(out ChartParamsSavePlan plan, out string error)
        {
            plan = new ChartParamsSavePlan();
            error = "";

            string title = (ChartTitleDraft ?? "").Trim();
            string unit = (YUnitDraft ?? "").Trim();

            if (string.IsNullOrWhiteSpace(title))
            {
                error = "工单号不能为空，请输入有效的工单名称";
                return false;
            }
            if (string.IsNullOrWhiteSpace(unit))
            {
                error = "Y 轴单位不能为空，请输入单位（例如 mm）";
                return false;
            }
            if (!TryParseChartParamNumber(YRangeMaxDraft, out double yRangeMax))
            {
                error = $"量程上限必须为有效数字（当前输入：{YRangeMaxDraft}）";
                return false;
            }
            if (!TryParseChartParamNumber(UpperLimitDraft, out double upperLimit))
            {
                error = $"上限阈值必须为有效数字（当前输入：{UpperLimitDraft}）";
                return false;
            }
            if (!TryParseChartParamNumber(StandardValueDraft, out double standardValue))
            {
                error = $"标准值必须为有效数字（当前输入：{StandardValueDraft}）";
                return false;
            }
            if (!TryParseChartParamNumber(LowerLimitDraft, out double lowerLimit))
            {
                error = $"下限阈值必须为有效数字（当前输入：{LowerLimitDraft}）";
                return false;
            }

            if (yRangeMax <= 0)
            {
                error = "量程上限必须大于 0";
                return false;
            }
            if (upperLimit <= lowerLimit)
            {
                error = $"上限阈值（{FormatChartParamNumber(upperLimit)}）必须大于下限阈值（{FormatChartParamNumber(lowerLimit)}）";
                return false;
            }
            if (standardValue < lowerLimit || standardValue > upperLimit)
            {
                error = $"标准值（{FormatChartParamNumber(standardValue)}）必须位于下限阈值（{FormatChartParamNumber(lowerLimit)}）与上限阈值（{FormatChartParamNumber(upperLimit)}）之间";
                return false;
            }
            if (yRangeMax < upperLimit)
            {
                error = $"量程上限（{FormatChartParamNumber(yRangeMax)}）不能小于上限阈值（{FormatChartParamNumber(upperLimit)}）";
                return false;
            }

            string oldTitle = (ChartTitle ?? "").Trim();
            string oldUnit = (YUnit ?? "").Trim();

            bool titleChanged = !string.Equals(title, oldTitle, StringComparison.Ordinal);
            bool unitChanged = !string.Equals(unit, oldUnit, StringComparison.Ordinal);
            bool rangeChanged = yRangeMax != YRangeMax;
            bool upperChanged = upperLimit != UpperLimit;
            bool standardChanged = standardValue != StandardValue;
            bool lowerChanged = lowerLimit != LowerLimit;
            bool thresholdGroupChanged = unitChanged || rangeChanged || upperChanged || standardChanged || lowerChanged;
            bool hasChanges = titleChanged || thresholdGroupChanged;

            if (hasChanges)
            {
                if (titleChanged && !AuthService.Can(Permission.EditWorkOrder))
                {
                    error = "当前账号无修改工单号权限，保存已拦截";
                    return false;
                }
                if (thresholdGroupChanged && !AuthService.Can(Permission.EditThreshold))
                {
                    error = "当前账号无修改图表阈值/量程权限，保存已拦截";
                    return false;
                }
            }

            string csvPath = "";
            bool csvExists = false;
            if (titleChanged)
            {
                csvPath = CSVApi.GetDailyCsvPath(title);
                csvExists = File.Exists(csvPath);
            }

            string confirmation = hasChanges
                ? BuildChartParamsConfirmation(titleChanged, unitChanged, rangeChanged, upperChanged,
                    standardChanged, lowerChanged, oldTitle, title, oldUnit, unit,
                    yRangeMax, upperLimit, standardValue, lowerLimit, csvPath, csvExists)
                : "";

            plan = new ChartParamsSavePlan
            {
                HasChanges = hasChanges,
                TitleChanged = titleChanged,
                YUnitChanged = unitChanged,
                YRangeMaxChanged = rangeChanged,
                UpperLimitChanged = upperChanged,
                StandardValueChanged = standardChanged,
                LowerLimitChanged = lowerChanged,
                ThresholdGroupChanged = thresholdGroupChanged,
                LimitAutoSendRelevantChanged = upperChanged || lowerChanged,
                ChartTitle = title,
                YUnit = unit,
                YRangeMax = yRangeMax,
                UpperLimit = upperLimit,
                StandardValue = standardValue,
                LowerLimit = lowerLimit,
                OldChartTitle = oldTitle,
                OldYUnit = oldUnit,
                OldYRangeMax = YRangeMax,
                OldUpperLimit = UpperLimit,
                OldStandardValue = StandardValue,
                OldLowerLimit = LowerLimit,
                CsvPath = csvPath,
                CsvFileExists = csvExists,
                ConfirmationMessage = confirmation
            };
            return true;
        }

        private string BuildChartParamsConfirmation(
            bool titleChanged, bool unitChanged, bool rangeChanged, bool upperChanged,
            bool standardChanged, bool lowerChanged,
            string oldTitle, string title, string oldUnit, string unit,
            double yRangeMax, double upperLimit, double standardValue, double lowerLimit,
            string csvPath, bool csvExists)
        {
            var sb = new StringBuilder();
            sb.Append("即将保存以下图表绘参修改：");

            if (titleChanged) sb.Append($"\n  • 工单号：{oldTitle} → {title}");
            if (unitChanged) sb.Append($"\n  • Y 轴单位：{oldUnit} → {unit}");
            if (rangeChanged) sb.Append($"\n  • 量程上限：{FormatChartParamNumber(YRangeMax)} → {FormatChartParamNumber(yRangeMax)}");
            if (upperChanged) sb.Append($"\n  • 上限阈值：{FormatChartParamNumber(UpperLimit)} → {FormatChartParamNumber(upperLimit)}");
            if (standardChanged) sb.Append($"\n  • 标准值：{FormatChartParamNumber(StandardValue)} → {FormatChartParamNumber(standardValue)}");
            if (lowerChanged) sb.Append($"\n  • 下限阈值：{FormatChartParamNumber(LowerLimit)} → {FormatChartParamNumber(lowerLimit)}");

            if (titleChanged)
            {
                sb.Append("\n\n【CSV 保护提示】工单号已变更！");
                if (csvExists)
                {
                    sb.Append($"\n后续采集数据将继续追加到已有 CSV 文件：\n{csvPath}\n旧工单 CSV 不会被修改，请确认没有误增或误删字符。");
                }
                else
                {
                    sb.Append($"\n后续采集数据将写入新的 CSV 文件：\n{csvPath}\n该文件当前不存在，将在收到下一批数据时自动创建；旧工单 CSV 不会被修改。");
                }

                if (IsCommActive)
                {
                    sb.Append("\n当前通讯正在运行：确认保存后下一批数据就会按新工单存盘，请务必核对工单号是否正确。");
                }
            }

            if ((upperChanged || lowerChanged) && AutoSendLimitsOnChange && IsCommActive)
            {
                sb.Append("\n\n提示：阈值变更自动下发已开启，保存后将自动向设备下发新的上下限。");
            }

            sb.Append("\n\n未确认保存前，图表显示与 CSV 存盘仍使用原参数。是否确认保存并应用？");
            return sb.ToString();
        }
    }
}
