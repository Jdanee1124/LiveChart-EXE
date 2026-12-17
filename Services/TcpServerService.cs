using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LineChart.Services
{
    /// <summary>
    /// 标准工业 TCP 服务端通讯服务类（Socket Server）
    /// 核心职责：充当“数据接收站”。在本机开放一个网络端口（默认 3000），
    /// 等待外部视觉软件（如台达 DMV）、外部工控机或模拟脚本作为客户端主动连接进来，并实时推流送入测量数据。
    /// 支持多客户端并发连接、端口占用防呆检测、以及异常掉线状态自适应。
    /// </summary>
    public class TcpServerService : IDisposable
    {
        // 核心事件1：任意连入的客户端推送新数据到达时触发
        public event Action<string>? DataReceived;

        // 核心事件2：服务端运行状态文本变更时触发
        public event Action<string, bool>? StatusChanged;

        // 核心事件3：客户端接入/离开状态变更时触发（用于联动指示灯变绿/变黄）
        public event Action<bool>? ClientConnectedChanged;

        // 底层封装的 .NET 网络监听器套接字
        private TcpListener? _listener;

        // 任务取消控制令箭：用于通知主监听死循环安全停机
        private CancellationTokenSource? _cts;

        // 当前在线连接的客户端物理数量统计（线程安全计数）
        private int _connectedClients = 0;

        // 已连入客户端的发送句柄表（用于向第一路视觉客户端下发上下限/指令）
        private int _nextClientId = 0;
        private readonly ConcurrentDictionary<int, (NetworkStream Stream, SemaphoreSlim WriteLock)> _clientStreams = new();

        // 快捷属性：判断 TCP 服务端是否正处于物理监听运行中
        public bool IsRunning => _listener != null;

        // 快捷属性：判断当前是否有外部客户端连入
        public bool HasClients => _connectedClients > 0;

        // 服务端绑定的本地监听 IP（127.0.0.1 仅允许本机内部通信；0.0.0.0 允许局域网外部所有网卡通信）
        public string BindIp { get; set; } = "127.0.0.1";

        // 服务端开放的通信端口号（默认 3000）
        public int Port { get; set; } = 3000;

        /// <summary>
        /// 启动 TCP 服务端端口监听
        /// </summary>
        public Task<bool> StartAsync()
        {
            // 如果已经在运行中，直接返回
            if (IsRunning) return Task.FromResult(true);

            try
            {
                // 解析待绑定的 IP 地址对象
                IPAddress ip = BindIp == "0.0.0.0"
                    ? IPAddress.Any
                    : IPAddress.TryParse(BindIp, out var parsed) ? parsed : IPAddress.Any;

                _cts = new CancellationTokenSource();

                // 实例化底层 TCP 监听器并绑定 IP 与端口
                _listener = new TcpListener(ip, Port);

                // 真正发起 Windows Socket 系统的 bind 和 listen 系统调用，开启网络监听
                _listener.Start();

                // 触发通知：服务已成功挂起，正在等待客户端连入
                StatusChanged?.Invoke($"TCP 服务已启动 (监听 {BindIp}:{Port})，等待客户端连接...", false);

                // 在后台独立线程池任务中启动客户端接入监听大循环
                _ = Task.Run(() => AcceptClientsLoopAsync(_cts.Token));
                return Task.FromResult(true);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                // 【现场常见故障】：端口 3000 已被其它软件（或者双开的自己）占用了
                StatusChanged?.Invoke($"启动失败: 端口 {Port} 已被其他程序占用(请关闭占用该端口的软件后再试)！", false);
                Stop();
                return Task.FromResult(false);
            }
            catch (Exception ex)
            {
                // 捕获其余网络启动异常
                StatusChanged?.Invoke($"启动 TCP 服务失败: {ex.Message}", false);
                Stop();
                return Task.FromResult(false);
            }
        }

        /// <summary>
        /// 客户端接入等待大循环（门卫角色）
        /// 持续监听是否有新的外部客户端敲门连入。
        /// </summary>
        private async Task AcceptClientsLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _listener != null)
            {
                try
                {
                    // 异步挂起等待客户端接入。无客户端接入时线程完全休眠，0 CPU 消耗
                    TcpClient client = await _listener.AcceptTcpClientAsync(token);

                    // 获取连入客户端的远程 IP 和端口字符串（如 "127.0.0.1:54321"）
                    string remoteEp = client.Client.RemoteEndPoint?.ToString() ?? "未知客户端";
                    int clientId = Interlocked.Increment(ref _nextClientId);

                    // 使用 Interlocked.Increment 进行多线程原子安全加 1
                    Interlocked.Increment(ref _connectedClients);

                    // 状态变绿：已有对端设备连入
                    ClientConnectedChanged?.Invoke(true);
                    StatusChanged?.Invoke($"客户端已连接 [{remoteEp}]", true);

                    // 为每一个连入的客户端开辟一个专属的独立工作线程去处理数据，互不阻塞干扰
                    _ = Task.Run(() => HandleClientAsync(clientId, client, remoteEp, token), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                    {
                        StatusChanged?.Invoke($"客户端接入异常: {ex.Message}", false);
                    }
                }
            }
        }

        /// <summary>
        /// 针对单个已连接客户端的数据收发流水线
        /// </summary>
        private async Task HandleClientAsync(int clientId, TcpClient client, string remoteEp, CancellationToken token)
        {
            // 分配 8KB 临时内存接收数据包
            byte[] buffer = new byte[8192];

            // 每个连接独立的报文分行器：TCP 是字节流，读到的一段可能不完整，必须按行还原成完整报文
            var framer = new LineFramer();

            using (client)
            using (var stream = client.GetStream())
            using (var writeLock = new SemaphoreSlim(1, 1))
            {
                _clientStreams[clientId] = (stream, writeLock);
                try
                {
                    // 只要该客户端没有断开，循环读取数据
                    while (!token.IsCancellationRequested && client.Connected)
                    {
                        try
                        {
                            // 异步读取从客户端冲入的网络数据
                            int bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, token);
                            if (bytesRead == 0) break; // 读取到 0 字节代表对端已主动挂断

                            // 将收到的字节流还原为文本，再交给分行器取出本次已经完整的报文
                            // 同一批读到的多条报文合并成一次事件，保持与改动前“一次读取一次事件”一致
                            string text = Encoding.UTF8.GetString(buffer, 0, bytesRead);
                            List<string> lines = framer.Append(text);
                            if (lines.Count > 0)
                            {
                                EmitData(string.Join("\n", lines), remoteEp);
                            }

                            // 末尾还扣着半截数值：安排一次延时兜底，超时仍无新数据就按完整报文发出
                            if (framer.HasPending)
                            {
                                ScheduleIdleFlush(framer, remoteEp, token);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            LogService.Error($"数据接收中断 [{remoteEp}]: {ex.Message}");
                            break;
                        }
                    }
                }
                finally
                {
                    // 连接结束：把扣留中的残片按一条报文发出，避免丢掉对端最后发出的数据
                    if (framer.TryTakePending(out string tail))
                    {
                        EmitData(tail, remoteEp);
                    }

                    _clientStreams.TryRemove(clientId, out _);
                }
            }

            // 离开循环代表该客户端已断开，原子减 1
            Interlocked.Decrement(ref _connectedClients);
            bool hasRemaining = _connectedClients > 0;
            ClientConnectedChanged?.Invoke(hasRemaining);

            if (IsRunning)
            {
                if (hasRemaining)
                {
                    // 若还有其它客户端在线
                    StatusChanged?.Invoke($"客户端断开 [{remoteEp}]，剩余 {_connectedClients} 个连接", true);
                }
                else
                {
                    // 最后一个客户端也断开了，指示灯转为等待中的黄色
                    StatusChanged?.Invoke($"客户端已断开 [{remoteEp}]，等待重新连接...", false);
                }
            }
        }

        /// <summary>
        /// 把一条完整报文抛给上层订阅者（空报文直接忽略，订阅者抛异常只记日志不影响接收循环）
        /// </summary>
        private void EmitData(string text, string remoteEp)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            try
            {
                DataReceived?.Invoke(text);
            }
            catch (Exception ex)
            {
                LogService.Error($"数据处理异常 [{remoteEp}]: {ex.Message}");
            }
        }

        /// <summary>
        /// 残片延时兜底：等待一个扣留周期后，若期间没有新数据到达，就把残片按一条完整报文发出。
        /// 每次扣留都会重新安排，因此连续到达的数据只会由最后一次安排负责发出。
        /// </summary>
        private void ScheduleIdleFlush(LineFramer framer, string remoteEp, CancellationToken token)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(LineFramer.IdleFlushTimeout + TimeSpan.FromMilliseconds(20), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (framer.TryTakePendingIfIdle(out string tail))
                {
                    EmitData(tail, remoteEp);
                }
            }, token);
        }

        /// <summary>
        /// 向当前所有已连入的 TCP 客户端广播发送文本指令
        /// </summary>
        public async Task<int> BroadcastAsync(string payload)
        {
            if (!IsRunning || _clientStreams.IsEmpty) return 0;

            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            int sentCount = 0;

            foreach (var kv in _clientStreams)
            {
                var (stream, writeLock) = kv.Value;
                try
                {
                    await writeLock.WaitAsync();
                    try
                    {
                        await stream.WriteAsync(bytes, 0, bytes.Length);
                        await stream.FlushAsync();
                        sentCount++;
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }
                catch (Exception ex)
                {
                    LogService.Warn($"TCP 服务端发送至客户端 #{kv.Key} 失败: {ex.Message}");
                }
            }

            return sentCount;
        }

        /// <summary>
        /// 停止服务端监听并断开所有连接
        /// </summary>
        public void Stop()
        {
            _cts?.Cancel();
            _clientStreams.Clear();
            try
            {
                // 停止底层 Socket 端口绑定，释放端口给其他程序使用
                _listener?.Stop();
            }
            catch { }

            _listener = null;
            _cts = null;
            _connectedClients = 0;

            ClientConnectedChanged?.Invoke(false);
            StatusChanged?.Invoke("TCP 服务已停止", false);
        }

        /// <summary>
        /// 垃圾回收释放规范
        /// </summary>
        public void Dispose()
        {
            Stop();
        }
    }
}
