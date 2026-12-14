using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LineChart.Controls;
using LineChart.Services;
using LineChart.ViewModels;
using System;
using System.IO;
using System.Threading.Tasks;

namespace LineChart.Views
{
    /// <summary>
    /// 主界面代码后置类（Code-Behind）
    /// 核心职责：充当“界面事件连接桥梁”。
    /// 将后台业务模型（MainWindowViewModel）中的通信数据与操作指令，
    /// 精准调度送入高性能自研折线图控件（MyLiveChart）中进行高速渲染。
    /// </summary>
    public partial class MainWindow : Window
    {
        // 引用前台 XAML 中定义的折线图自定义控件实例
        private MyLiveChart? _chartControl;

        // 进入单应用模式前的窗口状态，退出时用于还原
        private WindowState _windowStateBeforeKiosk = WindowState.Normal;

        // 清空确认框是否正在显示：防止重复弹窗
        private bool _clearDialogOpen = false;

        /// <summary>
        /// 主窗口构造函数：初始化界面与组件
        /// </summary>
        public MainWindow()
        {
            // 加载 MainWindow.axaml 中声明的视觉布局、按钮、下拉框与网格
            InitializeComponent();
        }

        /// <summary>
        /// 标题栏空白区域按住左键：拖动窗口
        /// </summary>
        private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (WindowState == WindowState.FullScreen) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount != 1) return;
            if (e.Source is Visual source && source.FindAncestorOfType<Button>() != null) return;
            BeginMoveDrag(e);
        }

        /// <summary>
        /// 双击标题栏：最大化 / 还原切换
        /// </summary>
        private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) => ToggleMaxRestore();

        private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void OnMaxRestoreClick(object? sender, RoutedEventArgs e) => ToggleMaxRestore();

        private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

        private void ToggleMaxRestore() =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        /// <summary>
        /// 主窗口关闭：记录一条退出日志，便于日志文件还原软件使用时段
        /// </summary>
        protected override void OnClosing(WindowClosingEventArgs e)
        {
            // 单应用模式下禁止常规关窗，避免现场误触退出
            if (DataContext is MainWindowViewModel vmKiosk && vmKiosk.IsKioskMode)
            {
                e.Cancel = true;
                LogService.Warn("单应用模式：已拦截窗口关闭操作（请用 Ctrl+Alt+Shift+Q 或关闭工具页开关退出）");
                return;
            }

            LogService.Info("主窗口关闭，程序准备退出");
            base.OnClosing(e);
        }

        /// <summary>
        /// 应用 / 解除单应用模式（Kiosk）
        /// 开启：窗口钉在主屏全屏置顶、禁用缩放，并安装系统按键屏蔽钩子；
        /// 关闭：卸载钩子并还原窗口原始状态。
        /// </summary>
        private void ApplyKioskMode(bool enable)
        {
            if (enable)
            {
                _windowStateBeforeKiosk = WindowState;

                // 先把窗口移动到主屏左上角，再切全屏，保证占据的是工控机主屏幕
                if (WindowState == WindowState.FullScreen) WindowState = WindowState.Normal;
                var primaryScreen = Screens.Primary ?? Screens.ScreenFromWindow(this);
                if (primaryScreen != null)
                {
                    Position = primaryScreen.Bounds.Position;
                }

                WindowState = WindowState.FullScreen;
                Topmost = true;
                CanResize = false;

                KioskService.Enable();
                LogService.Info("单应用模式：窗口已全屏置顶并固定到主屏");
            }
            else
            {
                KioskService.Disable();

                Topmost = false;
                CanResize = true;
                WindowState = _windowStateBeforeKiosk == WindowState.FullScreen
                    ? WindowState.Normal
                    : _windowStateBeforeKiosk;
                _windowStateBeforeKiosk = WindowState.Normal;

                LogService.Info("单应用模式：窗口已恢复正常显示");
            }
        }

        /// <summary>
        /// 清空图表前的二次确认流程
        /// 只有用户在确认框中明确点“确定清空”后才真正清除波形；取消则不产生任何影响。
        /// </summary>
        private async void ConfirmAndClearAsync()
        {
            // 防止用户连续狂点导致叠出多个确认框
            if (_clearDialogOpen) return;
            _clearDialogOpen = true;

            try
            {
                var dialog = new ConfirmDialog(
                    "清空图表",
                    "即将清除当前内存中的全部波形数据，并复位右下角指标。\n历史 CSV 数据文件不受影响，是否继续？",
                    "确定清空");

                bool confirmed = await dialog.ShowDialog<bool>(this);
                if (!confirmed)
                {
                    LogService.Info("清空图表：用户取消了操作");
                    return;
                }

                _chartControl?.ClearData();

                if (DataContext is MainWindowViewModel vm)
                {
                    vm.ResetMetrics();
                    vm.StatusMessage = "图表数据已清空（历史 CSV 保留）";
                }
            }
            catch (Exception ex)
            {
                LogService.Error($"清空确认流程异常: {ex.Message}");
            }
            finally
            {
                _clearDialogOpen = false;
            }
        }

        /// <summary>
        /// 窗口已在屏幕上完全展开并可见后的生命周期回调
        /// 【工业经验】：绝对不要在构造函数里做繁重的跨控件事件绑定，因为此时控件可能尚未完成尺寸测量；
        /// 在 OnOpened 中绑定事件，能 100% 确保界面组件已经就绪，不会发生空引用或尺寸为 0 的 Bug。
        /// </summary>
        protected override void OnOpened(System.EventArgs e)
        {
            base.OnOpened(e);

            // 从 XAML 视觉树中通过 Name="ChartControl" 寻找并持有折线图控件实例
            _chartControl = this.FindControl<MyLiveChart>("ChartControl");

            // ========== 单应用模式（Kiosk）事件接线 ==========
            if (DataContext is MainWindowViewModel kioskVm)
            {
                // 工具页开关 / 工具菜单切换时，真正执行全屏锁定或解除
                kioskVm.OnKioskModeChangedRequested += enable =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplyKioskMode(enable));
                };

                // 现场紧急退出组合：Ctrl+Alt+Shift+Q
                KioskService.EmergencyExitRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (DataContext is MainWindowViewModel v && v.IsKioskMode)
                        {
                            LogService.Warn("单应用模式：检测到紧急退出组合 Ctrl+Alt+Shift+Q");
                            v.IsKioskMode = false;
                        }
                    });
                };

                // 上次关闭前开着单应用模式，则启动后自动恢复锁定
                if (kioskVm.IsKioskMode)
                {
                    ApplyKioskMode(true);
                }

                // 唤起成功后：找到新弹出的窗口，与主程序左右各占屏幕 50%
                kioskVm.OnWakeTargetLaunched += targetPath =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
                    {
                        // 单应用模式（全屏锁定）下不做分屏，避免把锁定界面挤掉
                        if (kioskVm.IsKioskMode) return;

                        IntPtr appHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                        if (appHandle == IntPtr.Zero)
                        {
                            LogService.Warn("唤起分屏：未获取到本程序窗口句柄，已跳过分屏");
                            return;
                        }

                        LogService.Info("唤起分屏：正在等待被唤起的窗口出现...");

                        // exe 目标按进程名精确定位；文件夹目标只认 explorer；
                        // 其余文档/网址才走通用识别，避免误抓无关窗口
                        bool isExe = File.Exists(targetPath) &&
                                     string.Equals(Path.GetExtension(targetPath), ".exe", StringComparison.OrdinalIgnoreCase);
                        string? exePath = isExe ? targetPath : null;
                        string? expectedProcessName = Directory.Exists(targetPath) ? "explorer" : null;

                        IntPtr targetHandle = await WindowLayoutService.WaitForNewWindowAsync(
                            TimeSpan.FromSeconds(8), exePath, expectedProcessName);
                        if (targetHandle == IntPtr.Zero)
                        {
                            LogService.Warn("唤起分屏：未找到被唤起的窗口，已跳过分屏");
                            return;
                        }

                        // 先退出最大化/全屏，否则系统会覆盖我们设置的半屏尺寸
                        if (WindowState == WindowState.Maximized || WindowState == WindowState.FullScreen)
                        {
                            WindowState = WindowState.Normal;
                        }

                        // 临时放宽最小尺寸限制，保证小屏也能压到半屏宽度
                        MinWidth = 420;
                        MinHeight = 300;

                        if (WindowLayoutService.ArrangeSideBySide(appHandle, targetHandle))
                        {
                            LogService.Info("唤起分屏：左侧为被唤起页面，右侧为本程序，各占屏幕 50%");

                            // 部分程序启动后会恢复上次保存的位置，稍后再压一次，确保最终仍是半屏
                            await Task.Delay(400);
                            WindowLayoutService.ArrangeSideBySide(appHandle, targetHandle);
                        }
                        else
                        {
                            LogService.Warn("唤起分屏：窗口排列失败");
                        }
                    });
                };

                // 工具页勾选了“随本程序启动时打开”，则开机自动唤起目标（事件已先挂好，确保也能分屏）
                if (kioskVm.WakeOnStartup && !string.IsNullOrWhiteSpace(kioskVm.WakePath))
                {
                    LogService.Info("随本程序启动，自动唤起预设目标");
                    kioskVm.LaunchWakeTarget();
                }

                // 菜单「登录」：切换到左侧登录页
                var navLogin = this.FindControl<RadioButton>("NavLogin");
                kioskVm.OnOpenLoginPageRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (navLogin != null) navLogin.IsChecked = true;
                    });
                };
            }

            // 判断当前界面的数据上下文是否是 MainWindowViewModel，且折线图控件已成功寻得
            if (DataContext is MainWindowViewModel vm && _chartControl != null)
            {
                // ========== 工业防呆：输入框失焦自动复原校验 ==========
                // 当操作工清空输入框或输入未完成字符后点击其他位置时，自动还原为最后一次合法的配方值
                AddHandler(Avalonia.Input.InputElement.LostFocusEvent, (sender, args) =>
                {
                    if (args.Source is TextBox tb)
                    {
                        string text = tb.Text?.Trim() ?? "";
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            vm.RefreshSettingText();
                        }
                    }
                }, Avalonia.Interactivity.RoutingStrategies.Bubble);

                // ========== 桥梁1：收到串口/网口真实测量数据时 ==========
                // 当通信线程收到下位机传来的数据字符串时，触发此事件
                vm.OnDataReceived += data =>
                {
                    // 【线程安全跨线程调度】：网口和串口运行在后台独立线程中，
                    // Windows 严禁非 UI 线程直接触碰界面控件；
                    // 必须通过 Dispatcher.UIThread.Post 将数据安全封送至主 UI 线程排队消费。
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        // 将数据字符串塞入图表的 DataInput 属性，触发实时折线动态绘制与存盘
                        _chartControl.DataInput = data;
                    });
                };

                // ========== 桥梁2：用户点击顶部“复位视角”按钮时 ==========
                vm.OnResetViewRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        // 命令折线图将 X 轴缩放间距恢复默认，并开启 80% 黄金视口自动跟随
                        _chartControl.ResetView();
                    });
                };

                // ========== 桥梁3：菜单/工具栏“清空数据”统一走二次确认 ==========
                vm.OnClearDataRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(ConfirmAndClearAsync);
                };

                // 图表头部自带的「清空」按钮同样必须先确认
                _chartControl.ClearRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(ConfirmAndClearAsync);
                };

                // ========== 桥梁4：左下角点击“截图”完成后的状态反馈 ==========
                _chartControl.ChartCaptured += msg =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        // 将截图成功并保存至 D:\MyData 的完整路径显示在窗口最底部的状态栏中
                        vm.StatusMessage = msg;
                    });
                };

                // ========== 桥梁6：收到“微观聚焦 / 自动跟随”切换请求时 ==========
                vm.OnToggleAutoYRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (_chartControl != null) _chartControl.IsAutoYScale = !_chartControl.IsAutoYScale;
                    });
                };

                vm.OnToggleFollowRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (_chartControl != null) _chartControl.IsFollowing = !_chartControl.IsFollowing;
                    });
                };

                // ========== 桥梁7：数据菜单“截取图表” ==========
                vm.OnCaptureChartRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (_chartControl == null) return;
                        var res = _chartControl.CaptureChartImage();
                        vm.StatusMessage = res.Message;
                    });
                };

                // ========== 桥梁5：图表数据产生跳变刷新后的指标统计联动 ==========
                _chartControl.DataUpdated += () =>
                {
                    // 当图表新增了一个点，立即通知 ViewModel 刷新右下角指标栏：
                    // 同步更新“最新值”、“全天平均值”与“累计数据总点数”
                    vm.UpdateMetrics(_chartControl.LatestValue, _chartControl.AverageValue, _chartControl.DataCount);
                };
            }
        }
    }
}
