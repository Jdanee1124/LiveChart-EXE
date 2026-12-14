using System;
using System.Collections.Generic;

namespace LineChart.Services
{
    /// <summary>
    /// 用户角色分级
    /// </summary>
    public enum UserRole
    {
        None = 0,      // 未登录
        Worker = 1,    // 操作员：日常测量、查看数据
        Admin = 2      // 管理员：维护参数、通信与系统设置
    }

    /// <summary>
    /// 操作权限点（分级授权预留）
    /// 现阶段只做定义与占位，不启用实际拦截；后续按角色矩阵逐步收紧。
    /// 规划中的分级：
    /// - 操作员（Worker）：清空图表、截取图表、查看数据
    /// - 管理员（Admin）：以上全部 + 修改阈值/通信参数 + 单应用模式 + 账号管理
    /// </summary>
    public enum Permission
    {
        ClearChart,
        CaptureChart,
        ViewData,
        EditThreshold,
        EditCommunication,
        ToggleKiosk,
        LaunchExternal,
        ManageOperators
    }

    /// <summary>
    /// 登录结果：成功标志 + 给界面展示的提示语 + 解析出的角色
    /// </summary>
    public class LoginResult
    {
        public bool Success { get; init; }
        public string Message { get; init; } = "";
        public UserRole Role { get; init; } = UserRole.None;
    }

    /// <summary>
    /// 本机账号认证服务（静态工具类）
    /// 核心职责：校验操作员/管理员账号，维护当前登录人与角色，并把登录、失败、登出写入运行日志。
    /// 账号目前内置在本机程序中（离线工控机场景），后续可平滑替换为配置文件或数据库，界面层无需改动。
    /// </summary>
    public static class AuthService
    {
        /// <summary>
        /// 本机账号表：用户名（不区分大小写） → 密码 + 角色
        /// </summary>
        private sealed record Account(string Password, UserRole Role);

        private static readonly Dictionary<string, Account> Accounts = new(StringComparer.OrdinalIgnoreCase)
        {
            ["worker"] = new Account("1234", UserRole.Worker),
            ["admin"] = new Account("2222", UserRole.Admin)
        };

        /// <summary>
        /// 当前登录用户名（未登录时为空字符串）
        /// </summary>
        public static string CurrentUser { get; private set; } = "";

        /// <summary>
        /// 当前登录角色（未登录时为 None）
        /// </summary>
        public static UserRole CurrentRole { get; private set; } = UserRole.None;

        /// <summary>
        /// 当前是否已有用户登录
        /// </summary>
        public static bool IsLoggedIn => CurrentRole != UserRole.None;

        /// <summary>
        /// 当前角色的中文名称（用于界面与日志展示）
        /// </summary>
        public static string CurrentRoleName => CurrentRole switch
        {
            UserRole.Worker => "操作员",
            UserRole.Admin => "管理员",
            _ => "未登录"
        };

        /// <summary>
        /// 校验账号密码并建立登录状态
        /// </summary>
        public static LoginResult Login(string? userName, string? password)
        {
            string user = (userName ?? "").Trim();
            string pwd = password ?? "";

            if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(pwd))
            {
                return new LoginResult { Success = false, Message = "请输入用户名和密码" };
            }

            if (!Accounts.TryGetValue(user, out var account) || account.Password != pwd)
            {
                // 不区分“用户名错”还是“密码错”，避免泄露账号是否存在
                LogService.Warn($"登录失败：用户名[{user}] 账号或密码不正确");
                return new LoginResult { Success = false, Message = "用户名或密码错误" };
            }

            CurrentUser = user;
            CurrentRole = account.Role;

            LogService.Info($"登录成功：{user}（{CurrentRoleName}）");
            return new LoginResult
            {
                Success = true,
                Message = $"登录成功：{user}（{CurrentRoleName}）",
                Role = account.Role
            };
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
        /// 权限判断预留接口
        /// 现阶段：只要已登录就一律放行；后续在此按 CurrentRole 收紧到具体权限点，
        /// 界面层只需在敏感操作前调用 Can(...) 即可完成分级，不需要改业务代码。
        /// </summary>
        public static bool Can(Permission permission)
        {
            if (!IsLoggedIn) return false;
            return true;
        }
    }
}
