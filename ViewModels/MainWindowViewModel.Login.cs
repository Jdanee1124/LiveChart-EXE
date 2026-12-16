using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的登录与二级权限管理分区（partial）
    /// 负责操作员/管理员登录登出、二级权限计算属性与管理员账号管理。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 登录页输入的用户名
        [ObservableProperty]
        private string _loginUserName = "";

        // 登录页输入的密码（界面上以圆点遮罩显示）
        [ObservableProperty]
        private string _loginPassword = "";

        // 登录状态提示文字
        [ObservableProperty]
        private string _loginStatusText = "当前未登录（只读观察模式），登录后可操作。";

        // 登录状态圆点颜色（灰色未登录 / 绿色已登录 / 红色失败）
        [ObservableProperty]
        private string _loginStatusColor = "#757575";

        // ========== 管理员账号管理表单字段 ==========

        public ObservableCollection<UserSummary> ManagedUsers { get; } = new();

        public List<string> ManageableRoles { get; } = new() { "操作员", "管理员" };

        [ObservableProperty]
        private string _newAccountName = "";

        [ObservableProperty]
        private string _newAccountPassword = "";

        [ObservableProperty]
        private string _newAccountRole = "操作员";

        [ObservableProperty]
        private string _adminConfirmPassword = "";

        [ObservableProperty]
        private string _accountManageStatus = "";

        [ObservableProperty]
        private UserSummary? _selectedManagedUser;

        // ========== 当前身份与二级权限计算属性 ==========

        public bool IsLoggedIn => AuthService.IsLoggedIn;

        public bool ShowLoginWarningPill => AuthService.IsPermissionEnforcementEnabled && !IsLoggedIn;

        public bool IsAdmin => AuthService.CurrentRole == UserRole.Admin;

        public bool CanEditWorkOrder => AuthService.Can(Permission.EditWorkOrder);
        public bool CanEditThreshold => AuthService.Can(Permission.EditThreshold);
        public bool CanEditCommunication => AuthService.Can(Permission.EditCommunication);
        public bool CanOperateComm => AuthService.Can(Permission.ToggleComm);
        public bool CanToggleCommAndAuth => AuthService.Can(Permission.ToggleComm) && CanToggleComm;
        public bool CanClearChart => AuthService.Can(Permission.ClearChart);
        public bool CanViewData => AuthService.Can(Permission.ViewData);
        public bool CanToggleKiosk => AuthService.Can(Permission.ToggleKiosk);
        public bool CanLaunchExternal => AuthService.Can(Permission.LaunchExternal);
        public bool CanManageOperators => AuthService.Can(Permission.ManageOperators);

        // 底部状态栏展示的操作员信息（如 "worker（操作员）"）
        public string OperatorDisplay => AuthService.IsLoggedIn
            ? $"{AuthService.CurrentUser}（{AuthService.CurrentRoleName}）"
            : "未登录";

        // 菜单点「登录」时触发，由 MainWindow 切换到登录页
        public event Action? OnOpenLoginPageRequested;

        /// <summary>
        /// 统一刷新全部权限与角色展示属性
        /// </summary>
        private void RefreshAuthState()
        {
            OnPropertyChanged(nameof(IsLoggedIn));
            OnPropertyChanged(nameof(ShowLoginWarningPill));
            OnPropertyChanged(nameof(IsAdmin));
            OnPropertyChanged(nameof(OperatorDisplay));
            OnPropertyChanged(nameof(CanEditWorkOrder));
            OnPropertyChanged(nameof(CanEditThreshold));
            OnPropertyChanged(nameof(CanEditCommunication));
            OnPropertyChanged(nameof(CanOperateComm));
            OnPropertyChanged(nameof(CanToggleCommAndAuth));
            OnPropertyChanged(nameof(CanClearChart));
            OnPropertyChanged(nameof(CanViewData));
            OnPropertyChanged(nameof(CanToggleKiosk));
            OnPropertyChanged(nameof(CanLaunchExternal));
            OnPropertyChanged(nameof(CanManageOperators));

            RefreshManagedUsers();
        }

        private void RefreshManagedUsers()
        {
            ManagedUsers.Clear();
            if (!IsAdmin) return;

            foreach (var u in AuthService.GetUserSummaries())
            {
                ManagedUsers.Add(u);
            }
        }

        /// <summary>
        /// 登录页「登录」按钮：校验账号密码并更新登录状态
        /// </summary>
        [RelayCommand]
        public void Login()
        {
            var result = AuthService.Login(LoginUserName, LoginPassword);

            LoginStatusText = result.Message;
            LoginStatusColor = result.Success ? "#4CAF50" : "#FF6B6B";
            StatusMessage = result.Message;

            if (result.Success)
            {
                LoginPassword = "";
                AccountManageStatus = "";
                RefreshAuthState();
            }
        }

        /// <summary>
        /// 登录页「登出」按钮 / 菜单：退出当前登录
        /// </summary>
        [RelayCommand]
        public void Logout()
        {
            if (!AuthService.IsLoggedIn)
            {
                LoginStatusText = "当前未登录，无需登出。";
                LoginStatusColor = "#757575";
                return;
            }

            AuthService.Logout();
            LoginPassword = "";
            AdminConfirmPassword = "";
            AccountManageStatus = "";
            LoginStatusText = "已登出，当前处于只读观察模式。";
            LoginStatusColor = "#757575";
            StatusMessage = "已退出登录";

            RefreshAuthState();
        }

        /// <summary>
        /// 管理员新建自建账号
        /// </summary>
        [RelayCommand]
        private void CreateAccount()
        {
            var role = NewAccountRole == "管理员" ? UserRole.Admin : UserRole.Worker;
            var res = AuthService.CreateUser(NewAccountName, NewAccountPassword, role, AdminConfirmPassword);

            AccountManageStatus = res.Message;
            StatusMessage = res.Message;
            if (res.Success)
            {
                NewAccountName = "";
                NewAccountPassword = "";
                AdminConfirmPassword = "";
                RefreshManagedUsers();
            }
        }

        /// <summary>
        /// 管理员删除选中账号
        /// </summary>
        [RelayCommand]
        private void DeleteAccount(UserSummary? user)
        {
            var target = user ?? SelectedManagedUser;
            if (target == null)
            {
                AccountManageStatus = "请先选中要删除的账号";
                return;
            }

            var res = AuthService.DeleteUser(target.UserName, AdminConfirmPassword);
            AccountManageStatus = res.Message;
            StatusMessage = res.Message;
            if (res.Success)
            {
                AdminConfirmPassword = "";
                RefreshManagedUsers();
            }
        }

        /// <summary>
        /// 管理员重置选中账号密码（新密码取自表单新密码栏）
        /// </summary>
        [RelayCommand]
        private void ResetAccountPassword(UserSummary? user)
        {
            var target = user ?? SelectedManagedUser;
            if (target == null)
            {
                AccountManageStatus = "请先选中要重置密码的账号";
                return;
            }

            var res = AuthService.ResetPassword(target.UserName, NewAccountPassword, AdminConfirmPassword);
            AccountManageStatus = res.Message;
            StatusMessage = res.Message;
            if (res.Success)
            {
                NewAccountPassword = "";
                AdminConfirmPassword = "";
            }
        }

        /// <summary>
        /// 菜单「登录」：展开参数面板并切换到登录页
        /// </summary>
        [RelayCommand]
        public void OpenLoginPage()
        {
            IsSettingsOpen = true;
            OnOpenLoginPageRequested?.Invoke();
        }
    }
}
