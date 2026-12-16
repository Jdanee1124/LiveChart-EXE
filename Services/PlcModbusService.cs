using NModbus;
using NModbus.Serial;
using System;
using System.IO.Ports;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LineChart.Services
{
    /// <summary>
    /// 基于开源 NModbus (MIT) 的第二路 PLC 通讯服务
    /// 同时支持「主站（Master：本软件主动读写 PLC）」与「从站（Slave：本软件监听并响应外部 PLC 主站读写）」，
    /// 传输层覆盖串口 RS485 (RTU)、TCP 与 UDP（端口可配置）。
    /// </summary>
    public sealed class PlcModbusService : IDisposable
    {
        private readonly ModbusFactory _factory = new();
        private readonly SemaphoreSlim _ioLock = new(1, 1);

        private SerialPort? _serialPort;
        private TcpClient? _tcpClient;
        private TcpListener? _tcpListener;
        private UdpClient? _udpClient;

        private IModbusMaster? _master;
        private IModbusSlaveNetwork? _slaveNetwork;
        private IModbusSlave? _slave;
        private NotifyingSlaveDataStore? _slaveStore;
        private CancellationTokenSource? _slaveCts;

        public bool IsConnected { get; private set; }
        public bool IsSlaveMode { get; private set; }
        public string ActiveSerialPortName { get; private set; } = "";
        public string ConnectionMode { get; private set; } = "";

        public event Action<bool>? ConnectionLost;
        public event Action<ushort, ushort[]>? SlaveHoldingRegistersWritten;

        /// <summary>
        /// 建立 PLC 底层链路并启动对应的 NModbus 主站或从站实例
        /// </summary>
        public async Task<(bool Success, string Message)> ConnectAsync(
            string role,
            string connectionMode,
            string serialPortName,
            int baudRate,
            string ip,
            int port,
            byte slaveId,
            int timeoutMs)
        {
            Disconnect();

            int safeTimeout = Math.Clamp(timeoutMs, 500, 30000);
            int safePort = Math.Clamp(port, 1, 65535);
            ConnectionMode = connectionMode;
            IsSlaveMode = role == "从站";

            try
            {
                if (IsSlaveMode)
                {
                    return StartSlave(connectionMode, serialPortName, baudRate, ip, safePort, slaveId, safeTimeout);
                }

                return await StartMasterAsync(connectionMode, serialPortName, baudRate, ip, safePort, safeTimeout);
            }
            catch (OperationCanceledException)
            {
                Disconnect();
                return (false, $"PLC 连接超时 [{ip}:{safePort}]");
            }
            catch (Exception ex)
            {
                Disconnect();
                return (false, $"PLC 连接失败：{ex.Message}");
            }
        }

        private async Task<(bool Success, string Message)> StartMasterAsync(
            string connectionMode,
            string serialPortName,
            int baudRate,
            string ip,
            int port,
            int timeoutMs)
        {
            if (connectionMode == "串口")
            {
                if (string.IsNullOrWhiteSpace(serialPortName) || serialPortName == "(未检测到串口)")
                {
                    return (false, "未检测到可用 PLC 串口");
                }

                var sp = new SerialPort(serialPortName, baudRate, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = timeoutMs,
                    WriteTimeout = timeoutMs
                };
                sp.Open();

                _serialPort = sp;
                _master = _factory.CreateRtuMaster(sp);
                _master.Transport.ReadTimeout = timeoutMs;
                _master.Transport.WriteTimeout = timeoutMs;
                ActiveSerialPortName = serialPortName;
                IsConnected = true;

                return (true, $"PLC 主站串口 [{serialPortName}, {baudRate} bps] 已连接 (Modbus RTU)");
            }
            else if (connectionMode == "TCP")
            {
                var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(timeoutMs);
                await tcp.ConnectAsync(ip, port, cts.Token);

                _tcpClient = tcp;
                _master = _factory.CreateMaster(tcp);
                _master.Transport.ReadTimeout = timeoutMs;
                _master.Transport.WriteTimeout = timeoutMs;
                IsConnected = true;

                return (true, $"PLC 主站已连接 [{ip}:{port}] (Modbus TCP)");
            }
            else
            {
                var udp = new UdpClient();
                udp.Connect(ip, port);

                _udpClient = udp;
                _master = _factory.CreateMaster(udp);
                _master.Transport.ReadTimeout = timeoutMs;
                _master.Transport.WriteTimeout = timeoutMs;
                IsConnected = true;

                return (true, $"PLC 主站 UDP 已就绪（目标 {ip}:{port}，Modbus UDP）");
            }
        }

        private (bool Success, string Message) StartSlave(
            string connectionMode,
            string serialPortName,
            int baudRate,
            string ip,
            int port,
            byte slaveId,
            int timeoutMs)
        {
            var store = new NotifyingSlaveDataStore();
            store.HoldingPointSource.Written += (startAddr, pts) =>
            {
                SlaveHoldingRegistersWritten?.Invoke(startAddr, pts);
            };

            _slaveStore = store;
            _slave = _factory.CreateSlave(slaveId, store);
            _slaveCts = new CancellationTokenSource();

            string statusMsg;
            if (connectionMode == "串口")
            {
                if (string.IsNullOrWhiteSpace(serialPortName) || serialPortName == "(未检测到串口)")
                {
                    Disconnect();
                    return (false, "未检测到可用 PLC 串口");
                }

                var sp = new SerialPort(serialPortName, baudRate, Parity.None, 8, StopBits.One)
                {
                    ReadTimeout = timeoutMs,
                    WriteTimeout = timeoutMs
                };
                sp.Open();

                _serialPort = sp;
                _slaveNetwork = _factory.CreateRtuSlaveNetwork(sp);
                ActiveSerialPortName = serialPortName;
                statusMsg = $"PLC 从站串口监听中 [{serialPortName}, {baudRate} bps, 站号 {slaveId}] (RTU)";
            }
            else if (connectionMode == "TCP")
            {
                IPAddress bindIp = string.IsNullOrWhiteSpace(ip) || ip == "0.0.0.0"
                    ? IPAddress.Any
                    : (IPAddress.TryParse(ip, out var parsed) ? parsed : IPAddress.Any);

                var listener = new TcpListener(bindIp, port);
                listener.Start();

                _tcpListener = listener;
                _slaveNetwork = _factory.CreateSlaveNetwork(listener);
                statusMsg = $"PLC 从站 TCP 监听中 [{bindIp}:{port}, 站号 {slaveId}]";
            }
            else
            {
                var udp = new UdpClient(port);
                _udpClient = udp;
                _slaveNetwork = _factory.CreateSlaveNetwork(udp);
                statusMsg = $"PLC 从站 UDP 监听中 [端口 {port}, 站号 {slaveId}]";
            }

            _slaveNetwork.AddSlave(_slave);
            IsConnected = true;

            var token = _slaveCts.Token;
            var network = _slaveNetwork;
            _ = Task.Run(async () =>
            {
                try
                {
                    await network.ListenAsync(token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                    {
                        LogService.Error($"PLC 从站监听异常中断: {ex.Message}");
                        bool wasConnected = IsConnected;
                        Disconnect();
                        if (wasConnected) ConnectionLost?.Invoke(false);
                    }
                }
            }, token);

            return (true, statusMsg);
        }

        /// <summary>
        /// 计算最终 Modbus 协议寄存器地址（支持“台达 D 区自动 +4096 映射”）
        /// </summary>
        public static ushort ResolveRegisterAddress(string plcType, string addressMode, int rawAddress)
        {
            int addr = Math.Max(0, rawAddress);
            if (addressMode == "台达D区(+4096)" ||
                (addressMode == "自动" && plcType == "台达Modbus" && addr < 4096))
            {
                addr += 4096;
            }
            return (ushort)Math.Clamp(addr, 0, ushort.MaxValue);
        }

        /// <summary>
        /// 读取保持寄存器（主站发 03 请求；从站读本机共享寄存器区）
        /// </summary>
        public async Task<ushort[]> ReadHoldingRegistersAsync(byte slaveId, ushort startAddress, ushort count)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (!IsConnected) throw new InvalidOperationException("PLC 尚未连接");

                if (IsSlaveMode && _slaveStore != null)
                {
                    return _slaveStore.HoldingRegisters.ReadPoints(startAddress, count);
                }

                if (_master == null) throw new InvalidOperationException("PLC 主站未就绪");
                return await _master.ReadHoldingRegistersAsync(slaveId, startAddress, count);
            }
            catch (Exception ex)
            {
                HandleIoError(ex);
                throw;
            }
            finally
            {
                _ioLock.Release();
            }
        }

        /// <summary>
        /// 写入单个保持寄存器（主站发 06 请求；从站写入本机寄存器区供外部主站读取）
        /// </summary>
        public async Task WriteSingleRegisterAsync(byte slaveId, ushort address, ushort value)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (!IsConnected) throw new InvalidOperationException("PLC 尚未连接");

                if (IsSlaveMode && _slaveStore != null)
                {
                    _slaveStore.HoldingRegisters.WritePoints(address, new[] { value });
                    return;
                }

                if (_master == null) throw new InvalidOperationException("PLC 主站未就绪");
                await _master.WriteSingleRegisterAsync(slaveId, address, value);
            }
            catch (Exception ex)
            {
                HandleIoError(ex);
                throw;
            }
            finally
            {
                _ioLock.Release();
            }
        }

        /// <summary>
        /// 写入多个连续保持寄存器（主站发 16 请求；从站写入本机寄存器区）
        /// </summary>
        public async Task WriteMultipleRegistersAsync(byte slaveId, ushort startAddress, ushort[] values)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (!IsConnected) throw new InvalidOperationException("PLC 尚未连接");

                if (IsSlaveMode && _slaveStore != null)
                {
                    _slaveStore.HoldingRegisters.WritePoints(startAddress, values);
                    return;
                }

                if (_master == null) throw new InvalidOperationException("PLC 主站未就绪");
                await _master.WriteMultipleRegistersAsync(slaveId, startAddress, values);
            }
            catch (Exception ex)
            {
                HandleIoError(ex);
                throw;
            }
            finally
            {
                _ioLock.Release();
            }
        }

        public static ushort[] EncodeFloat32(float value, bool swapWords = false)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
            ushort hi = (ushort)((bytes[0] << 8) | bytes[1]);
            ushort lo = (ushort)((bytes[2] << 8) | bytes[3]);
            return swapWords ? new[] { lo, hi } : new[] { hi, lo };
        }

        public static float DecodeFloat32(ushort r0, ushort r1, bool swapWords = false)
        {
            ushort hi = swapWords ? r1 : r0;
            ushort lo = swapWords ? r0 : r1;
            byte[] bytes = new[]
            {
                (byte)(hi >> 8), (byte)(hi & 0xFF),
                (byte)(lo >> 8), (byte)(lo & 0xFF)
            };
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
            return BitConverter.ToSingle(bytes, 0);
        }

        public static ushort[] EncodeInt32(int value, bool swapWords = false)
        {
            uint u = unchecked((uint)value);
            ushort hi = (ushort)(u >> 16);
            ushort lo = (ushort)(u & 0xFFFF);
            return swapWords ? new[] { lo, hi } : new[] { hi, lo };
        }

        public static int DecodeInt32(ushort r0, ushort r1, bool swapWords = false)
        {
            ushort hi = swapWords ? r1 : r0;
            ushort lo = swapWords ? r0 : r1;
            return unchecked((int)(((uint)hi << 16) | lo));
        }

        private void HandleIoError(Exception ex)
        {
            if (!IsSlaveMode && ex is System.IO.IOException or SocketException or ObjectDisposedException)
            {
                bool wasConnected = IsConnected;
                Disconnect();
                if (wasConnected) ConnectionLost?.Invoke(false);
            }
        }

        public void Disconnect()
        {
            IsConnected = false;
            IsSlaveMode = false;
            ActiveSerialPortName = "";

            try { _slaveCts?.Cancel(); } catch { }
            _slaveCts?.Dispose();
            _slaveCts = null;

            try { (_slaveNetwork as IDisposable)?.Dispose(); } catch { }
            _slaveNetwork = null;
            _slave = null;
            _slaveStore = null;

            try { (_master as IDisposable)?.Dispose(); } catch { }
            _master = null;

            try { _tcpListener?.Stop(); } catch { }
            _tcpListener = null;

            try { _serialPort?.Close(); _serialPort?.Dispose(); } catch { }
            _serialPort = null;

            try { _tcpClient?.Close(); _tcpClient?.Dispose(); } catch { }
            _tcpClient = null;

            try { _udpClient?.Close(); _udpClient?.Dispose(); } catch { }
            _udpClient = null;
        }

        public void Dispose()
        {
            Disconnect();
            _ioLock.Dispose();
        }

        private sealed class NotifyingSlaveDataStore : ISlaveDataStore
        {
            public NotifyingPointSource<bool> CoilDiscreteSource { get; } = new();
            public NotifyingPointSource<bool> CoilInputSource { get; } = new();
            public NotifyingPointSource<ushort> HoldingPointSource { get; } = new();
            public NotifyingPointSource<ushort> InputPointSource { get; } = new();

            public IPointSource<bool> CoilDiscretes => CoilDiscreteSource;
            public IPointSource<bool> CoilInputs => CoilInputSource;
            public IPointSource<ushort> HoldingRegisters => HoldingPointSource;
            public IPointSource<ushort> InputRegisters => InputPointSource;
        }

        private sealed class NotifyingPointSource<T> : IPointSource<T>
        {
            private readonly T[] _points = new T[65536];
            private readonly object _sync = new();

            public event Action<ushort, T[]>? Written;

            public T[] ReadPoints(ushort startAddress, ushort numberOfPoints)
            {
                var result = new T[numberOfPoints];
                lock (_sync)
                {
                    int len = Math.Min(numberOfPoints, _points.Length - startAddress);
                    if (len > 0) Array.Copy(_points, startAddress, result, 0, len);
                }
                return result;
            }

            public void WritePoints(ushort startAddress, T[] points)
            {
                if (points == null || points.Length == 0) return;
                lock (_sync)
                {
                    int len = Math.Min(points.Length, _points.Length - startAddress);
                    if (len > 0) Array.Copy(points, 0, _points, startAddress, len);
                }
                Written?.Invoke(startAddress, points);
            }
        }
    }
}
