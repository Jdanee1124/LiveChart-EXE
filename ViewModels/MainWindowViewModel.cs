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
    /// - MainWindowViewModel.DataCommands.cs   查看数据 / 打开目录
    /// </summary>
    public partial class MainWindowViewModel : ViewModelBase
    {
        // ========== 1. 线缆规格与质量公差 ==========

        // 当前检测的线缆规格名称（默认“线缆”，对应按天存盘的 CSV 文件名）
        [ObservableProperty]
        private string _chartTitle = "线缆";

        // Y 轴物理测量单位（默认“mm”，在左上角与右下角数值后展示）
        [ObservableProperty]
        private string _yUnit = "mm";

        // 固定量程模式下的 Y 轴刻度最大值（默认 3000.0）
        [ObservableProperty]
        private double _yRangeMax = 3000.0;

        // 上限超差报警红线阈值（默认 2500.0）
        [ObservableProperty]
        private double _upperLimit = 2500.0;

        // 下限超差报警红线阈值（默认 500.0）
        [ObservableProperty]
        private double _lowerLimit = 500.0;

        // 工艺标准参考中位线（默认 1500.0，绿色辅助线）
        [ObservableProperty]
        private double _standardValue = 1500.0;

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

        /// <summary>
        /// ViewModel 构造函数：开机流水线配置
        /// </summary>
        public MainWindowViewModel()
        {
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
            _isInitializing = true;
            try
            {
                var cfg = ConfigService.Load();
                if (!string.IsNullOrWhiteSpace(cfg.ChartTitle)) ChartTitle = cfg.ChartTitle;
                if (!string.IsNullOrWhiteSpace(cfg.YUnit)) YUnit = cfg.YUnit;
                if (cfg.YRangeMax > 0) YRangeMax = cfg.YRangeMax;
                UpperLimit = cfg.UpperLimit;
                StandardValue = cfg.StandardValue;
                LowerLimit = cfg.LowerLimit;

                if (!string.IsNullOrWhiteSpace(cfg.SelectedCommType) && CommTypes.Contains(cfg.SelectedCommType))
                {
                    SelectedCommType = cfg.SelectedCommType;
                }

                if (!string.IsNullOrWhiteSpace(cfg.ServerIp)) ServerIp = cfg.ServerIp;
                if (cfg.ServerPort > 0) ServerPort = cfg.ServerPort;

                if (!string.IsNullOrWhiteSpace(cfg.ClientTargetIp)) ClientTargetIp = cfg.ClientTargetIp;
                if (cfg.ClientTargetPort > 0) ClientTargetPort = cfg.ClientTargetPort;

                if (!string.IsNullOrWhiteSpace(cfg.SerialPortName)) SelectedSerialPort = cfg.SerialPortName;
                if (cfg.SerialBaudRate > 0) SelectedBaudRate = cfg.SerialBaudRate;

                // 还原 PLC 连接参数
                if (!string.IsNullOrWhiteSpace(cfg.PlcType) && PlcTypes.Contains(cfg.PlcType))
                {
                    SelectedPlcType = cfg.PlcType;
                }
                if (!string.IsNullOrWhiteSpace(cfg.PlcConnectionMode) && PlcConnectionTypes.Contains(cfg.PlcConnectionMode))
                {
                    SelectedPlcConnectionType = cfg.PlcConnectionMode;
                }
                if (!string.IsNullOrWhiteSpace(cfg.PlcRole) && PlcRoles.Contains(cfg.PlcRole))
                {
                    SelectedPlcRole = cfg.PlcRole;
                }
                if (!string.IsNullOrWhiteSpace(cfg.PlcSerialPort)) PlcSerialPort = cfg.PlcSerialPort;
                if (cfg.PlcBaudRate > 0) PlcBaudRate = cfg.PlcBaudRate;
                if (!string.IsNullOrWhiteSpace(cfg.PlcIp)) PlcIp = cfg.PlcIp;
                if (cfg.PlcPort is >= 1 and <= 65535) PlcPort = cfg.PlcPort;
                if (cfg.PlcTimeout > 0) PlcTimeout = cfg.PlcTimeout;

                // 还原对象数量（1~4）
                if (cfg.CommObjectCount is >= 1 and <= 4) CommObjectCount = cfg.CommObjectCount;

                // 还原 PLC 交互数量与各交互块的数据起始地址及内容页配置
                if (cfg.PlcInteractionCount is >= 1 and <= 4) PlcInteractionCount = cfg.PlcInteractionCount;
                RebuildPlcInteractionPoints();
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
                        var pt = PlcInteractionPoints[i];
                        if (!string.IsNullOrWhiteSpace(item.Direction)) pt.Direction = item.Direction;
                        if (item.ItemCount is >= 1 and <= 16) pt.ItemCount = item.ItemCount;
                        if (!string.IsNullOrWhiteSpace(item.WriteTestValue)) pt.WriteTestValue = item.WriteTestValue;

                        if (item.Fields is { Count: > 0 })
                        {
                            int fCount = Math.Min(item.Fields.Count, pt.Fields.Count);
                            for (int j = 0; j < fCount; j++)
                            {
                                var src = item.Fields[j];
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

                // 还原通讯内容页设置
                if (!string.IsNullOrWhiteSpace(cfg.VisionSendTemplate)) VisionSendTemplate = cfg.VisionSendTemplate;
                if (cfg.VisionLineEnding is "CRLF" or "LF" or "无") VisionLineEnding = cfg.VisionLineEnding;
                AutoSendLimitsOnChange = cfg.AutoSendLimitsOnChange;
                if (cfg.PlcSlaveId is >= 1 and <= 247) PlcSlaveId = cfg.PlcSlaveId;
                if (cfg.PlcPollIntervalMs >= 50) PlcPollIntervalMs = cfg.PlcPollIntervalMs;
                if (cfg.PlcAddressMode is "直接地址" or "台达D区(+4096)") PlcAddressMode = cfg.PlcAddressMode;

                // 还原上次选择的界面主题
                if (cfg.Theme is "Dark" or "Light") ThemeName = cfg.Theme;

                // 还原单应用模式与“启动即封屏”开关（窗口打开后由 MainWindow 负责真正启用）
                IsKioskMode = cfg.SingleAppMode;
                KioskOnStartup = cfg.KioskOnStartup;

                // 还原上次填写的唤起路径与“随程序启动打开”开关
                if (!string.IsNullOrWhiteSpace(cfg.WakePath)) WakePath = cfg.WakePath;
                WakeOnStartup = cfg.WakeOnStartup;
            }
            finally
            {
                _isInitializing = false;
            }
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
                if (AutoSendLimitsOnChange && e.PropertyName is nameof(UpperLimit) or nameof(LowerLimit) && IsCommActive)
                {
                    _ = SendVisionLimitsAsync();
                }
            }

            // 过滤判断：只有当属于配方参数的属性发生变化时，才触发写入 config.json
            if (e.PropertyName is nameof(ChartTitle) or nameof(YUnit) or nameof(YRangeMax)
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
                or nameof(ThemeName) or nameof(IsKioskMode) or nameof(KioskOnStartup) or nameof(WakePath)
                or nameof(WakeOnStartup))
            {
                SaveCurrentConfig();
            }
        }

        /// <summary>
        /// 抓取当前最新的属性状态并保存至磁盘
        /// </summary>
        private void SaveCurrentConfig()
        {
            var cfg = new AppConfig
            {
                ChartTitle = this.ChartTitle,
                YUnit = this.YUnit,
                YRangeMax = this.YRangeMax,
                UpperLimit = this.UpperLimit,
                StandardValue = this.StandardValue,
                LowerLimit = this.LowerLimit,
                SelectedCommType = this.SelectedCommType,
                ServerIp = this.ServerIp,
                ServerPort = this.ServerPort,
                ClientTargetIp = this.ClientTargetIp,
                ClientTargetPort = this.ClientTargetPort,
                SerialPortName = this.SelectedSerialPort,
                SerialBaudRate = this.SelectedBaudRate,
                CommObjectCount = this.CommObjectCount,
                PlcType = this.SelectedPlcType,
                PlcConnectionMode = this.SelectedPlcConnectionType,
                PlcRole = this.SelectedPlcRole,
                PlcSerialPort = this.PlcSerialPort,
                PlcBaudRate = this.PlcBaudRate,
                PlcIp = this.PlcIp,
                PlcPort = this.PlcPort,
                PlcTimeout = this.PlcTimeout,
                PlcInteractionCount = this.PlcInteractionCount,
                PlcDataStartAddresses = PlcInteractionPoints.Select(p => p.DataStartAddress).ToList(),
                PlcInteractionConfigs = PlcInteractionPoints.Select(p => new PlcInteractionConfigItem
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
                }).ToList(),
                VisionSendTemplate = this.VisionSendTemplate,
                VisionLineEnding = this.VisionLineEnding,
                AutoSendLimitsOnChange = this.AutoSendLimitsOnChange,
                PlcSlaveId = this.PlcSlaveId,
                PlcPollIntervalMs = this.PlcPollIntervalMs,
                PlcAddressMode = this.PlcAddressMode,
                Theme = this.ThemeName,
                SingleAppMode = this.IsKioskMode,
                KioskOnStartup = this.KioskOnStartup,
                WakePath = this.WakePath,
                WakeOnStartup = this.WakeOnStartup
            };
            ConfigService.Save(cfg);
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
    }
}
