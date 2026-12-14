using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineChart.Services;
using System;

namespace LineChart.ViewModels
{
    /// <summary>
    /// 主界面 ViewModel 的登录分区（partial）
    /// 负责操作员/管理员的登录、登出与当前操作员展示。
    /// </summary>
    public partial class MainWindowViewModel
    {
        // 登录页输入的用户名
        [ObservableProperty]
        private string _loginUserName = "";

        // 登录页输入的密码（界面上以圆点遮罩显示）
        [ObservableProperty]
        private string _loginPassword = "";

        // 登录状态提示文字（未登录 / 登录成功 / 用户名或密码错误 / 已登出）
        [ObservableProperty]
        private string _loginStatusText = "当前未登录，登录后可记录操作员与操作日志。";

        // 登录状态圆点颜色（灰色未登录 / 绿色已登录 / 红色失败）
        [ObservableProperty]
        private string _loginStatusColor = "#757575";

        // 当前是否已登录（由 AuthService 同步而来）
        public bool IsLoggedIn => AuthService.IsLoggedIn;

        // 底部状态栏展示的操作员信息（如 "worker（操作员）"）
        public string OperatorDisplay => AuthService.IsLoggedIn
            ? $"{AuthService.CurrentUser}（{AuthService.CurrentRoleName}）"
            : "未登录";

        // 菜单点「登录」时触发，由 MainWindow 切换到登录页
        public event Action? OnOpenLoginPageRequested;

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
                // 登录成功后立即清空密码框，避免密码长时间停留在界面上
                LoginPassword = "";
                OnPropertyChanged(nameof(IsLoggedIn));
                OnPropertyChanged(nameof(OperatorDisplay));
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
            LoginStatusText = "已登出，当前未登录。";
            LoginStatusColor = "#757575";
            StatusMessage = "已退出登录";

            OnPropertyChanged(nameof(IsLoggedIn));
            OnPropertyChanged(nameof(OperatorDisplay));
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
