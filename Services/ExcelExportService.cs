using MiniExcelLibs;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace LineChart.Services
{
    /// <summary>
    /// Excel 筛选导出服务（基于 Apache-2.0 协议的 MiniExcel 流式写入）
    /// 支持「双表(全部+仅超标)」、「仅全部数据」、「仅超标(NG)」三种模式，10 万行级内存占用极低。
    /// </summary>
    public static class ExcelExportService
    {
        public static string ExportDirectory => Path.Combine(CSVApi.SaveDirectory, "Exports");

        public static string ExportToXlsx(
            string workOrder,
            string exportMode,
            IReadOnlyList<CSVApi.CsvDataRow> rows)
        {
            if (!Directory.Exists(ExportDirectory))
            {
                Directory.CreateDirectory(ExportDirectory);
            }

            string safeOrder = CSVApi.GetSafeFileName(workOrder);
            string suffix = exportMode switch
            {
                "仅超标(NG)" => "仅超标",
                "仅全部数据" => "全部",
                _ => "全部与超标"
            };

            string fileName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeOrder}_{suffix}.xlsx";
            string filePath = Path.Combine(ExportDirectory, fileName);

            int total = rows.Count;
            int ngCount = 0;
            foreach (var r in rows)
            {
                if (r.Result == "NG") ngCount++;
            }
            int okCount = total - ngCount;
            double passRate = total > 0 ? (okCount * 100.0 / total) : 0;

            var first = rows.Count > 0 ? rows[0] : null;
            var summarySheet = new[]
            {
                new
                {
                    工单号 = string.IsNullOrWhiteSpace(workOrder) ? "未命名工单" : workOrder,
                    导出时间 = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    导出范围 = exportMode,
                    标准值 = first?.StandardValue.ToString("F3", CultureInfo.InvariantCulture) ?? "--",
                    上限 = first?.UpperLimit.ToString("F3", CultureInfo.InvariantCulture) ?? "--",
                    下限 = first?.LowerLimit.ToString("F3", CultureInfo.InvariantCulture) ?? "--",
                    总点数 = total,
                    OK数 = okCount,
                    NG数 = ngCount,
                    合格率 = $"{passRate:F2}%"
                }
            };

            var sheets = new Dictionary<string, object>
            {
                ["统计汇总"] = summarySheet
            };

            if (exportMode is "双表(全部+仅超标)" or "仅全部数据")
            {
                sheets["全部数据"] = rows.Select(r => new
                {
                    序号 = r.Index,
                    工单 = r.WorkOrder,
                    操作员 = r.OperatorName,
                    时间戳 = r.Time.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    实测值 = Math.Round(r.Value, 3),
                    标准值 = Math.Round(r.StandardValue, 3),
                    上限 = Math.Round(r.UpperLimit, 3),
                    下限 = Math.Round(r.LowerLimit, 3),
                    总共 = Math.Round(r.Total, 3),
                    结果 = r.Result,
                    超限点及所在米数 = r.ExceedDetail
                });
            }

            if (exportMode is "双表(全部+仅超标)" or "仅超标(NG)")
            {
                sheets["仅超标(NG)"] = rows
                    .Where(r => r.Result == "NG")
                    .Select(r => new
                    {
                        超限点序号 = r.Index,
                        所在米数_总共 = Math.Round(r.Total, 3),
                        超差方向 = r.Value > r.UpperLimit ? "超上限" : "超下限",
                        实测值 = Math.Round(r.Value, 3),
                        上限 = Math.Round(r.UpperLimit, 3),
                        下限 = Math.Round(r.LowerLimit, 3),
                        工单 = r.WorkOrder,
                        操作员 = r.OperatorName,
                        时间戳 = r.Time.ToString("yyyy-MM-dd HH:mm:ss.fff")
                    });
            }

            MiniExcel.SaveAs(filePath, sheets, overwriteFile: true);
            return filePath;
        }
    }
}
