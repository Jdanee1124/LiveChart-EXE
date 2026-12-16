using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的「通讯内容」分区（partial）
    /// 负责第一路（视觉/主通讯）下发上限/下限与收发测试，以及第二路（PLC Modbus）读写任务执行与轮询预览。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // ========== 第一路：视觉 / 主通讯发送区 ==========

        public List<string> VisionLineEndings { get; } = new() { "CRLF", "LF", "无" };

        [ObservableProperty]
        private string _visionSendTemplate = "SET,UP={Upper},LOW={Lower}";

        [ObservableProperty]
        private string _visionLineEnding = "CRLF";

        [ObservableProperty]
        private bool _autoSendLimitsOnChange = false;

        [ObservableProperty]
        private string _customSendPayload = "";

        [ObservableProperty]
        private string _lastVisionSentText = "尚未发送";

        [ObservableProperty]
        private string _lastVisionReceivedText = "尚未收到数据";

        partial void OnVisionSendTemplateChanged(string value) => OnPropertyChanged(nameof(VisionSendPreview));
        partial void OnVisionLineEndingChanged(string value) => OnPropertyChanged(nameof(VisionSendPreview));

        /// <summary>
        /// 实时渲染当前上下限代入模板后的待发送报文预览
        /// </summary>
        public string VisionSendPreview => FormatVisionTemplate(VisionSendTemplate);

        private string FormatVisionTemplate(string template)
        {
            string raw = string.IsNullOrWhiteSpace(template) ? "" : template;
            return raw
                .Replace("{Upper}", UpperLimit.ToString("F3", CultureInfo.InvariantCulture))
                .Replace("{Lower}", LowerLimit.ToString("F3", CultureInfo.InvariantCulture))
                .Replace("{Std}", StandardValue.ToString("F3", CultureInfo.InvariantCulture))
                .Replace("{Order}", string.IsNullOrWhiteSpace(ChartTitle) ? "未命名工单" : ChartTitle.Trim());
        }

        private string AppendLineEnding(string body) => VisionLineEnding switch
        {
            "CRLF" => body + "\r\n",
            "LF" => body + "\n",
            _ => body
        };

        /// <summary>
        /// 第一路：按模板下发当前上限/下限到视觉或对端设备
        /// </summary>
        [RelayCommand]
        private async Task SendVisionLimitsAsync()
        {
            await SendFirstChannelPayloadAsync(VisionSendPreview, "下发上下限");
        }

        /// <summary>
        /// 第一路：发送自定义调试报文
        /// </summary>
        [RelayCommand]
        private async Task SendCustomVisionAsync()
        {
            if (string.IsNullOrWhiteSpace(CustomSendPayload))
            {
                StatusMessage = "请先输入要发送的报文内容";
                return;
            }
            await SendFirstChannelPayloadAsync(CustomSendPayload.Trim(), "自定义发送");
        }

        private async Task SendFirstChannelPayloadAsync(string body, string actionLabel)
        {
            if (!AuthService.Can(Permission.ToggleComm))
            {
                StatusMessage = "权限提示：请先登录（操作员或管理员）后再发送报文";
                return;
            }

            if (IsNoneMode || !IsCommActive)
            {
                StatusMessage = "第一路通讯尚未启动，无法发送";
                return;
            }

            string wirePayload = AppendLineEnding(body);
            bool sentOk = false;
            string detail = "";

            if (IsServerMode && _tcpServer != null)
            {
                int clients = await _tcpServer.BroadcastAsync(wirePayload);
                sentOk = clients > 0;
                detail = sentOk ? $"已群发至 {clients} 个客户端" : "当前无客户端连入";
            }
            else if (IsClientMode && _tcpClient != null)
            {
                sentOk = await _tcpClient.SendAsync(wirePayload);
                detail = sentOk ? "已发送至目标服务端" : "目标服务端未连接";
            }
            else if (IsSerialMode && _serialPortService != null)
            {
                sentOk = _serialPortService.Send(wirePayload);
                detail = sentOk ? $"已从串口 {SelectedSerialPort} 发送" : "串口未打开";
            }

            if (sentOk)
            {
                LastVisionSentText = $"{DateTime.Now:HH:mm:ss}  {body}";
                StatusMessage = $"[{actionLabel}] {detail}: {body}";
                LogService.Info($"第一路{actionLabel}（{detail}）: {body}");
            }
            else
            {
                StatusMessage = $"[{actionLabel}失败] {detail}";
                LogService.Warn($"第一路{actionLabel}失败（{detail}）");
            }
        }

        // ========== 第二路：PLC Modbus 读写交互区 ==========

        public List<string> PlcAddressModes { get; } = new() { "直接地址", "台达D区(+4096)" };

        [ObservableProperty]
        private int _plcSlaveId = 1;

        [ObservableProperty]
        private int _plcPollIntervalMs = 200;

        [ObservableProperty]
        private string _plcAddressMode = "直接地址";

        [ObservableProperty]
        private bool _isPlcPolling = false;

        [ObservableProperty]
        private string _plcContentStatusText = "连接 PLC 后可测试单行读写或开启轮询";

        private CancellationTokenSource? _plcPollCts;

        public string PlcPollingButtonText => IsPlcPolling ? "停止轮询" : "开启轮询";

        partial void OnIsPlcPollingChanged(bool value)
        {
            OnPropertyChanged(nameof(PlcPollingButtonText));
        }

        /// <summary>
        /// 单行执行 PLC Modbus 读/写测试
        /// </summary>
        [RelayCommand]
        private async Task ExecutePlcInteractionAsync(PlcInteractionPoint? point)
        {
            if (point == null) return;
            if (!AuthService.Can(Permission.ToggleComm))
            {
                PlcContentStatusText = "权限提示：请先登录后再执行 PLC 读写";
                return;
            }
            if (_plcModbus == null || !_plcModbus.IsConnected)
            {
                PlcContentStatusText = "PLC 尚未连接，请先在「通讯连接 -> PLC连接」完成连接";
                return;
            }

            await ExecutePlcPointCoreAsync(point, writeToLog: true);
        }

        /// <summary>
        /// 批量立即写入全部“写入”行（例如一键下发上限/下限到 PLC）
        /// </summary>
        [RelayCommand]
        private async Task WriteAllPlcPointsAsync()
        {
            if (!AuthService.Can(Permission.ToggleComm))
            {
                PlcContentStatusText = "权限提示：请先登录后再写入 PLC";
                return;
            }
            if (_plcModbus == null || !_plcModbus.IsConnected)
            {
                PlcContentStatusText = "PLC 尚未连接";
                return;
            }

            foreach (var point in PlcInteractionPoints)
            {
                if (point.IsWriteDirection)
                {
                    await ExecutePlcPointCoreAsync(point, writeToLog: true);
                }
            }
        }

        /// <summary>
        /// 开启 / 停止第二路 PLC 定时读取轮询（独立后台任务，与第一路完全并行）
        /// </summary>
        [RelayCommand]
        private void TogglePlcPolling()
        {
            if (IsPlcPolling)
            {
                StopPlcPollingLoop();
                PlcContentStatusText = "已停止 PLC 定时轮询";
                return;
            }

            if (!AuthService.Can(Permission.ToggleComm))
            {
                PlcContentStatusText = "权限提示：请先登录后再开启 PLC 轮询";
                return;
            }
            if (_plcModbus == null || !_plcModbus.IsConnected)
            {
                PlcContentStatusText = "PLC 尚未连接，无法开启轮询";
                return;
            }

            _plcPollCts = new CancellationTokenSource();
            var token = _plcPollCts.Token;
            IsPlcPolling = true;
            PlcContentStatusText = $"PLC 后台轮询中（周期 {Math.Max(50, PlcPollIntervalMs)} ms）";

            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested && _plcModbus is { IsConnected: true })
                {
                    foreach (var pt in PlcInteractionPoints)
                    {
                        if (token.IsCancellationRequested) break;
                        if (!pt.IsWriteDirection)
                        {
                            await ExecutePlcPointCoreAsync(pt, writeToLog: false);
                        }
                    }

                    try
                    {
                        await Task.Delay(Math.Max(50, PlcPollIntervalMs), token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() => IsPlcPolling = false);
            }, token);
        }

        private void StopPlcPollingLoop()
        {
            try { _plcPollCts?.Cancel(); } catch { }
            _plcPollCts?.Dispose();
            _plcPollCts = null;
            IsPlcPolling = false;
        }

        private async Task ExecutePlcPointCoreAsync(PlcInteractionPoint point, bool writeToLog)
        {
            if (_plcModbus == null || !_plcModbus.IsConnected) return;

            byte slaveId = (byte)Math.Clamp(PlcSlaveId, 1, 247);
            ushort addr = PlcModbusService.ResolveRegisterAddress(SelectedPlcType, PlcAddressMode, point.DataStartAddress);

            try
            {
                if (point.IsWriteDirection)
                {
                    double val = point.Purpose switch
                    {
                        "写上限" => UpperLimit,
                        "写下限" => LowerLimit,
                        _ => double.TryParse(point.WriteTestValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                            ? parsed
                            : 0d
                    };

                    if (point.DataType == "32位Float")
                    {
                        ushort[] regs = PlcModbusService.EncodeFloat32((float)val);
                        await _plcModbus.WriteMultipleRegistersAsync(slaveId, addr, regs);
                    }
                    else
                    {
                        double scale = point.DataType == "16位整数(×1000)" ? 1000.0 : 1.0;
                        short scaled = (short)Math.Clamp(Math.Round(val * scale), short.MinValue, short.MaxValue);
                        await _plcModbus.WriteSingleRegisterAsync(slaveId, addr, unchecked((ushort)scaled));
                    }

                    string okText = $"已写 {val:F3} -> @{addr}";
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        point.LastResultText = okText;
                        PlcContentStatusText = $"{point.Title}（{point.Purpose}）{okText}";
                    });

                    if (writeToLog) LogService.Info($"PLC {point.Title} 写入成功：从站{slaveId} 地址{addr} 值={val:F3}");
                }
                else
                {
                    ushort regCount = point.DataType == "32位Float" ? (ushort)2 : (ushort)1;
                    ushort[] regs = await _plcModbus.ReadHoldingRegistersAsync(slaveId, addr, regCount);

                    string formatted;
                    if (point.DataType == "32位Float" && regs.Length >= 2)
                    {
                        float fv = PlcModbusService.DecodeFloat32(regs[0], regs[1]);
                        formatted = fv.ToString("F3", CultureInfo.InvariantCulture);
                    }
                    else
                    {
                        short rawSigned = unchecked((short)regs[0]);
                        if (point.Purpose == "读NG/OK")
                        {
                            formatted = rawSigned == 0 ? "OK (0)" : $"NG ({rawSigned})";
                        }
                        else if (point.DataType == "16位整数(×1000)")
                        {
                            formatted = (rawSigned / 1000.0).ToString("F3", CultureInfo.InvariantCulture);
                        }
                        else
                        {
                            formatted = rawSigned.ToString(CultureInfo.InvariantCulture);
                        }
                    }

                    string readText = $"{formatted} (@{addr})";
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        point.LastResultText = readText;
                        if (writeToLog) PlcContentStatusText = $"{point.Title}（{point.Purpose}）读取：{readText}";
                    });

                    if (writeToLog) LogService.Info($"PLC {point.Title} 读取成功：从站{slaveId} 地址{addr} 结果={formatted}");
                }
            }
            catch (Exception ex)
            {
                string errText = $"失败: {ex.Message}";
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    point.LastResultText = errText;
                    PlcContentStatusText = $"{point.Title} {errText}";
                });
                if (writeToLog) LogService.Error($"PLC {point.Title} 交互异常（地址{addr}）: {ex.Message}");
            }
        }
    }
}
