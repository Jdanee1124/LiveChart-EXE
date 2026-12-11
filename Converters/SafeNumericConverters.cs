using System;
using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace LineChart.Converters
{
    /// <summary>
    /// 工业级安全浮点数双向绑定转换器（彻底消灭 FormatException 与红框报错码）
    /// 核心防呆：
    /// 1. 当操作工在界面删除、清空或正在输入小数点（如 ""、"-"、"15."）时，
    ///    返回 BindingOperations.DoNothing，绝不抛出任何异常，彻底阻断 DataValidationErrors 红色报错弹窗；
    /// 2. 当输入完整有效数值时，原子化解析为 double 并提交写入 ViewModel。
    /// </summary>
    public class SafeDoubleConverter : IValueConverter
    {
        public static readonly SafeDoubleConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is double d)
            {
                return d.ToString("0.###", CultureInfo.InvariantCulture);
            }
            if (value is float f)
            {
                return f.ToString("0.###", CultureInfo.InvariantCulture);
            }
            return value?.ToString() ?? "0";
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string? str = value?.ToString()?.Trim();
            
            // 操作工清空文本框或正在清退字符时，暂不向 ViewModel 提交，保持原值，不抛异常
            if (string.IsNullOrWhiteSpace(str))
            {
                return BindingOperations.DoNothing;
            }

            // 支持中英两种文化下的小数点解析
            if (double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ||
                double.TryParse(str, NumberStyles.Float, CultureInfo.CurrentCulture, out result))
            {
                return result;
            }

            // 若输入了非法字符（如字母、符号），静默吞掉，不报错、不污染后台
            return BindingOperations.DoNothing;
        }
    }

    /// <summary>
    /// 工业级安全整型双向绑定转换器（用于端口号、波特率等整数输入防呆）
    /// </summary>
    public class SafeIntConverter : IValueConverter
    {
        public static readonly SafeIntConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return value?.ToString() ?? "0";
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string? str = value?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(str))
            {
                return BindingOperations.DoNothing;
            }

            if (int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            {
                return result;
            }

            return BindingOperations.DoNothing;
        }
    }
}
