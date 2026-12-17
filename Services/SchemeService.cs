using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LineChart.Services
{
    /// <summary>
    /// 命名方案文件模型：只保存四组参数（通讯连接/通讯内容/图表绘参/工具唤起）及其元信息。
    /// </summary>
    public class SchemeDocument
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
        public string UpdatedBy { get; set; } = "";
        public string AppVersion { get; set; } = "";
        public SchemeConfig Config { get; set; } = new();
    }

    /// <summary>
    /// 方案列表展示摘要（供“切换方案”弹窗使用）
    /// </summary>
    public sealed record SchemeSummary(
        string FileName,
        string Name,
        string ProductTitle,
        string Description,
        DateTime UpdatedAt,
        string UpdatedBy)
    {
        public string UpdatedAtDisplay => UpdatedAt.ToString("yyyy-MM-dd HH:mm");
        public string ProductDisplay => string.IsNullOrWhiteSpace(ProductTitle) ? "未命名工单" : ProductTitle;
        public string OperatorDisplay => string.IsNullOrWhiteSpace(UpdatedBy) ? "未知" : UpdatedBy;
        public string DescriptionDisplay => string.IsNullOrWhiteSpace(Description) ? "（无说明）" : Description;
    }

    /// <summary>
    /// 命名方案读写服务（静态工具类）
    /// 方案目录位于数据目录下的 Project 子目录，随 CSVApi.SaveDirectory 联动；
    /// 保存采用“临时文件 + 刷盘 + 原子替换 + .bak 备份”，读取带结构与版本校验并在主文件损坏时回退 .bak。
    /// </summary>
    public static class SchemeService
    {
        private const int MaxSchemeNameLength = 80;
        private const string SchemeExtension = ".json";

        // 独占锁：避免同一进程内多个菜单操作同时写方案文件
        private static readonly object FileLock = new();

        // 方案 JSON 序列化选项：缩进排版、中文不转义（方便现场直接查看/备份）
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>
        /// 方案目录：跟随当前 CSV 存储目录下的 Project 子目录（默认 D:\MyData\Project）
        /// </summary>
        public static string SchemeDirectory => Path.Combine(CSVApi.SaveDirectory, "Project");

        /// <summary>
        /// 获取当前程序版本号（写入方案元信息，便于追溯）
        /// </summary>
        public static string GetAppVersion()
        {
            var assembly = typeof(SchemeService).Assembly;
            string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plusIndex = info.IndexOf('+');
                return plusIndex >= 0 ? info[..plusIndex] : info;
            }
            return assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        }

        /// <summary>
        /// 仅检查方案文件名的格式与路径安全，不访问磁盘。
        /// </summary>
        public static bool IsValidSchemeFileName(string? fileName)
        {
            if (!IsValidFileNameSyntax(fileName)) return false;
            return TryResolveSchemePath(fileName, out _, out _);
        }

        private static bool IsValidFileNameSyntax(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            if (fileName.Length > MaxSchemeNameLength + SchemeExtension.Length + 8) return false;
            if (!string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal)) return false;
            if (Path.IsPathRooted(fileName)) return false;
            if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            if (fileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return false;
            if (fileName is "." or "..") return false;
            if (!fileName.EndsWith(SchemeExtension, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        private static bool TryResolveSchemePath(string? fileName, out string path, out string error)
        {
            path = "";
            error = "";

            if (!IsValidFileNameSyntax(fileName))
            {
                error = "方案文件名无效";
                return false;
            }

            try
            {
                string directory = Path.GetFullPath(SchemeDirectory);
                string candidate = Path.GetFullPath(Path.Combine(directory, fileName!));
                string directoryPrefix = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                         + Path.DirectorySeparatorChar;

                if (!candidate.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    error = "方案文件路径越界";
                    return false;
                }

                path = candidate;
                return true;
            }
            catch (Exception ex)
            {
                error = $"方案路径无效：{ex.Message}";
                return false;
            }
        }

        /// <summary>
        /// 根据用户填写的方案名称生成安全的方案文件名（仅文件名，不含目录）
        /// </summary>
        public static bool TryBuildFileName(string? schemeName, out string fileName, out string error)
        {
            fileName = "";
            error = "";

            string trimmed = (schemeName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                error = "方案名称不能为空";
                return false;
            }
            if (trimmed.Length > MaxSchemeNameLength)
            {
                error = $"方案名称不能超过 {MaxSchemeNameLength} 个字符";
                return false;
            }

            char[] invalidChars = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(trimmed.Length);
            foreach (char ch in trimmed)
            {
                builder.Append(invalidChars.Contains(ch) ? '_' : ch);
            }

            string safe = builder.ToString().Trim().TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(safe) || safe is "." or "..")
            {
                error = "方案名称包含不可用于文件名的字符";
                return false;
            }

            if (IsReservedWindowsDeviceName(safe))
            {
                safe = "_" + safe;
            }

            string candidate = safe + SchemeExtension;
            if (!IsValidSchemeFileName(candidate))
            {
                error = "方案名称无法生成合法的方案文件名";
                return false;
            }

            fileName = candidate;
            return true;
        }

        private static bool IsReservedWindowsDeviceName(string name)
        {
            string stem = name;
            int dotIndex = stem.IndexOf('.');
            if (dotIndex >= 0) stem = stem[..dotIndex];
            stem = stem.Trim().ToUpperInvariant();

            if (stem is "CON" or "PRN" or "AUX" or "NUL") return true;
            if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                && char.IsDigit(stem[3]) && stem[3] != '0')
            {
                return true;
            }
            return false;
        }

        /// <summary>
        /// 判断指定方案文件是否存在于方案目录中
        /// </summary>
        public static bool Exists(string? fileName)
        {
            return TryResolveSchemePath(fileName, out string path, out _) && File.Exists(path);
        }

        /// <summary>
        /// 读取方案目录下的全部有效方案摘要，按最近更新时间倒序排列。
        /// </summary>
        public static List<SchemeSummary> GetAll()
        {
            var result = new List<SchemeSummary>();

            try
            {
                string directory = SchemeDirectory;
                if (!Directory.Exists(directory)) return result;

                foreach (string path in Directory.EnumerateFiles(directory, "*" + SchemeExtension, SearchOption.TopDirectoryOnly))
                {
                    string fileName = Path.GetFileName(path);
                    if (!IsValidSchemeFileName(fileName)) continue;
                    if (!TryLoad(fileName, out SchemeDocument? document, out _) || document == null) continue;

                    result.Add(new SchemeSummary(
                        fileName,
                        document.Name,
                        document.Config?.ChartTitle ?? "",
                        document.Description,
                        document.UpdatedAt,
                        document.UpdatedBy));
                }
            }
            catch (Exception ex)
            {
                LogService.Error($"扫描方案目录失败：{ex.Message}");
            }

            return result
                .OrderByDescending(item => item.UpdatedAt)
                .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// 按文件名加载并校验方案；主文件缺失或损坏时尝试 .bak 备份兜底。
        /// </summary>
        public static bool TryLoad(string? fileName, out SchemeDocument? document, out string error)
        {
            document = null;
            error = "";

            if (!TryResolveSchemePath(fileName, out string path, out error))
            {
                return false;
            }

            lock (FileLock)
            {
                string primaryError;
                if (TryReadDocument(path, out SchemeDocument? primary, out primaryError))
                {
                    document = primary;
                    return true;
                }

                string backupPath = path + ".bak";
                if (File.Exists(backupPath) && TryReadDocument(backupPath, out SchemeDocument? backup, out _))
                {
                    LogService.Warn($"方案文件 {Path.GetFileName(path)} 无法读取（{primaryError}），已从 .bak 备份恢复");
                    document = backup;
                    return true;
                }

                error = primaryError;
                LogService.Warn($"读取方案失败 [{Path.GetFileName(path)}]：{primaryError}");
                return false;
            }
        }

        private static bool TryReadDocument(string path, out SchemeDocument? document, out string error)
        {
            document = null;
            error = "";

            try
            {
                if (!File.Exists(path))
                {
                    error = $"方案文件不存在：{Path.GetFileName(path)}";
                    return false;
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    error = "方案文件为空";
                    return false;
                }

                SchemeDocument? parsed = JsonSerializer.Deserialize<SchemeDocument>(json, JsonOptions);
                if (!ValidateDocument(parsed, out error))
                {
                    return false;
                }

                document = parsed;
                return true;
            }
            catch (Exception ex)
            {
                error = $"方案文件解析失败：{ex.Message}";
                return false;
            }
        }

        private static bool ValidateDocument(SchemeDocument? document, out string error)
        {
            error = "";

            if (document == null)
            {
                error = "方案文件内容为空";
                return false;
            }
            if (document.SchemaVersion != SchemeDocument.CurrentSchemaVersion)
            {
                error = $"不支持的方案版本：{document.SchemaVersion}";
                return false;
            }
            if (string.IsNullOrWhiteSpace(document.Name))
            {
                error = "方案名称缺失";
                return false;
            }
            if (document.Config == null)
            {
                error = "方案参数缺失";
                return false;
            }
            if (string.IsNullOrWhiteSpace(document.Config.ChartTitle)
                || string.IsNullOrWhiteSpace(document.Config.YUnit)
                || string.IsNullOrWhiteSpace(document.Config.SelectedCommType)
                || string.IsNullOrWhiteSpace(document.Config.PlcType)
                || string.IsNullOrWhiteSpace(document.Config.PlcConnectionMode)
                || string.IsNullOrWhiteSpace(document.Config.PlcRole)
                || string.IsNullOrWhiteSpace(document.Config.PlcAddressMode)
                || string.IsNullOrWhiteSpace(document.Config.VisionLineEnding))
            {
                error = "方案参数字段不完整";
                return false;
            }
            if (document.Config.PlcDataStartAddresses == null || document.Config.PlcInteractionConfigs == null)
            {
                error = "PLC 交互配置缺失";
                return false;
            }

            return true;
        }

        /// <summary>
        /// 保存方案文件（覆盖同名文件时自动生成 .bak 备份）。
        /// description 传 null 表示覆盖时保留旧说明；传空字符串表示明确清空说明。
        /// </summary>
        public static bool TrySave(
            string? fileName,
            string? name,
            string? description,
            SchemeConfig? config,
            string? updatedBy,
            out SchemeDocument? savedDocument,
            out string error)
        {
            savedDocument = null;
            error = "";

            if (!TryResolveSchemePath(fileName, out string path, out error))
            {
                return false;
            }

            string trimmedName = (name ?? "").Trim();
            if (string.IsNullOrWhiteSpace(trimmedName))
            {
                error = "方案名称不能为空";
                return false;
            }
            if (trimmedName.Length > MaxSchemeNameLength)
            {
                error = $"方案名称不能超过 {MaxSchemeNameLength} 个字符";
                return false;
            }
            if (config == null)
            {
                error = "方案参数为空";
                return false;
            }

            lock (FileLock)
            {
                try
                {
                    SchemeDocument? existing = null;
                    if (File.Exists(path))
                    {
                        TryReadDocument(path, out existing, out _);
                    }

                    DateTime now = DateTime.Now;
                    var document = new SchemeDocument
                    {
                        SchemaVersion = SchemeDocument.CurrentSchemaVersion,
                        Name = trimmedName,
                        Description = description ?? existing?.Description ?? "",
                        CreatedAt = existing?.CreatedAt ?? now,
                        UpdatedAt = now,
                        UpdatedBy = string.IsNullOrWhiteSpace(updatedBy) ? "未登录" : updatedBy.Trim(),
                        AppVersion = GetAppVersion(),
                        Config = config
                    };

                    if (!ValidateDocument(document, out error))
                    {
                        return false;
                    }

                    string json = JsonSerializer.Serialize(document, JsonOptions);
                    string directory = Path.GetDirectoryName(path) ?? SchemeDirectory;
                    Directory.CreateDirectory(directory);

                    string tempPath = path + ".tmp";
                    try
                    {
                        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                        {
                            writer.Write(json);
                            writer.Flush();
                            stream.Flush(true);
                        }

                        if (File.Exists(path))
                        {
                            // File.Replace 原子替换正式文件，同时把上一版完整文件转存为 .bak
                            File.Replace(tempPath, path, path + ".bak", ignoreMetadataErrors: true);
                        }
                        else
                        {
                            File.Move(tempPath, path, overwrite: true);
                        }
                    }
                    catch
                    {
                        try
                        {
                            if (File.Exists(tempPath)) File.Delete(tempPath);
                        }
                        catch
                        {
                            // 忽略临时文件清理失败，保留原始异常
                        }
                        throw;
                    }

                    savedDocument = document;
                    LogService.Info($"方案已写入：{Path.GetFileName(path)}（{document.Name}，产品/工单：{document.Config.ChartTitle}）");
                    return true;
                }
                catch (Exception ex)
                {
                    error = $"保存方案失败：{ex.Message}";
                    LogService.Error($"保存方案失败 [{fileName}]：{ex.Message}");
                    return false;
                }
            }
        }
    }
}
