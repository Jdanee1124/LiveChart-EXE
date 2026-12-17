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
        // ========== 通讯内容页内部切换：通讯内容 / PLC内容 ==========

        [ObservableProperty]
        private bool _isPlcContentTabSelected;

        public bool IsCommContentTabSelected => !IsPlcContentTabSelected;

        partial void OnIsPlcContentTabSelectedChanged(bool value)
        {
            OnPropertyChanged(nameof(IsCommContentTabSelected));
        }

        [RelayCommand]
        private void SelectCommContentTab() => IsPlcContentTabSelected = false;

        [RelayCommand]
        private void SelectPlcContentTab() => IsPlcContentTabSelected = true;

        /// <summary>
        /// 保留最近 N 行记录（最新在最前）
        /// </summary>
        private static string PrependRecentLines(string current, string newest, string emptySentinel, int maxLines = 3)
        {
            var lines = new List<string>(maxLines) { newest };
            if (!string.IsNullOrWhiteSpace(current) && current != emptySentinel)
            {
                foreach (string old in current.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (lines.Count >= maxLines) break;
                    lines.Add(old);
                }
            }
            return string.Join("\n", lines);
        }

        // ========== 第一路：主通讯发送区 ==========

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
                LastVisionSentText = PrependRecentLines(
                    LastVisionSentText,
                    $"{DateTime.Now:HH:mm:ss}  {body}",
                    "尚未发送");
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
            OnPropertyChanged(nameof(CanTogglePlcPolling));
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

        private static double ParseFieldDouble(string? text, double fallback)
        {
            if (string.IsNullOrWhiteSpace(text)) return fallback;
            return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                ? d
                : fallback;
        }

        /// <summary>
        /// 从站模式下收到外部 Modbus 主站写入保持寄存器时，刷新「通讯内容」中对应读取行的回显
        /// </summary>
        private void OnSlaveHoldingRegistersWritten(ushort startAddress, ushort[] points)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
            {
                int writeEnd = startAddress + points.Length - 1;
                foreach (var pt in PlcInteractionPoints)
                {
                    if (pt.IsWriteDirection) continue;
                    int totalRegs = 0;
                    foreach (var f in pt.Fields)
                    {
                        if (!string.IsNullOrWhiteSpace(f.Content) && f.Content != "null")
                        {
                            totalRegs += f.RegisterCount;
                        }
                    }
                    if (totalRegs == 0) continue;

                    ushort baseAddr = PlcModbusService.ResolveRegisterAddress(SelectedPlcType, PlcAddressMode, pt.DataStartAddress);
                    int blockEnd = baseAddr + totalRegs - 1;

                    if (writeEnd >= baseAddr && startAddress <= blockEnd)
                    {
                        await ExecutePlcPointCoreAsync(pt, writeToLog: false);
                        PlcContentStatusText = $"从站收到主站写入 @{startAddress}，已同步 {pt.Title}";
                    }
                }
            });
        }

        private async Task ExecutePlcPointCoreAsync(PlcInteractionPoint point, bool writeToLog)
        {
            if (_plcModbus == null || !_plcModbus.IsConnected) return;

            var activeFields = new List<PlcInteractionFieldItem>();
            int totalRegs = 0;
            foreach (var f in point.Fields)
            {
                if (!string.IsNullOrWhiteSpace(f.Content) && f.Content != "null")
                {
                    activeFields.Add(f);
                    totalRegs += f.RegisterCount;
                }
            }

            if (activeFields.Count == 0 || totalRegs == 0)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    point.LastResultText = PrependRecentLines(point.LastResultText, "未启用（全为 null）", "待执行", 5);
                });
                return;
            }

            byte slaveId = (byte)Math.Clamp(PlcSlaveId, 1, 247);
            ushort addr = PlcModbusService.ResolveRegisterAddress(SelectedPlcType, PlcAddressMode, point.DataStartAddress);

            try
            {
                if (point.IsWriteDirection)
                {
                    var packed = new List<ushort>(totalRegs);
                    var summaryParts = new List<string>(activeFields.Count);

                    foreach (var f in activeFields)
                    {
                        double baseVal;
                        if (f.Content == "写上限") baseVal = UpperLimit;
                        else if (f.Content == "写下限") baseVal = LowerLimit;
                        else if (f.Content == "写标准值") baseVal = StandardValue;
                        else
                        {
                            baseVal = ParseFieldDouble(f.CustomValue, 0d);
                        }

                        double scale = ParseFieldDouble(f.Scale, 1.0);
                        double offset = ParseFieldDouble(f.Offset, 0.0);
                        double transformed = baseVal * scale + offset;

                        if (f.ValueType == "浮点型" && f.ByteLength == "4字符")
                        {
                            packed.AddRange(PlcModbusService.EncodeFloat32((float)transformed));
                        }
                        else if (f.ValueType == "整型" && f.ByteLength == "4字符")
                        {
                            int int32 = (int)Math.Clamp(Math.Round(transformed), int.MinValue, int.MaxValue);
                            packed.AddRange(PlcModbusService.EncodeInt32(int32));
                        }
                        else
                        {
                            short int16 = (short)Math.Clamp(Math.Round(transformed), short.MinValue, short.MaxValue);
                            packed.Add(unchecked((ushort)int16));
                        }

                        string label = f.IsCustomContent ? $"User#{f.Index}" : f.Content;
                        summaryParts.Add($"{label}:{transformed:0.###}");
                    }

                    if (packed.Count == 1)
                    {
                        await _plcModbus.WriteSingleRegisterAsync(slaveId, addr, packed[0]);
                    }
                    else
                    {
                        await _plcModbus.WriteMultipleRegistersAsync(slaveId, addr, packed.ToArray());
                    }

                    string okText = $"已写 [{string.Join(" | ", summaryParts)}] -> @{addr}";
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        point.LastResultText = PrependRecentLines(point.LastResultText, okText, "待执行", 5);
                        PlcContentStatusText = $"{point.Title} {okText}";
                    });

                    if (writeToLog) LogService.Info($"PLC {point.Title} 写入成功：从站{slaveId} 地址{addr} {string.Join(", ", summaryParts)}");
                }
                else
                {
                    ushort[] regs = await _plcModbus.ReadHoldingRegistersAsync(slaveId, addr, (ushort)totalRegs);

                    var summaryParts = new List<string>(activeFields.Count);
                    int cursor = 0;

                    foreach (var f in activeFields)
                    {
                        double scale = ParseFieldDouble(f.Scale, 1.0);
                        double offset = ParseFieldDouble(f.Offset, 0.0);
                        double rawVal;

                        if (f.ValueType == "浮点型" && f.ByteLength == "4字符" && cursor + 1 < regs.Length)
                        {
                            rawVal = PlcModbusService.DecodeFloat32(regs[cursor], regs[cursor + 1]);
                        }
                        else if (f.ValueType == "整型" && f.ByteLength == "4字符" && cursor + 1 < regs.Length)
                        {
                            rawVal = PlcModbusService.DecodeInt32(regs[cursor], regs[cursor + 1]);
                        }
                        else if (cursor < regs.Length)
                        {
                            rawVal = unchecked((short)regs[cursor]);
                        }
                        else
                        {
                            summaryParts.Add($"{f.Content}:--");
                            cursor += f.RegisterCount;
                            continue;
                        }

                        double finalVal = rawVal * scale + offset;
                        string formatted;
                        if (f.Content == "读NG/OK")
                        {
                            formatted = finalVal == 0 ? "OK(0)" : $"NG({finalVal:0.###})";
                        }
                        else if (f.ValueType == "整型" && Math.Abs(scale - 1.0) < 1e-9 && Math.Abs(offset) < 1e-9)
                        {
                            formatted = ((long)Math.Round(finalVal)).ToString(CultureInfo.InvariantCulture);
                        }
                        else
                        {
                            formatted = finalVal.ToString("F3", CultureInfo.InvariantCulture);
                        }

                        summaryParts.Add($"{f.Content}:{formatted}");
                        cursor += f.RegisterCount;
                    }

                    string readText = $"{string.Join(" | ", summaryParts)} (@{addr})";
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        point.LastResultText = PrependRecentLines(point.LastResultText, readText, "待执行", 5);
                        if (writeToLog) PlcContentStatusText = $"{point.Title} 读取：{readText}";
                    });

                    if (writeToLog) LogService.Info($"PLC {point.Title} 读取成功：从站{slaveId} 地址{addr} {string.Join(", ", summaryParts)}");
                }
            }
            catch (Exception ex)
            {
                string errText = $"失败: {ex.Message}";
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    point.LastResultText = PrependRecentLines(point.LastResultText, errText, "待执行", 5);
                    PlcContentStatusText = $"{point.Title} {errText}";
                });
                if (writeToLog) LogService.Error($"PLC {point.Title} 交互异常（地址{addr}）: {ex.Message}");
            }
        }
    }
}
