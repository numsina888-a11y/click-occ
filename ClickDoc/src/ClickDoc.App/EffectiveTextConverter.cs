using System.Globalization;
using System.Windows.Data;
using ClickDoc.Core.Models;

namespace ClickDoc.App.Views;

/// <summary>
/// 把 Step 的 UserText / GeneratedText 合并为最终展示文本（与 <see cref="Step.EffectiveText"/> 语义一致），
/// 供步骤列表在 XAML 里直接绑定两个源属性。
/// </summary>
public sealed class EffectiveTextConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type? targetType, object? parameter, CultureInfo? culture)
    {
        string? user = values.Length > 0 ? values[0] as string : null;
        string? generated = values.Length > 1 ? values[1] as string : null;

        if (!string.IsNullOrWhiteSpace(user))
        {
            return user!;
        }

        return string.IsNullOrWhiteSpace(generated) ? "(未生成描述)" : generated!;
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo? culture)
        => new object[] { System.Windows.DependencyProperty.UnsetValue, System.Windows.DependencyProperty.UnsetValue };
}
