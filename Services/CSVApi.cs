using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace LineChart.Services
{
    /// <summary>
    /// CSV 数据持久化服务类（工业数据存储核心）
    /// 核心职责：按天、按工单号自动分表，将接收到的每一个测量点流式追加保存到 D:\MyData 中。
    /// 字段：工单、操作员、毫秒时间戳、实测值、标准值、上限、下限、总共（实测值累计）。
    /// 具备秒级毫秒时间戳、防跨进程占用冲突锁、以及 30 天超期滚动清理机制。
    /// </summary>
    public class CSVApi
    {
        // 数据统一保存的主目录：锁定在 D 盘的 MyData 文件夹，方便现场直接寻找
        public static string SaveDirectory { get; set; } = @"D:\MyData";

        // 多线程文件并发互斥锁：确保在多线程高速写入时，文件流不会发生写入冲突或字节错位
        private static readonly object FileLock = new();

        // 每个数据文件当前的“总共”累计值缓存：程序重启后从文件最后一行续算，保证累计不归零
        private static readonly Dictionary<string, double> _totalCache = new(StringComparer.OrdinalIgnoreCase);

        // CSV 标准表头（新增字段时只改这一处，新文件自动生效）
        private const string CsvHeader = "工单,操作员,时间戳,实测值,标准值,上限,下限,总共";

        /// <summary>
        /// 过滤文件名中的非法字符
        /// 防止用户在“工单号”中输入如 \ / : * ? " < > | 等 Windows 禁用的特殊字符导致崩溃
        /// </summary>
        /// <param name="rawName">用户输入的原始工单号</param>
        /// <returns>清洗替换后的合法文件名字符</returns>
        public static string GetSafeFileName(string? rawName)
        {
            // 如果工单号为空，默认使用“未命名工单”兜底
            string safe = string.IsNullOrWhiteSpace(rawName) ? "未命名工单" : rawName.Trim();

            // 遍历 Windows 操作系统规定的所有非法字符，逐一替换为下划线 '_'
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                safe = safe.Replace(c, '_');
            }
            return safe;
        }

        /// <summary>
        /// 获取当天对应的 CSV 文件全路径
        /// 规则：D:\MyData\yyyy-MM-dd_工单号.csv（例如：D:\MyData\2026-10-28_WO20261028001.csv）
        /// </summary>
        /// <param name="workOrder">当前工单号</param>
        /// <returns>磁盘上的绝对文件物理路径</returns>
        public static string GetDailyCsvPath(string? workOrder)
        {
            string safeName = GetSafeFileName(workOrder);
            string dir = SaveDirectory;
            // 按当前系统日期的年月日动态拼接生成文件名
            return Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}_{safeName}.csv");
        }

        /// <summary>
        /// 实时追加数据点至当天的工单 CSV 文件中
        /// 【核心设计】：采用 Append 模式流式追加，不把大文件吃进内存，每次收到几条写几条，写完立即刷盘。
        /// </summary>
        /// <param name="workOrder">工单号（同时决定文件所属文件）</param>
        /// <param name="standardValue">当前标准值（工艺基准线）</param>
        /// <param name="upperLimit">当前上限阈值</param>
        /// <param name="lowerLimit">当前下限阈值</param>
        /// <param name="values">本次收到的测量数值列表</param>
        /// <param name="times">每个数值到达时记录的精准时间戳列表</param>
        public static void AppendPoints(string? workOrder, double standardValue, double upperLimit, double lowerLimit,
                                        IReadOnlyList<double> values, IReadOnlyList<DateTime> times)
        {
            // 防呆校验：如果没有有效数据，直接返回
            if (values == null || values.Count == 0) return;

            try
            {
                string dir = SaveDirectory;
                // 1. 检查 D:\MyData 目录是否存在，若不存在则自动递归创建
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // 2. 写入前顺便触发一次旧文件检查，自动清理 30 天前的历史归档文件
                CleanUpOldFiles(dir);

                // 3. 计算获取今天专属的 CSV 文件完整路径
                string filePath = GetDailyCsvPath(workOrder);

                // 4. 操作员：谁登录的就写谁，未登录写“未登录”，保证数据可追溯
                string operatorName = AuthService.IsLoggedIn ? AuthService.CurrentUser : "未登录";
                string orderText = string.IsNullOrWhiteSpace(workOrder) ? "未命名工单" : workOrder.Trim();

                // 5. 进入独占线程锁
                lock (FileLock)
                {
                    // 判断该文件此前是否已经存在（用于决定是否需要补写首行表头）
                    bool existed = File.Exists(filePath);

                    // 续算“总共”：同一天同一工单重启程序后，累计值从文件最后一行接着累加
                    double total = GetOrSeedTotal(filePath);

                    // 【核心重点】：
                    // FileMode.Append：以“末尾追加”方式打开，指针直接移到文件末尾，绝不覆写老数据；
                    // FileAccess.Write：本软件拥有写权限；
                    // FileShare.ReadWrite：关键参数！允许外部 Excel 或用户在软件写数据的同时双击打开查看，互不锁死！
                    using var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    using var sw = new StreamWriter(fs, Encoding.UTF8);

                    // 如果是今天新创建的空文件，第一行必须写上标准 CSV 表头
                    if (!existed)
                    {
                        sw.WriteLine(CsvHeader);
                        LogService.Info($"新建当日数据文件: {Path.GetFileName(filePath)}");
                    }

                    // 计算需要写入的数据量（取数值和时间戳集合的较小值，防止下标越界）
                    int count = Math.Min(values.Count, times.Count);
                    for (int i = 0; i < count; i++)
                    {
                        // 每来一个点就把实测值累计进“总共”，并用不变区域文化格式化，避免小数逗号问题
                        total += values[i];

                        // 格式化输出：毫秒级时间戳 + 实测值/标准值/上下限/累计值，全部 3 位小数
                        sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                            $"{orderText},{operatorName},{times[i]:yyyy-MM-dd HH:mm:ss.fff},{values[i]:F3},{standardValue:F3},{upperLimit:F3},{lowerLimit:F3},{total:F3}"));
                    }

                    // 回写缓存，保证同一天同一工单的后续批次继续累加
                    _totalCache[filePath] = total;
                }
            }
            catch (Exception ex)
            {
                // 捕获可能发生的磁盘权限或IO异常，写入运行日志，绝不允许存盘失败导致上位机崩溃
                LogService.Error($"自动保存 CSV 失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 取出（或首次初始化）指定文件当前的“总共”累计值
        /// </summary>
        private static double GetOrSeedTotal(string filePath)
        {
            if (_totalCache.TryGetValue(filePath, out double cached)) return cached;

            // 首次写入该文件：若已存在历史数据，从最后一行续算；否则从 0 开始
            double seeded = TryReadLastTotal(filePath, out double last) ? last : 0d;
            _totalCache[filePath] = seeded;
            return seeded;
        }

        /// <summary>
        /// 高效读取 CSV 最后一行的“总共”列（只读文件尾部 4KB，绝不整文件加载）
        /// </summary>
        private static bool TryReadLastTotal(string filePath, out double total)
        {
            total = 0;
            try
            {
                if (!File.Exists(filePath)) return false;

                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long length = fs.Length;
                if (length <= 0) return false;

                int readSize = (int)Math.Min(4096, length);
                fs.Seek(-readSize, SeekOrigin.End);
                var buffer = new byte[readSize];
                int read = fs.Read(buffer, 0, readSize);
                if (read <= 0) return false;

                // 只取完整写入的最后一行，尾部读到的半截中文乱码不影响最后一行的取值
                string tail = Encoding.UTF8.GetString(buffer, 0, read);
                var lines = tail.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return false;

                string lastLine = lines[^1].TrimEnd('\r');
                var cells = lastLine.Split(',');
                if (cells.Length < 8) return false;

                return double.TryParse(cells[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out total);
            }
            catch
            {
                // 读不到就当从 0 开始，绝不因历史文件异常阻断实时存盘
                return false;
            }
        }

        /// <summary>
        /// 滚动清理 30 天前的超期旧数据文件
        /// 核心职责：工控机硬盘保护神，防止产线 365 天无休运行把系统盘直接塞满爆死。
        /// </summary>
        /// <param name="path">数据保存的主目录路径</param>
        private static void CleanUpOldFiles(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    // 检索该目录下所有的 .csv 数据文件
                    var files = Directory.GetFiles(path, "*.csv");

                    // 计算出 30 天前的时间阈值点
                    DateTime threshold = DateTime.Now.AddDays(-30);

                    foreach (string file in files)
                    {
                        var info = new FileInfo(file);
                        // 如果文件的最后修改时间早于 30 天前，认定为超期过期文件，直接删除
                        if (info.LastWriteTime < threshold)
                        {
                            try { info.Delete(); } catch { }
                        }
                    }
                }
            }
            catch { }
        }
    }
}
