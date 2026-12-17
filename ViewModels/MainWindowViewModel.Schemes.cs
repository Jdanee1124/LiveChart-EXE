using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.IO;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的“文件/方案”分区（partial）
    /// 负责当前方案指针、未保存标记、新建/切换/保存/另存业务状态，以及向界面层请求弹窗的事件。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 当前方案文件名（只存文件名，实际目录由 SchemeService 管理）
        [ObservableProperty]
        private string _currentSchemeFile = "";

        // 当前方案名称（空字符串表示未命名方案）
        [ObservableProperty]
        private string _currentSchemeName = "";

        // 当前方案是否有未保存修改（顶部菜单栏方案指示器圆点绑定此字段）
        [ObservableProperty]
        private bool _schemeDirty = false;

        // 是否已经绑定到磁盘上的命名方案
        public bool HasCurrentScheme => !string.IsNullOrWhiteSpace(CurrentSchemeFile);

        // 顶部指示器显示的方案名称（未命名时显示“未命名方案”）
        public string SchemeDisplayName => string.IsNullOrWhiteSpace(CurrentSchemeName) ? "未命名方案" : CurrentSchemeName;

        // 顶部菜单栏右侧方案指示文字：“方案：XXX”
        public string SchemeIndicatorText => $"方案：{SchemeDisplayName}";

        // 方案指示器悬停提示
        public string SchemeIndicatorToolTip
        {
            get
            {
                if (!HasCurrentScheme)
                {
                    return SchemeDirty
                        ? "当前为未保存的新方案，可通过「另存」命名保存"
                        : "当前未命名方案；修改参数后可另存为方案";
                }

                string state = SchemeDirty ? "有未保存修改" : "已保存";
                return $"{CurrentSchemeName}（{CurrentSchemeFile}，{state}）";
            }
        }

        // 以下事件由 MainWindow 订阅并负责弹出对应对话框
        public event Action? OnNewSchemeRequested;
        public event Action? OnSwitchSchemeRequested;
        public event Action? OnSaveAsSchemeRequested;

        partial void OnCurrentSchemeFileChanged(string value)
        {
            OnPropertyChanged(nameof(HasCurrentScheme));
            OnPropertyChanged(nameof(SchemeIndicatorToolTip));
        }

        partial void OnCurrentSchemeNameChanged(string value)
        {
            OnPropertyChanged(nameof(SchemeDisplayName));
            OnPropertyChanged(nameof(SchemeIndicatorText));
            OnPropertyChanged(nameof(SchemeIndicatorToolTip));
        }

        partial void OnSchemeDirtyChanged(bool value)
        {
            OnPropertyChanged(nameof(SchemeIndicatorToolTip));
        }

        /// <summary>
        /// 文件菜单/快捷键「新建」：请求界面层执行未保存确认、断开确认后重置参数
        /// </summary>
        [RelayCommand]
        public void NewScheme()
        {
            OnNewSchemeRequested?.Invoke();
        }

        /// <summary>
        /// 文件菜单/快捷键「切换」：请求界面层选择方案并确认断开通讯
        /// </summary>
        [RelayCommand]
        public void SwitchScheme()
        {
            OnSwitchSchemeRequested?.Invoke();
        }

        /// <summary>
        /// 文件菜单/快捷键「保存」：有当前方案则直接覆盖；没有当前方案则转到另存
        /// </summary>
        [RelayCommand]
        public void SaveScheme()
        {
            if (!HasCurrentScheme)
            {
                OnSaveAsSchemeRequested?.Invoke();
                return;
            }

            if (!TrySaveCurrentScheme(out string error))
            {
                StatusMessage = $"保存方案失败：{error}";
                LogService.Error($"方案保存失败：{error}");
                return;
            }

            StatusMessage = $"方案已保存：{CurrentSchemeName}";
            LogService.Info($"方案保存：{CurrentSchemeName}（{CurrentSchemeFile}）");
        }

        /// <summary>
        /// 文件菜单/快捷键「另存」：请求界面层输入名称与说明
        /// </summary>
        [RelayCommand]
        public void SaveAsScheme()
        {
            OnSaveAsSchemeRequested?.Invoke();
        }

        /// <summary>
        /// 覆盖保存当前已命名方案（保留原说明与创建时间）
        /// </summary>
        public bool TrySaveCurrentScheme(out string error)
        {
            error = "";
            if (!HasCurrentScheme || string.IsNullOrWhiteSpace(CurrentSchemeName))
            {
                error = "当前没有已命名方案，请使用另存";
                return false;
            }

            SchemeConfig config = BuildSchemeConfig();
            if (!SchemeService.TrySave(CurrentSchemeFile, CurrentSchemeName, null, config, GetSchemeOperator(), out _, out error))
            {
                return false;
            }

            SchemeDirty = false;
            SaveCurrentConfig();
            return true;
        }

        /// <summary>
        /// 另存为新命名方案，成功后把当前方案指针切换到新文件
        /// </summary>
        public bool TrySaveSchemeAs(string schemeName, string description, out string error)
        {
            error = "";
            string trimmedName = (schemeName ?? "").Trim();

            if (!SchemeService.TryBuildFileName(trimmedName, out string fileName, out error))
            {
                return false;
            }

            SchemeConfig config = BuildSchemeConfig();
            string? normalizedDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
            if (!SchemeService.TrySave(fileName, trimmedName, normalizedDescription, config, GetSchemeOperator(), out SchemeDocument? saved, out error))
            {
                return false;
            }

            CurrentSchemeFile = fileName;
            CurrentSchemeName = saved?.Name ?? trimmedName;
            SchemeDirty = false;
            SaveCurrentConfig();

            StatusMessage = $"方案已另存：{CurrentSchemeName}（产品/工单：{ChartTitle}）";
            LogService.Info($"方案另存：{CurrentSchemeName} -> {fileName}，产品/工单[{ChartTitle}]");
            return true;
        }

        /// <summary>
        /// 新建方案：只重置方案四组参数，保留登录、主题、封屏与图表数据。
        /// 调用前界面层已完成未保存确认与通讯断开确认。
        /// </summary>
        public void ResetToNewScheme()
        {
            // 以 new AppConfig() 作为四组参数默认值来源；ApplySchemeConfig 只应用方案子集
            ApplySchemeConfig(new AppConfig());

            CurrentSchemeFile = "";
            CurrentSchemeName = "";
            SchemeDirty = true;
            SaveCurrentConfig();

            StatusMessage = "已新建方案：通讯连接/通讯内容/图表绘参/工具已恢复默认，可另存命名";
            LogService.Info("方案：新建并重置四组参数（保留登录、主题、封屏与图表数据）");
        }

        /// <summary>
        /// 应用磁盘上读取到的方案并更新当前方案指针（调用前界面层已确认断开通讯）
        /// </summary>
        public bool LoadScheme(string fileName, SchemeDocument document, out string error)
        {
            error = "";
            if (!SchemeService.IsValidSchemeFileName(fileName))
            {
                error = "方案文件名无效";
                return false;
            }
            if (document?.Config == null)
            {
                error = "方案内容为空";
                return false;
            }

            ApplySchemeConfig(document.Config);

            CurrentSchemeFile = fileName;
            CurrentSchemeName = document.Name ?? "";
            SchemeDirty = false;
            SaveCurrentConfig();

            StatusMessage = $"已切换方案：{SchemeDisplayName}（产品/工单：{ChartTitle}）";
            LogService.Info($"方案切换：{SchemeDisplayName}（{fileName}），产品/工单[{ChartTitle}]");
            return true;
        }

        /// <summary>
        /// 当前主通讯或 PLC 是否仍在运行（切换/新建前需要二次确认并停止）
        /// </summary>
        public bool HasActiveCommunication => IsCommActive || IsPlcConnected || IsPlcPolling;

        /// <summary>
        /// 切换/新建方案前停止主通讯与 PLC（含 PLC 轮询），应用方案后不自动重连
        /// </summary>
        public void StopCommunicationsForSchemeChange()
        {
            StopAllCommunications();
            StopPlcConnection();
            _plcLastAttemptFailed = false;
            RaisePlcUiChanged();
            UpdateCommButtonAndBadge();

            StatusMessage = "已断开主通讯与 PLC，准备应用方案";
            LogService.Info("方案操作：已按要求停止主通讯与 PLC 连接");
        }

        /// <summary>
        /// 启动时从 config.json 恢复当前方案指针；若文件被删除则降级为待另存的未命名方案。
        /// </summary>
        private void RestoreSchemePointer(AppConfig cfg)
        {
            string file = cfg.CurrentSchemeFile ?? "";
            string name = cfg.CurrentSchemeName ?? "";
            bool dirty = cfg.SchemeDirty;

            if (!string.IsNullOrWhiteSpace(file))
            {
                if (SchemeService.Exists(file))
                {
                    CurrentSchemeFile = file;
                    CurrentSchemeName = string.IsNullOrWhiteSpace(name)
                        ? Path.GetFileNameWithoutExtension(file)
                        : name;
                    SchemeDirty = dirty;
                    return;
                }

                LogService.Warn($"方案指针失效：{file} 不存在，当前转为未命名方案");
                CurrentSchemeFile = "";
                CurrentSchemeName = "";
                SchemeDirty = true;
                return;
            }

            CurrentSchemeFile = "";
            CurrentSchemeName = "";
            SchemeDirty = dirty;
        }

        private static string GetSchemeOperator()
        {
            return AuthService.IsLoggedIn
                ? $"{AuthService.CurrentUser}（{AuthService.CurrentRoleName}）"
                : "未登录";
        }
    }
}
