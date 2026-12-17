using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LineChart.Services;

namespace LineChart.Views
{
    /// <summary>
    /// 另存方案对话框返回结果：已校验的方案名称与说明
    /// </summary>
    public sealed record SaveSchemeResult(string Name, string Description);

    /// <summary>
    /// 另存方案输入框：输入方案名称与可选说明，名称合法性在关闭前校验。
    /// </summary>
    public partial class SaveSchemeDialog : Window
    {
        public SaveSchemeDialog()
        {
            InitializeComponent();
        }

        public SaveSchemeDialog(string? initialName, string? initialDescription) : this()
        {
            var nameInput = this.FindControl<TextBox>("NameInput");
            if (nameInput != null) nameInput.Text = initialName ?? "";

            var descriptionInput = this.FindControl<TextBox>("DescriptionInput");
            if (descriptionInput != null) descriptionInput.Text = initialDescription ?? "";

            UpdateFileNamePreview();

            Opened += (_, _) =>
            {
                if (nameInput == null) return;
                nameInput.Focus();
                nameInput.SelectAll();
            };
        }

        private void OnNameTextChanged(object? sender, TextChangedEventArgs e)
        {
            UpdateFileNamePreview();
            HideError();
        }

        private void UpdateFileNamePreview()
        {
            var preview = this.FindControl<TextBlock>("FileNamePreviewText");
            var nameInput = this.FindControl<TextBox>("NameInput");
            if (preview == null) return;

            string name = nameInput?.Text?.Trim() ?? "";
            preview.Text = SchemeService.TryBuildFileName(name, out string fileName, out _)
                ? $"将保存为：{fileName}"
                : "";
        }

        private void OnSaveClick(object? sender, RoutedEventArgs e) => Submit();

        private void OnCancelClick(object? sender, RoutedEventArgs e) => Close((SaveSchemeResult?)null);

        private void Submit()
        {
            var nameInput = this.FindControl<TextBox>("NameInput");
            string name = nameInput?.Text?.Trim() ?? "";

            if (!SchemeService.TryBuildFileName(name, out _, out string error))
            {
                ShowError(error);
                nameInput?.Focus();
                return;
            }

            var descriptionInput = this.FindControl<TextBox>("DescriptionInput");
            string description = (descriptionInput?.Text ?? "").Trim();
            Close(new SaveSchemeResult(name, description));
        }

        private void ShowError(string message)
        {
            var errorText = this.FindControl<TextBlock>("ErrorText");
            if (errorText == null) return;
            errorText.Text = message;
            errorText.IsVisible = true;
        }

        private void HideError()
        {
            var errorText = this.FindControl<TextBlock>("ErrorText");
            if (errorText == null) return;
            errorText.IsVisible = false;
        }

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close((SaveSchemeResult?)null);
                return;
            }

            if (e.Key == Key.Enter && ReferenceEquals(e.Source, this.FindControl<TextBox>("NameInput")))
            {
                e.Handled = true;
                Submit();
            }
        }
    }
}
