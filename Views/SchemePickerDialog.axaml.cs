using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using LineChart.Services;
using System;
using System.Collections.Generic;
using System.Linq;

namespace LineChart.Views
{
    /// <summary>
    /// 切换方案选择框：列出 Project 目录下全部有效方案，双击或点“切换到此方案”返回所选方案文件名。
    /// </summary>
    public partial class SchemePickerDialog : Window
    {
        private readonly List<SchemeSummary> _schemes;

        public SchemePickerDialog()
        {
            InitializeComponent();
            _schemes = new List<SchemeSummary>();
        }

        public SchemePickerDialog(
            IEnumerable<SchemeSummary> schemes,
            string? currentFileName = null,
            string? currentSchemeName = null)
            : this()
        {
            _schemes = (schemes ?? Enumerable.Empty<SchemeSummary>()).ToList();

            var list = this.FindControl<ListBox>("SchemeList");
            if (list != null) list.ItemsSource = _schemes;

            string currentText = string.IsNullOrWhiteSpace(currentSchemeName) ? "未命名方案" : currentSchemeName.Trim();
            var currentTextBlock = this.FindControl<TextBlock>("CurrentSchemeText");
            if (currentTextBlock != null) currentTextBlock.Text = $"当前方案：{currentText}";

            bool hasSchemes = _schemes.Count > 0;

            var emptyState = this.FindControl<StackPanel>("EmptyState");
            if (emptyState != null) emptyState.IsVisible = !hasSchemes;

            var emptyPath = this.FindControl<TextBlock>("EmptyPathText");
            if (emptyPath != null) emptyPath.Text = $"方案目录：{SchemeService.SchemeDirectory}";

            var confirmButton = this.FindControl<Button>("ConfirmButton");
            if (confirmButton != null) confirmButton.IsEnabled = hasSchemes;

            if (list != null)
            {
                list.IsVisible = hasSchemes;
                if (hasSchemes)
                {
                    var current = _schemes.FirstOrDefault(item =>
                        string.Equals(item.FileName, currentFileName, StringComparison.OrdinalIgnoreCase));
                    list.SelectedItem = current ?? _schemes[0];
                }
            }
        }

        private void OnCancelClick(object? sender, RoutedEventArgs e) => Close((string?)null);

        private void OnConfirmClick(object? sender, RoutedEventArgs e) => ConfirmSelection();

        private void OnSchemeDoubleTapped(object? sender, TappedEventArgs e)
        {
            ConfirmSelection();
            e.Handled = true;
        }

        private void ConfirmSelection()
        {
            var list = this.FindControl<ListBox>("SchemeList");
            if (list?.SelectedItem is SchemeSummary selected)
            {
                Close(selected.FileName);
            }
        }

        private void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close((string?)null);
            }
            else if (e.Key == Key.Enter && !ReferenceEquals(e.Source, this.FindControl<Button>("ConfirmButton")))
            {
                e.Handled = true;
                ConfirmSelection();
            }
        }
    }
}
