using LineChart.Services;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;

string dataDir = CSVApi.SaveDirectory;
Directory.CreateDirectory(dataDir);

Console.WriteLine("=== 1. 生成多场景测试 CSV 文件 ===");
GenerateSampleCsvFiles(dataDir);

Console.WriteLine("\n=== 2. 实测 ScanDataFiles 冷扫描 vs 指纹缓存热扫描 ===");
var sw = Stopwatch.StartNew();
var scannedCold = CSVApi.ScanDataFiles();
sw.Stop();
Console.WriteLine($"冷扫描 ({scannedCold.Count} 个合规文件): {sw.ElapsedMilliseconds} ms");
foreach (var f in scannedCold)
{
    Console.WriteLine($"  - {f.FileName} | 工单={f.WorkOrder} | 操作员={f.OperatorName} | 点数={f.PointCount} | 损坏={f.IsCorrupted}");
}

sw.Restart();
var scannedHot = CSVApi.ScanDataFiles();
sw.Stop();
Console.WriteLine($"指纹缓存热扫描 ({scannedHot.Count} 个文件): {sw.ElapsedMilliseconds} ms");

string benchCsv = Path.Combine(dataDir, "2026-12-16_WO-BENCH-100K.csv");
var benchRecord = scannedCold.Find(r => r.FilePath.Equals(benchCsv, StringComparison.OrdinalIgnoreCase))!;

Console.WriteLine("\n=== 3. 实测 10 万条 CSV 读取与筛选响应时间 ===");
sw.Restart();
bool readOk = CSVApi.TryReadSeries(benchRecord, out var vals, out var times, out var totals, out var ngFlags, out _, out _, out _, out _);
sw.Stop();
Console.WriteLine($"TryReadSeries 全量加载 (回放): {sw.ElapsedMilliseconds} ms, ok={readOk}, count={vals.Count}");

sw.Restart();
var splitAll = ReadWithLegacySplit(benchCsv);
sw.Stop();
Console.WriteLine($"传统 string.Split 全量解析 10W 行: {sw.ElapsedMilliseconds} ms, rows={splitAll.Count}");

sw.Restart();
var spanAll = CSVApi.ReadRowsFast(benchCsv);
sw.Stop();
Console.WriteLine($"ReadOnlySpan 快速流式全量解析 10W 行: {sw.ElapsedMilliseconds} ms, rows={spanAll.Count}");

sw.Restart();
var spanNg = CSVApi.ReadRowsFast(benchCsv, onlyNg: true);
sw.Stop();
Console.WriteLine($"ReadOnlySpan 仅超标(NG) 筛选: {sw.ElapsedMilliseconds} ms, ngRows={spanNg.Count}");

DateTime sliceStart = new(2026, 12, 16, 9, 0, 0);
DateTime sliceEnd = new(2026, 12, 16, 10, 0, 0);
sw.Restart();
var spanComplex = CSVApi.ReadRowsFast(benchCsv, onlyNg: false, operatorFilter: "admin", startTime: sliceStart, endTime: sliceEnd);
sw.Stop();
Console.WriteLine($"ReadOnlySpan 复合筛选 (操作员=admin + 1小时区间): {sw.ElapsedMilliseconds} ms, matched={spanComplex.Count}");

Console.WriteLine("\n=== 4. 实测 10 万条 MiniExcel 导出耗时 ===");
sw.Restart();
string xlsxNg = ExcelExportService.ExportToXlsx("WO-BENCH-100K", "仅超标(NG)", spanAll);
sw.Stop();
Console.WriteLine($"导出仅超标(NG) xlsx: {sw.ElapsedMilliseconds} ms, size={new FileInfo(xlsxNg).Length / 1024} KB");

sw.Restart();
string xlsxDual = ExcelExportService.ExportToXlsx("WO-BENCH-100K", "双表(全部+仅超标)", spanAll);
sw.Stop();
Console.WriteLine($"导出双表(全部+仅超标 10W 行) xlsx: {sw.ElapsedMilliseconds} ms, size={new FileInfo(xlsxDual).Length / 1024} KB");

Console.WriteLine("\n=== 5. 实测 SQLite 10 万条建库、索引与同条件查询 ===");
string dbPath = Path.Combine(Path.GetTempPath(), "linechart_bench_100k.db");
if (File.Exists(dbPath)) File.Delete(dbPath);

