using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LineChart.Services
{
    /// <summary>
    /// 用户角色分级
    /// </summary>
    public enum UserRole
    {
        None = 0,      // 未登录（只读观察）
        Worker = 1,    // 操作员：日常采集、工单、清空图表、查看回放数据、唤起分屏
        Admin = 2      // 管理员：以上全部 + 修改阈值/通信/PLC参数 + 单应用封屏 + 账号增删改
    }

    /// <summary>
    /// 操作权限点
    /// </summary>
    public enum Permission
    {
        ClearChart,
        ViewData,
        EditWorkOrder,
        ToggleComm,
        EditThreshold,
        EditCommunication,
        ToggleKiosk,
        LaunchExternal,
        ManageOperators
    }

    /// <summary>
    /// 登录与账号操作通用结果
    /// </summary>
    public class AuthOperationResult
    {
        public bool Success { get; init; }
        public string Message { get; init; } = "";
        public UserRole Role { get; init; } = UserRole.None;
    }

    /// <summary>
    /// 供界面账号列表展示的只读账户摘要（绝不包含盐值或密码哈希）
    /// </summary>
    public sealed record UserSummary(string UserName, UserRole Role, bool IsBuiltIn)
    {
        public string RoleDisplay => Role == UserRole.Admin ? "管理员" : "操作员";
        public string TagDisplay => IsBuiltIn ? "内置保底" : "自建账号";
    }

    /// <summary>
    /// 本机自建账号认证与分级授权服务
    /// 安全机制：
    /// 1. 密码采用 PBKDF2-SHA256 + 16 字节随机盐不可逆存储，users.json 无明文密码；
    /// 2. 账本整体附带 HMAC-SHA256 完整性签名，防止现场手工篡改 JSON 提权；
    /// 3. 原子写入（.tmp + Flush + File.Move）防断电损坏；
    /// 4. 内置保底管理员（admin）不可删除/降级，且系统禁止删除最后一个管理员或当前登录账号；
    /// 5. 新增/删除/改密强制要求当前管理员再次验证密码，并写入审计日志；
    /// 6. 连续 5 次登录失败触发 30 秒防爆破锁定。
    /// </summary>
    public static class AuthService
    {
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private const int Pbkdf2Iterations = 100_000;
        private const int MaxFailedAttempts = 5;
        private static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(30);

        // HMAC 完整性签名密钥（防止直接用记事本改 users.json 中的 Role 提权）
        private static readonly byte[] IntegrityKey = Encoding.UTF8.GetBytes("SHXJ_LineChart_Users_Integrity_2026!#");

        private static readonly string UsersPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "users.json");
        private static readonly string UsersTempPath = UsersPath + ".tmp";
        private static readonly object StoreLock = new();

        private sealed class StoredUser
        {
            public string UserName { get; set; } = "";
            public UserRole Role { get; set; } = UserRole.Worker;
            public string SaltBase64 { get; set; } = "";
            public string HashBase64 { get; set; } = "";
            public bool IsBuiltIn { get; set; }
        }

        private sealed class UserStoreFile
        {
            public List<StoredUser> Users { get; set; } = new();
            public string Signature { get; set; } = "";
        }

        private static Dictionary<string, StoredUser> _users = new(StringComparer.OrdinalIgnoreCase);
        private static bool _initialized;

        // 调试期临时开关：设为 false 时暂不拦截任何操作，后续上线改为 true 即恢复二级权限控制
        public static bool IsPermissionEnforcementEnabled { get; set; } = false;

        private static int _failedAttempts;
        private static DateTime _lockoutUntilUtc = DateTime.MinValue;

        public static string CurrentUser { get; private set; } = "";
        public static UserRole CurrentRole { get; private set; } = UserRole.None;
        public static bool IsLoggedIn => CurrentRole != UserRole.None;

        public static string CurrentRoleName => CurrentRole switch
        {
            UserRole.Worker => "操作员",
            UserRole.Admin => "管理员",
            _ => "未登录"
        };

        static AuthService()
        {
            EnsureInitialized();
        }

        private static void EnsureInitialized()
        {
            if (_initialized) return;
            lock (StoreLock)
            {
                if (_initialized) return;
                LoadOrSeedLocked();
                _initialized = true;
            }
        }

        /// <summary>
        /// 从磁盘加载账本；若不存在、损坏或签名验证不通过，则以默认账号初始化并落盘
        /// </summary>
        private static void LoadOrSeedLocked()
        {
            if (TryLoadStore(UsersPath, out var loaded) || TryLoadStore(UsersTempPath, out loaded))
            {
                _users = loaded;
                // 确保至少存在一个管理员保底账号
                if (!_users.Values.Any(u => u.Role == UserRole.Admin))
                {
                    _users["admin"] = CreateStoredUser("admin", "2222", UserRole.Admin, isBuiltIn: true);
                    SaveStoreLocked();
                }
                return;
            }

            _users = new Dictionary<string, StoredUser>(StringComparer.OrdinalIgnoreCase)
            {
                ["worker"] = CreateStoredUser("worker", "1234", UserRole.Worker, isBuiltIn: false),
                ["admin"] = CreateStoredUser("admin", "2222", UserRole.Admin, isBuiltIn: true)
            };
            SaveStoreLocked();
        }

        private static bool TryLoadStore(string path, out Dictionary<string, StoredUser> map)
        {
            map = new Dictionary<string, StoredUser>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return false;
                string json = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json)) return false;

                var file = JsonSerializer.Deserialize<UserStoreFile>(json);
                if (file == null || file.Users == null || file.Users.Count == 0) return false;

                string expectedSig = ComputeStoreSignature(file.Users);
                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(expectedSig),
                        Encoding.UTF8.GetBytes(file.Signature ?? "")))
                {
                    LogService.Error($"安全告警：检测到 {Path.GetFileName(path)} 签名校验失败，已重置为安全默认账本");
                    return false;
                }

                foreach (var u in file.Users)
                {
                    if (!string.IsNullOrWhiteSpace(u.UserName))
                    {
                        map[u.UserName.Trim()] = u;
                    }
                }
                return map.Count > 0;
            }
            catch (Exception ex)
            {
                LogService.Warn($"读取用户账本 {Path.GetFileName(path)} 失败: {ex.Message}");
                return false;
            }
        }

        private static void SaveStoreLocked()
        {
            try
            {
                var list = _users.Values
                    .OrderByDescending(u => u.IsBuiltIn)
                    .ThenByDescending(u => u.Role)
                    .ThenBy(u => u.UserName, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var payload = new UserStoreFile
                {
                    Users = list,
                    Signature = ComputeStoreSignature(list)
                };

                string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });

                using (var fs = new FileStream(UsersTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                {
                    sw.Write(json);
                    sw.Flush();
                    fs.Flush(true);
                }

                File.Move(UsersTempPath, UsersPath, true);
            }
            catch (Exception ex)
            {
                LogService.Error($"保存用户账本失败: {ex.Message}");
            }
        }

        private static string ComputeStoreSignature(IEnumerable<StoredUser> users)
        {
            var sb = new StringBuilder();
            foreach (var u in users.OrderBy(x => x.UserName, StringComparer.OrdinalIgnoreCase))
            {
                sb.Append(u.UserName).Append('|')
                  .Append((int)u.Role).Append('|')
                  .Append(u.SaltBase64).Append('|')
                  .Append(u.HashBase64).Append('|')
                  .Append(u.IsBuiltIn ? '1' : '0').Append('\n');
            }

            using var hmac = new HMACSHA256(IntegrityKey);
            byte[] mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToBase64String(mac);
        }

        private static StoredUser CreateStoredUser(string userName, string password, UserRole role, bool isBuiltIn)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, HashSize);
            return new StoredUser
            {
                UserName = userName,
                Role = role,
                SaltBase64 = Convert.ToBase64String(salt),
                HashBase64 = Convert.ToBase64String(hash),
                IsBuiltIn = isBuiltIn
            };
        }

        private static bool VerifyPassword(StoredUser user, string password)
        {
            try
            {
                byte[] salt = Convert.FromBase64String(user.SaltBase64);
                byte[] expected = Convert.FromBase64String(user.HashBase64);
                byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, expected.Length);
                return CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 获取全部账号摘要列表（仅管理员可调用）
        /// </summary>
        public static IReadOnlyList<UserSummary> GetUserSummaries()
        {
            EnsureInitialized();
            if (CurrentRole != UserRole.Admin) return Array.Empty<UserSummary>();

            lock (StoreLock)
            {
                return _users.Values
                    .OrderByDescending(u => u.IsBuiltIn)
                    .ThenByDescending(u => u.Role)
                    .ThenBy(u => u.UserName, StringComparer.OrdinalIgnoreCase)
                    .Select(u => new UserSummary(u.UserName, u.Role, u.IsBuiltIn))
                    .ToList();
            }
        }

        /// <summary>
        /// 校验账号密码并建立登录状态（含 5 次失败防爆破锁定）
        /// </summary>
        public static AuthOperationResult Login(string? userName, string? password)
        {
            EnsureInitialized();

            string user = (userName ?? "").Trim();
            string pwd = password ?? "";

            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(pwd))
            {
                return new AuthOperationResult { Success = false, Message = "请输入用户名和密码" };
            }

            lock (StoreLock)
            {
                DateTime now = DateTime.UtcNow;
                if (now < _lockoutUntilUtc)
                {
                    int waitSec = (int)Math.Ceiling((_lockoutUntilUtc - now).TotalSeconds);
                    return new AuthOperationResult
                    {
                        Success = false,
                        Message = $"连续输错密码次数过多，请 {waitSec} 秒后再试"
                    };
                }

                if (!_users.TryGetValue(user, out var account) || !VerifyPassword(account, pwd))
                {
                    _failedAttempts++;
                    if (_failedAttempts >= MaxFailedAttempts)
                    {
                        _lockoutUntilUtc = now.Add(LockoutDuration);
                        _failedAttempts = 0;
                        LogService.Warn($"安全告警：登录连续失败 {MaxFailedAttempts} 次，已锁定 30 秒（最后尝试用户名[{user}]）");
                        return new AuthOperationResult
                        {
                            Success = false,
                            Message = "连续输错 5 次密码，已临时锁定 30 秒"
                        };
                    }

                    LogService.Warn($"登录失败：用户名[{user}] 账号或密码不正确");
                    return new AuthOperationResult { Success = false, Message = "用户名或密码错误" };
                }

                _failedAttempts = 0;
                _lockoutUntilUtc = DateTime.MinValue;
                CurrentUser = account.UserName;
                CurrentRole = account.Role;

                LogService.Info($"登录成功：{CurrentUser}（{CurrentRoleName}）");
                return new AuthOperationResult
                {
                    Success = true,
                    Message = $"登录成功：{CurrentUser}（{CurrentRoleName}）",
                    Role = account.Role
                };
            }
        }

        /// <summary>
        /// 退出当前登录状态
        /// </summary>
        public static void Logout()
        {
            if (!IsLoggedIn) return;

            LogService.Info($"退出登录：{CurrentUser}（{CurrentRoleName}）");
            CurrentUser = "";
            CurrentRole = UserRole.None;
        }

        /// <summary>
        /// 管理员新增自建账号（强制校验管理员身份 + 二次验证当前管理员密码）
        /// </summary>
        public static AuthOperationResult CreateUser(string? newUserName, string? newPassword, UserRole role, string? adminConfirmPassword)
        {
            EnsureInitialized();

            if (CurrentRole != UserRole.Admin)
            {
                return new AuthOperationResult { Success = false, Message = "权限不足：仅管理员可新建账号" };
            }

            if (role is not (UserRole.Worker or UserRole.Admin))
            {
                return new AuthOperationResult { Success = false, Message = "角色无效" };
            }

            string cleanUser = (newUserName ?? "").Trim();
            string pwd = newPassword ?? "";
            if (cleanUser.Length < 2 || cleanUser.Length > 24 || cleanUser.Any(c => char.IsWhiteSpace(c) || c == '|'))
            {
                return new AuthOperationResult { Success = false, Message = "用户名长度需为 2~24 位且不能包含空格" };
            }

            if (pwd.Length < 4)
            {
                return new AuthOperationResult { Success = false, Message = "密码长度至少 4 位" };
            }

            lock (StoreLock)
            {
                if (!VerifyCurrentAdminLocked(adminConfirmPassword))
                {
                    LogService.Warn($"新建账号被拒绝：管理员[{CurrentUser}] 二次密码验证失败");
                    return new AuthOperationResult { Success = false, Message = "当前管理员密码验证失败，无法创建账号" };
                }

                if (_users.ContainsKey(cleanUser))
                {
                    return new AuthOperationResult { Success = false, Message = $"账号 [{cleanUser}] 已存在" };
                }

                _users[cleanUser] = CreateStoredUser(cleanUser, pwd, role, isBuiltIn: false);
                SaveStoreLocked();

                string roleName = role == UserRole.Admin ? "管理员" : "操作员";
                LogService.Info($"账号管理：管理员[{CurrentUser}] 新建{roleName}账号 [{cleanUser}]");
                return new AuthOperationResult { Success = true, Message = $"已创建{roleName}账号：{cleanUser}" };
            }
        }

        /// <summary>
        /// 管理员删除账号（保护内置管理员、当前登录账号与最后一个管理员）
        /// </summary>
        public static AuthOperationResult DeleteUser(string? targetUserName, string? adminConfirmPassword)
        {
            EnsureInitialized();

            if (CurrentRole != UserRole.Admin)
            {
                return new AuthOperationResult { Success = false, Message = "权限不足：仅管理员可删除账号" };
            }

            string target = (targetUserName ?? "").Trim();
            if (string.IsNullOrEmpty(target))
            {
                return new AuthOperationResult { Success = false, Message = "请先选择要删除的账号" };
            }

            lock (StoreLock)
            {
                if (!VerifyCurrentAdminLocked(adminConfirmPassword))
                {
                    LogService.Warn($"删除账号被拒绝：管理员[{CurrentUser}] 二次密码验证失败");
                    return new AuthOperationResult { Success = false, Message = "当前管理员密码验证失败，无法删除账号" };
                }

                if (!_users.TryGetValue(target, out var user))
                {
                    return new AuthOperationResult { Success = false, Message = $"账号 [{target}] 不存在" };
                }

                if (user.IsBuiltIn)
                {
                    return new AuthOperationResult { Success = false, Message = $"[{user.UserName}] 为内置保底账号，禁止删除" };
                }

                if (string.Equals(user.UserName, CurrentUser, StringComparison.OrdinalIgnoreCase))
                {
                    return new AuthOperationResult { Success = false, Message = "不能删除当前正在登录的账号" };
                }

                if (user.Role == UserRole.Admin && _users.Values.Count(u => u.Role == UserRole.Admin) <= 1)
                {
                    return new AuthOperationResult { Success = false, Message = "系统至少保留一个管理员账号，禁止删除" };
                }

                _users.Remove(target);
                SaveStoreLocked();

                LogService.Info($"账号管理：管理员[{CurrentUser}] 删除了账号 [{user.UserName}]");
                return new AuthOperationResult { Success = true, Message = $"已删除账号：{user.UserName}" };
            }
        }

        /// <summary>
        /// 管理员重置指定账号密码（需二次验证当前管理员密码）
        /// </summary>
        public static AuthOperationResult ResetPassword(string? targetUserName, string? newPassword, string? adminConfirmPassword)
        {
            EnsureInitialized();

            if (CurrentRole != UserRole.Admin)
            {
                return new AuthOperationResult { Success = false, Message = "权限不足：仅管理员可重置密码" };
            }

            string target = (targetUserName ?? "").Trim();
            string pwd = newPassword ?? "";
            if (string.IsNullOrEmpty(target) || pwd.Length < 4)
            {
                return new AuthOperationResult { Success = false, Message = "请选择账号并输入至少 4 位新密码" };
            }

            lock (StoreLock)
            {
                if (!VerifyCurrentAdminLocked(adminConfirmPassword))
                {
                    return new AuthOperationResult { Success = false, Message = "当前管理员密码验证失败，无法重置密码" };
                }

                if (!_users.TryGetValue(target, out var user))
                {
                    return new AuthOperationResult { Success = false, Message = $"账号 [{target}] 不存在" };
                }

                _users[target] = CreateStoredUser(user.UserName, pwd, user.Role, user.IsBuiltIn);
                SaveStoreLocked();

                LogService.Info($"账号管理：管理员[{CurrentUser}] 重置了账号 [{user.UserName}] 的密码");
                return new AuthOperationResult { Success = true, Message = $"已重置 [{user.UserName}] 的密码" };
            }
        }

        private static bool VerifyCurrentAdminLocked(string? adminConfirmPassword)
        {
            if (string.IsNullOrEmpty(adminConfirmPassword)) return false;
            if (!_users.TryGetValue(CurrentUser, out var current)) return false;
            return current.Role == UserRole.Admin && VerifyPassword(current, adminConfirmPassword);
        }

        /// <summary>
        /// 分级权限检查：调试期关闭拦截时全放行；启用后按 None / Worker / Admin 矩阵放行
        /// </summary>
        public static bool Can(Permission permission)
        {
            if (!IsPermissionEnforcementEnabled) return true;

            return CurrentRole switch
            {
                UserRole.Admin => true,
                UserRole.Worker => permission is Permission.ClearChart
                                            or Permission.ViewData
                                            or Permission.EditWorkOrder
                                            or Permission.ToggleComm
                                            or Permission.LaunchExternal,
                _ => false
            };
        }
    }
}
