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
                SaveCurrentConfig();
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
}
