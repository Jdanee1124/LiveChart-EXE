using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace LineChart.Services
{
    /// <summary>
    /// 日志级别：信息 / 警告 / 错误
    /// </summary>
    public enum LogLevel
    {
        Info,
        Warn,
        Error
    }

    /// <summary>
    /// 统一运行日志服务（静态工具类）
    /// 核心职责：把软件内发生的所有操作、通信状态、存盘结果、异常报错与超差报警，
    /// 按“年月日时分秒 + 内容”的格式持续追加写入唯一文件 D:\MyData\Logs\运行日志.txt。
    /// 不做按天分文件，所有历史记录始终保留在同一个文本中，现场可直接用记事本查看。
    /// 保留策略：只保留最近 30 天，启动时与跨天运行时会自动清理更早的历史行。
    /// </summary>
    public static class LogService
    {
        // 日志保留天数：超过该天数的历史记录在自动清理时移除
        private const int RetentionDays = 30;

        // 日志统一存放目录：与 CSV 数据同在 D:\MyData 下，便于现场一次打包带走
        public static string LogDirectory { get; set; } = @"D:\MyData\Logs";

        // 多线程文件并发互斥锁：通信线程、UI 线程、图表线程都可能写日志，必须串行化
        private static readonly object FileLock = new();

        // 带 BOM 的 UTF-8 编码：保证 Windows 记事本打开中文不乱码
        private static readonly UTF8Encoding Utf8WithBom = new(true);

        // 最近一次执行过期清理的日期：保证长期不关机时每天只清理一次
        private static DateTime _lastCleanupDate = DateTime.MinValue;

        /// <summary>
        /// 唯一日志文件的绝对路径（D:\MyData\Logs\运行日志.txt）
        /// 固定单文件、永不分割，软件生命周期内所有日志都持续追加到这一个文本里。
        /// </summary>
        public static string LogFilePath => Path.Combine(LogDirectory, "运行日志.txt");

        /// <summary>
        /// 软件启动时初始化日志目录，清理超过保留期的历史记录，并写入启动分隔标记
        /// </summary>
        public static void Initialize()
        {
            try
            {
                if (!Directory.Exists(LogDirectory))
                {
                    Directory.CreateDirectory(LogDirectory);
                }

                // 开机先做一次过期日志清理（只保留最近 30 天）
                CleanUpExpiredEntries();

                Info("==================== 软件启动 ====================");
            }
            catch
            {
                // 日志目录不可写时静默降级，绝不允许日志系统拖垮主程序
            }
        }

        /// <summary>
        /// 记录普通操作信息
        /// </summary>
        public static void Info(string message) => Write(LogLevel.Info, message);

        /// <summary>
        /// 记录警告（如超差报警、断线重连）
        /// </summary>
        public static void Warn(string message) => Write(LogLevel.Warn, message);

        /// <summary>
        /// 记录错误（如通信异常、存盘失败）
        /// </summary>
        public static void Error(string message) => Write(LogLevel.Error, message);

        /// <summary>
        /// 核心写入方法：拼接“年月日时分秒.毫秒 [级别] 内容”后追加落盘
        /// </summary>
        public static void Write(LogLevel level, string message)
        {
            // 防呆：空消息不记录，避免产生大量无意义空行
            if (string.IsNullOrWhiteSpace(message)) return;

            // 级别中文标签，方便现场人员一眼分辨严重程度
            string levelTag = level switch
            {
                LogLevel.Warn => "警告",
                LogLevel.Error => "错误",
                _ => "信息"
            };

            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{levelTag}] {message}";

            try
            {
                lock (FileLock)
                {
                    // 目录可能被外部删除，每次写入前兜底检查
                    if (!Directory.Exists(LogDirectory))
                    {
                        Directory.CreateDirectory(LogDirectory);
                    }

                    // 跨天运行时自动执行一次过期清理，保证长期不关机的工控机也只保留最近 30 天
                    if (_lastCleanupDate != DateTime.Today)
                    {
                        CleanUpExpiredEntries();
                    }

                    // 追加写入并强制刷盘：断电时最多丢最后一行，不会把已有日志清空或写成半截乱码
                    using (var stream = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var writer = new StreamWriter(stream, Utf8WithBom))
                    {
                        writer.WriteLine(line);
                        writer.Flush();
                        stream.Flush(true); // 绕过系统缓存，确保本条日志真正落盘
                    }
                }
            }
            catch
            {
                // 磁盘满 / 无权限等极端情况下静默忽略，同时仍输出到调试窗口便于开发期观察
                Debug.WriteLine(line);
            }
        }

        /// <summary>
        /// 清理日志文件中超过保留天数（30 天）的历史行
        /// 通过“先写临时文件再替换”的方式，避免清理中途异常把原日志截断。
        /// </summary>
        private static void CleanUpExpiredEntries()
        {
            lock (FileLock)
            {
                try
                {
                    // 先标记今天已清理，防止清理日志再次触发清理导致递归
                    _lastCleanupDate = DateTime.Today;

                    if (!File.Exists(LogFilePath)) return;

                    DateTime threshold = DateTime.Today.AddDays(-RetentionDays);
                    var keptLines = new List<string>();
                    int removedCount = 0;

                    // 以 ReadWrite 共享方式读取，允许用户此刻正用记事本查看日志
                    using (var fs = new FileStream(LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var reader = new StreamReader(fs, Encoding.UTF8))
                    {
                        string? line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (TryParseLineDate(line, out DateTime lineDate) && lineDate < threshold)
                            {
                                removedCount++;
                                continue;
                            }
                            keptLines.Add(line);
                        }
                    }

                    if (removedCount == 0) return;

                    // 1. 先把保留内容完整写入临时文件并强制刷盘
                    string tempPath = LogFilePath + ".tmp";
                    using (var tempStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var tempWriter = new StreamWriter(tempStream, Utf8WithBom))
                    {
                        foreach (string kept in keptLines)
                        {
                            tempWriter.WriteLine(kept);
                        }
                        tempWriter.Flush();
                        tempStream.Flush(true);
                    }

                    // 2. 用原子替换代替“先删后移”：任意时刻断电，日志文件要么是旧的、要么是新的，
                    //    绝不会出现删除旧文件后尚未移入新文件导致重启后日志空白的情况。
                    if (File.Exists(LogFilePath))
                    {
                        File.Replace(tempPath, LogFilePath, null);
                    }
                    else
                    {
                        File.Move(tempPath, LogFilePath);
                    }

                    Write(LogLevel.Info, $"日志清理：已移除 {removedCount} 条超过 {RetentionDays} 天的历史记录");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"日志清理失败: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 从日志行首解析日期（格式 yyyy-MM-dd）；解析失败的行一律保留
        /// </summary>
        private static bool TryParseLineDate(string line, out DateTime date)
        {
            date = default;
            if (line.Length < 10) return false;

            return DateTime.TryParseExact(
                line.Substring(0, 10),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date);
        }

        /// <summary>
        /// 用 Windows 记事本打开唯一运行日志文件（帮助菜单「日志」调用）
        /// </summary>
        /// <returns>成功打开返回 true</returns>
        public static bool OpenLogFile()
        {
            try
            {
                // 日志文件尚未创建时先落一条访问记录，保证文件一定存在
                Write(LogLevel.Info, "用户通过帮助菜单查看运行日志");

                Process.Start(new ProcessStartInfo
                {
                    FileName = "notepad.exe",
                    Arguments = $"\"{LogFilePath}\"",
                    UseShellExecute = true
                });
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
