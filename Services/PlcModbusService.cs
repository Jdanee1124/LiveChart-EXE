using NModbus;
using NModbus.Serial;
using System;
using System.IO.Ports;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace LineChart.Services
{
    /// <summary>
    /// 基于开源 NModbus (MIT) 的第二路 PLC 通讯服务
    /// 支持 Modbus RTU（串口 RS485）、Modbus TCP（502 端口）与 Modbus UDP。
    /// 独占底层传输句柄并串行化 Modbus 事务，确保收发报文不被其他接收循环抢包。
    /// </summary>
    public sealed class PlcModbusService : IDisposable
    {
        private readonly ModbusFactory _factory = new();
        private readonly SemaphoreSlim _ioLock = new(1, 1);

        private SerialPort? _serialPort;
        private TcpClient? _tcpClient;
        private UdpClient? _udpClient;
        private IModbusMaster? _master;

        public bool IsConnected { get; private set; }
        public string ActiveSerialPortName { get; private set; } = "";
        public string ConnectionMode { get; private set; } = "";

        public event Action<bool>? ConnectionLost;

        /// <summary>
        /// 建立 PLC 底层链路并构建对应的 NModbus 主站实例
        /// </summary>
        public async Task<(bool Success, string Message)> ConnectAsync(
            string connectionMode,
            string serialPortName,
            int baudRate,
            string ip,
            int port,
            int timeoutMs)
        {
            Disconnect();

            int safeTimeout = Math.Clamp(timeoutMs, 500, 30000);
            ConnectionMode = connectionMode;

            try
            {
                if (connectionMode == "串口")
                {
                    if (string.IsNullOrWhiteSpace(serialPortName) || serialPortName == "(未检测到串口)")
                    {
                        return (false, "未检测到可用 PLC 串口");
                    }

                    var sp = new SerialPort(serialPortName, baudRate, Parity.None, 8, StopBits.One)
                    {
                        ReadTimeout = safeTimeout,
                        WriteTimeout = safeTimeout
                    };
                    sp.Open();

                    _serialPort = sp;
                    _master = _factory.CreateRtuMaster(sp);
                    _master.Transport.ReadTimeout = safeTimeout;
                    _master.Transport.WriteTimeout = safeTimeout;
                    ActiveSerialPortName = serialPortName;
                    IsConnected = true;

                    return (true, $"PLC 串口 [{serialPortName}, {baudRate} bps] 已连接 (Modbus RTU)");
                }
                else if (connectionMode == "TCP")
                {
                    var tcp = new TcpClient();
                    using var cts = new CancellationTokenSource(safeTimeout);
                    await tcp.ConnectAsync(ip, port, cts.Token);

                    _tcpClient = tcp;
                    _master = _factory.CreateMaster(tcp);
                    _master.Transport.ReadTimeout = safeTimeout;
                    _master.Transport.WriteTimeout = safeTimeout;
                    IsConnected = true;

                    return (true, $"PLC 已连接 [{ip}:{port}] (Modbus TCP)");
                }
                else
                {
                    var udp = new UdpClient();
                    udp.Connect(ip, port);

                    _udpClient = udp;
                    _master = _factory.CreateMaster(udp);
                    _master.Transport.ReadTimeout = safeTimeout;
                    _master.Transport.WriteTimeout = safeTimeout;
                    IsConnected = true;

                    return (true, $"PLC UDP 已就绪（目标 {ip}:{port}，Modbus UDP）");
                }
            }
            catch (OperationCanceledException)
            {
                Disconnect();
                return (false, $"PLC 连接超时 [{ip}:{port}]");
            }
            catch (Exception ex)
            {
                Disconnect();
                return (false, $"PLC 连接失败：{ex.Message}");
            }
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
        /// 异步读取保持寄存器（功能码 03）
        /// </summary>
        public async Task<ushort[]> ReadHoldingRegistersAsync(byte slaveId, ushort startAddress, ushort count)
        {
            await _ioLock.WaitAsync();
            try
            {
                EnsureMaster();
                return await _master!.ReadHoldingRegistersAsync(slaveId, startAddress, count);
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
        /// 异步写入单个保持寄存器（功能码 06）
        /// </summary>
        public async Task WriteSingleRegisterAsync(byte slaveId, ushort address, ushort value)
        {
            await _ioLock.WaitAsync();
            try
            {
                EnsureMaster();
                await _master!.WriteSingleRegisterAsync(slaveId, address, value);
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
        /// 异步写入多个连续保持寄存器（功能码 16，用于 32 位 Float）
        /// </summary>
        public async Task WriteMultipleRegistersAsync(byte slaveId, ushort startAddress, ushort[] values)
        {
            await _ioLock.WaitAsync();
            try
            {
                EnsureMaster();
                await _master!.WriteMultipleRegistersAsync(slaveId, startAddress, values);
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
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes); // 标准网络序 ABCD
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

        private void EnsureMaster()
        {
            if (!IsConnected || _master == null)
            {
                throw new InvalidOperationException("PLC 尚未连接");
            }
        }

        private void HandleIoError(Exception ex)
        {
            if (ex is System.IO.IOException or SocketException or ObjectDisposedException)
            {
                bool wasConnected = IsConnected;
                Disconnect();
                if (wasConnected) ConnectionLost?.Invoke(false);
            }
        }

        public void Disconnect()
        {
            IsConnected = false;
            ActiveSerialPortName = "";

            try { (_master as IDisposable)?.Dispose(); } catch { }
            _master = null;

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
    }
}
