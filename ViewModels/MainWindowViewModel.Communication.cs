using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的通信分区（partial）
    /// 负责三种通信模式的参数、启停控制、状态灯计算与数据汇聚。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // ========== 通信模式与动态面板联动 ==========

        // 通信方式下拉框的可选数据源列表（共 4 种模式）
        public List<string> CommTypes { get; } = new()
        {
            "网络通讯 (服务端)",
            "网络通讯 (客户端)",
            "串口通讯",
            "不使用"
        };

        // 当前选中的通信方式（默认第一项“网络通讯 (服务端)”）
        [ObservableProperty]
        private string _selectedCommType = "网络通讯 (服务端)";

        // 对象数量可选范围（1~4）：一帧数据中包含的测量对象（通道）数
        public List<int> CommObjectCounts { get; } = new() { 1, 2, 3, 4 };

        // 当前选中的对象数量（默认 1）
        [ObservableProperty]
        private int _commObjectCount = 1;

        // ========== 通讯连接页内部切换：通讯连接 / PLC连接 ==========

        // true 时展示 PLC 连接参数页，false 时展示通讯连接参数页
        [ObservableProperty]
        private bool _isPlcTabSelected;

        // 通讯连接参数页是否显示（与 IsPlcTabSelected 互斥）
        public bool IsCommTabSelected => !IsPlcTabSelected;

        partial void OnIsPlcTabSelectedChanged(bool value)
        {
            OnPropertyChanged(nameof(IsCommTabSelected));
        }

        // 切到“通讯连接”页
        [RelayCommand]
        private void SelectCommTab() => IsPlcTabSelected = false;

        // 切到“PLC连接”页
        [RelayCommand]
        private void SelectPlcTab() => IsPlcTabSelected = true;

        // ========== PLC 连接参数（当前仅做界面配置与存档，尚未接入实际 PLC 通讯） ==========

        // PLC 类型下拉框可选项
        public List<string> PlcTypes { get; } = new() { "不使用", "Modbus", "台达Modbus" };

        // 当前选中的 PLC 类型（默认“不使用”）
        [ObservableProperty]
        private string _selectedPlcType = "不使用";

        // PLC 连接方式下拉框可选项
        public List<string> PlcConnectionTypes { get; } = new() { "串口", "TCP", "UDP" };

        // 当前选中的 PLC 连接方式（默认“串口”）
        [ObservableProperty]
        private string _selectedPlcConnectionType = "串口";

        // PLC 主从角色（主站：主动读写 PLC；从站：监听并响应外部 PLC 主站）
        public List<string> PlcRoles { get; } = new() { "主站", "从站" };

        [ObservableProperty]
        private string _selectedPlcRole = "主站";

        // PLC 通讯使用的串口号
        [ObservableProperty]
        private string _plcSerialPort = "COM1";

        // PLC 通讯使用的波特率
        [ObservableProperty]
        private int _plcBaudRate = 9600;

        // PLC 设备 IP 地址 / 从站监听 IP
        [ObservableProperty]
        private string _plcIp = "127.0.0.1";

        // PLC 网络端口号（Modbus TCP/UDP 默认 502，现已开放配置）
        [ObservableProperty]
        private int _plcPort = 502;

        // PLC 反馈超时时间（毫秒）
        [ObservableProperty]
        private int _plcTimeout = 3000;

        // ========== PLC 交互明细（多数据块读写） ==========

        // 交互数量可选范围（1~4）：与 PLC 之间的数据块交互次数
        public List<int> PlcInteractionCounts { get; } = new() { 1, 2, 3, 4 };

        // 当前交互数量（默认 1）
        [ObservableProperty]
        private int _plcInteractionCount = 1;

        // 交互明细行集合：行数由交互数量决定，每行只需填写数据起始地址
        public ObservableCollection<PlcInteractionPoint> PlcInteractionPoints { get; } = new();

        partial void OnPlcInteractionCountChanged(int value) => RebuildPlcInteractionPoints();

        /// <summary>
        /// 按交互数量重建明细行，已有行填写的起始地址原样保留
        /// </summary>
        private void RebuildPlcInteractionPoints()
        {
            int target = Math.Clamp(PlcInteractionCount, 1, 4);
            var oldAddresses = PlcInteractionPoints.Select(p => p.DataStartAddress).ToList();

            foreach (var point in PlcInteractionPoints) point.PropertyChanged -= OnPlcPointChanged;
            PlcInteractionPoints.Clear();

            for (int i = 0; i < target; i++)
            {
                int address = i < oldAddresses.Count ? oldAddresses[i] : 0;
                string dir = i == 0 || i == 1 ? "写入" : "读取";
                string purpose = i switch
                {
                    0 => "写上限",
                    1 => "写下限",
                    2 => "读节距",
                    _ => "读NG/OK"
                };
                var point = new PlcInteractionPoint(i + 1, address, dir, purpose);
                point.PropertyChanged += OnPlcPointChanged;
                point.FieldsChanged += SaveIfReady;
                PlcInteractionPoints.Add(point);
            }
        }

        private void SaveIfReady()
        {
            if (_isInitializing) return;
            if (!SchemeDirty) SchemeDirty = true;
            ScheduleConfigSave();
        }

        /// <summary>
        /// 任一交互行的地址被修改时自动存盘
        /// </summary>
        private void OnPlcPointChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (_isInitializing) return;
            if (!SchemeDirty) SchemeDirty = true;
            ScheduleConfigSave();
        }

        // ========== PLC 连接状态与启停（由 NModbus 独占管理底层链路） ==========

        private PlcModbusService? _plcModbus;

        // PLC 是否已连接
        [ObservableProperty]
        private bool _isPlcConnected;

        // PLC 状态灯文字
        [ObservableProperty]
        private string _plcStatusText = "[未启用]";

        // PLC 状态灯颜色
        [ObservableProperty]
        private string _plcStatusColor = "#757575";

        // PLC 连接按钮文字
        [ObservableProperty]
        private string _plcConnectButtonText = "连接";

        // 上一次连接是否失败（用于状态灯显示红色 [连接失败]）
        private bool _plcLastAttemptFailed;

        // PLC 连接会话代次：每次发起新连接或断开都递增。
        // 旧连接实例的 Close()/Stop() 会同步触发状态事件，而回调是排队投递到 UI 线程的，
        // 若不加代次校验，这些迟到回调会把新连接刚设好的状态覆盖掉（表现为“底层已连上、界面却显示未连接”）。
        private int _plcSessionId;

        // 是否启用 PLC（类型选择“不使用”时整页参数置灰）
        public bool IsPlcEnabled => SelectedPlcType != "不使用";

        // 串口方式：显示并可编辑串口号/波特率
        public bool IsPlcSerialMode => SelectedPlcConnectionType == "串口";

        // 网络方式：显示并可编辑 PLC IP
        public bool IsPlcNetworkMode => SelectedPlcConnectionType is "TCP" or "UDP";

        // 串口字段可编辑：PLC 启用且当前为串口方式
        public bool CanEditPlcSerialFields => IsPlcEnabled && IsPlcSerialMode;

        // PLC IP 可编辑：PLC 启用且当前为网络方式
        public bool CanEditPlcIp => IsPlcEnabled && IsPlcNetworkMode;

        // 连接按钮是否可用
        public bool CanTogglePlc => IsPlcEnabled;

        partial void OnSelectedPlcTypeChanged(string value)
        {
            StopPlcConnection();
            _plcLastAttemptFailed = false;
            RaisePlcUiChanged();
        }

        partial void OnSelectedPlcConnectionTypeChanged(string value)
        {
            StopPlcConnection();
            _plcLastAttemptFailed = false;
            RaisePlcUiChanged();
        }

        partial void OnSelectedPlcRoleChanged(string value)
        {
            StopPlcConnection();
            _plcLastAttemptFailed = false;
            RaisePlcUiChanged();
        }

        /// <summary>
        /// 刷新 PLC 页的显隐/置灰联动与状态灯
        /// </summary>
        private void RaisePlcUiChanged()
        {
            OnPropertyChanged(nameof(IsPlcEnabled));
            OnPropertyChanged(nameof(IsPlcSerialMode));
            OnPropertyChanged(nameof(IsPlcNetworkMode));
            OnPropertyChanged(nameof(CanEditPlcSerialFields));
            OnPropertyChanged(nameof(CanEditPlcIp));
            OnPropertyChanged(nameof(CanTogglePlc));
            OnPropertyChanged(nameof(CanTogglePlcAndAuth));
            OnPropertyChanged(nameof(PlcMenuActionText));
            UpdatePlcStatus();
        }

        /// <summary>
        /// 根据当前连接状态刷新 PLC 状态灯与按钮文字
        /// </summary>
        private void UpdatePlcStatus()
        {
            if (!IsPlcEnabled)
            {
                PlcStatusText = "[未启用]";
                PlcStatusColor = "#757575";
                PlcConnectButtonText = "连接";
                return;
            }

            if (IsPlcConnected)
            {
                PlcStatusText = SelectedPlcRole == "从站" ? "[监听中]" : "[已连接]";
                PlcStatusColor = "#4CAF50";
                PlcConnectButtonText = "断开";
            }
            else if (_plcLastAttemptFailed)
            {
                PlcStatusText = "[连接失败]";
                PlcStatusColor = "#EF5350";
                PlcConnectButtonText = "连接";
            }
            else
            {
                PlcStatusText = "[未连接]";
                PlcStatusColor = "#757575";
                PlcConnectButtonText = "连接";
            }
        }

        /// <summary>
        /// PLC 连接/断开命令（基于 NModbus RTU / TCP / UDP）
        /// </summary>
        [RelayCommand]
        private async Task TogglePlcConnectionAsync()
        {
            if (!IsPlcEnabled) return;
            if (!AuthService.Can(Permission.EditCommunication))
            {
                StatusMessage = "权限提示：仅管理员可连接或配置 PLC";
                return;
            }

            // 已连接则执行断开
            if (IsPlcConnected)
            {
                StopPlcConnection();
                _plcLastAttemptFailed = false;
                UpdatePlcStatus();
                StatusMessage = "PLC 连接已断开";
                LogService.Info("PLC：已断开连接");
                return;
            }

            _plcLastAttemptFailed = false;

            // 串口互斥校验：PLC 与通讯连接不能同时占用同一个 COM 口
            if (IsPlcSerialMode && _serialPortService != null && _serialPortService.IsOpen
                && string.Equals(SelectedSerialPort, PlcSerialPort, StringComparison.OrdinalIgnoreCase))
            {
                _plcLastAttemptFailed = true;
                StatusMessage = $"PLC 串口 [{PlcSerialPort}] 已被通讯连接占用，请改用其它串口";
                LogService.Warn($"PLC：串口 [{PlcSerialPort}] 与通讯连接冲突，已阻止本次连接");
                UpdatePlcStatus();
                return;
            }

            int session = ++_plcSessionId;
            int safePort = PlcPort is >= 1 and <= 65535 ? PlcPort : 502;
            byte slaveId = (byte)Math.Clamp(PlcSlaveId, 1, 247);

            StatusMessage = IsPlcSerialMode
                ? $"正在打开 PLC {SelectedPlcRole}串口 [{PlcSerialPort}, {PlcBaudRate} bps]..."
                : $"正在启动 PLC {SelectedPlcRole} [{PlcIp}:{safePort}]...";

            _plcModbus = new PlcModbusService();
            _plcModbus.ConnectionLost += connected =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (session != _plcSessionId) return;
                    IsPlcConnected = connected;
                    UpdatePlcStatus();
                });
            };
            _plcModbus.SlaveHoldingRegistersWritten += OnSlaveHoldingRegistersWritten;

            var (ok, message) = await _plcModbus.ConnectAsync(
                SelectedPlcRole,
                SelectedPlcConnectionType,
                PlcSerialPort,
                PlcBaudRate,
                PlcIp,
                safePort,
                slaveId,
                PlcTimeout);

            if (session != _plcSessionId)
            {
                _plcModbus.Dispose();
                _plcModbus = null;
                return;
            }

            IsPlcConnected = ok;
            _plcLastAttemptFailed = !ok;
            StatusMessage = message;
            if (ok) LogService.Info(message);
            else LogService.Error(message);

            UpdatePlcStatus();
        }

        /// <summary>
        /// 释放 PLC 全部底层连接
        /// </summary>
        private void StopPlcConnection()
        {
            _plcSessionId++;
            StopPlcPollingLoop();

            if (_plcModbus != null)
            {
                try { _plcModbus.Dispose(); } catch { }
                _plcModbus = null;
            }

            IsPlcConnected = false;
        }

        // 界面动态显隐布尔计算属性：当选中模式一（服务端）时，前台仅显示服务端 IP/端口输入框
        public bool IsServerMode => SelectedCommType == "网络通讯 (服务端)";

        // 界面动态显隐布尔计算属性：当选中模式二（客户端）时，前台仅显示目标 IP/端口输入框
        public bool IsClientMode => SelectedCommType == "网络通讯 (客户端)";

        // 界面动态显隐布尔计算属性：当选中模式三（串口）时，前台仅显示串口下拉列表与波特率选择
        public bool IsSerialMode => SelectedCommType == "串口通讯";

        // 界面动态显隐布尔计算属性：当选择“不使用”时，前台显示“(通信已关闭)”灰色提示
        public bool IsNoneMode => SelectedCommType == "不使用";

        // 按钮启用状态：只有在非“不使用”模式下，通信启停大按钮才允许点击
        public bool CanToggleComm => !IsNoneMode;

        // ========== 各通信专属参数 ==========

        // 服务端模式专属：本地绑定的服务 IP（默认 127.0.0.1）
        [ObservableProperty]
        private string _serverIp = "127.0.0.1";

        // 服务端模式专属：本地监听的服务端口号（默认 3000）
        [ObservableProperty]
        private int _serverPort = 3000;

        // 客户端模式专属：要连接的目标设备 IP（默认 127.0.0.1）
        [ObservableProperty]
        private string _clientTargetIp = "127.0.0.1";

        // 客户端模式专属：要连接的目标设备端口（默认 3000）
        [ObservableProperty]
        private int _clientTargetPort = 3000;

        // 串口模式专属：动态绑定的当前可用串口下拉列表
        public ObservableCollection<string> AvailableSerialPorts { get; } = new();

        // 串口模式专属：支持的常用工业波特率列表
        public List<int> AvailableBaudRates { get; } = new() { 9600, 19200, 38400, 57600, 115200 };

        // 串口模式专属：当前选中的串口号（默认 COM1）
        [ObservableProperty]
        private string _selectedSerialPort = "COM1";

        // 串口模式专属：当前选中的波特率（默认 9600）
        [ObservableProperty]
        private int _selectedBaudRate = 9600;

        // ========== 通信状态指示 ==========

        // 当前底层通信链路是否处于激活运行状态（true=已启动，false=已停止）
        [ObservableProperty]
        private bool _isCommActive = false;

        // 当前是否有对端设备连入（true=对端在线，false=无连接）
        [ObservableProperty]
        private bool _isClientConnected = false;

        // 顶部通信状态圆点右侧的文本（如 "[已连接]"、"[监听中]"、"[已关闭]"）
        [ObservableProperty]
        private string _connectionBadgeText = "[未启动]";

        // 顶部通信指示圆点的颜色十六进制字符串（绿色 #4CAF50、橙色 #FFA726、灰色 #757575）
        [ObservableProperty]
        private string _connectionBadgeColor = "#757575";

        // 通信主控制按钮的文本（根据当前状态动态切换为“启动服务/停止服务”或“打开串口/关闭串口”）
        [ObservableProperty]
        private string _connectButtonText = "启动服务";

        // ========== 底层服务实例与事件管道 ==========

        // TCP 服务端服务底层对象
        private TcpServerService? _tcpServer;

        // TCP 客户端服务底层对象
        private TcpClientService? _tcpClient;

        // 串口服务底层对象
        private SerialPortService? _serialPortService;

        // 最近一次已写入日志的状态文本：用于过滤通信状态机高频重复提示，避免刷屏
        private string _lastLoggedStatus = "";

        // 通讯连接会话代次：每次启动/停止通信都递增。
        // 与 PLC 同理，旧实例的 Stop()/Close() 会同步触发状态事件并排队投递到 UI 线程，
        // 若无代次校验，这些迟到回调会把刚启动的新连接状态覆盖成“已停止”。
        private int _commSessionId;

        // 收到原始数据时触发（MainWindow 转发给图表控件）
        public event Action<string>? OnDataReceived;

        /// <summary>
        /// 当用户在下拉框切换了通信方式时触发
        /// </summary>
        /// <param name="value">新选中的模式名称</param>
        partial void OnSelectedCommTypeChanged(string value)
        {
            // 1. 安全第一：切换模式前，必须先把上一种正在运行的通信服务彻底关死释放
            StopAllCommunications();

            // 2. 通知界面更新各个显隐控制属性（让不相干的输入框隐藏，相干的输入框显示）
            OnPropertyChanged(nameof(IsServerMode));
            OnPropertyChanged(nameof(IsClientMode));
            OnPropertyChanged(nameof(IsSerialMode));
            OnPropertyChanged(nameof(IsNoneMode));
            OnPropertyChanged(nameof(CanToggleComm));
            OnPropertyChanged(nameof(CanToggleCommAndAuth));
            OnPropertyChanged(nameof(CommMenuActionText));

            // 3. 刷新按钮文字和指示灯
            UpdateCommButtonAndBadge();

            // 4. 更新底部状态栏说明
            if (IsNoneMode)
            {
                StatusMessage = "通信已设置为【不使用】";
            }
            else
            {
                StatusMessage = $"通信模式已切换为：{value}";
            }

            // 5. 将用户的最新模式选择存盘记忆
            if (!_isInitializing)
            {
                ScheduleConfigSave();
            }

            // 6. 记录模式切换操作
            LogService.Info($"通信模式切换为：{value}");
        }

        /// <summary>
        /// 状态计算中枢：根据当前选中的通信模式和实际连接状态，精确计算按钮文字和指示灯颜色
        /// </summary>
        private void UpdateCommButtonAndBadge()
        {
            // 模式0：不使用通信
            if (IsNoneMode)
            {
                ConnectButtonText = "未启用";
                ConnectionBadgeText = "[未启用]";
                ConnectionBadgeColor = "#757575"; // 灰色
                return;
            }

            // 模式1：服务端
            if (IsServerMode)
            {
                ConnectButtonText = IsCommActive ? "停止服务" : "启动服务";
                if (!IsCommActive)
                {
                    ConnectionBadgeText = "[未启动]";
                    ConnectionBadgeColor = "#757575"; // 灰色
                }
                else if (IsClientConnected)
                {
                    ConnectionBadgeText = "[已连接]";
                    ConnectionBadgeColor = "#4CAF50"; // 绿色（有下位机已连入）
                }
                else
                {
                    ConnectionBadgeText = "[监听中]";
                    ConnectionBadgeColor = "#FFA726"; // 橙色（服务已开，等待连入）
                }
            }
            // 模式2：客户端
            else if (IsClientMode)
            {
                ConnectButtonText = IsCommActive ? "断开连接" : "连接服务";
                if (!IsCommActive)
                {
                    ConnectionBadgeText = "[未连接]";
                    ConnectionBadgeColor = "#757575"; // 灰色
                }
                else if (IsClientConnected)
                {
                    ConnectionBadgeText = "[已连接]";
                    ConnectionBadgeColor = "#4CAF50"; // 绿色（握手成功）
                }
                else
                {
                    ConnectionBadgeText = "[连接中]";
                    ConnectionBadgeColor = "#FFA726"; // 橙色（正在握手重试中）
                }
            }
            // 模式3：串口通讯
            else if (IsSerialMode)
            {
                ConnectButtonText = IsCommActive ? "关闭串口" : "打开串口";
                if (!IsCommActive)
                {
                    ConnectionBadgeText = "[已关闭]";
                    ConnectionBadgeColor = "#757575"; // 灰色
                }
                else
                {
                    ConnectionBadgeText = $"[已打开]";
                    ConnectionBadgeColor = "#4CAF50"; // 绿色（串口物理占用成功）
                }
            }
        }

        /// <summary>
        /// 重新扫描本机所有串口并更新下拉框
        /// </summary>
        public void RefreshSerialPortsList()
        {
            var ports = SerialPortService.GetAvailablePorts();
            AvailableSerialPorts.Clear();
            foreach (var p in ports)
            {
                AvailableSerialPorts.Add(p);
            }

            // 如果此前选中的串口拔掉了，安全切回第一项
            if (!AvailableSerialPorts.Contains(SelectedSerialPort))
            {
                SelectedSerialPort = AvailableSerialPorts.FirstOrDefault() ?? "(未检测到串口)";
            }

            LogService.Info($"串口扫描完成，共检测到 {AvailableSerialPorts.Count} 个端口" +
                            (AvailableSerialPorts.Count > 0 ? $"：{string.Join(", ", AvailableSerialPorts)}" : ""));
        }

        /// <summary>
        /// 界面上串口旁边的【🔄】刷新按钮绑定的命令
        /// </summary>
        [RelayCommand]
        public void RefreshSerialPorts()
        {
            RefreshSerialPortsList();
            StatusMessage = $"已刷新本机串口列表 (共检测到 {AvailableSerialPorts.Count} 个端口)";
        }

        /// <summary>
        /// 核心总开关命令：界面顶部蓝色/红色大按钮绑定的切换通信执行方法
        /// </summary>
        [RelayCommand]
        public async Task ToggleCommAsync()
        {
            if (IsNoneMode) return;
            if (!AuthService.Can(Permission.ToggleComm))
            {
                StatusMessage = "权限提示：请先登录（操作员或管理员）后再启停通讯";
                return;
            }

            // 分流调用各自模式的启停方法
            if (IsServerMode)
            {
                await ToggleServerModeAsync();
            }
            else if (IsClientMode)
            {
                await ToggleClientModeAsync();
            }
            else if (IsSerialMode)
            {
                ToggleSerialMode();
            }
        }

        /// <summary>
        /// 模式一：切换 TCP 服务端的开启与停止
        /// </summary>
        private async Task ToggleServerModeAsync()
        {
            if (IsCommActive)
            {
                // 若正在运行，执行停机
                StopAllCommunications();
                StatusMessage = "TCP 服务已停止";
                LogService.Info("TCP 服务端已停止");
                UpdateCommButtonAndBadge();
            }
            else
            {
                // 若处于停止，执行开机
                int session = ++_commSessionId;
                StatusMessage = $"正在启动 TCP 服务 (监听 {ServerIp}:{ServerPort})...";
                LogService.Info($"启动 TCP 服务端，监听 {ServerIp}:{ServerPort}");
                _tcpServer = new TcpServerService
                {
                    BindIp = ServerIp,
                    Port = ServerPort
                };

                // 挂载数据接收委托：收到数据后送入主界面
                _tcpServer.DataReceived += HandleIncomingData;

                // 挂载状态变更委托
                _tcpServer.StatusChanged += (msg, clientActive) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (session != _commSessionId) return;
                        StatusMessage = msg;
                        LogStatus(msg);
                        IsClientConnected = clientActive;
                        UpdateCommButtonAndBadge();
                    });
                };

                // 挂载客户端在线状态委托
                _tcpServer.ClientConnectedChanged += (connected) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (session != _commSessionId) return;
                        IsClientConnected = connected;
                        UpdateCommButtonAndBadge();
                    });
                };

                // 异步启动端口监听
                bool ok = await _tcpServer.StartAsync();
                IsCommActive = ok;
                if (!ok)
                {
                    LogService.Error($"TCP 服务端启动失败，请检查端口 {ServerPort} 是否被占用");
                }
                UpdateCommButtonAndBadge();
            }
        }

        /// <summary>
        /// 模式二：切换 TCP 客户端的连接与断开
        /// </summary>
        private async Task ToggleClientModeAsync()
        {
            if (IsCommActive)
            {
                StopAllCommunications();
                StatusMessage = "已断开 TCP 客户端连接";
                LogService.Info("TCP 客户端已断开");
                UpdateCommButtonAndBadge();
            }
            else
            {
                int session = ++_commSessionId;
                StatusMessage = $"正在连接目标 TCP 服务端 [{ClientTargetIp}:{ClientTargetPort}]...";
                LogService.Info($"开始连接 TCP 服务端 [{ClientTargetIp}:{ClientTargetPort}]（开启断线自动重连）");
                _tcpClient = new TcpClientService
                {
                    TargetIp = ClientTargetIp,
                    TargetPort = ClientTargetPort,
                    AutoReconnect = true // 开启断线自动重试重连
                };

                _tcpClient.DataReceived += HandleIncomingData;

                _tcpClient.StatusChanged += (msg, connected) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (session != _commSessionId) return;
                        StatusMessage = msg;
                        LogStatus(msg);
                        IsClientConnected = connected;
                        UpdateCommButtonAndBadge();
                    });
                };

                _tcpClient.ConnectedChanged += (connected) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (session != _commSessionId) return;
                        IsClientConnected = connected;
                        UpdateCommButtonAndBadge();
                    });
                };

                bool ok = await _tcpClient.StartAsync();
                IsCommActive = ok;
                if (!ok)
                {
                    LogService.Error($"TCP 客户端启动失败，目标 {ClientTargetIp}:{ClientTargetPort}");
                }
                UpdateCommButtonAndBadge();
            }
        }

        /// <summary>
        /// 模式三：切换物理串口的打开与关闭
        /// </summary>
        private void ToggleSerialMode()
        {
            if (IsCommActive)
            {
                StopAllCommunications();
                StatusMessage = $"串口 [{SelectedSerialPort}] 已关闭";
                LogService.Info($"串口 [{SelectedSerialPort}] 已关闭");
                UpdateCommButtonAndBadge();
            }
            else
            {
                // 串口互斥校验：通讯连接不能抢用 PLC 已经占用的同一个 COM 口
                if (_plcModbus != null && _plcModbus.IsConnected && _plcModbus.ConnectionMode == "串口"
                    && string.Equals(SelectedSerialPort, _plcModbus.ActiveSerialPortName, StringComparison.OrdinalIgnoreCase))
                {
                    StatusMessage = $"串口 [{SelectedSerialPort}] 已被 PLC 连接占用，请改用其它串口";
                    LogService.Warn($"通讯连接：串口 [{SelectedSerialPort}] 与 PLC 冲突，已阻止本次打开");
                    UpdateCommButtonAndBadge();
                    return;
                }

                int session = ++_commSessionId;
                StatusMessage = $"正在打开串口 [{SelectedSerialPort}, {SelectedBaudRate} bps]...";
                LogService.Info($"打开串口 [{SelectedSerialPort}, {SelectedBaudRate} bps]");
                _serialPortService = new SerialPortService
                {
                    PortName = SelectedSerialPort,
                    BaudRate = SelectedBaudRate
                };

                _serialPortService.DataReceived += HandleIncomingData;

                _serialPortService.StatusChanged += (msg, isOpen) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (session != _commSessionId) return;
                        StatusMessage = msg;
                        LogStatus(msg);
                        IsCommActive = isOpen;
                        UpdateCommButtonAndBadge();
                    });
                };

                _serialPortService.IsOpenChanged += (isOpen) =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (session != _commSessionId) return;
                        IsCommActive = isOpen;
                        UpdateCommButtonAndBadge();
                    });
                };

                bool ok = _serialPortService.Open();
                IsCommActive = ok;
                if (!ok)
                {
                    LogService.Error($"串口 [{SelectedSerialPort}] 打开失败，请检查端口是否被占用");
                }
                UpdateCommButtonAndBadge();
            }
        }

        /// <summary>
        /// 全局停止并销毁当前运行的所有通信服务，确保无孤儿线程残留
        /// </summary>
        private void StopAllCommunications()
        {
            // 作废当前会话：关闭过程中同步抛出的状态事件，其回调都将因代次过期被丢弃
            _commSessionId++;

            bool stoppedAny = false;

            if (_tcpServer != null)
            {
                try { _tcpServer.Stop(); _tcpServer.Dispose(); } catch { }
                _tcpServer = null;
                stoppedAny = true;
            }

            if (_tcpClient != null)
            {
                try { _tcpClient.Stop(); _tcpClient.Dispose(); } catch { }
                _tcpClient = null;
                stoppedAny = true;
            }

            if (_serialPortService != null)
            {
                try { _serialPortService.Close(); _serialPortService.Dispose(); } catch { }
                _serialPortService = null;
                stoppedAny = true;
            }

            if (stoppedAny)
            {
                LogService.Info("已停止并释放当前全部通信服务");
            }

            IsCommActive = false;
            IsClientConnected = false;
        }

        /// <summary>
        /// 数据到达总汇聚方法：将各个通信线程抛出的数据统一封送至 UI 主线程并对外触发 OnDataReceived
        /// </summary>
        private void HandleIncomingData(string data)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                LastVisionReceivedText = PrependRecentLines(
                    LastVisionReceivedText,
                    $"{DateTime.Now:HH:mm:ss}  {data}",
                    "尚未收到数据");
                OnDataReceived?.Invoke(data);
            });
        }

        /// <summary>
        /// 通信状态文本统一写日志：相同文本只记一次，防止重连提示刷爆日志
        /// </summary>
        private void LogStatus(string message)
        {
            if (string.IsNullOrWhiteSpace(message) || message == _lastLoggedStatus) return;
            _lastLoggedStatus = message;
            LogService.Info(message);
        }
    }

    /// <summary>
    /// PLC 交互明细行：每组包含“读/写开关 + 执行按钮 + 可扩展数据项表（序号|内容|类型|长度|倍率|偏移）”
    /// </summary>
    public partial class PlcInteractionPoint : ObservableObject
    {
        public static List<string> AvailablePurposes { get; } = new() { "null", "写上限", "写下限", "写标准值", "读节距", "读NG/OK", "User:" };
        public static List<string> AvailableValueTypes { get; } = new() { "浮点型", "整型" };
        public static List<string> AvailableByteLengths { get; } = new() { "2字符", "4字符" };

        public int Index { get; }
        public string Title => $"交互 {Index}";

        [ObservableProperty]
        private int _dataStartAddress;

        [ObservableProperty]
        private string _direction = "读取";

        // 决定下方子表行数的数量（1~16）
        [ObservableProperty]
        private int _itemCount = 1;

        public ObservableCollection<PlcInteractionFieldItem> Fields { get; } = new();

        [ObservableProperty]
        private string _writeTestValue = "0";

        [ObservableProperty]
        private string _lastResultText = "待执行";

        public event Action? FieldsChanged;

        // 读/写方向互斥：必须且只能勾选一个，取消当前方向时拒绝并让界面回弹
        public bool IsWriteDirection
        {
            get => Direction == "写入";
            set
            {
                if (value)
                {
                    if (Direction != "写入") Direction = "写入";
                    return;
                }

                // 不允许把“写入”取消成两个都不选：短暂切换再切回，触发真实值变化让界面勾选回弹
                if (Direction == "写入")
                {
                    Direction = "读取";
                    Direction = "写入";
                }
            }
        }

        public bool IsReadDirection
        {
            get => Direction != "写入";
            set
            {
                if (value)
                {
                    if (Direction != "读取") Direction = "读取";
                    return;
                }

                // 不允许把“读取”取消成两个都不选：短暂切换再切回，触发真实值变化让界面勾选回弹
                if (Direction != "写入")
                {
                    Direction = "写入";
                    Direction = "读取";
                }
            }
        }

        partial void OnDirectionChanged(string value)
        {
            OnPropertyChanged(nameof(IsWriteDirection));
            OnPropertyChanged(nameof(IsReadDirection));
        }

        partial void OnItemCountChanged(int value)
        {
            RebuildFields();
            FieldsChanged?.Invoke();
        }

        public void RebuildFields(string? firstContentDefault = null)
        {
            int target = Math.Clamp(ItemCount, 1, 16);
            if (target != ItemCount)
            {
                ItemCount = target;
                return;
            }

            while (Fields.Count > target)
            {
                var removed = Fields[^1];
                removed.PropertyChanged -= OnFieldItemChanged;
                Fields.RemoveAt(Fields.Count - 1);
            }

            while (Fields.Count < target)
            {
                int idx = Fields.Count + 1;
                string content = idx == 1 && !string.IsNullOrEmpty(firstContentDefault) ? firstContentDefault : "null";
                var item = new PlcInteractionFieldItem(idx, content);
                item.PropertyChanged += OnFieldItemChanged;
                Fields.Add(item);
            }
        }

        private void OnFieldItemChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            FieldsChanged?.Invoke();
        }

        public PlcInteractionPoint(int index, int dataStartAddress, string direction = "写入", string defaultContent = "写上限")
        {
            Index = index;
            _dataStartAddress = dataStartAddress;
            _direction = direction;
            RebuildFields(defaultContent);
        }
    }

    /// <summary>
    /// 交互块内的单行输出/读取字段（序号 | 内容 | 类型 | 长度 | 倍率 | 偏移）
    /// </summary>
    public partial class PlcInteractionFieldItem : ObservableObject
    {
        public int Index { get; }

        [ObservableProperty]
        private string _content;

        [ObservableProperty]
        private string _customValue = "0";

        [ObservableProperty]
        private string _valueType = "浮点型";

        [ObservableProperty]
        private string _byteLength = "4字符";

        [ObservableProperty]
        private string _scale = "1";

        [ObservableProperty]
        private string _offset = "0";

        public bool IsCustomContent => Content == "User:";

        partial void OnContentChanged(string value)
        {
            OnPropertyChanged(nameof(IsCustomContent));
        }

        public int RegisterCount => ByteLength == "4字符" ? 2 : 1;

        public PlcInteractionFieldItem(int index, string content = "null")
        {
            Index = index;
            _content = content;
        }
    }
}
