using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace LineChart.Views
{
    /// <summary>
    /// 单按钮提示框：用于方案读写失败等需要明确告知用户的场景。
    /// </summary>
    public partial class MessageDialog : Window
    {
        public MessageDialog()
        {
            InitializeComponent();
        }

        public MessageDialog(string title, string message, string buttonText = "知道了") : this()
        {
            string safeTitle = string.IsNullOrWhiteSpace(title) ? "提示" : title.Trim();
            Title = safeTitle;

            var titleText = this.FindControl<TextBlock>("TitleText");
            if (titleText != null) titleText.Text = safeTitle;

            var messageText = this.FindControl<TextBlock>("MessageText");
            if (messageText != null) messageText.Text = message ?? "";

            var okButton = this.FindControl<Button>("OkButton");
            if (okButton != null && !string.IsNullOrWhiteSpace(buttonText)) okButton.Content = buttonText;
        }

        private void OnOkClick(object? sender, RoutedEventArgs e) => Close();

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key is Key.Enter or Key.Escape or Key.Space)
            {
                e.Handled = true;
                Close();
            }
        }
    }
}
