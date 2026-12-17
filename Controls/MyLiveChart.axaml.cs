using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using LineChart.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LineChart.Controls
{
    /// <summary>
    /// 自研高性能工业级动态折线图用户控件（Core Chart Engine）
    /// 核心职责：承载整个软件的核心视觉呈现。
    /// 包含：微观动态自适应对焦（方案A）、10万点滑动窗口内存防爆、
    /// 80% 黄金视口自动吸附、空气墙拖拽碰撞保护、参考线防重叠避让、以及时间戳对齐的高清截图。
    /// </summary>
    public partial class MyLiveChart : UserControl
    {
        // ========== 1. Avalonia 依赖属性注册（DirectProperty，实现 XAML 双向数据绑定） ==========

        // 外部原始数据输入属性：接收如 "30.123" 或多值 "12.5, 30.1"
        public static readonly DirectProperty<MyLiveChart, object> DataInputProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, object>(nameof(DataInput), o => o.DataInput, (o, v) => o.DataInput = v);

        // 图表顶部标题文本属性（对应当前工单号）
        public static readonly DirectProperty<MyLiveChart, string> ChartTitleProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, string>(nameof(ChartTitle), o => o.ChartTitle, (o, v) => o.ChartTitle = v);

        // 折线主体颜色画刷属性（默认青色 Cyan）
        public static readonly DirectProperty<MyLiveChart, IBrush> LineColorProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, IBrush>(nameof(LineColor), o => o.LineColor, (o, v) => o.LineColor = v);

        // Y 轴固定量程上限最大值属性（默认 3000.0）
        public static readonly DirectProperty<MyLiveChart, double> YRangeMaxProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, double>(nameof(YRangeMax), o => o.YRangeMax, (o, v) => o.YRangeMax = v);

        // Y 轴物理测量单位属性（默认 "mm"）
        public static readonly DirectProperty<MyLiveChart, string> YUnitProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, string>(nameof(YUnit), o => o.YUnit, (o, v) => o.YUnit = v);

        // 上限阈值报警红线数值属性
        public static readonly DirectProperty<MyLiveChart, double> UpperLimitProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, double>(nameof(UpperLimit), o => o.UpperLimit, (o, v) => o.UpperLimit = v);

        // 下限阈值报警红线数值属性
        public static readonly DirectProperty<MyLiveChart, double> LowerLimitProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, double>(nameof(LowerLimit), o => o.LowerLimit, (o, v) => o.LowerLimit = v);

        // 标准参考基准线数值属性（绿色参考线）
        public static readonly DirectProperty<MyLiveChart, double> StandardValueProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, double>(nameof(StandardValue), o => o.StandardValue, (o, v) => o.StandardValue = v);

        // 是否启用微观局部自适应自动聚焦属性（默认 true）
        public static readonly DirectProperty<MyLiveChart, bool> IsAutoYScaleProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, bool>(nameof(IsAutoYScale), o => o.IsAutoYScale, (o, v) => o.IsAutoYScale = v);

        // 是否开启“自动跟随最新数据”属性（供界面胶囊开关双向绑定）
        public static readonly DirectProperty<MyLiveChart, bool> IsFollowingProperty =
            AvaloniaProperty.RegisterDirect<MyLiveChart, bool>(nameof(IsFollowing), o => o.IsFollowing, (o, v) => o.IsFollowing = v);

        // ========== 2. 内部私有业务状态字段 ==========

        private object dataInput = 0.0;
        private string chartTitle = "SHXJ-LiveChart";
        private IBrush lineColor = Brushes.Cyan;
        private double yRangeMax = 3000.0;
        private string yUnit = "mm";

        private double upperLimit = 2500.0;
        private double lowerLimit = 500.0;
        private double standardValue = 1500.0;
        private bool _isAutoYScale = true; // 默认启用方案A：微观局部动态自适应缩放

        // 实时缓冲保留的最大点数（与改动前一致）
        private const int MaxPoints = 100000;

        // 环形缓冲在上限之外留出的余量：保证“丢弃最老数据”一定发生在“覆盖最老数据”之前，
        // 追加时永远不会覆盖掉还没来得及计入统计的老数据
        private const int RingSlack = 5000;

        // 核心环形缓存池：数值缓存、时间戳缓存、累计米数与是否超标标记
        // 追加与裁剪都只移动头指针，不搬移数组；逻辑下标 0 仍是最老的数据
        private readonly RingBuffer<double> _valueBuffer = new(MaxPoints + RingSlack);
        private readonly RingBuffer<DateTime> _timeBuffer = new(MaxPoints + RingSlack);
        private readonly RingBuffer<double> _totalBuffer = new(MaxPoints + RingSlack);
        private readonly RingBuffer<bool> _isNgBuffer = new(MaxPoints + RingSlack);
        private readonly List<ExceedPointRecord> _liveExceedPoints = new();

        private double _liveSum;
        private double _liveRunningTotal;
        private int _livePointSerial;
        private int _liveOkCount;
        private int _liveNgCount;

        // ========== 3. XAML 界面控件引用指针 ==========

        private Polyline? _polyline;            // 承载高速多段折线的几何图形节点
        private Canvas? _canvas;                // 折线主画布（GraphCanvas）
        private Canvas? _xAxisCanvas;           // 底部 X 轴刻度画布
        private TextBlock? _totalCountLabel;    // 底部右下角 Total 计数文字
        private Line? _avgLine;                 // 橙色平均值虚线
        private TextBlock? _avgLabel;           // 左侧 Y 轴均值标签
        private TextBlock? _followStatusBadge;  // 顶栏右侧“[跟随中]/[手动视角]”状态角标

        private Line? _upperLine, _lowerLine, _stdLine;          // 红色上限线、红色下限线、绿色标准参考线
        private TextBlock? _upperLabel, _lowerLabel, _stdLabel;  // 左侧 Y 轴对应的文本标签

        private TextBlock? _topAxisLabel;       // 左侧 Y 轴最顶部的当前量程最大刻度文本
        private TextBlock? _bottomAxisLabel;    // 左侧 Y 轴最底部的当前量程最小刻度文本
        private Button? _autoYBtn;              // 顶栏右侧【🎯 微观聚焦】切换开关按钮

        // ========== 4. 视口镜头动力学与缩放平移控制系统 ==========

        private double _xStep = 25.0;           // 点间距（每个采样点在 X 轴占用的物理像素宽度，默认25px）
        private const double MinXStep = 2.0;    // 极限缩小保护阈值（防止无限缩小导致像素重叠卡死）
        private const double MaxXStep = 100.0;  // 极限放大跨度阈值（单个点最大展开到 100px）
        private const double ZoomSpeed = 1.2;   // 鼠标滚轮每滚一格的缩放倍率（1.2 倍平滑缩放）

        private double _panX = 0;               // 【灵魂参数】：视口全局横向位移偏移量。所有拖拽与平移均改变此值
        private bool _isDragging = false;        // 用户当前是否按住鼠标左键处于拖拽中
        private bool _isFollowing = true;        // 是否开启“自动跟随最新数据”状态
        private Point _lastMousePos;             // 记录上一帧鼠标的位置，用于差量计算位移

        // 报警状态记忆：只在“进入超差 / 恢复正常”的瞬间写日志，避免每个超差点都刷屏
        private bool _upAlarmActive = false;     // 当前是否处于超上限报警状态
        private bool _downAlarmActive = false;   // 当前是否处于超下限报警状态

        // 无效数据日志节流时间：防止下位机持续发送非数字内容时把日志文件刷爆
        private DateTime _lastInvalidDataLog = DateTime.MinValue;

        // ========== 5. 历史 CSV 回放通道（只读，不写盘，不影响实时采集） ==========

        // 回放数据缓存：回放期间绘制只读这一份，实时数据仍照常进入 _valueBuffer
        private readonly List<double> _replayValues = new();
        private readonly List<DateTime> _replayTimes = new();
        private readonly List<double> _replayTotals = new();
        private readonly List<bool> _replayIsNg = new();
        private readonly List<ExceedPointRecord> _replayExceedPoints = new();
        private double _replaySum;
        private int _replayOkCount;
        private int _replayNgCount;

        // 回放使用的标准值 / 上下限（取自 CSV 记录）
        private double _replayStandard;
        private double _replayUpper;
        private double _replayLower;
        private bool _hasReplayLimits;

        // 当前是否处于回放状态
        private bool _isReplaying;

        // 顶栏回放角标与清空按钮（进入回放时点亮角标、禁用清空）
        private Control? _replayBadge;
        private TextBlock? _replayBadgeText;
        private Button? _clearButton;

        // 对外开放的回调事件
        public event Action? DataUpdated;               // 数据发生增量并刷新时触发
        public event Action? ClearRequested;            // 用户点击图表头部「清空」时触发（交由上层做二次确认）
        public event Action<bool>? ReplayStateChanged;  // 回放状态变化（true=进入回放，false=退出回放）

        // 当前是否处于历史 CSV 回放状态
        public bool IsReplaying => _isReplaying;

        // 当前参与绘制的数据源：回放时用回放缓存，否则用实时环形缓存
        private IReadOnlyList<double> ActiveValues => _isReplaying ? _replayValues : _valueBuffer;

        // 供外部只读查询的实时指标属性（回放时自动反映回放数据，O(1) 计算）
        public int DataCount => ActiveValues.Count;
        public double AverageValue => ActiveValues.Count > 0
            ? (_isReplaying ? _replaySum : _liveSum) / ActiveValues.Count
            : 0;
        public double LatestValue => ActiveValues.Count > 0 ? ActiveValues[^1] : 0;

        /// <summary>
        /// 超限点记录（供界面展示与 Excel 导出复用）
        /// </summary>
        public sealed record ExceedPointRecord(int Index, double Value, double MeterTotal, DateTime Time, string Direction);

        /// <summary>
        /// 统计快照结构
        /// </summary>
        public sealed record ChartStatisticsSnapshot(
            int TotalCount,
            int OkCount,
            int NgCount,
            double PassRate,
            IReadOnlyList<ExceedPointRecord> ExceedPoints);

        /// <summary>
        /// 获取当前视图（实时或回放）的超限统计快照
        /// </summary>
        public ChartStatisticsSnapshot GetStatisticsSnapshot()
        {
            int total = ActiveValues.Count;
            int ok = _isReplaying ? _replayOkCount : _liveOkCount;
            int ng = _isReplaying ? _replayNgCount : _liveNgCount;
            double rate = total > 0 ? (ok * 100.0 / total) : 0;
            var exceed = _isReplaying ? _replayExceedPoints : _liveExceedPoints;
            return new ChartStatisticsSnapshot(total, ok, ng, rate, exceed);
        }

        /// <summary>
        /// 导出当前实时缓冲区全部测量点（当未打开历史文件、直接导出实时画面时调用）
        /// </summary>
        public List<CSVApi.CsvDataRow> GetLiveExportRows(string workOrder)
        {
            var rows = new List<CSVApi.CsvDataRow>(_valueBuffer.Count);
            string op = AuthService.IsLoggedIn ? AuthService.CurrentUser : "未登录";
            string orderText = string.IsNullOrWhiteSpace(workOrder) ? "未命名工单" : workOrder.Trim();

            for (int i = 0; i < _valueBuffer.Count; i++)
            {
                double val = _valueBuffer[i];
                double total = i < _totalBuffer.Count ? _totalBuffer[i] : 0;
                bool isNg = i < _isNgBuffer.Count ? _isNgBuffer[i] : (val > UpperLimit || val < LowerLimit);
                int idx = i + 1;

                rows.Add(new CSVApi.CsvDataRow
                {
                    Index = idx,
                    WorkOrder = orderText,
                    OperatorName = op,
                    Time = i < _timeBuffer.Count ? _timeBuffer[i] : DateTime.Now,
                    Value = val,
                    StandardValue = StandardValue,
                    UpperLimit = UpperLimit,
                    LowerLimit = LowerLimit,
                    Total = total,
                    Result = isNg ? "NG" : "OK",
                    ExceedDetail = isNg ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"第{idx}点 @ {total:F3}") : "-"
                });
            }

            return rows;
        }

        // 回放/实时各自生效的参考线与量程（回放时用 CSV 记录里的值，退出后自动回到界面参数）
        private double EffUpperLimit => _isReplaying && _hasReplayLimits ? _replayUpper : UpperLimit;
        private double EffLowerLimit => _isReplaying && _hasReplayLimits ? _replayLower : LowerLimit;
        private double EffStandardValue => _isReplaying && _hasReplayLimits ? _replayStandard : StandardValue;

        /// <summary>
        /// 自动跟随最新数据开关（供图表头部“自动跟随”胶囊开关双向绑定）
        /// 打开时立即把视口吸附到最新数据；关闭时停留在当前回看位置。
        /// </summary>
        public bool IsFollowing
        {
            get => _isFollowing;
            set
            {
                if (_isFollowing == value) return;
                SetAndRaise(IsFollowingProperty, ref _isFollowing, value);
                LogService.Info(value ? "图表：已开启自动跟随最新数据" : "图表：已关闭自动跟随（手动回看视角）");
                if (value)
                {
                    _isDragging = false;
                    UpdateFollowPanX();
                }
                UpdateBadge();
                RedrawChart();
            }
        }

        // ========== 6. 数据到达重绘节流 ==========

        // 数据到达触发的重绘间隔：无论数据多快，界面每秒最多重绘约 30 次
        private const int DataRedrawIntervalMs = 33;

        // 一次性定时器：把同一时间片内到达的多批数据合并成一次重绘
        private readonly DispatcherTimer _dataRedrawTimer;

        // 是否已经安排过一次重绘（避免重复排队）
        private bool _dataRedrawScheduled;

        /// <summary>
        /// 折线图控件构造函数
        /// </summary>
        public MyLiveChart()
        {
            InitializeComponent();
            // 监听窗口尺寸变化事件：当用户拉大/拉小窗口时，自适应触发重绘重新排版
            this.SizeChanged += (s, e) => RedrawChart();

            // 数据到达的重绘走节流定时器；鼠标拖拽、滚轮缩放等用户操作仍然即时重绘
            // 定时器在第一次触发时立即停止（见 OnDataRedrawTick），因此实际只触发一次
            _dataRedrawTimer = new DispatcherTimer(
                TimeSpan.FromMilliseconds(DataRedrawIntervalMs),
                DispatcherPriority.Background,
                OnDataRedrawTick);
        }

        /// <summary>
        /// 安排一次合并重绘：已安排则不再重复排队，到点后统一重绘并通知上层刷新指标
        /// </summary>
        private void ScheduleDataRedraw()
        {
            if (_dataRedrawScheduled) return;

            _dataRedrawScheduled = true;
            _dataRedrawTimer.Start();
        }

        /// <summary>
        /// 合并重绘到点：重绘一次并通知上层刷新指标统计
        /// </summary>
        private void OnDataRedrawTick(object? sender, EventArgs e)
        {
            _dataRedrawTimer.Stop();
            _dataRedrawScheduled = false;

            RedrawChart();
            DataUpdated?.Invoke();
        }

        /// <summary>
        /// 加载 MyLiveChart.axaml XAML 视觉模板
        /// </summary>
        private void InitializeComponent()
        {
            AvaloniaXamlLoader.Load(this);
        }

        /// <summary>
        /// 当控件被成功挂载到操作系统窗口视觉树上时触发
        /// 在此阶段通过名称一一抓取 XAML 中的元素实例句柄
        /// </summary>
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _polyline = this.FindControl<Polyline>("MainPolyline");
            _canvas = this.FindControl<Canvas>("GraphCanvas");
            _xAxisCanvas = this.FindControl<Canvas>("XAxisCanvas");
            _totalCountLabel = this.FindControl<TextBlock>("TotalCountLabel");
            _avgLine = this.FindControl<Line>("AverageLine");
            _avgLabel = this.FindControl<TextBlock>("AverageLabel");
            _followStatusBadge = this.FindControl<TextBlock>("FollowStatusBadge");

            _upperLine = this.FindControl<Line>("UpperLimitLine");
            _lowerLine = this.FindControl<Line>("LowerLimitLine");
            _stdLine = this.FindControl<Line>("StandardLine");

            _upperLabel = this.FindControl<TextBlock>("UpperLimitLabel");
            _lowerLabel = this.FindControl<TextBlock>("LowerLimitLabel");
            _stdLabel = this.FindControl<TextBlock>("StandardLabel");

            _topAxisLabel = this.FindControl<TextBlock>("TopAxisLabel");
            _bottomAxisLabel = this.FindControl<TextBlock>("BottomAxisLabel");
            _autoYBtn = this.FindControl<Button>("AutoYBtn");
            _replayBadge = this.FindControl<Control>("ReplayBadge");
            _replayBadgeText = this.FindControl<TextBlock>("ReplayBadgeText");
            _clearButton = this.FindControl<Button>("ClearButton");

            if (_canvas != null)
            {
                // 关键点：给 Canvas 设置透明背景，保证鼠标点击、按住拖拽时能正常击中命中（Hit-Testable）
                _canvas.Background = Brushes.Transparent;
            }

            // 初始化角标文字与按钮高亮颜色
            UpdateBadge();
            UpdateAutoYBtnState();
            // 首次全量渲染
            RedrawChart();
        }

        /// <summary>
        /// 数据总入口属性包装器
        /// 支持在任意工作线程安全调用：内部自动调度转入 UI 主线程执行
        /// </summary>
        public object DataInput
        {
            get => dataInput;
            set
            {
                if (!Dispatcher.UIThread.CheckAccess())
                {
                    Dispatcher.UIThread.Post(() => DataInput = value);
                    return;
                }
                SetAndRaise(DataInputProperty, ref dataInput, value);

                // 此时已在界面线程上，直接处理，不再多排一次队
                UpdateChartCore(value);
            }
        }

        // 各参数包装器：当外部修改了参数，自动触发 SetAndRaise 并重新绘制折线图
        public string YUnit { get => yUnit; set { SetAndRaise(YUnitProperty, ref yUnit, value); RedrawChart(); } }
        public string ChartTitle { get => chartTitle; set { SetAndRaise(ChartTitleProperty, ref chartTitle, value); } }
        public IBrush LineColor { get => lineColor; set { SetAndRaise(LineColorProperty, ref lineColor, value); if (_polyline != null) _polyline.Stroke = lineColor; } }
        public double YRangeMax { get => yRangeMax; set { SetAndRaise(YRangeMaxProperty, ref yRangeMax, value); RedrawChart(); } }

        public double UpperLimit { get => upperLimit; set { SetAndRaise(UpperLimitProperty, ref upperLimit, value); RedrawChart(); } }
        public double LowerLimit { get => lowerLimit; set { SetAndRaise(LowerLimitProperty, ref lowerLimit, value); RedrawChart(); } }
        public double StandardValue { get => standardValue; set { SetAndRaise(StandardValueProperty, ref standardValue, value); RedrawChart(); } }

        /// <summary>
        /// 微观动态自适应聚焦模式开关属性
        /// </summary>
        public bool IsAutoYScale
        {
            get => _isAutoYScale;
            set
            {
                if (_isAutoYScale == value) return;
                SetAndRaise(IsAutoYScaleProperty, ref _isAutoYScale, value);
                LogService.Info(value ? "图表：已切换为微观聚焦（自动缩放）" : "图表：已切换为固定量程");
                UpdateAutoYBtnState();
                RedrawChart();
            }
        }

        /// <summary>
        /// 联动刷新顶部【🎯 微观聚焦】按钮的外观与文本
        /// </summary>
        private void UpdateAutoYBtnState()
        {
            if (_autoYBtn != null)
            {
                if (_isAutoYScale)
                {
                    _autoYBtn.Content = "🎯 微观聚焦";
                    _autoYBtn.Background = new SolidColorBrush(Color.Parse("#0288D1")); // 蓝色高亮
                    _autoYBtn.Foreground = Brushes.White;
                }
                else
                {
                    _autoYBtn.Content = "📐 固定量程";
                    _autoYBtn.Background = new SolidColorBrush(Color.Parse("#424242")); // 灰色朴素
                    _autoYBtn.Foreground = Brushes.LightGray;
                }
            }
        }

        /// <summary>
        /// 点击顶栏切换按钮时触发
        /// </summary>
        public void OnToggleAutoYClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            IsAutoYScale = !IsAutoYScale;
        }

        /// <summary>
        /// 供 C# 后台代码直接塞入单一浮点数的快捷方法
        /// </summary>
        public void PushValue(double val)
        {
            UpdateChart(val.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// 进入历史 CSV 回放：只切换“显示数据源”，实时采集与写盘完全不受影响
        /// 注意：绝不改动 ChartTitle，它同时是实时存盘的工单名，改了会把实时数据写进历史文件
        /// </summary>
        public void LoadReplay(IReadOnlyList<double> values, IReadOnlyList<DateTime> times,
                               IReadOnlyList<double> totals, IReadOnlyList<bool> isNgFlags,
                               double std, double upper, double lower, string workOrder)
        {
            void Apply()
            {
                _replayValues.Clear();
                _replayValues.AddRange(values);
                _replayTimes.Clear();
                _replayTotals.Clear();
                _replayIsNg.Clear();
                _replayExceedPoints.Clear();

                double sum = 0;
                double fallbackTotal = 0;
                int ok = 0;
                int ng = 0;

                for (int i = 0; i < values.Count; i++)
                {
                    double val = values[i];
                    sum += val;

                    DateTime t = i < times.Count ? times[i] : DateTime.Now;
                    _replayTimes.Add(t);

                    double tot;
                    if (i < totals.Count)
                    {
                        tot = totals[i];
                        fallbackTotal = tot;
                    }
                    else
                    {
                        fallbackTotal += val;
                        tot = fallbackTotal;
                    }
                    _replayTotals.Add(tot);

                    bool isNg = i < isNgFlags.Count ? isNgFlags[i] : (val > upper || val < lower);
                    _replayIsNg.Add(isNg);
                    if (isNg)
                    {
                        ng++;
                        string dir = val > upper ? "超上限" : "超下限";
                        _replayExceedPoints.Add(new ExceedPointRecord(i + 1, val, tot, t, dir));
                    }
                    else
                    {
                        ok++;
                    }
                }

                _replaySum = sum;
                _replayOkCount = ok;
                _replayNgCount = ng;

                _replayStandard = std;
                _replayUpper = upper;
                _replayLower = lower;
                _hasReplayLimits = upper > 0 || lower > 0 || std > 0;

                _isReplaying = true;

                // 回放从第一个点开始看，并恢复自动跟随
                _xStep = 25.0;
                _panX = 0;
                _isDragging = false;
                IsFollowing = true;
                UpdateFollowPanX();

                UpdateReplayUi(workOrder);
                RedrawChart();
                DataUpdated?.Invoke();
            }

            if (Dispatcher.UIThread.CheckAccess()) Apply();
            else Dispatcher.UIThread.Post(Apply);
        }

        /// <summary>
        /// 退出回放：丢弃回放缓存，立刻回到实时画面（无实时数据时即为空表）
        /// </summary>
        public void ExitReplay()
        {
            void Apply()
            {
                if (!_isReplaying) return;

                _replayValues.Clear();
                _replayTimes.Clear();
                _replayTimes.TrimExcess();
                _replayTotals.Clear();
                _replayIsNg.Clear();
                _replayExceedPoints.Clear();
                _replaySum = 0;
                _replayOkCount = 0;
                _replayNgCount = 0;
                _hasReplayLimits = false;
                _isReplaying = false;

                // 回到实时视图：复位缩放，跟随最新数据
                _xStep = 25.0;
                _panX = 0;
                _isDragging = false;
                IsFollowing = true;
                UpdateFollowPanX();

                UpdateReplayUi();
                RedrawChart();
                DataUpdated?.Invoke();
            }

            if (Dispatcher.UIThread.CheckAccess()) Apply();
            else Dispatcher.UIThread.Post(Apply);
        }

        /// <summary>
        /// 刷新回放态界面：顶栏角标显隐 + 清空按钮禁用
        /// </summary>
        private void UpdateReplayUi(string workOrder = "")
        {
            if (_replayBadge != null) _replayBadge.IsVisible = _isReplaying;
            if (_replayBadgeText != null)
            {
                _replayBadgeText.Text = string.IsNullOrWhiteSpace(workOrder) ? "回放中" : $"回放中 · {workOrder}";
            }
            if (_clearButton != null)
            {
                _clearButton.IsEnabled = !_isReplaying;
                ToolTip.SetTip(_clearButton, _isReplaying ? "回放中不可清空（退出回放后可清空）" : "清空当前图表缓冲区");
            }

            ReplayStateChanged?.Invoke(_isReplaying);
        }

        /// <summary>
        /// 清空折线图数据逻辑
        /// </summary>
        public void ClearData()
        {
            // 已在 UI 线程时直接执行，保证外部“确认清空”后指标复位顺序稳定
            if (Dispatcher.UIThread.CheckAccess())
            {
                ClearDataCore();
            }
            else
            {
                Dispatcher.UIThread.Post(ClearDataCore);
            }
        }

        /// <summary>
        /// 清空折线图数据的实际执行体
        /// </summary>
        private void ClearDataCore()
        {
            // 回放期间禁止清空：避免误清实时采集缓冲区
            if (_isReplaying) return;

            _valueBuffer.Clear();       // 清空实测数值缓存
            _timeBuffer.Clear();        // 清空时间戳缓存
            _totalBuffer.Clear();
            _isNgBuffer.Clear();
            _liveExceedPoints.Clear();
            _liveSum = 0;
            _liveRunningTotal = 0;
            _livePointSerial = 0;
            _liveOkCount = 0;
            _liveNgCount = 0;
            _panX = 0;                  // 视口复位
            _upAlarmActive = false;     // 报警状态一并复位
            _downAlarmActive = false;
            IsFollowing = true;        // 恢复跟随
            UpdateBadge();
            RedrawChart();
            DataUpdated?.Invoke();      // 触发更新回调
            LogService.Info("图表：已清空内存数据（历史 CSV 文件保留）");
        }

        /// <summary>
        /// 复位视角逻辑：把时间轴缩放倍率和位置还原
        /// </summary>
        public void ResetView()
        {
            Dispatcher.UIThread.Post(() =>
            {
                _xStep = 25.0;              // 间距恢复默认 25px
                IsFollowing = true;        // 恢复自动跟随
                UpdateFollowPanX();         // 重新计算吸附
                UpdateBadge();
                RedrawChart();
                LogService.Info("图表：视口已复位（缩放与平移已还原）");
            });
        }

        /// <summary>
        /// 刷新顶栏右侧“[跟随中]/[手动视角]”提示角标
        /// </summary>
        private void UpdateBadge()
        {
            if (_followStatusBadge != null)
            {
                _followStatusBadge.Text = _isFollowing ? "[跟随中]" : "[手动视角]";
                _followStatusBadge.Foreground = _isFollowing ? Brushes.LimeGreen : Brushes.Orange;
            }
        }

        /// <summary>
        /// 顶栏“复位视角”按钮点击事件处理器
        /// </summary>
        private void OnResetViewClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            ResetView();
        }

        /// <summary>
        /// 顶栏“清空”按钮点击事件处理器
        /// </summary>
        private void OnClearDataClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            // 不在控件内部直接清空，先抛给上层界面弹二次确认，确认后才执行 ClearData()
            ClearRequested?.Invoke();
        }

        /// <summary>
        /// 数据入口（任意线程可调用）：把数据封送到界面线程后交给 <see cref="UpdateChartCore"/> 处理
        /// </summary>
        private void UpdateChart(object rawInput)
        {
            Dispatcher.UIThread.Post(() => UpdateChartCore(rawInput));
        }

        /// <summary>
        /// 核心数据解析与流式吞吐流水线（必须在界面线程上执行）
        /// 接收外部传入的任意格式字符串，如 "30.125"、"12.3, 45.6\n78.9"
        /// 具备多值解析、时间锚定、存盘入队、10万点滑动窗口切除与黄金视口吸附。
        /// </summary>
        private void UpdateChartCore(object rawInput)
        {
            try
            {
                if (rawInput == null) return;
                string currentStr = rawInput.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(currentStr)) return;

                // 1. 全局多符号拆分：兼容逗号、分号、空格、Tab制表符以及换行符
                var parts = currentStr.Split(new[] { ',', ';', ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                var newValues = new List<double>();
                foreach (var part in parts)
                {
                    // 优先以不变区域文化解析浮点数（防止某些欧洲操作系统逗号当小数点的Bug）
                    if (double.TryParse(part.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ||
                        double.TryParse(part.Trim(), out d))
                    {
                        newValues.Add(d);
                    }
                }

                if (newValues.Count == 0)
                {
                    // 无法解析为数字：30 秒内只记录一次，避免异常数据流把日志刷爆
                    if (DateTime.Now - _lastInvalidDataLog > TimeSpan.FromSeconds(30))
                    {
                        _lastInvalidDataLog = DateTime.Now;
                        string preview = currentStr.Length > 80 ? currentStr.Substring(0, 80) + "..." : currentStr;
                        LogService.Warn($"收到无法解析的数据（已忽略）: {preview}");
                    }
                    return;
                }

                // 2. 为本次进入的每一个数值打上毫秒级的到达时间戳，并同步维护实时 OK/NG 与超限点统计
                var incomingTimes = new List<DateTime>();
                foreach (var val in newValues)
                {
                    var t = DateTime.Now;
                    _valueBuffer.Add(val);
                    _timeBuffer.Add(t);
                    incomingTimes.Add(t);

                    _liveSum += val;
                    _liveRunningTotal += val;
                    _livePointSerial++;
                    _totalBuffer.Add(_liveRunningTotal);

                    bool isNg = val > UpperLimit || val < LowerLimit;
                    _isNgBuffer.Add(isNg);
                    if (isNg)
                    {
                        _liveNgCount++;
                        string dir = val > UpperLimit ? "超上限" : "超下限";
                        _liveExceedPoints.Add(new ExceedPointRecord(_livePointSerial, val, _liveRunningTotal, t, dir));
                    }
                    else
                    {
                        _liveOkCount++;
                    }
                }

                // 2.1 上下限超差报警检测：仅在“进入报警 / 恢复正常”的瞬间落日志
                CheckAlarm(newValues);

                // 3. 【核心第一步】：数据交给后台存盘队列，由后台线程写入工单 CSV 文件，保证 0 漏点且不阻塞界面
                //    入队后 newValues / incomingTimes 的所有权转交给队列，本方法不再修改它们
                CsvBackgroundWriter.Enqueue(ChartTitle, StandardValue, UpperLimit, LowerLimit, newValues, incomingTimes);

                // 4. 【内存防爆保护】：环形缓冲区滑动窗口（保持 <= 10 万点）
                //    丢弃最老的数据只移动头指针，不再搬移整个数组；
                //    累计均值与 OK/NG 计数仍按实际被丢弃的点重算，结果与改动前一致。
                if (_valueBuffer.Count > MaxPoints)
                {
                    int removeCount = _valueBuffer.Count - MaxPoints;
                    for (int k = 0; k < removeCount; k++)
                    {
                        _liveSum -= _valueBuffer[k];
                        if (_isNgBuffer[k]) _liveNgCount = Math.Max(0, _liveNgCount - 1);
                        else _liveOkCount = Math.Max(0, _liveOkCount - 1);
                    }
                    _valueBuffer.TrimOldest(removeCount);
                    _timeBuffer.TrimOldest(removeCount);
                    _totalBuffer.TrimOldest(removeCount);
                    _isNgBuffer.TrimOldest(removeCount);
                    if (_liveExceedPoints.Count > 5000)
                    {
                        _liveExceedPoints.RemoveRange(0, _liveExceedPoints.Count - 5000);
                    }
                }

                // 5. 如果处于跟随模式，且用户没有按住鼠标拖拽，自动平移视口追随最新数据
                if (!_isDragging && _isFollowing)
                {
                    UpdateFollowPanX();
                }

                // 6. 合并重绘：无论数据多快，界面每秒最多重绘约 30 次；重绘时一并通知上层刷新指标统计
                ScheduleDataRedraw();
            }
            catch (Exception ex)
            {
                LogService.Error($"图表数据处理异常: {ex.Message}");
            }
        }

        /// <summary>
        /// 上下限超差报警检测
        /// 每批新数据只比较极值，并且只在状态翻转（正常→超差、超差→正常）时写运行日志，
        /// 既保证报警可追溯，又不会因为连续超差把日志文件撑爆。
        /// </summary>
        private void CheckAlarm(IReadOnlyList<double> values)
        {
            if (values.Count == 0) return;

            double maxVal = values.Max();
            double minVal = values.Min();
            string cable = string.IsNullOrWhiteSpace(ChartTitle) ? "未命名工单" : ChartTitle;

            // 上限报警
            if (!_upAlarmActive && maxVal > UpperLimit)
            {
                _upAlarmActive = true;
                LogService.Warn($"【超上限报警】{cable} 实测值 {maxVal:F3} > 上限 {UpperLimit:F3}");
            }
            else if (_upAlarmActive && maxVal <= UpperLimit)
            {
                _upAlarmActive = false;
                LogService.Info($"【上限恢复】{cable} 实测值已回到上限 {UpperLimit:F3} 以内（本批最大 {maxVal:F3}）");
            }

            // 下限报警
            if (!_downAlarmActive && minVal < LowerLimit)
            {
                _downAlarmActive = true;
                LogService.Warn($"【超下限报警】{cable} 实测值 {minVal:F3} < 下限 {LowerLimit:F3}");
            }
            else if (_downAlarmActive && minVal >= LowerLimit)
            {
                _downAlarmActive = false;
                LogService.Info($"【下限恢复】{cable} 实测值已回到下限 {LowerLimit:F3} 以上（本批最小 {minVal:F3}）");
            }
        }

        /// <summary>
        /// 安全计算获取折线画布的有效物理像素宽度
        /// </summary>
        private double GetCanvasWidth()
        {
            if (_canvas != null && _canvas.Bounds.Width > 10) return _canvas.Bounds.Width;
            if (this.Bounds.Width > 100) return this.Bounds.Width - 80;
            return 800; // 兜底默认宽度
        }

        /// <summary>
        /// 跟随模式的摇杆控制算法：自动计算最新数据是否应该平移画布，
        /// 确保新生成的数据永远粘在屏幕 80% 相对位置的最佳视觉观察点。
        /// </summary>
        private void UpdateFollowPanX()
        {
            double w = GetCanvasWidth();
            if (w < 10) return;

            // 计算最新一个数据点在全局世界坐标系下的绝对物理 X 位置
            double lastPointX = Math.Max(0, (ActiveValues.Count - 1) * _xStep);
            // 黄金观察点：屏幕右侧 80% 处（留出右侧 20% 空白展示未来走向）
            double targetX = w * 0.8;

            // 数据量还很少时，停在最左侧不动
            if (lastPointX < targetX)
            {
                _panX = 0;
            }
            else
            {
                // 数据超出了 80% 范围，平移视口将最新点锁定在 80%
                _panX = targetX - lastPointX;
            }
        }

        /// <summary>
        /// 核心渲染引擎：基于屏幕绝对坐标系重新结算所有的图形节点位置。
        /// 包含自适应微观局部动态聚焦算法 (方案A)、空气墙物理碰撞检测、以及视口外节点裁剪优化。
        /// </summary>
        private void RedrawChart()
        {
            if (_canvas == null || _polyline == null || _xAxisCanvas == null) return;

            if (_canvas.Background == null) _canvas.Background = Brushes.Transparent;
            _canvas.RenderTransform = null;
            _xAxisCanvas.RenderTransform = null;

            _polyline.StrokeThickness = 2.0;

            // 当前参与绘制的数据源（回放时读回放缓存，实时时读实时缓存）
            var values = ActiveValues;

            double w = GetCanvasWidth();
            double h = _canvas.Bounds.Height;
            if (w < 10 || h < 10) return;

            // 画布上下各预留 8px 像素安全边距，防止折线恰好顶格时被边缘线裁切
            double padding = 8.0;
            double actualH = h - 2 * padding;

            // ========== 核心算法：微观局部动态自适应缩放 (方案 A) ==========
            double currentMin = 0.0;
            double currentMax = YRangeMax > 0.1 ? YRangeMax : 1000.0;

            if (_isAutoYScale || _isReplaying)
            {
                // 1. O(可见视口) 计算当前屏幕内数据的极值与均值（绝不遍历全部 10 万点）
                int visStart = Math.Max(0, (int)Math.Floor((-50 - _panX) / _xStep));
                int visEnd = Math.Min(values.Count - 1, (int)Math.Ceiling((w + 50 - _panX) / _xStep));

                if (visStart > visEnd && values.Count > 0)
                {
                    visStart = Math.Max(0, values.Count - 50);
                    visEnd = values.Count - 1;
                }

                if (values.Count > 0 && visStart <= visEnd)
                {
                    double minV = double.MaxValue;
                    double maxV = double.MinValue;
                    double visSum = 0;
                    int visCount = 0;

                    for (int i = visStart; i <= visEnd; i++)
                    {
                        double v = values[i];
                        if (v < minV) minV = v;
                        if (v > maxV) maxV = v;
                        visSum += v;
                        visCount++;
                    }
                    double avgV = visSum / Math.Max(1, visCount);

                    // 判断辅助线（标准值、上下限）是否属于当前数据的量级邻域，避免远隔千里（如默认 2500）的无效预设撑爆量程
                    double thresholdSpan = Math.Max(2.0, Math.Max(maxV - minV, Math.Abs(avgV) * 0.4));

                    bool stdRelevant = Math.Abs(EffStandardValue - avgV) <= thresholdSpan;
                    bool upperRelevant = Math.Abs(EffUpperLimit - avgV) <= thresholdSpan;
                    bool lowerRelevant = Math.Abs(EffLowerLimit - avgV) <= thresholdSpan;

                    // 若工艺标准和上下限设定在合理公差范围内，量程必须包容它们，让工人看得见公差红线
                    if (stdRelevant)
                    {
                        minV = Math.Min(minV, EffStandardValue);
                        maxV = Math.Max(maxV, EffStandardValue);
                    }
                    if (upperRelevant)
                    {
                        maxV = Math.Max(maxV, EffUpperLimit);
                    }
                    if (lowerRelevant)
                    {
                        minV = Math.Min(minV, EffLowerLimit);
                    }

                    double span = maxV - minV;
                    // 防止完全一条水平直线时跨度为0导致除以零错误
                    if (span < 0.05)
                    {
                        span = 0.1;
                        double center = (minV + maxV) / 2.0;
                        minV = center - 0.05;
                        maxV = center + 0.05;
                    }

                    // 上下各留 15% 呼吸空间，使波形跳动饱满且美观
                    double margin = span * 0.15;
                    currentMin = minV - margin;
                    currentMax = maxV + margin;
                }
                else
                {
                    // 暂无数据时，若配置了标准值，聚焦于标准值附近
                    if (EffStandardValue > 0)
                    {
                        currentMin = Math.Max(0, EffStandardValue * 0.9);
                        currentMax = EffStandardValue * 1.1;
                    }
                }
            }

            // 同步刷新左侧 Y 轴顶底刻度文本（带 3 位小数精准反馈）
            if (_topAxisLabel != null)
            {
                _topAxisLabel.Text = currentMax.ToString("F3");
            }
            if (_bottomAxisLabel != null)
            {
                _bottomAxisLabel.Text = currentMin.ToString("F3");
            }

            // ========== 拖拽空气墙物理规则碰撞检测 ==========
            double lastPointX = Math.Max(0, (values.Count - 1) * _xStep);

            // 【规则一向右拖壁垒】：向右拖拽查看老数据时，最多拖到最新数据卡在80%的地方（限制看未来空气）
            double minPanX = (w * 0.8) - lastPointX;
            if (minPanX > 0) minPanX = 0;

            // 【规则二向左拖壁垒】：向左滑回看新数据时，最多只能拖到第一个点到达Y轴（不允许轴分离）
            double maxPanX = 0;

            // 如果撞壁，锁死 _panX 不让它继续滑行产生视口脱节
            if (_panX < minPanX && !_isFollowing) _panX = minPanX;
            if (_panX > maxPanX) _panX = maxPanX;

            double spanY = currentMax - currentMin;
            if (spanY < 0.000001) spanY = 1.0;

            // ========== O(可见窗口) 几何与圆点渲染：10 万点回放/拖拽保持零卡顿 ==========
            int polyStart = Math.Max(0, (int)Math.Floor((-w - _panX) / _xStep));
            int polyEnd = Math.Min(values.Count - 1, (int)Math.Ceiling((w * 2 - _panX) / _xStep));

            var polylinePoints = new List<Point>(Math.Max(0, polyEnd - polyStart + 1));

            // 每次重绘先清空旧的圆点和文本标签
            _canvas.Children.RemoveAll(_canvas.Children.Where(c => c is Ellipse || c is TextBlock).ToList());
            bool showDetails = _xStep >= 10.0;

            for (int i = polyStart; i <= polyEnd; i++)
            {
                double px = i * _xStep + _panX;
                double safeVal = values[i];
                double py = (h - padding) - ((safeVal - currentMin) / spanY * actualH);
                py = Math.Clamp(py, padding, h - padding);

                var pt = new Point(px, py);
                polylinePoints.Add(pt);

                if (showDetails && px >= -50 && px <= w + 50)
                {
                    IBrush dotColor = i % 2 == 0 ? Brushes.Red : Brushes.Orange;
                    var dot = new Ellipse { Width = 6, Height = 6, Fill = dotColor, StrokeThickness = 1, Stroke = Brushes.White };
                    Canvas.SetLeft(dot, px - 3);
                    Canvas.SetTop(dot, py - 3);
                    _canvas.Children.Add(dot);

                    var label = new TextBlock
                    {
                        Text = safeVal.ToString("F3"),
                        Foreground = dotColor,
                        FontSize = 10,
                        FontWeight = FontWeight.SemiBold,
                        Width = 70,
                        TextAlignment = TextAlignment.Center
                    };
                    Canvas.SetLeft(label, px - 35);
                    Canvas.SetTop(label, i % 2 == 0 ? py - 22 : py + 8);
                    _canvas.Children.Add(label);
                }
            }
            _polyline.Points = polylinePoints;

            // ========== 底部 X 轴采样序号生成（仅计算视口区间） ==========
            _xAxisCanvas.Children.Clear();
            int stepCount = _xStep < 40 ? (int)Math.Ceiling(40 / _xStep) : 1;
            int tickStart = Math.Max(0, (int)Math.Floor((-50 - _panX) / _xStep));
            tickStart = (tickStart / stepCount) * stepCount;
            int tickEnd = Math.Min(values.Count - 1, (int)Math.Ceiling((w + 50 - _panX) / _xStep));
            for (int i = tickStart; i <= tickEnd; i += stepCount)
            {
                double px = i * _xStep + _panX;
                if (px >= -50 && px <= w + 50)
                {
                    var label = new TextBlock { Text = (i + 1).ToString(), Foreground = Brushes.Gray, FontSize = 10, Width = 40, TextAlignment = TextAlignment.Center };
                    Canvas.SetLeft(label, px - 20);
                    Canvas.SetTop(label, 2);
                    _xAxisCanvas.Children.Add(label);
                }
            }

            // 刷新右下角 Total 统计数
            if (_totalCountLabel != null)
            {
                _totalCountLabel.Text = $"Total: {values.Count}";
            }

            // 调度更新工艺上下限与均值辅助线（O(1) 均值读取）
            UpdateLimitLines(h, padding, currentMin, currentMax, actualH, AverageValue, values.Count > 0);
        }

        /// <summary>
        /// 用于辅助线文本标签碰撞检测的中间数据结构
        /// </summary>
        private class LabelCollisionItem
        {
            public TextBlock Label { get; set; } = null!; // 对应的文本控件
            public double ExactY { get; set; }           // 真实物理数学 Y 坐标
            public double AdjustedY { get; set; }        // 避让碰撞后调整的 Y 坐标
            public string Text { get; set; } = "";       // 展示的文本内容（如“标准: 30.000”）
        }

        /// <summary>
        /// 辅助线更新与 1D Relaxation 智能标签碰撞避让算法
        /// 核心设计：横线（Line）必须严谨保持在真实物理坐标上；
        /// 文本标签（Label）如果发生相互重叠遮挡（间距 < 16px），自动沿 Y 轴平滑上下推移错开！
        /// </summary>
        private void UpdateLimitLines(double h, double padding, double currentMin, double currentMax, double actualH, double avgValue, bool hasData)
        {
            if (_canvas == null) return;
            double span = currentMax - currentMin;
            if (span < 0.000001) span = 1.0;

            // 1. 物理辅助横线更新（保持真实物理位置不变）
            void UpdateLineOnly(Line? line, double val, bool show)
            {
                if (line == null) return;
                // 仅当数值在当前视口范围（包括边缘 5% 缓冲区）内时才绘制，否则隐藏
                if (!show || val > currentMax + span * 0.05 || val < currentMin - span * 0.05)
                {
                    line.IsVisible = false;
                    return;
                }
                // 真实物理 Y 坐标映射
                double y = (h - padding) - ((val - currentMin) / span * actualH);
                y = Math.Clamp(y, padding, h - padding);
                line.IsVisible = true;
                // 横贯整个画布绘制无限长水平虚线
                line.StartPoint = new Point(-1000000, y);
                line.EndPoint = new Point(5000000, y);
            }

            // 更新四条辅助线的位置
            UpdateLineOnly(_upperLine, EffUpperLimit, true);
            UpdateLineOnly(_lowerLine, EffLowerLimit, true);
            UpdateLineOnly(_stdLine, EffStandardValue, true);
            UpdateLineOnly(_avgLine, avgValue, hasData);

            // 2. 收集需要显示的文本标签，用于智能避让重叠
            var activeLabels = new List<LabelCollisionItem>();

            void CollectLabel(TextBlock? label, double val, string prefix, bool show)
            {
                if (label == null) return;
                // 不在视口范围内的标签不显示
                if (!show || val > currentMax + span * 0.05 || val < currentMin - span * 0.05)
                {
                    label.IsVisible = false;
                    return;
                }
                double y = (h - padding) - ((val - currentMin) / span * actualH);
                y = Math.Clamp(y, padding, h - padding);
                activeLabels.Add(new LabelCollisionItem
                {
                    Label = label,
                    ExactY = y,
                    AdjustedY = y,
                    Text = prefix + val.ToString("F3")
                });
            }

            CollectLabel(_upperLabel, EffUpperLimit, "上限: ", true);
            CollectLabel(_lowerLabel, EffLowerLimit, "下限: ", true);
            CollectLabel(_stdLabel, EffStandardValue, "标准: ", true);
            CollectLabel(_avgLabel, avgValue, "均值: ", hasData);

            // 隐藏未在 activeLabels 中的所有辅助标签
            if (_upperLabel != null && !activeLabels.Any(x => x.Label == _upperLabel)) _upperLabel.IsVisible = false;
            if (_lowerLabel != null && !activeLabels.Any(x => x.Label == _lowerLabel)) _lowerLabel.IsVisible = false;
            if (_stdLabel != null && !activeLabels.Any(x => x.Label == _stdLabel)) _stdLabel.IsVisible = false;
            if (_avgLabel != null && !activeLabels.Any(x => x.Label == _avgLabel)) _avgLabel.IsVisible = false;

            if (activeLabels.Count == 0) return;

            // 3. 标签智能避让算法 (1D Relaxation Collision Resolution)
            // 按照 Y 坐标从上至下排序（Y 越小越靠近顶部）
            activeLabels.Sort((a, b) => a.ExactY.CompareTo(b.ExactY));

            const double MinSpacing = 16.0; // 11.5号字舒适行高避让阈值（至少间隔16px）

            // 迭代多轮进行双向挤压避让松弛
            for (int pass = 0; pass < 6; pass++)
            {
                bool adjusted = false;
                for (int i = 0; i < activeLabels.Count - 1; i++)
                {
                    double overlap = MinSpacing - (activeLabels[i + 1].AdjustedY - activeLabels[i].AdjustedY);
                    if (overlap > 0)
                    {
                        adjusted = true;
                        // 重叠了：上面的往上推一半，下面的往下挤一半
                        double halfShift = overlap / 2.0;
                        activeLabels[i].AdjustedY -= halfShift;
                        activeLabels[i + 1].AdjustedY += halfShift;
                    }
                }
                if (!adjusted) break;
            }

            // 4. 边界吸附限制：不遮挡顶部刻度（TopAxisLabel ~32px）与底部刻度（BottomAxisLabel ~h - 22px）
            double topLimit = 32.0;
            double bottomLimit = h - 22.0;

            // 顶部向下推移边界保护
            for (int i = 0; i < activeLabels.Count; i++)
            {
                if (activeLabels[i].AdjustedY < topLimit)
                {
                    activeLabels[i].AdjustedY = topLimit;
                }
                if (i > 0 && activeLabels[i].AdjustedY < activeLabels[i - 1].AdjustedY + MinSpacing)
                {
                    activeLabels[i].AdjustedY = activeLabels[i - 1].AdjustedY + MinSpacing;
                }
            }

            // 底部向上回拉边界保护
            for (int i = activeLabels.Count - 1; i >= 0; i--)
            {
                if (activeLabels[i].AdjustedY > bottomLimit)
                {
                    activeLabels[i].AdjustedY = bottomLimit;
                }
                if (i < activeLabels.Count - 1 && activeLabels[i].AdjustedY > activeLabels[i + 1].AdjustedY - MinSpacing)
                {
                    activeLabels[i].AdjustedY = activeLabels[i + 1].AdjustedY - MinSpacing;
                }
            }

            // 5. 将计算出的避让坐标安全赋值到 Canvas 上
            foreach (var item in activeLabels)
            {
                item.Label.IsVisible = true;
                item.Label.Text = item.Text;
                Canvas.SetTop(item.Label, item.AdjustedY - 7); // -7 像素居中对齐参考虚线
            }
        }

        /// <summary>
        /// 鼠标滚轮缩放事件响应
        /// 以鼠标指针当前所在的物理像素位置为不动中心点，进行精准以鼠为轴放大缩小。
        /// </summary>
        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (_canvas == null) return;

            // 获取鼠标在画布中的当前坐标
            var currentPos = e.GetPosition(_canvas);
            // 滚轮向上放大，滚轮向下缩小
            double zoomFactor = e.Delta.Y > 0 ? ZoomSpeed : 1.0 / ZoomSpeed;
            double oldXStep = _xStep;
            // 限制缩放步长在安全边界内
            double newXStep = Math.Clamp(_xStep * zoomFactor, MinXStep, MaxXStep);

            if (oldXStep == newXStep) return;
            _xStep = newXStep;

            // 以鼠标位置为锚点重新结算 _panX，保证放缩时鼠标下的数据点位置纹丝不动！
            _panX = currentPos.X - (currentPos.X - _panX) * (_xStep / oldXStep);
            IsFollowing = false; // 用户主动滚动滚轮放大时，自动切为手动视角，暂停吸附跟随

            UpdateBadge();
            RedrawChart();
        }

        /// <summary>
        /// 鼠标左键按下事件：开启拖拽平移模式
        /// </summary>
        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _isDragging = true;
                _lastMousePos = e.GetPosition(this);
                // 鼠标指针变为“抓手”手势
                Cursor = new Cursor(StandardCursorType.Hand);
                // 捕获鼠标指针，防止拖拽过快甩出窗口导致事件丢失
                e.Pointer.Capture(this);
                e.Handled = true;
                IsFollowing = false; // 拖拽时立即暂停自动跟随，方便工人仔细检查历史波形
                UpdateBadge();
            }
        }

        /// <summary>
        /// 鼠标在界面上滑动移动事件：横向拖拽平移图表
        /// </summary>
        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_isDragging && _canvas != null)
            {
                var currentPos = e.GetPosition(this);
                // 视口横向偏移量累加两帧之间的鼠标位移差
                _panX += currentPos.X - _lastMousePos.X;
                _lastMousePos = currentPos;
                // 重绘图表
                RedrawChart();
            }
        }

        /// <summary>
        /// 鼠标左键松开释放事件：结束拖拽，并进行边界与跟随吸附判断
        /// </summary>
        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            if (_isDragging)
            {
                _isDragging = false;
                Cursor = Cursor.Default; // 恢复默认箭头光标
                e.Pointer.Capture(null); // 释放鼠标捕获

                double w = GetCanvasWidth();
                double lastPointX = Math.Max(0, (ActiveValues.Count - 1) * _xStep);
                double targetPanX = (w * 0.8) - lastPointX;
                if (targetPanX > 0) targetPanX = 0;

                // 智能判定：如果用户把画面拖回了最右侧最新数据处（距离小于 50px），
                // 自动恢复【跟随中】模式，省去用户再去手动点一次“复位视角”按钮的繁琐。
                if (Math.Abs(_panX - targetPanX) < 50)
                {
                    IsFollowing = true;
                    _panX = targetPanX;
                }
                UpdateBadge();
                RedrawChart();
            }
        }
    }
}
