using Avalonia.Controls;
using Avalonia.Interactivity;

namespace LineChart.Views
{
    /// <summary>
    /// 通用二次确认对话框（模态）
    /// 用于“清空图表”等不可撤销的敏感操作：用户必须明确点“确定”，否则一律按取消处理。
    /// 通过 ShowDialog&lt;bool&gt; 返回用户选择：true = 确认，false = 取消/关闭。
    /// </summary>
    public partial class ConfirmDialog : Window
    {
        /// <summary>
        /// 设计器 / XAML 加载所需的默认构造函数
        /// </summary>
        public ConfirmDialog()
        {
            InitializeComponent();
        }

        /// <summary>
        /// 业务构造函数：传入标题、说明文字与确认按钮文案
        /// </summary>
        public ConfirmDialog(string title, string message, string confirmText = "确定", string cancelText = "取消")
            : this()
        {
            Title = title;

            var titleText = this.FindControl<TextBlock>("TitleText");
            if (titleText != null) titleText.Text = title;

            var messageText = this.FindControl<TextBlock>("MessageText");
            if (messageText != null) messageText.Text = message;

            var confirmButton = this.FindControl<Button>("ConfirmButton");
            if (confirmButton != null) confirmButton.Content = confirmText;

            var cancelButton = this.FindControl<Button>("CancelButton");
            if (cancelButton != null) cancelButton.Content = cancelText;
        }

        private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

        private void OnConfirmClick(object? sender, RoutedEventArgs e) => Close(true);
    }
}