using (var conn = new SqliteConnection($"Data Source={dbPath}"))
{
    conn.Open();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = @"
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE Measurements (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WorkOrder TEXT NOT NULL,
                OperatorName TEXT NOT NULL,
                TimeTicks INTEGER NOT NULL,
                Value REAL NOT NULL,
                StandardValue REAL NOT NULL,
                UpperLimit REAL NOT NULL,
                LowerLimit REAL NOT NULL,
                Total REAL NOT NULL,
                Result TEXT NOT NULL
            );";
        cmd.ExecuteNonQuery();
    }

    sw.Restart();
    using (var tx = conn.BeginTransaction())
    using (var cmd = conn.CreateCommand())
    {
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO Measurements (WorkOrder, OperatorName, TimeTicks, Value, StandardValue, UpperLimit, LowerLimit, Total, Result)
                            VALUES ($wo, $op, $t, $v, $s, $u, $l, $tot, $r);";
        var pWo = cmd.Parameters.Add("$wo", SqliteType.Text);
        var pOp = cmd.Parameters.Add("$op", SqliteType.Text);
        var pT = cmd.Parameters.Add("$t", SqliteType.Integer);
        var pV = cmd.Parameters.Add("$v", SqliteType.Real);
        var pS = cmd.Parameters.Add("$s", SqliteType.Real);
        var pU = cmd.Parameters.Add("$u", SqliteType.Real);
        var pL = cmd.Parameters.Add("$l", SqliteType.Real);
        var pTot = cmd.Parameters.Add("$tot", SqliteType.Real);
        var pR = cmd.Parameters.Add("$r", SqliteType.Text);

        foreach (var r in spanAll)
        {
            pWo.Value = r.WorkOrder;
            pOp.Value = r.OperatorName;
            pT.Value = r.Time.Ticks;
            pV.Value = r.Value;
            pS.Value = r.StandardValue;
            pU.Value = r.UpperLimit;
            pL.Value = r.LowerLimit;
            pTot.Value = r.Total;
            pR.Value = r.Result;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
    sw.Stop();
    Console.WriteLine($"SQLite 事务批量写入 10W 行: {sw.ElapsedMilliseconds} ms, dbSize={new FileInfo(dbPath).Length / 1024} KB");

    sw.Restart();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = @"
            CREATE INDEX IX_Result ON Measurements(Result);
            CREATE INDEX IX_OpTime ON Measurements(OperatorName, TimeTicks);";
        cmd.ExecuteNonQuery();
    }
    sw.Stop();
    Console.WriteLine($"SQLite 创建复合索引: {sw.ElapsedMilliseconds} ms");

    sw.Restart();
    int sqlNgCount = 0;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT Id, Value, Total, TimeTicks FROM Measurements WHERE Result = 'NG';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) sqlNgCount++;
    }
    sw.Stop();
    Console.WriteLine($"SQLite 索引查询仅超标(NG): {sw.ElapsedMilliseconds} ms, ngRows={sqlNgCount}");

    sw.Restart();
    int sqlComplexCount = 0;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT Id, Value, Total, TimeTicks FROM Measurements WHERE OperatorName = 'admin' AND TimeTicks BETWEEN $s AND $e;";
        cmd.Parameters.AddWithValue("$s", sliceStart.Ticks);
        cmd.Parameters.AddWithValue("$e", sliceEnd.Ticks);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) sqlComplexCount++;
    }
    sw.Stop();
    Console.WriteLine($"SQLite 索引复合查询 (admin + 1小时): {sw.ElapsedMilliseconds} ms, matched={sqlComplexCount}");

    sw.Restart();
    int sqlAllCount = 0;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT Value, TimeTicks, Total, Result FROM Measurements;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) sqlAllCount++;
    }
    sw.Stop();
    Console.WriteLine($"SQLite 全表扫描 10W 行: {sw.ElapsedMilliseconds} ms, rows={sqlAllCount}");
}

SqliteConnection.ClearAllPools();
if (File.Exists(dbPath)) File.Delete(dbPath);
// 清理基准导出临时产生的 Exports 测试文件? 保留一份供用户查看
Console.WriteLine("\n测试完成。");

