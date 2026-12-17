using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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

        // 每个数据文件当前的“总共”累计值缓存与点数序号缓存：程序重启后从文件续算，保证累计与点号不归零
        private static readonly Dictionary<string, double> _totalCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, int> _pointCountCache = new(StringComparer.OrdinalIgnoreCase);

        // 扫描文件元数据缓存：按 (LastWriteTimeUtc, Length) 跳过未变更的历史文件，消除切页卡顿
        private static readonly Dictionary<string, (DateTime LastWriteUtc, long Length, CsvRecordInfo? Record)> _scanCache =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly object ScanCacheLock = new();

        // 最近一次执行超期文件清理的日期：保证长期不关机时每天只清理一次，避免每批数据都扫描整个数据目录
        private static DateTime _lastCleanupDate = DateTime.MinValue;

        // CSV 标准表头（支持新旧两个版本表头兼容读取）
        private const string CsvHeader = "工单,操作员,时间戳,实测值,标准值,上限,下限,总共,结果,超限点及所在米数";
        private const string LegacyCsvHeader = "工单,操作员,时间戳,实测值,标准值,上限,下限,总共";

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
        /// 获取指定工单号对应的 CSV 文件全路径（换单新建，同工单跨天或切回仍追加原文件）
        /// 规则：在 D:\MyData 中查找已有 yyyy-MM-dd_工单号.csv；若存在则继续追加到该文件，
        /// 仅当该工单尚未生成过文件时，才新建 D:\MyData\yyyy-MM-dd_工单号.csv。
        /// </summary>
        /// <param name="workOrder">当前工单号</param>
        /// <returns>磁盘上的绝对文件物理路径</returns>
        public static string GetDailyCsvPath(string? workOrder)
        {
            string safeName = GetSafeFileName(workOrder);
            string dir = SaveDirectory;

            string? existing = FindExistingWorkOrderFile(dir, safeName);
            if (!string.IsNullOrEmpty(existing))
            {
                return existing;
            }

            // 首次为该工单建表：按首次创建日期 + 工单号命名
            return Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}_{safeName}.csv");
        }

        /// <summary>
        /// 在数据目录中精确匹配同一工单的历史 CSV（格式为 yyyy-MM-dd_{safeName}.csv）
        /// </summary>
        private static string? FindExistingWorkOrderFile(string dir, string safeName)
        {
            try
            {
                if (!Directory.Exists(dir)) return null;

                string suffix = $"_{safeName}.csv";
                string? bestPath = null;
                DateTime bestTime = DateTime.MinValue;

                foreach (string path in Directory.GetFiles(dir, $"*_{safeName}.csv"))
                {
                    string fileName = Path.GetFileName(path);
                    // 严格校验前缀是 yyyy-MM-dd（10位）+ _ + safeName + .csv，避免 A_WO1 误匹配 WO1
                    if (fileName.Length != 10 + suffix.Length) continue;
                    if (!fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!DateTime.TryParseExact(fileName.AsSpan(0, 10), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    {
                        continue;
                    }

                    var lastWrite = File.GetLastWriteTimeUtc(path);
                    if (bestPath == null || lastWrite > bestTime)
                    {
                        bestPath = path;
                        bestTime = lastWrite;
                    }
                }

                return bestPath;
            }
            catch
            {
                return null;
            }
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
            // 操作员在调用时刻确定：谁登录的就写谁，未登录写“未登录”，保证数据可追溯
            string operatorName = AuthService.IsLoggedIn ? AuthService.CurrentUser : "未登录";
            AppendPointsCore(workOrder, standardValue, upperLimit, lowerLimit, values, times, operatorName);
        }

        /// <summary>
        /// 追加数据点的实际执行体：操作员由调用方显式传入。
        /// 后台存盘队列在数据到达时就确定操作员，避免排队期间登录状态变化导致记录归属错误。
        /// </summary>
        internal static void AppendPointsCore(string? workOrder, double standardValue, double upperLimit, double lowerLimit,
                                               IReadOnlyList<double> values, IReadOnlyList<DateTime> times, string operatorName)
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

                // 2. 每天最多触发一次旧文件检查，自动清理 30 天前的历史归档文件
                CleanUpOldFilesOncePerDay(dir);

                // 3. 计算获取今天专属的 CSV 文件完整路径
                string filePath = GetDailyCsvPath(workOrder);

                // 4. 工单文本兜底：空工单统一记为“未命名工单”
                string orderText = string.IsNullOrWhiteSpace(workOrder) ? "未命名工单" : workOrder.Trim();

                // 5. 进入独占线程锁
                lock (FileLock)
                {
                    // 判断该文件此前是否已经存在（用于决定是否需要补写首行表头）
                    bool existed = File.Exists(filePath);

                    // 续算“总共”与点序号：同一工单跨天或重启程序后，累计值与点号从原文件末尾接着累加
                    (double total, int pointIndex) = GetOrSeedFileState(filePath);

                    // 【核心重点】：
                    // FileMode.Append：以“末尾追加”方式打开，指针直接移到文件末尾，绝不覆写老数据；
                    // FileAccess.Write：本软件拥有写权限；
                    // FileShare.ReadWrite：关键参数！允许外部 Excel 或用户在软件写数据的同时双击打开查看，互不锁死！
                    using var fs = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    using var sw = new StreamWriter(fs, Encoding.UTF8);

                    // 如果是新创建的空文件，第一行必须写上标准 CSV 表头
                    if (!existed)
                    {
                        sw.WriteLine(CsvHeader);
                        LogService.Info($"新建工单数据文件: {Path.GetFileName(filePath)}");
                    }

                    // 计算需要写入的数据量（取数值和时间戳集合的较小值，防止下标越界）
                    int count = Math.Min(values.Count, times.Count);
                    for (int i = 0; i < count; i++)
                    {
                        double val = values[i];
                        total += val;
                        pointIndex++;

                        bool isNg = val > upperLimit || val < lowerLimit;
                        string resultText = isNg ? "NG" : "OK";
                        string exceedText = isNg
                            ? string.Create(CultureInfo.InvariantCulture, $"第{pointIndex}点 @ {total:F3}")
                            : "-";

                        // 格式化输出：毫秒级时间戳 + 实测值/标准值/上下限/累计值 + 结果 + 超限点及所在米数
                        sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                            $"{orderText},{operatorName},{times[i]:yyyy-MM-dd HH:mm:ss.fff},{val:F3},{standardValue:F3},{upperLimit:F3},{lowerLimit:F3},{total:F3},{resultText},{exceedText}"));
                    }

                    // 回写缓存，保证同一工单后续批次继续累加
                    _totalCache[filePath] = total;
                    _pointCountCache[filePath] = pointIndex;
                }
            }
            catch (Exception ex)
            {
                // 捕获可能发生的磁盘权限或IO异常，写入运行日志，绝不允许存盘失败导致上位机崩溃
                LogService.Error($"自动保存 CSV 失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 取出（或首次初始化）指定文件当前的“总共”累计值与已有数据点序号
        /// </summary>
        private static (double total, int pointCount) GetOrSeedFileState(string filePath)
        {
            if (_totalCache.TryGetValue(filePath, out double cachedTotal) &&
                _pointCountCache.TryGetValue(filePath, out int cachedCount))
            {
                return (cachedTotal, cachedCount);
            }

            double seededTotal = TryReadLastTotal(filePath, out double last) ? last : 0d;
            int seededCount = CountDataLinesFast(filePath);

            _totalCache[filePath] = seededTotal;
            _pointCountCache[filePath] = seededCount;
            return (seededTotal, seededCount);
        }

        /// <summary>
        /// 高速统计历史 CSV 已有数据行数（64KB 字节块扫换行，10 万行仅数毫秒，绝不拆分字符串）
        /// </summary>
        private static int CountDataLinesFast(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return 0;

                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length == 0) return 0;

                byte[] buffer = new byte[65536];
                int newlineCount = 0;
                byte lastByte = 0;
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] == (byte)'\n') newlineCount++;
                    }
                    lastByte = buffer[read - 1];
                }

                // 若末行无换行符，总行数再补 1；再减去首行表头
                int totalLines = newlineCount + (lastByte == (byte)'\n' ? 0 : 1);
                return Math.Max(0, totalLines - 1);
            }
            catch
            {
                return 0;
            }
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

                // 第 8 列（索引 7）固定为“总共”，兼容 8 列旧格式与 10 列新格式
                return double.TryParse(cells[7], NumberStyles.Float, CultureInfo.InvariantCulture, out total);
            }
            catch
            {
                // 读不到就当从 0 开始，绝不因历史文件异常阻断实时存盘
                return false;
            }
        }

        // ========== 只读回放：数据文件扫描与解析（不写盘） ==========

        /// <summary>
        /// 数据文件条目：供「查看数据」页逐行展示
        /// </summary>
        public class CsvRecordInfo
        {
            public string FilePath { get; set; } = "";
            public string FileName { get; set; } = "";
            public string WorkOrder { get; set; } = "";
            public string OperatorName { get; set; } = "";
            public int PointCount { get; set; }
            public DateTime LastWriteTime { get; set; }
            public DateTime FirstTime { get; set; }
            // 文件被其它程序独占占用（读取时抛 IOException）
            public bool IsLocked { get; set; }
            // 表头合法但整份文件没有一行可解析数据
            public bool IsCorrupted { get; set; }
        }

        /// <summary>
        /// 扫描 D:\MyData 下全部 CSV（带文件指纹缓存：未改动过的历史文件 0 磁盘开销，彻底消除切页卡顿）
        /// 兼容新表头（10 列）与历史旧表头（8 列），按最后修改时间倒序返回。
        /// </summary>
        public static List<CsvRecordInfo> ScanDataFiles()
        {
            var list = new List<CsvRecordInfo>();

            try
            {
                if (!Directory.Exists(SaveDirectory)) return list;

                var currentPaths = Directory.GetFiles(SaveDirectory, "*.csv");
                var currentSet = new HashSet<string>(currentPaths, StringComparer.OrdinalIgnoreCase);

                // 清理已被用户删除的历史文件缓存
                lock (ScanCacheLock)
                {
                    var staleKeys = _scanCache.Keys.Where(k => !currentSet.Contains(k)).ToList();
                    foreach (var k in staleKeys) _scanCache.Remove(k);
                }

                foreach (string path in currentPaths)
                {
                    var info = new FileInfo(path);
                    DateTime lastWriteUtc = info.LastWriteTimeUtc;
                    long length = info.Length;

                    // 指纹命中：修改时间与字节数均未变，直接复用上次解析结果
                    lock (ScanCacheLock)
                    {
                        if (_scanCache.TryGetValue(path, out var cached) &&
                            cached.LastWriteUtc == lastWriteUtc &&
                            cached.Length == length)
                        {
                            if (cached.Record != null) list.Add(CloneRecord(cached.Record));
                            continue;
                        }
                    }

                    CsvRecordInfo? parsed = ParseCsvRecordMetadata(info);
                    lock (ScanCacheLock)
                    {
                        // 被占用文件不缓存，下次刷新重新检测是否已解锁
                        if (parsed == null || !parsed.IsLocked)
                        {
                            _scanCache[path] = (lastWriteUtc, length, parsed != null ? CloneRecord(parsed) : null);
                        }
                    }

                    if (parsed != null)
                    {
                        list.Add(parsed);
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Error($"扫描数据文件失败: {ex.Message}");
            }

            return list.OrderByDescending(x => x.LastWriteTime).ToList();
        }

        private static CsvRecordInfo? ParseCsvRecordMetadata(FileInfo info)
        {
            var record = new CsvRecordInfo
            {
                FilePath = info.FullName,
                FileName = info.Name,
                LastWriteTime = info.LastWriteTime
            };

            try
            {
                using var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8, true);

                // 兼容 10 列新表头与 8 列旧表头
                if (!IsSupportedHeader(sr.ReadLine())) return null;

                int valid = 0;
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var cells = line.Split(',');
                    if (cells.Length < 8) continue;
                    if (!DateTime.TryParse(cells[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) continue;
                    if (!double.TryParse(cells[3], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;

                    if (valid == 0)
                    {
                        record.WorkOrder = cells[0];
                        record.OperatorName = cells[1];
                        record.FirstTime = time;
                    }
                    valid++;
                }

                record.PointCount = valid;
                record.IsCorrupted = valid == 0;
                return record;
            }
            catch (IOException)
            {
                // 被 Excel 等程序独占打开：仍然列出来，双击时明确提示"被占用"
                record.IsLocked = true;
                return record;
            }
            catch
            {
                return null;
            }
        }

        private static CsvRecordInfo CloneRecord(CsvRecordInfo src) => new()
        {
            FilePath = src.FilePath,
            FileName = src.FileName,
            WorkOrder = src.WorkOrder,
            OperatorName = src.OperatorName,
            PointCount = src.PointCount,
            LastWriteTime = src.LastWriteTime,
            FirstTime = src.FirstTime,
            IsLocked = src.IsLocked,
            IsCorrupted = src.IsCorrupted
        };

        private static bool IsSupportedHeader(string? line)
        {
            string normalized = NormalizeLine(line);
            return normalized == CsvHeader || normalized == LegacyCsvHeader;
        }

        /// <summary>
        /// 单行测量记录结构（供回放统计、快速筛选与 Excel 导出复用）
        /// </summary>
        public sealed class CsvDataRow
        {
            public int Index { get; set; }
            public string WorkOrder { get; set; } = "";
            public string OperatorName { get; set; } = "";
            public DateTime Time { get; set; }
            public double Value { get; set; }
            public double StandardValue { get; set; }
            public double UpperLimit { get; set; }
            public double LowerLimit { get; set; }
            public double Total { get; set; }
            public string Result { get; set; } = "OK";
            public string ExceedDetail { get; set; } = "-";
        }

        /// <summary>
        /// 读取指定 CSV 的完整曲线数据（只读，绝不写盘）
        /// </summary>
        public static bool TryReadSeries(CsvRecordInfo record,
                                         out List<double> values, out List<DateTime> times,
                                         out double standardValue, out double upperLimit, out double lowerLimit,
                                         out string error)
        {
            return TryReadSeries(record, out values, out times, out _, out _,
                out standardValue, out upperLimit, out lowerLimit, out error);
        }

        /// <summary>
        /// 读取指定 CSV 的完整曲线与累计/OK-NG 判定数据（兼容 8 列旧表与 10 列新表）
        /// </summary>
        public static bool TryReadSeries(CsvRecordInfo record,
                                         out List<double> values, out List<DateTime> times,
                                         out List<double> totals, out List<bool> isNgFlags,
                                         out double standardValue, out double upperLimit, out double lowerLimit,
                                         out string error)
        {
            values = new List<double>();
            times = new List<DateTime>();
            totals = new List<double>();
            isNgFlags = new List<bool>();
            standardValue = 0;
            upperLimit = 0;
            lowerLimit = 0;
            error = "";

            try
            {
                using var fs = new FileStream(record.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8, true);

                if (!IsSupportedHeader(sr.ReadLine()))
                {
                    error = "文件格式与标准数据文件不一致";
                    return false;
                }

                bool metaFilled = false;
                double runningTotal = 0;
                string? line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var cells = line.Split(',');
                    if (cells.Length < 8) continue;
                    if (!DateTime.TryParse(cells[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) continue;
                    if (!double.TryParse(cells[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) continue;

                    double.TryParse(cells[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double rowStd);
                    double.TryParse(cells[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double rowUpper);
                    double.TryParse(cells[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double rowLower);

                    if (!double.TryParse(cells[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double rowTotal))
                    {
                        runningTotal += value;
                        rowTotal = runningTotal;
                    }
                    else
                    {
                        runningTotal = rowTotal;
                    }

                    bool isNg = cells.Length >= 9 && !string.IsNullOrWhiteSpace(cells[8])
                        ? string.Equals(cells[8].Trim(), "NG", StringComparison.OrdinalIgnoreCase)
                        : (value > rowUpper || value < rowLower);

                    if (!metaFilled)
                    {
                        standardValue = rowStd;
                        upperLimit = rowUpper;
                        lowerLimit = rowLower;
                        record.WorkOrder = cells[0];
                        record.OperatorName = cells[1];
                        metaFilled = true;
                    }

                    values.Add(value);
                    times.Add(time);
                    totals.Add(rowTotal);
                    isNgFlags.Add(isNg);
                }

                if (values.Count == 0)
                {
                    error = "文件已损坏：没有可用的数据行";
                    return false;
                }

                return true;
            }
            catch (IOException)
            {
                error = "文件被占用：请先在 Excel 等程序中关闭该文件后重试";
                return false;
            }
            catch (Exception ex)
            {
                error = $"读取失败：{ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 高速流式读取并筛选 CSV 行（采用 ReadOnlySpan 零数组分配切片，适用于 10 万行级快速导出与查询）
        /// </summary>
        public static List<CsvDataRow> ReadRowsFast(
            string filePath,
            bool onlyNg = false,
            string? operatorFilter = null,
            DateTime? startTime = null,
            DateTime? endTime = null)
        {
            var result = new List<CsvDataRow>();
            if (!File.Exists(filePath)) return result;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8, true, 65536);

            if (!IsSupportedHeader(sr.ReadLine())) return result;

            int index = 0;
            double runningTotal = 0;
            string? line;
            bool hasOpFilter = !string.IsNullOrWhiteSpace(operatorFilter);

            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                ReadOnlySpan<char> span = line.AsSpan();

                if (!TryNextToken(ref span, out var cOrder) ||
                    !TryNextToken(ref span, out var cOp) ||
                    !TryNextToken(ref span, out var cTime) ||
                    !TryNextToken(ref span, out var cVal) ||
                    !TryNextToken(ref span, out var cStd) ||
                    !TryNextToken(ref span, out var cUp) ||
                    !TryNextToken(ref span, out var cLow))
                {
                    continue;
                }

                TryNextToken(ref span, out var cTotal);
                bool hasResultCol = TryNextToken(ref span, out var cRes);
                bool hasExceedCol = TryNextToken(ref span, out var cExceed);

                index++;

                // 快速预过滤：当存在明确结果列且按 NG/操作员筛选时，不匹配行直接跳过后续耗时解析
                bool hasExplicitRes = hasResultCol && !cRes.IsEmpty;
                if (onlyNg && hasExplicitRes && !cRes.Trim().Equals("NG", StringComparison.OrdinalIgnoreCase)) continue;
                if (hasOpFilter && !cOp.Equals(operatorFilter.AsSpan(), StringComparison.OrdinalIgnoreCase)) continue;

                if (!DateTime.TryParse(cTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time)) continue;
                if (startTime.HasValue && time < startTime.Value) continue;
                if (endTime.HasValue && time > endTime.Value) continue;

                if (!double.TryParse(cVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)) continue;

                double.TryParse(cStd, NumberStyles.Float, CultureInfo.InvariantCulture, out double std);
                double.TryParse(cUp, NumberStyles.Float, CultureInfo.InvariantCulture, out double upper);
                double.TryParse(cLow, NumberStyles.Float, CultureInfo.InvariantCulture, out double lower);
                if (!double.TryParse(cTotal, NumberStyles.Float, CultureInfo.InvariantCulture, out double total))
                {
                    runningTotal += val;
                    total = runningTotal;
                }
                else
                {
                    runningTotal = total;
                }

                bool isNg = hasExplicitRes
                    ? cRes.Trim().Equals("NG", StringComparison.OrdinalIgnoreCase)
                    : (val > upper || val < lower);

                if (onlyNg && !isNg) continue;

                string resText = isNg ? "NG" : "OK";
                string exceedText = hasExceedCol && !cExceed.IsEmpty
                    ? cExceed.ToString()
                    : (isNg ? string.Create(CultureInfo.InvariantCulture, $"第{index}点 @ {total:F3}") : "-");

                result.Add(new CsvDataRow
                {
                    Index = index,
                    WorkOrder = cOrder.ToString(),
                    OperatorName = cOp.ToString(),
                    Time = time,
                    Value = val,
                    StandardValue = std,
                    UpperLimit = upper,
                    LowerLimit = lower,
                    Total = total,
                    Result = resText,
                    ExceedDetail = exceedText
                });
            }

            return result;
        }

        private static bool TryNextToken(ref ReadOnlySpan<char> span, out ReadOnlySpan<char> token)
        {
            if (span.IsEmpty)
            {
                token = ReadOnlySpan<char>.Empty;
                return false;
            }

            int comma = span.IndexOf(',');
            if (comma < 0)
            {
                token = span;
                span = ReadOnlySpan<char>.Empty;
                return true;
            }

            token = span[..comma];
            span = span[(comma + 1)..];
            return true;
        }

        /// <summary>
        /// 去除行首 BOM 与首尾空白，用于表头严格比对
        /// </summary>
        private static string NormalizeLine(string? line)
        {
            return string.IsNullOrEmpty(line) ? "" : line.Trim().TrimStart('\uFEFF');
        }

        /// <summary>
        /// 每天最多清理一次超期旧文件：避免每批数据都扫描整个数据目录
        /// </summary>
        /// <param name="path">数据保存的主目录路径</param>
        private static void CleanUpOldFilesOncePerDay(string path)
        {
            if (_lastCleanupDate == DateTime.Today) return;

            lock (ScanCacheLock)
            {
                if (_lastCleanupDate == DateTime.Today) return;
                _lastCleanupDate = DateTime.Today;
            }

            CleanUpOldFiles(path);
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
