using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace LineChart.Views
{
    /// <summary>
    /// 未保存修改的处理方式（默认 Cancel，关闭窗口/按 Esc 也视为取消）
    /// </summary>
    public enum UnsavedChangesChoice
    {
        Cancel = 0,
        Save = 1,
        Discard = 2
    }

    /// <summary>
    /// 三选一未保存确认框：保存 / 不保存 / 取消。
    /// 用于新建、切换方案前处理当前方案未保存修改。
    /// </summary>
    public partial class UnsavedChangesDialog : Window
    {
        public UnsavedChangesDialog()
        {
            InitializeComponent();
        }

        public UnsavedChangesDialog(string schemeDisplayName) : this()
        {
            string displayName = string.IsNullOrWhiteSpace(schemeDisplayName) ? "未命名方案" : schemeDisplayName.Trim();
            string message = $"当前方案「{displayName}」有未保存的修改。\n是否在继续操作前先保存这些修改？";

            var messageText = this.FindControl<TextBlock>("MessageText");
            if (messageText != null) messageText.Text = message;
        }

        private void OnSaveClick(object? sender, RoutedEventArgs e) => Close(UnsavedChangesChoice.Save);

        private void OnDiscardClick(object? sender, RoutedEventArgs e) => Close(UnsavedChangesChoice.Discard);

        private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(UnsavedChangesChoice.Cancel);

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(UnsavedChangesChoice.Cancel);
            }
        }
    }
}
