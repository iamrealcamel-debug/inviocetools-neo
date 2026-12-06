// Infrastructure/Converters.cs —— 按功能从合并文件 Ui.cs 拆分而来。
// ==================== Converters.cs ====================
namespace InvoiceTool.Infrastructure
{
    using System.Globalization;
    using System.Windows;
    using System.Windows.Data;

/// <summary>true → Collapsed，false → Visible。</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Visibility.Visible;
}
}

