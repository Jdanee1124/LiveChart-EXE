using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LineChart.Services
{
    /// <summary>
    /// 方案参数子集（DTO）：通讯连接、通讯内容、图表绘参、工具唤起。
    /// 方案文件只保存这一组参数；登录、主题、封屏、图表数据等运行现场信息不在其中。
    /// </summary>
    public class SchemeConfig
    {
        // ========== 1. 图表绘参 ==========

        // 当前检测线缆型号规格名称（默认“网线”，对应生成的 CSV 文件命名）
        public string ChartTitle { get; set; } = "网线";

        // Y 轴物理测量单位（默认“mm”，显示在坐标轴左上方）
        public string YUnit { get; set; } = "mm";

        // 固定量程模式下的 Y 轴全量程最大值（默认 300.0）
        public double YRangeMax { get; set; } = 300.0;

        // 质量控制上限红线阈值（默认 250.0，超限预警）
        public double UpperLimit { get; set; } = 250.0;

        // 工艺标准参考基准线（默认 150.0，绿色虚线）
        public double StandardValue { get; set; } = 150.0;

        // 质量控制下限红线阈值（默认 50.0，低于此值不合格）
        public double LowerLimit { get; set; } = 50.0;

        // ========== 2. 通讯连接 ==========

        // 当前选中的通信方式，共 4 种模式：
        // 1. "网络通讯 (服务端)" / 2. "网络通讯 (客户端)" / 3. "串口通讯" / 4. "不使用"
        public string SelectedCommType { get; set; } = "网络通讯 (服务端)";

        // 模式一：作为 TCP 服务端时绑定的本地监听 IP（默认 127.0.0.1）
        public string ServerIp { get; set; } = "127.0.0.1";

        // 模式一：作为 TCP 服务端时开放的监听端口号（默认 3000）
        public int ServerPort { get; set; } = 3000;

        // 模式二：作为 TCP 客户端时主动连接的外部目标设备 IP
        public string ClientTargetIp { get; set; } = "127.0.0.1";

        // 模式二：作为 TCP 客户端时主动连接的外部目标端口号
        public int ClientTargetPort { get; set; } = 3000;

        // 模式三：串口通讯使用的物理/虚拟 COM 端口号（例如 COM1, COM2）
        public string SerialPortName { get; set; } = "COM1";

        // 模式三：串口通讯波特率（默认 9600，常见还有 115200 等）
        public int SerialBaudRate { get; set; } = 9600;

        // 一次通讯数据中包含的测量对象（通道）数量（1~4）
        public int CommObjectCount { get; set; } = 1;

        // PLC 连接类型（"不使用" / "Modbus" / "台达Modbus"）
        public string PlcType { get; set; } = "不使用";

        // PLC 连接方式（"串口" / "TCP" / "UDP"）
        public string PlcConnectionMode { get; set; } = "串口";

        // PLC 通讯使用的串口号
        public string PlcSerialPort { get; set; } = "COM1";

        // PLC 通讯使用的波特率
        public int PlcBaudRate { get; set; } = 9600;

        // PLC 主从角色（"主站" / "从站"）
        public string PlcRole { get; set; } = "主站";

        // PLC 设备 IP / 本地监听 IP
        public string PlcIp { get; set; } = "127.0.0.1";

        // PLC 网络端口号（Modbus TCP/UDP 默认 502）
        public int PlcPort { get; set; } = 502;

        // PLC 反馈超时时间（毫秒）
        public int PlcTimeout { get; set; } = 3000;

        // 与 PLC 的交互（数据块）数量（1~4）
        public int PlcInteractionCount { get; set; } = 1;

        // 每个交互块的数据起始地址（按交互数量逐行对应）
        public List<int> PlcDataStartAddresses { get; set; } = new() { 0 };

        // 交互 1~4 的详细读写配置
        public List<PlcInteractionConfigItem> PlcInteractionConfigs { get; set; } = new();

        // ========== 3. 通讯内容 ==========

        // 第一路（视觉/主通讯）下发上限/下限模板
        public string VisionSendTemplate { get; set; } = "SET,UP={Upper},LOW={Lower}";

        // 第一路发送行尾结束符（"CRLF" / "LF" / "无"）
        public string VisionLineEnding { get; set; } = "CRLF";

        // 修改上限/下限后是否自动通过第一路下发
        public bool AutoSendLimitsOnChange { get; set; } = false;

        // 第二路 PLC Modbus 从站号（1~247）
        public int PlcSlaveId { get; set; } = 1;

        // 第二路 PLC 轮询周期（毫秒）
        public int PlcPollIntervalMs { get; set; } = 200;

        // 第二路 PLC 地址映射模式（"直接地址" / "台达D区(+4096)"）
        public string PlcAddressMode { get; set; } = "直接地址";

        // ========== 4. 工具（唤起） ==========

        // 工具菜单「唤起」的目标路径：可以是文件夹、exe/文档，或 http(s) 网址
        public string WakePath { get; set; } = "";

        // 是否在本程序启动时自动唤起上面的目标
        public bool WakeOnStartup { get; set; } = false;
    }

    /// <summary>
    /// 应用程序运行与界面参数持久化数据模型（DTO）
    /// 核心职责：充当“现场自动记忆底稿”，在 SchemeConfig 基础上额外包含主题、封屏等本机状态。
    /// </summary>
    public class AppConfig : SchemeConfig
    {
        // 界面主题偏好（"Dark" 深色 / "Light" 浅色），下次启动时自动还原
        public string Theme { get; set; } = "Dark";

        // 单应用模式（Kiosk）：当前运行态开关
        public bool SingleAppMode { get; set; } = false;

        // 是否在软件每次启动时自动进入封屏锁定状态
        public bool KioskOnStartup { get; set; } = false;

        // ========== 当前方案指针（只存文件名，不存绝对路径，避免迁移/备份后失效） ==========

        // 当前已加载/保存的方案文件名（位于 SchemeService.SchemeDirectory 下）
        public string CurrentSchemeFile { get; set; } = "";

        // 当前方案显示名称
        public string CurrentSchemeName { get; set; } = "";

        // 当前工作参数相对已保存方案是否存在未保存修改
        public bool SchemeDirty { get; set; } = false;
    }

    /// <summary>
    /// 单条 PLC 交互块配置持久化模型（支持按“输出项数量”动态配置 N 行子字段）
    /// </summary>
    public class PlcInteractionConfigItem
    {
        public string Direction { get; set; } = "写入";
        public int ItemCount { get; set; } = 1;
        public string WriteTestValue { get; set; } = "0";
        public List<PlcFieldConfigItem> Fields { get; set; } = new();
    }

    public class PlcFieldConfigItem
    {
        public string Content { get; set; } = "null";
        public string CustomValue { get; set; } = "0";
        public string ValueType { get; set; } = "浮点型";
        public string ByteLength { get; set; } = "4字符";
        public string Scale { get; set; } = "1";
        public string Offset { get; set; } = "0";
    }

    /// <summary>
    /// 参数持久化与自动记忆管理服务（静态工具类）
    /// 核心职责：软件关闭时自动将参数记忆落盘，软件下次启动时自动读取还原，
    /// 避免现场工人每次开机都要重新设置一遍参数。
    /// </summary>
    public static class ConfigService
    {
        // 配置文件存放路径：锁定在软件当前 EXE 同级目录下的 config.json 文件，保证软件移动到哪配方跟到哪
        private static readonly string ConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");

        // 配置文件写入用的临时文件：先写满临时文件并刷盘，再原子替换正式文件，防止断电写出半截 JSON
        private static readonly string ConfigTempPath = ConfigPath + ".tmp";

        // 独占文件互斥线程锁：防止高频多线程同时读写 config.json 导致文件损坏
        private static readonly object FileLock = new();

        /// <summary>
        /// 从磁盘加载历史配置参数
        /// </summary>
        /// <returns>若文件存在则返回反序列化好的配置对象；若第一次运行或损坏则返回安全默认值</returns>
        public static AppConfig Load()
        {
            try
            {
                // 1. 优先读取正式配置文件
                var cfg = TryReadConfig(ConfigPath);
                if (cfg != null)
                {
                    return cfg;
                }

                // 2. 正式文件缺失/损坏时，尝试用上次断电遗留的临时文件兜底恢复
                cfg = TryReadConfig(ConfigTempPath);
                if (cfg != null)
                {
                    LogService.Warn("检测到 config.json 缺失或损坏，已使用 config.json.tmp 恢复配置");
                    return cfg;
                }
            }
            catch (Exception ex)
            {
                // 若读取过程发生异常（如格式损坏），写入运行日志，但不抛出异常中断软件
                LogService.Error($"读取配置异常: {ex.Message}");
            }

            // 防呆保底：若文件不存在或读取失败，创建一个全新的默认配置对象，确保系统永远能正常启动
            return new AppConfig();
        }

        /// <summary>
        /// 尝试读取并反序列化指定配置文件；不存在或格式不合法时返回 null
        /// </summary>
        private static AppConfig? TryReadConfig(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;

                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return null;

                return JsonSerializer.Deserialize<AppConfig>(json);
            }
            catch (Exception ex)
            {
                // 单个文件损坏不能中断整体加载流程，否则永远轮不到临时文件兜底
                LogService.Warn($"配置文件 {Path.GetFileName(path)} 解析失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 将当前内存中的最新参数持久化保存到磁盘
        /// 采用“临时文件 + 强制刷盘 + 原子替换”三步，杜绝写到一半断电导致配置清空。
        /// </summary>
        /// <param name="config">当前界面最新的配置对象</param>
        public static void Save(AppConfig config)
        {
            try
            {
                // 进入独占线程锁，确保同一时刻只有一个写入操作
                lock (FileLock)
                {
                    // 设置 JSON 序列化选项：开启排版缩进（WriteIndented = true），生成人类一眼看得懂的工整 JSON
                    var options = new JsonSerializerOptions
                    {
                        WriteIndented = true
                    };

                    // 将配置对象序列化为格式化好的字符串
                    string json = JsonSerializer.Serialize(config, options);

                    // 1. 先把完整内容写入临时文件，并强制刷新到物理磁盘
                    using (var stream = new FileStream(ConfigTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        writer.Write(json);
                        writer.Flush();
                        stream.Flush(true); // 绕过系统缓存，确保真正落盘
                    }

                    // 2. 磁盘上已有一份完整的新配置，再原子替换正式文件。
                    //    任何时刻断电，正式文件要么是旧配置、要么是新配置，不会出现半截空白文件。
                    File.Move(ConfigTempPath, ConfigPath, true);
                }
            }
            catch (Exception ex)
            {
                // 捕获可能的文件权限不足或磁盘已满异常，写入运行日志
                LogService.Error($"保存配置异常: {ex.Message}");
            }
        }
    }
}