static List<CSVApi.CsvDataRow> ReadWithLegacySplit(string path)
{
    var list = new List<CSVApi.CsvDataRow>();
    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    using var sr = new StreamReader(fs, Encoding.UTF8);
    sr.ReadLine();
    int idx = 0;
    string? line;
    while ((line = sr.ReadLine()) != null)
    {
        var cells = line.Split(',');
        if (cells.Length < 10) continue;
        if (!DateTime.TryParse(cells[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) continue;
        if (!double.TryParse(cells[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) continue;
        idx++;
        double.TryParse(cells[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var s);
        double.TryParse(cells[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var u);
        double.TryParse(cells[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var l);
        double.TryParse(cells[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var tot);
        list.Add(new CSVApi.CsvDataRow
        {
            Index = idx,
            WorkOrder = cells[0],
            OperatorName = cells[1],
            Time = t,
            Value = v,
            StandardValue = s,
            UpperLimit = u,
            LowerLimit = l,
            Total = tot,
            Result = cells[8],
            ExceedDetail = cells[9]
        });
    }
    return list;
}

static void GenerateSampleCsvFiles(string dir)
{
    const string Header10 = "工单,操作员,时间戳,实测值,标准值,上限,下限,总共,结果,超限点及所在米数";
    const string Header8 = "工单,操作员,时间戳,实测值,标准值,上限,下限,总共";

    // 1. 正常达标工单 (300点，全部OK)
    Write10ColCsv(Path.Combine(dir, "2026-12-16_WO-NORMAL-OK.csv"), Header10, 300,
        new DateTime(2026, 12, 16, 8, 30, 0), 500, "WO-NORMAL-OK", 1500, 2500, 500,
        i => ("worker", 1500.0 + Math.Sin(i * 0.15) * 65.0 + (i % 7 - 3) * 4.5));

    // 2. 混合超限工单 (500点：超上限、超下限、边界等于上下限判OK、多操作员)
    Write10ColCsv(Path.Combine(dir, "2026-12-16_WO-MIXED-NG.csv"), Header10, 500,
        new DateTime(2026, 12, 16, 9, 0, 0), 400, "WO-MIXED-NG", 1500, 2500, 500,
        i =>
        {
            string op = i < 250 ? "worker" : "admin";
            if (i is >= 60 and <= 68) return (op, 2580.0 + (i - 60) * 12.5);   // 连续超上限
            if (i is 180 or 320) return (op, 420.0 - (i % 3) * 15.0);          // 脉冲超下限
            if (i == 240) return (op, 2500.0);                                 // 上限临界 -> OK
            if (i == 241) return (op, 500.0);                                  // 下限临界 -> OK
            if (i is >= 410 and <= 414) return (op, 2610.0);                   // 尾部超上限
            return (op, 1500.0 + Math.Cos(i * 0.12) * 120.0);
        });

    // 3. 旧版 8 列兼容文件 (200点，跨天历史格式)
    {
        string path = Path.Combine(dir, "2026-12-15_WO-LEGACY-8COL.csv");
        using var sw = new StreamWriter(path, false, new UTF8Encoding(false));
        sw.WriteLine(Header8);
        double total = 0;
        var t0 = new DateTime(2026, 12, 15, 16, 0, 0);
        for (int i = 0; i < 200; i++)
        {
            double v = i is 45 or 46 ? 265.0 : (i == 130 ? 35.0 : 150.0 + Math.Sin(i * 0.2) * 20.0);
            total += v;
            var t = t0.AddMilliseconds(i * 500);
            sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"WO-LEGACY-8COL,worker,{t:yyyy-MM-dd HH:mm:ss.fff},{v:F3},150.000,250.000,50.000,{total:F3}"));
        }
        Console.WriteLine($"已生成: {Path.GetFileName(path)} (200 点, 8列旧表兼容)");
    }

    // 4. 十万条压测文件 (100,000点，约3.5%超限，跨4小时，含 worker/admin 切换)
    Write10ColCsv(Path.Combine(dir, "2026-12-16_WO-BENCH-100K.csv"), Header10, 100_000,
        new DateTime(2026, 12, 16, 6, 0, 0), 150, "WO-BENCH-100K", 1500, 2500, 500,
        i =>
        {
            string op = (i / 25_000) % 2 == 0 ? "worker" : "admin";
            if (i % 57 == 0) return (op, 2620.0 + (i % 13) * 5.0); // 超上限
            if (i % 67 == 0) return (op, 430.0 - (i % 9) * 4.0);   // 超下限
            return (op, 1500.0 + Math.Sin(i * 0.05) * 180.0);
        });

    // 5. 异常边界：合法表头但无有效数据行
    {
        string path = Path.Combine(dir, "2026-12-14_WO-EMPTY-CORRUPT.csv");
        File.WriteAllText(path, Header10 + Environment.NewLine, new UTF8Encoding(false));
        Console.WriteLine($"已生成: {Path.GetFileName(path)} (空数据异常文件)");
    }

    // 6. 非标准表头干扰文件（扫描应自动忽略，不污染列表）
    {
        string path = Path.Combine(dir, "2026-12-14_NONSTANDARD-IGNORE.csv");
        File.WriteAllText(path, "ColA,ColB,ColC\n1,2,3\n", new UTF8Encoding(false));
        Console.WriteLine($"已生成: {Path.GetFileName(path)} (非标准表头干扰文件)");
    }
}

static void Write10ColCsv(
    string path,
    string header,
    int count,
    DateTime start,
    int stepMs,
    string workOrder,
    double std,
    double upper,
    double lower,
    Func<int, (string Op, double Val)> generator)
{
    using var sw = new StreamWriter(path, false, new UTF8Encoding(false), 65536);
    sw.WriteLine(header);
    double total = 0;
    for (int i = 0; i < count; i++)
    {
        var (op, val) = generator(i);
        total += val;
        bool isNg = val > upper || val < lower;
        string res = isNg ? "NG" : "OK";
        string exceed = isNg ? string.Create(CultureInfo.InvariantCulture, $"第{i + 1}点 @ {total:F3}") : "-";
        DateTime t = start.AddMilliseconds((long)i * stepMs);

        sw.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{workOrder},{op},{t:yyyy-MM-dd HH:mm:ss.fff},{val:F3},{std:F3},{upper:F3},{lower:F3},{total:F3},{res},{exceed}"));
    }
    Console.WriteLine($"已生成: {Path.GetFileName(path)} ({count:N0} 点)");
}
