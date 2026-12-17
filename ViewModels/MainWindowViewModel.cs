using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using LineChart.Services;
using System;
using System.Linq;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面业务逻辑控制器（VM 总入口 / 核心配方与状态）
    /// 为避免单文件膨胀，按职责拆分为多个 partial 文件，编译后仍是同一个类：
    /// - MainWindowViewModel.cs                核心参数、配置持久化、指标统计
    /// - MainWindowViewModel.Communication.cs  通信模式、启停与数据汇聚
    /// - MainWindowViewModel.ChartView.cs      图表视图操作（复位/清空/跟随/聚焦/截图）
    /// - MainWindowViewModel.SystemSettings.cs 主题、单应用模式、运行日志
    /// - MainWindowViewModel.Login.cs          操作员/管理员登录登出
    /// - MainWindowViewModel.ChartParams.cs    图表绘参草稿编辑、校验与保存保护
    /// - MainWindowViewModel.DataCommands.cs   查看数据 / 打开目录
    /// </summary>
    public partial class MainWindowViewModel : ViewModelBase
    {
        // ========== 1. 线缆规格与质量公差 ==========

        // 当前检测的线缆规格名称（默认“网线”，对应按天存盘的 CSV 文件名）
        [ObservableProperty]
        private string _chartTitle = "网线";

        // Y 轴物理测量单位（默认“mm”，在左上角与右下角数值后展示）
        [ObservableProperty]
        private string _yUnit = "mm";

        // 固定量程模式下的 Y 轴刻度最大值（默认 300.0）
        [ObservableProperty]
        private double _yRangeMax = 300.0;

        // 上限超差报警红线阈值（默认 250.0）
        [ObservableProperty]
        private double _upperLimit = 250.0;

        // 下限超差报警红线阈值（默认 50.0）
        [ObservableProperty]
        private double _lowerLimit = 50.0;

        // 工艺标准参考中位线（默认 150.0，绿色辅助线）
        [ObservableProperty]
        private double _standardValue = 150.0;

        // ========== 2. 状态反馈与指标统计 ==========

        // 窗口左下角常驻状态消息（提供保姆级操作提示与故障说明）
        [ObservableProperty]
        private string _statusMessage = "服务就绪，点击【启动服务】等待客户端连接";

        // 右下角统计栏：最新一次测量值文本（如 "30.123 mm"）
        [ObservableProperty]
        private string _latestValueText = "--";

        // 右下角统计栏：全天累计平均值文本（如 "30.005 mm"）
        [ObservableProperty]
        private string _averageValueText = "--";

        // 右下角统计栏：全天累计测量点总数计数（如 1024）
        [ObservableProperty]
        private int _totalPoints = 0;

        // ========== 3. 初始化保护标记 ==========

        // 在软件刚开机从 JSON 加载参数时设为 true，防止开机瞬间触发重复存盘与伪操作日志
        private bool _isInitializing = false;

        // 配置延迟保存计时器（一次性触发，参数变化时重新计时）：
        // 停止输入 600 毫秒后才写一次 config.json，避免每敲一个字符就完整重写一次配置文件
        private readonly DispatcherTimer _configSaveTimer;

        // 程序退出收尾是否已执行（重复调用只生效一次）
        private bool _isShutdown;

        /// <summary>
        /// ViewModel 构造函数：开机流水线配置
        /// </summary>
        public MainWindowViewModel()
        {
            // 0. 初始化配置延迟保存计时器（必须在挂载属性监听之前完成）
            //    定时器在第一次触发时立即停止（见 OnConfigSaveTimerTick），因此实际只触发一次
            _configSaveTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(600),
                DispatcherPriority.Background,
                OnConfigSaveTimerTick);

            // 1. 物理探测本机存在的串口硬件，填充下拉列表
            RefreshSerialPortsList();

            // 2. 从本地 config.json 读取上次关机时记忆的参数
            LoadSavedConfig();

            // 3. 根据当前模式初始化启停按钮文字和指示灯颜色
            UpdateCommButtonAndBadge();

            // 4. 还原上次选择的深色 / 浅色主题
            ApplyTheme(ThemeName);

            // 5. 挂载属性变化自动存档监听：任何参数被修改，自动触发持久化
            this.PropertyChanged += OnSettingPropertyChanged;

            // 6. 记录本次启动的关键配方信息，便于现场追溯
            LogService.Info($"参数已载入：工单[{ChartTitle}] 单位[{YUnit}] 通信[{SelectedCommType}] " +
                            $"上限[{UpperLimit:F3}] 标准[{StandardValue:F3}] 下限[{LowerLimit:F3}] 主题[{ThemeName}]");
        }

        /// <summary>
        /// 从磁盘 config.json 读取配方参数并覆盖内存属性
        /// </summary>
        private void LoadSavedConfig()
        {
            var cfg = ConfigService.Load();
            ApplyConfig(cfg);
            RestoreSchemePointer(cfg);
        }

        /// <summary>
        /// 将完整运行配置（方案参数 + 主题/封屏）应用到内存属性。
        /// 初始化期间跳过自动存盘与方案脏标记，避免加载过程反过来覆盖磁盘文件。
        /// </summary>
        private void ApplyConfig(AppConfig cfg)
        {
            bool previousInitializing = _isInitializing;
            _isInitializing = true;
            try
            {
                ApplySchemeConfigCore(cfg);

                // 还原上次选择的界面主题
                if (cfg.Theme is "Dark" or "Light") ThemeName = cfg.Theme;

                // 还原单应用模式与“启动即封屏”开关（窗口打开后由 MainWindow 负责真正启用）
                IsKioskMode = cfg.SingleAppMode;
                KioskOnStartup = cfg.KioskOnStartup;
            }
            finally
            {
                _isInitializing = previousInitializing;
            }
        }

        /// <summary>
        /// 将方案四组参数（通讯连接、通讯内容、图表绘参、工具唤起）应用到内存属性。
        /// 登录、主题、封屏与图表数据不在方案范围内，因此此方法不会触碰这些状态。
        /// </summary>
        private void ApplySchemeConfig(SchemeConfig cfg)
        {
            bool previousInitializing = _isInitializing;
            _isInitializing = true;
            try
            {
                ApplySchemeConfigCore(cfg);
            }
            finally
            {
                _isInitializing = previousInitializing;
            }
        }

        /// <summary>
        /// 方案参数统一应用核心：所有字段都按方案值落地，非法/缺失字段回退到安全默认值。
        /// 调用方必须已设置 _isInitializing 保护标记。
        /// </summary>
        private void ApplySchemeConfigCore(SchemeConfig cfg)
        {
            // ========== 图表绘参 ==========
            ChartTitle = string.IsNullOrWhiteSpace(cfg.ChartTitle) ? "网线" : cfg.ChartTitle;
            YUnit = string.IsNullOrWhiteSpace(cfg.YUnit) ? "mm" : cfg.YUnit;
            YRangeMax = cfg.YRangeMax > 0 ? cfg.YRangeMax : 300.0;
            UpperLimit = cfg.UpperLimit;
            StandardValue = cfg.StandardValue;
            LowerLimit = cfg.LowerLimit;

            // ========== 通讯连接：主通讯 ==========
            SelectedCommType = !string.IsNullOrWhiteSpace(cfg.SelectedCommType) && CommTypes.Contains(cfg.SelectedCommType)
                ? cfg.SelectedCommType
                : CommTypes[0];

            ServerIp = string.IsNullOrWhiteSpace(cfg.ServerIp) ? "127.0.0.1" : cfg.ServerIp;
            ServerPort = cfg.ServerPort is >= 1 and <= 65535 ? cfg.ServerPort : 3000;

            ClientTargetIp = string.IsNullOrWhiteSpace(cfg.ClientTargetIp) ? "127.0.0.1" : cfg.ClientTargetIp;
            ClientTargetPort = cfg.ClientTargetPort is >= 1 and <= 65535 ? cfg.ClientTargetPort : 3000;

            SelectedSerialPort = string.IsNullOrWhiteSpace(cfg.SerialPortName) ? "COM1" : cfg.SerialPortName;
            SelectedBaudRate = cfg.SerialBaudRate > 0 ? cfg.SerialBaudRate : 9600;
            CommObjectCount = cfg.CommObjectCount is >= 1 and <= 4 ? cfg.CommObjectCount : 1;

            // ========== 通讯连接：PLC ==========
            SelectedPlcType = !string.IsNullOrWhiteSpace(cfg.PlcType) && PlcTypes.Contains(cfg.PlcType)
                ? cfg.PlcType
                : "不使用";
            SelectedPlcConnectionType = !string.IsNullOrWhiteSpace(cfg.PlcConnectionMode) && PlcConnectionTypes.Contains(cfg.PlcConnectionMode)
                ? cfg.PlcConnectionMode
                : "串口";
            SelectedPlcRole = !string.IsNullOrWhiteSpace(cfg.PlcRole) && PlcRoles.Contains(cfg.PlcRole)
                ? cfg.PlcRole
                : "主站";
            PlcSerialPort = string.IsNullOrWhiteSpace(cfg.PlcSerialPort) ? "COM1" : cfg.PlcSerialPort;
            PlcBaudRate = cfg.PlcBaudRate > 0 ? cfg.PlcBaudRate : 9600;
            PlcIp = string.IsNullOrWhiteSpace(cfg.PlcIp) ? "127.0.0.1" : cfg.PlcIp;
            PlcPort = cfg.PlcPort is >= 1 and <= 65535 ? cfg.PlcPort : 502;
            PlcTimeout = cfg.PlcTimeout > 0 ? cfg.PlcTimeout : 3000;

            PlcInteractionCount = cfg.PlcInteractionCount is >= 1 and <= 4 ? cfg.PlcInteractionCount : 1;
            // 重建交互行，先清零地址再按方案覆盖，避免方案缺字段时残留上一次的旧地址
            RebuildPlcInteractionPoints();
            foreach (var point in PlcInteractionPoints)
            {
                point.DataStartAddress = 0;
            }
            if (cfg.PlcDataStartAddresses is { Count: > 0 })
            {
                int count = Math.Min(cfg.PlcDataStartAddresses.Count, PlcInteractionPoints.Count);
                for (int i = 0; i < count; i++)
                {
                    PlcInteractionPoints[i].DataStartAddress = cfg.PlcDataStartAddresses[i];
                }
            }

            if (cfg.PlcInteractionConfigs is { Count: > 0 })
            {
                int count = Math.Min(cfg.PlcInteractionConfigs.Count, PlcInteractionPoints.Count);
                for (int i = 0; i < count; i++)
                {
                    var item = cfg.PlcInteractionConfigs[i];
                    if (item == null) continue;
                    var pt = PlcInteractionPoints[i];
                    if (!string.IsNullOrWhiteSpace(item.Direction)) pt.Direction = item.Direction;
                    if (item.ItemCount is >= 1 and <= 16) pt.ItemCount = item.ItemCount;
                    if (!string.IsNullOrWhiteSpace(item.WriteTestValue)) pt.WriteTestValue = item.WriteTestValue;

                    if (item.Fields is { Count: > 0 })
                    {
                        int fieldCount = Math.Min(item.Fields.Count, pt.Fields.Count);
                        for (int j = 0; j < fieldCount; j++)
                        {
                            var src = item.Fields[j];
                            if (src == null) continue;
                            var dst = pt.Fields[j];
                            if (!string.IsNullOrWhiteSpace(src.Content))
                            {
                                dst.Content = src.Content is "自定义" or "User|" ? "User:" : src.Content;
                            }
                            if (!string.IsNullOrWhiteSpace(src.CustomValue)) dst.CustomValue = src.CustomValue;
                            if (!string.IsNullOrWhiteSpace(src.ValueType)) dst.ValueType = src.ValueType;
                            if (!string.IsNullOrWhiteSpace(src.ByteLength)) dst.ByteLength = src.ByteLength;
                            if (!string.IsNullOrWhiteSpace(src.Scale)) dst.Scale = src.Scale;
                            if (!string.IsNullOrWhiteSpace(src.Offset)) dst.Offset = src.Offset;
                        }
                    }
                }
            }

            // ========== 通讯内容 ==========
            VisionSendTemplate = string.IsNullOrWhiteSpace(cfg.VisionSendTemplate)
                ? "SET,UP={Upper},LOW={Lower}"
                : cfg.VisionSendTemplate;
            VisionLineEnding = cfg.VisionLineEnding is "CRLF" or "LF" or "无" ? cfg.VisionLineEnding : "CRLF";
            AutoSendLimitsOnChange = cfg.AutoSendLimitsOnChange;
            PlcSlaveId = cfg.PlcSlaveId is >= 1 and <= 247 ? cfg.PlcSlaveId : 1;
            PlcPollIntervalMs = cfg.PlcPollIntervalMs >= 50 ? cfg.PlcPollIntervalMs : 200;
            PlcAddressMode = cfg.PlcAddressMode is "直接地址" or "台达D区(+4096)" ? cfg.PlcAddressMode : "直接地址";

            // ========== 工具（唤起） ==========
            WakePath = cfg.WakePath ?? "";
            WakeOnStartup = cfg.WakeOnStartup;

            // 图表绘参草稿同步为新方案的已生效值，并清除旧方案的待保存提示
            ResetChartParamsDraftState();
        }

        /// <summary>
        /// 属性变化拦截器：任何用户在界面输入的文字发生变化时被调用
        /// </summary>
        private void OnSettingPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            // 如果处于开机初始化阶段，直接跳过，防止开机产生无意义的覆写
            if (_isInitializing) return;

            // 阈值/工单变动时同步更新「通讯内容」下发预览（并按开关自动下发第一路）
            if (e.PropertyName is nameof(UpperLimit) or nameof(LowerLimit) or nameof(StandardValue) or nameof(ChartTitle))
            {
                OnPropertyChanged(nameof(VisionSendPreview));
                if (AutoSendLimitsOnChange && e.PropertyName is nameof(UpperLimit) or nameof(LowerLimit) && IsCommActive && !_isApplyingChartParams)
                {
                    _ = SendVisionLimitsAsync();
                }
            }

            // 方案参数发生变化时标记“未保存”，并连同当前方案指针一起写入 config.json
            bool isSchemeProperty = IsSchemePropertyName(e.PropertyName);
            if (isSchemeProperty && !SchemeDirty)
            {
                SchemeDirty = true;
            }

            // 图表绘参整批应用期间不逐字段写盘，由 ApplyChartParams 在整批应用完成后统一写一次
            if (_isApplyingChartParams) return;

            if (isSchemeProperty
                || e.PropertyName is nameof(ThemeName) or nameof(IsKioskMode) or nameof(KioskOnStartup))
            {
                ScheduleConfigSave();
            }
        }

        /// <summary>
        /// 判断属性是否属于方案四组参数（通讯连接/通讯内容/图表绘参/工具唤起）；
        /// 主题、封屏等本机状态不计入方案脏标记。
        /// </summary>
        private static bool IsSchemePropertyName(string? propertyName)
        {
            return propertyName is nameof(ChartTitle) or nameof(YUnit) or nameof(YRangeMax)
                or nameof(UpperLimit) or nameof(StandardValue) or nameof(LowerLimit)
                or nameof(SelectedCommType)
                or nameof(ServerIp) or nameof(ServerPort)
                or nameof(ClientTargetIp) or nameof(ClientTargetPort)
                or nameof(SelectedSerialPort) or nameof(SelectedBaudRate)
                or nameof(CommObjectCount)
                or nameof(SelectedPlcType) or nameof(SelectedPlcConnectionType) or nameof(SelectedPlcRole)
                or nameof(PlcSerialPort) or nameof(PlcBaudRate) or nameof(PlcIp) or nameof(PlcPort) or nameof(PlcTimeout)
                or nameof(PlcInteractionCount)
                or nameof(VisionSendTemplate) or nameof(VisionLineEnding) or nameof(AutoSendLimitsOnChange)
                or nameof(PlcSlaveId) or nameof(PlcPollIntervalMs) or nameof(PlcAddressMode)
                or nameof(WakePath) or nameof(WakeOnStartup);
        }

        /// <summary>
        /// 抓取当前最新的属性状态并保存至磁盘
        /// </summary>
        private void SaveCurrentConfig()
        {
            ConfigService.Save(BuildConfig());
        }

        /// <summary>
        /// 推迟保存配置：停止输入 600 毫秒后才真正写盘，连续输入只写一次。
        /// 适用于打字、选择下拉项等过程中触发的保存；方案保存与退出收尾仍直接调用 SaveCurrentConfig。
        /// </summary>
        private void ScheduleConfigSave()
        {
            if (_isShutdown) return;

            _configSaveTimer.Stop();
            _configSaveTimer.Start();
        }

        /// <summary>
        /// 延迟保存到点：先停表再写盘，保证一次安排只写一次
        /// </summary>
        private void OnConfigSaveTimerTick(object? sender, EventArgs e)
        {
            _configSaveTimer.Stop();
            SaveCurrentConfig();
        }

        /// <summary>
        /// 仅抓取方案四组参数（用于方案文件另存/覆盖），不包含主题、封屏与方案指针
        /// </summary>
        private SchemeConfig BuildSchemeConfig()
        {
            var cfg = new SchemeConfig();
            PopulateSchemeConfig(cfg);
            return cfg;
        }

        /// <summary>
        /// 抓取完整运行配置（方案参数 + 主题、封屏、方案指针）
        /// </summary>
        private AppConfig BuildConfig()
        {
            var cfg = new AppConfig();
            PopulateSchemeConfig(cfg);
            cfg.Theme = ThemeName;
            cfg.SingleAppMode = IsKioskMode;
            cfg.KioskOnStartup = KioskOnStartup;
            cfg.CurrentSchemeFile = CurrentSchemeFile;
            cfg.CurrentSchemeName = CurrentSchemeName;
            cfg.SchemeDirty = SchemeDirty;
            return cfg;
        }

        /// <summary>
        /// 从当前 ViewModel 属性填充方案参数子集（唯一映射来源，配置与方案文件共用）
        /// </summary>
        private void PopulateSchemeConfig(SchemeConfig cfg)
        {
            // 图表绘参（空缺字段落回安全默认值，保证方案文件通过读取校验）
            cfg.ChartTitle = string.IsNullOrWhiteSpace(ChartTitle) ? "网线" : ChartTitle;
            cfg.YUnit = string.IsNullOrWhiteSpace(YUnit) ? "mm" : YUnit;
            cfg.YRangeMax = YRangeMax;
            cfg.UpperLimit = UpperLimit;
            cfg.StandardValue = StandardValue;
            cfg.LowerLimit = LowerLimit;

            // 通讯连接
            cfg.SelectedCommType = string.IsNullOrWhiteSpace(SelectedCommType) ? "网络通讯 (服务端)" : SelectedCommType;
            cfg.ServerIp = string.IsNullOrWhiteSpace(ServerIp) ? "127.0.0.1" : ServerIp;
            cfg.ServerPort = ServerPort;
            cfg.ClientTargetIp = string.IsNullOrWhiteSpace(ClientTargetIp) ? "127.0.0.1" : ClientTargetIp;
            cfg.ClientTargetPort = ClientTargetPort;
            cfg.SerialPortName = string.IsNullOrWhiteSpace(SelectedSerialPort) ? "COM1" : SelectedSerialPort;
            cfg.SerialBaudRate = SelectedBaudRate;
            cfg.CommObjectCount = CommObjectCount;
            cfg.PlcType = string.IsNullOrWhiteSpace(SelectedPlcType) ? "不使用" : SelectedPlcType;
            cfg.PlcConnectionMode = string.IsNullOrWhiteSpace(SelectedPlcConnectionType) ? "串口" : SelectedPlcConnectionType;
            cfg.PlcRole = string.IsNullOrWhiteSpace(SelectedPlcRole) ? "主站" : SelectedPlcRole;
            cfg.PlcSerialPort = string.IsNullOrWhiteSpace(PlcSerialPort) ? "COM1" : PlcSerialPort;
            cfg.PlcBaudRate = PlcBaudRate;
            cfg.PlcIp = string.IsNullOrWhiteSpace(PlcIp) ? "127.0.0.1" : PlcIp;
            cfg.PlcPort = PlcPort;
            cfg.PlcTimeout = PlcTimeout;
            cfg.PlcInteractionCount = PlcInteractionCount;
            cfg.PlcDataStartAddresses = PlcInteractionPoints.Select(p => p.DataStartAddress).ToList();
            cfg.PlcInteractionConfigs = PlcInteractionPoints.Select(p => new PlcInteractionConfigItem
            {
                Direction = p.Direction,
                ItemCount = p.ItemCount,
                WriteTestValue = p.WriteTestValue,
                Fields = p.Fields.Select(f => new PlcFieldConfigItem
                {
                    Content = f.Content,
                    CustomValue = f.CustomValue,
                    ValueType = f.ValueType,
                    ByteLength = f.ByteLength,
                    Scale = f.Scale,
                    Offset = f.Offset
                }).ToList()
            }).ToList();

            // 通讯内容
            cfg.VisionSendTemplate = string.IsNullOrWhiteSpace(VisionSendTemplate) ? "SET,UP={Upper},LOW={Lower}" : VisionSendTemplate;
            cfg.VisionLineEnding = string.IsNullOrWhiteSpace(VisionLineEnding) ? "CRLF" : VisionLineEnding;
            cfg.AutoSendLimitsOnChange = AutoSendLimitsOnChange;
            cfg.PlcSlaveId = PlcSlaveId;
            cfg.PlcPollIntervalMs = PlcPollIntervalMs;
            cfg.PlcAddressMode = string.IsNullOrWhiteSpace(PlcAddressMode) ? "直接地址" : PlcAddressMode;

            // 工具（唤起）
            cfg.WakePath = WakePath ?? "";
            cfg.WakeOnStartup = WakeOnStartup;
        }

        /// <summary>
        /// 工业防呆强制同步：当操作工输入空字符或非法内容且移开焦点时，
        /// 触发界面绑定重新读取 ViewModel 中保持的最新合法数值，自动抹去非法输入或空白
        /// </summary>
        public void RefreshSettingText()
        {
            OnPropertyChanged(nameof(YRangeMax));
            OnPropertyChanged(nameof(UpperLimit));
            OnPropertyChanged(nameof(StandardValue));
            OnPropertyChanged(nameof(LowerLimit));
            OnPropertyChanged(nameof(ServerPort));
            OnPropertyChanged(nameof(ClientTargetPort));
            OnPropertyChanged(nameof(PlcPort));
            OnPropertyChanged(nameof(PlcTimeout));
        }

        /// <summary>
        /// 供界面控件调用的指标统计更新公共方法
        /// </summary>
        /// <param name="latest">最新单点测量值</param>
        /// <param name="avg">当前所有点的平均值</param>
        /// <param name="count">累计数据点总数</param>
        public void UpdateMetrics(double latest, double avg, int count)
        {
            LatestValueText = latest.ToString("F3") + " " + YUnit;
            AverageValueText = avg.ToString("F3") + " " + YUnit;
            TotalPoints = count;
        }

        /// <summary>
        /// 程序退出统一收尾：停止通讯与 PLC、解除封屏按键屏蔽、写完延迟保存的配置与后台存盘队列。
        /// 由主窗口在关闭时调用；重复调用只生效一次。
        /// </summary>
        public void Shutdown()
        {
            if (_isShutdown) return;
            _isShutdown = true;

            // 1. 停止全部主通讯与 PLC（StopPlcConnection 内部已包含停止 PLC 后台轮询）
            try { StopAllCommunications(); }
            catch (Exception ex) { LogService.Error($"退出时停止通讯异常: {ex.Message}"); }

            try { StopPlcConnection(); }
            catch (Exception ex) { LogService.Error($"退出时断开 PLC 异常: {ex.Message}"); }

            // 2. 解除单应用模式的系统按键屏蔽（进程退出时系统也会回收，这里显式还原）
            try { KioskService.Disable(); }
            catch (Exception ex) { LogService.Error($"退出时解除按键屏蔽异常: {ex.Message}"); }

            // 3. 把延迟保存还没写出去的配置立即写一次
            try
            {
                _configSaveTimer.Stop();
                SaveCurrentConfig();
            }
            catch (Exception ex) { LogService.Error($"退出时保存配置异常: {ex.Message}"); }

            // 4. 等待后台存盘队列写完，避免丢失最后几批测量数据
            if (!CsvBackgroundWriter.Complete(TimeSpan.FromSeconds(5)))
            {
                LogService.Warn("程序退出：后台存盘队列未能在 5 秒内写完");
            }

            // 5. 解除属性监听，避免收尾过程中再触发保存
            this.PropertyChanged -= OnSettingPropertyChanged;

            LogService.Info("程序退出收尾完成：通讯/PLC/按键屏蔽已释放，配置与存盘已写完");
        }
    }
}
