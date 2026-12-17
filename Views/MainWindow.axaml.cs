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

        // 清空确认框 / 退出确认框防重入标记
        private bool _clearDialogOpen = false;
        private bool _closeDialogOpen = false;
        private bool _confirmedClose = false;

        // 方案弹窗流程防重入标记（新建/切换/另存共用一个模态流程）
        private bool _schemeDialogOpen = false;

        // 图表绘参保存保护确认框防重入标记
        private bool _chartParamsDialogOpen = false;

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
        /// 主窗口关闭：封屏态直接拦截；未封屏态弹出二次确认框防误触关闭
        /// </summary>
        protected override void OnClosing(WindowClosingEventArgs e)
        {
            // 系统关机或应用级强制关闭不弹模态框阻塞
            if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
            {
                LogService.Info($"主窗口关闭（{e.CloseReason}），程序准备退出");
                base.OnClosing(e);
                return;
            }

            // 单应用模式下禁止常规关窗，避免现场误触退出
            if (DataContext is MainWindowViewModel vmKiosk && vmKiosk.IsKioskMode)
            {
                e.Cancel = true;
                LogService.Warn("单应用模式：已拦截窗口关闭操作（请用 Ctrl+Alt+Shift+Q 或关闭工具页开关退出）");
                return;
            }

            // 未封屏状态：需二次确认后才允许退出
            if (!_confirmedClose)
            {
                e.Cancel = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(ConfirmAndCloseAsync);
                return;
            }

            LogService.Info("主窗口关闭，程序准备退出");
            base.OnClosing(e);
        }

        /// <summary>
        /// 窗口已关闭：统一释放通讯、PLC 与封屏按键屏蔽，并写完后台存盘队列与延迟保存的配置。
        /// 不做这一步时，程序退出后队列里尚未写出的测量数据会丢失。
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            if (DataContext is not MainWindowViewModel vm) return;

            try
            {
                vm.Shutdown();
            }
            catch (Exception ex)
            {
                LogService.Error($"退出收尾异常: {ex.Message}");
            }
        }

        private async void ConfirmAndCloseAsync()
        {
            if (_closeDialogOpen) return;
            _closeDialogOpen = true;

            try
            {
                var dialog = new ConfirmDialog(
                    "退出程序",
                    "确定要关闭监测软件吗？正在进行的采集与通讯将随之停止。",
                    "确定退出",
                    "取消");

                bool confirmed = await dialog.ShowDialog<bool>(this);
                if (!confirmed)
                {
                    LogService.Info("退出程序：用户取消了关闭操作");
                    return;
                }

                _confirmedClose = true;
                Close();
            }
            catch (Exception ex)
            {
                LogService.Error($"退出确认流程异常: {ex.Message}");
            }
            finally
            {
                _closeDialogOpen = false;
            }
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
            if (!AuthService.Can(Permission.ClearChart))
            {
                if (DataContext is MainWindowViewModel vmAuth)
                {
                    vmAuth.StatusMessage = "权限提示：请先登录（操作员或管理员）后再清空图表";
                }
                return;
            }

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
        /// 文件菜单「新建」：先处理未保存修改，再确认断开运行中的通讯，最后重置四组方案参数。
        /// </summary>
        private async void NewSchemeAsync()
        {
            if (_schemeDialogOpen) return;
            if (DataContext is not MainWindowViewModel vm) return;

            _schemeDialogOpen = true;
            try
            {
                if (!await ResolveSchemeDirtyAsync(vm)) return;
                if (!await ConfirmDisconnectForSchemeAsync(vm, "新建方案")) return;

                vm.ResetToNewScheme();
            }
            catch (Exception ex)
            {
                LogService.Error($"新建方案流程异常: {ex.Message}");
                await ShowSchemeErrorAsync("新建方案失败", ex.Message);
            }
            finally
            {
                _schemeDialogOpen = false;
            }
        }

        /// <summary>
        /// 文件菜单「切换」：先选目标方案并读取校验，再处理未保存修改与断开通讯确认，
        /// 最后一次性应用目标方案（含产品/工单标题，不自动重连）。
        /// </summary>
        private async void SwitchSchemeAsync()
        {
            if (_schemeDialogOpen) return;
            if (DataContext is not MainWindowViewModel vm) return;

            _schemeDialogOpen = true;
            try
            {
                var schemes = SchemeService.GetAll();
                var picker = new SchemePickerDialog(schemes, vm.CurrentSchemeFile, vm.SchemeDisplayName);
                string? fileName = await picker.ShowDialog<string?>(this);
                if (string.IsNullOrWhiteSpace(fileName)) return;

                if (!SchemeService.TryLoad(fileName, out SchemeDocument? document, out string loadError) || document == null)
                {
                    await ShowSchemeErrorAsync("读取方案失败", loadError);
                    return;
                }

                if (!await ResolveSchemeDirtyAsync(vm)) return;
                if (!await ConfirmDisconnectForSchemeAsync(vm, "切换方案")) return;

                if (!vm.LoadScheme(fileName, document, out string applyError))
                {
                    await ShowSchemeErrorAsync("切换方案失败", applyError);
                }
            }
            catch (Exception ex)
            {
                LogService.Error($"切换方案流程异常: {ex.Message}");
                await ShowSchemeErrorAsync("切换方案失败", ex.Message);
            }
            finally
            {
                _schemeDialogOpen = false;
            }
        }

        /// <summary>
        /// 文件菜单/快捷键「另存」：弹窗输入方案名称与说明并保存。
        /// </summary>
        private async void SaveAsSchemeAsync()
        {
            if (_schemeDialogOpen) return;
            if (DataContext is not MainWindowViewModel vm) return;

            _schemeDialogOpen = true;
            try
            {
                await SaveSchemeAsDialogAsync(vm);
            }
            catch (Exception ex)
            {
                LogService.Error($"另存方案流程异常: {ex.Message}");
                await ShowSchemeErrorAsync("另存方案失败", ex.Message);
            }
            finally
            {
                _schemeDialogOpen = false;
            }
        }

        /// <summary>
        /// 未保存修改三选一处理：保存（无当前方案时转另存）/ 不保存 / 取消。
        /// 返回 false 表示用户取消或保存失败，调用方必须中止后续方案操作。
        /// </summary>
        private async Task<bool> ResolveSchemeDirtyAsync(MainWindowViewModel vm)
        {
            if (!vm.SchemeDirty) return true;

            var dialog = new UnsavedChangesDialog(vm.SchemeDisplayName);
            UnsavedChangesChoice choice = await dialog.ShowDialog<UnsavedChangesChoice>(this);

            switch (choice)
            {
                case UnsavedChangesChoice.Save:
                    if (vm.HasCurrentScheme)
                    {
                        if (!vm.TrySaveCurrentScheme(out string saveError))
                        {
                            await ShowSchemeErrorAsync("保存方案失败", saveError);
                            return false;
                        }

                        vm.StatusMessage = $"方案已保存：{vm.CurrentSchemeName}";
                        return true;
                    }

                    // 无当前命名方案：保存即转为另存流程
                    return await SaveSchemeAsDialogAsync(vm);

                case UnsavedChangesChoice.Discard:
                    return true;

                default:
                    LogService.Info("方案操作：存在未保存修改，用户已取消");
                    return false;
            }
        }

        /// <summary>
        /// 另存对话框：校验名称、处理同名覆盖确认后写入方案文件。
        /// </summary>
        private async Task<bool> SaveSchemeAsDialogAsync(MainWindowViewModel vm)
        {
            var dialog = new SaveSchemeDialog(vm.CurrentSchemeName, "");
            SaveSchemeResult? result = await dialog.ShowDialog<SaveSchemeResult?>(this);
            if (result == null) return false;

            if (!SchemeService.TryBuildFileName(result.Name, out string fileName, out string nameError))
            {
                await ShowSchemeErrorAsync("方案名称无效", nameError);
                return false;
            }

            if (SchemeService.Exists(fileName))
            {
                var overwriteDialog = new ConfirmDialog(
                    "覆盖已有方案",
                    $"方案「{result.Name}」已存在（{fileName}）。\n是否覆盖保存？旧版本会自动保留为 .bak 备份，覆盖后该方案成为当前方案。",
                    "覆盖保存",
                    "取消");
                if (!await overwriteDialog.ShowDialog<bool>(this)) return false;
            }

            if (!vm.TrySaveSchemeAs(result.Name, result.Description, out string saveError))
            {
                await ShowSchemeErrorAsync("保存方案失败", saveError);
                return false;
            }

            return true;
        }

        /// <summary>
        /// 主通讯或 PLC 任一运行时，应用方案前必须二次确认断开；确认后立即停止两者且不自动重连。
        /// </summary>
        private async Task<bool> ConfirmDisconnectForSchemeAsync(MainWindowViewModel vm, string actionName)
        {
            if (!vm.HasActiveCommunication) return true;

            var dialog = new ConfirmDialog(
                $"{actionName}前断开通讯",
                "主通讯或 PLC 当前正在运行，需要先断开通讯，是否继续？\n\n确认后将立即停止主通讯与 PLC 连接；应用方案后不会自动重连。",
                "断开并继续",
                "取消");

            if (!await dialog.ShowDialog<bool>(this))
            {
                LogService.Info($"{actionName}：用户已取消断开通讯确认");
                return false;
            }

            vm.StopCommunicationsForSchemeChange();
            return true;
        }

        /// <summary>
        /// 图表绘参「保存」保护确认：展示改动明细、CSV 新建/续写提示与通讯运行警告，
        /// 用户明确确认后才把整批草稿应用到 ViewModel；取消则保持现状。
        /// </summary>
        private async void ConfirmAndSaveChartParamsAsync()
        {
            if (_chartParamsDialogOpen) return;
            if (DataContext is not MainWindowViewModel vm) return;

            ChartParamsSavePlan? plan = vm.PendingChartParamsPlan;
            if (plan == null) return;

            _chartParamsDialogOpen = true;
            try
            {
                var dialog = new ConfirmDialog(
                    "保存图表绘参",
                    plan.ConfirmationMessage,
                    "确认保存",
                    "取消");

                bool confirmed = await dialog.ShowDialog<bool>(this);
                if (!confirmed)
                {
                    vm.CancelPendingChartParamsSave();
                    return;
                }

                if (!vm.ApplyChartParams(plan, out string error))
                {
                    await ShowSchemeErrorAsync("保存图表绘参失败", error);
                }
            }
            catch (Exception ex)
            {
                LogService.Error($"保存图表绘参确认流程异常：{ex.Message}");
                await ShowSchemeErrorAsync("保存图表绘参失败", ex.Message);
            }
            finally
            {
                _chartParamsDialogOpen = false;
            }
        }

        /// <summary>
        /// 方案读写异常提示：同时更新状态栏并弹窗告知用户。
        /// </summary>
        private async Task ShowSchemeErrorAsync(string title, string message)
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.StatusMessage = $"{title}：{message}";
            }

            var dialog = new MessageDialog(title, message, "知道了");
            await dialog.ShowDialog(this);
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

                // 勾选“启动即封屏”或上次关闭前处于单应用模式，则启动后自动进入封屏锁定
                if (kioskVm.KioskOnStartup && !kioskVm.IsKioskMode)
                {
                    kioskVm.IsKioskMode = true;
                }
                else if (kioskVm.IsKioskMode)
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

                        // 唤起并分屏时自动收起参数边栏，把宽度让给波形图
                        if (kioskVm.IsSettingsOpen)
                        {
                            kioskVm.IsSettingsOpen = false;
                            LogService.Info("唤起：参数边栏已自动收起");
                        }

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
                            LogService.Info("唤起分屏：左侧为本程序，右侧为被唤起页面，各占屏幕 50%");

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
                    kioskVm.LaunchWakeTargetOnStartup();
                }

                // 图表绘参「保存」：必须先通过保护确认框，确认后才应用草稿（重点提示工单号变更会新建/切换 CSV）
                kioskVm.OnSaveChartParamsRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(ConfirmAndSaveChartParamsAsync);
                };

                // 文件菜单/快捷键的方案流程：新建 / 切换 / 另存
                kioskVm.OnNewSchemeRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(NewSchemeAsync);
                };
                kioskVm.OnSwitchSchemeRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(SwitchSchemeAsync);
                };
                kioskVm.OnSaveAsSchemeRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(SaveAsSchemeAsync);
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
                    // 该事件由 ViewModel 在界面线程上触发（HandleIncomingData 已完成封送），
                    // 且 DataInput 自身也做了跨线程保护，这里无需再排一次队
                    _chartControl.DataInput = data;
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

                // ========== 桥梁5：图表数据产生跳变刷新后的指标与超限统计联动 ==========
                _chartControl.DataUpdated += () =>
                {
                    vm.UpdateMetrics(_chartControl.LatestValue, _chartControl.AverageValue, _chartControl.DataCount);
                    vm.UpdateExceedStats(_chartControl.GetStatisticsSnapshot());
                };

                // ========== 桥梁7：历史 CSV 异步只读回放（10 万点后台读取，不阻塞 UI） ==========
                vm.ReplayRequested += item =>
                {
                    Task.Run(() =>
                    {
                        bool ok = CSVApi.TryReadSeries(
                            item.Info,
                            out var values,
                            out var times,
                            out var totals,
                            out var isNgFlags,
                            out double std,
                            out double upper,
                            out double lower,
                            out string error);

                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (ok)
                            {
                                _chartControl.LoadReplay(values, times, totals, isNgFlags, std, upper, lower, item.WorkOrder);
                                vm.OnReplayStarted(item);
                                LogService.Info($"回放：已加载 {item.FileName}（{values.Count} 点）");
                            }
                            else
                            {
                                vm.StatusMessage = $"[回放失败] {item.FileName}：{error}";
                                LogService.Warn($"回放失败 {item.FileName}：{error}");
                            }
                        });
                    });
                };

                vm.ReplayCloseRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        _chartControl.ExitReplay();
                        vm.OnReplayStopped();
                        vm.UpdateMetrics(_chartControl.LatestValue, _chartControl.AverageValue, _chartControl.DataCount);
                        vm.UpdateExceedStats(_chartControl.GetStatisticsSnapshot());
                        vm.StatusMessage = vm.IsCommActive
                            ? "已退出回放，回到实时最新画面"
                            : "已退出回放（当前无实时数据，图表为空）";
                        LogService.Info("回放：已退出，恢复实时画面");
                    });
                };

                // ========== 桥梁8：Excel 筛选导出（全部 / 仅超标 / 双表） ==========
                vm.ExportExcelRequested += async (exportMode, selectedItem) =>
                {
                    try
                    {
                        string? csvPath = vm.IsCsvReplaying && !string.IsNullOrWhiteSpace(vm.ActiveReplayFilePath)
                            ? vm.ActiveReplayFilePath
                            : selectedItem?.Info.FilePath;

                        string workOrder = vm.IsCsvReplaying && !string.IsNullOrWhiteSpace(vm.ReplayFileName)
                            ? Path.GetFileNameWithoutExtension(vm.ReplayFileName)
                            : (selectedItem != null ? selectedItem.WorkOrder : vm.ChartTitle);

                        System.Collections.Generic.List<CSVApi.CsvDataRow> rows;
                        if (!string.IsNullOrWhiteSpace(csvPath) && File.Exists(csvPath))
                        {
                            rows = await Task.Run(() => CSVApi.ReadRowsFast(csvPath));
                        }
                        else
                        {
                            rows = _chartControl.GetLiveExportRows(vm.ChartTitle);
                        }

                        if (rows.Count == 0)
                        {
                            vm.ExportStatusText = exportMode == "仅超标(NG)" ? "当前数据无超标(NG)记录" : "暂无可导出的数据";
                            vm.StatusMessage = vm.ExportStatusText;
                            return;
                        }

                        string outPath = await Task.Run(() => ExcelExportService.ExportToXlsx(workOrder, exportMode, rows));
                        vm.LastExportedFilePath = outPath;
                        vm.ExportStatusText = $"已导出：{Path.GetFileName(outPath)}";
                        vm.StatusMessage = $"[Excel导出] {outPath}";
                        LogService.Info($"Excel 导出完成（{exportMode}）：{outPath}");
                    }
                    catch (Exception ex)
                    {
                        vm.ExportStatusText = $"导出失败：{ex.Message}";
                        vm.StatusMessage = vm.ExportStatusText;
                        LogService.Error($"Excel 导出失败: {ex.Message}");
                    }
                };
            }
        }

        /// <summary>
        /// 双击数据文件行：加载该 CSV 到折线图（回放）
        /// </summary>
        private void OnCsvRowDoubleTapped(object? sender, TappedEventArgs e)
        {
            if (sender is Control control && control.DataContext is CsvRecordItem item &&
                DataContext is MainWindowViewModel vm)
            {
                vm.LoadCsvRecordCommand.Execute(item);
                e.Handled = true;
            }
        }
    }
}
