using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using LineChart.ViewModels;
using LineChart.Views;

namespace LineChart
{
    /// <summary>
    /// 全局应用程序生命周期与样式配置类
    /// 负责接管软件从冷启动、加载全局样式、实例化主界面到最终退出的全生命周期管理。
    /// </summary>
    public partial class App : Application
    {
        /// <summary>
        /// 第一阶段：初始化方法
        /// 当程序启动时由 Avalonia 引擎第一个调用。
        /// </summary>
        public override void Initialize()
        {
            // 解析并加载 App.axaml 中声明的全局资源（例如 Fluent 深色暗黑主题、全局矢量画刷、图标等）
            AvaloniaXamlLoader.Load(this);
        }

        /// <summary>
        /// 第二阶段：框架初始化完成事件
        /// 当底层的平台窗口系统（Win32）准备就绪后触发，此时正是创建并弹出主界面的最佳时机。
        /// </summary>
        public override void OnFrameworkInitializationCompleted()
        {
            // 判断当前程序是否以标准的“桌面窗口模式”运行（区别于移动端或嵌入式无头模式）
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                // 创建主窗口 MainWindow，并为其装配数据核心（DataContext = MainWindowViewModel）
                // 这一步正是经典 MVVM 架构中 View（视图）与 ViewModel（视图模型）产生物理绑定的“交钥匙时刻”
                desktop.MainWindow = new MainWindow
                {
                    DataContext = new MainWindowViewModel(),
                };
            }

            // 调用父类基类逻辑，完成标准初始化的收尾动作
            base.OnFrameworkInitializationCompleted();
        }
    }
}
