using System.Text;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;

namespace ClickDoc.Core.Text;

/// <summary>
/// 模板引擎：{动词}「{元素名}」{控件类型}。
/// 四级降级选词 + 方位词计算全部在这里，保证描述风格全局一致。
/// </summary>
public sealed class DescriptionGenerator : IDescriptionGenerator
{
    public string Generate(CapturedAction action, StepTarget target, DescriptionTemplate template)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(template);

        return action.Type switch
        {
            StepType.Scroll => RenderScroll(action, template),
            StepType.Hotkey => Render(template.HotkeyPattern, action, target),
            StepType.WindowSwitch => Render(template.WindowSwitchPattern, action, target),
            StepType.Drag => Render(template.DragPattern, action, target),
            StepType.Type => RenderTyping(action, target, template),
            _ => RenderPointer(action, target, template),
        };
    }

    private static string RenderTyping(CapturedAction action, StepTarget target, DescriptionTemplate template)
    {
        // IsPassword → 固定安全文案，永不出现明文
        if (target.IsPassword)
        {
            return template.PasswordPattern;
        }

        if (!target.HasName)
        {
            return RenderFallbackOrPlaceholder(action, target, template);
        }

        return Render(template.TypePattern, action, target);
    }

    private static string RenderScroll(CapturedAction action, DescriptionTemplate template)
    {
        string direction = action.ScrollDelta >= 0 ? "上方" : "下方";
        return template.ScrollPattern.Replace("{方向}", direction, StringComparison.Ordinal);
    }

    private static string RenderPointer(CapturedAction action, StepTarget target, DescriptionTemplate template)
    {
        // 级别 ①/② 命中：有元素名
        if (target.HasName)
        {
            return Render(template.Pattern, action, target);
        }

        return RenderFallbackOrPlaceholder(action, target, template);
    }

    private static string RenderFallbackOrPlaceholder(
        CapturedAction action, StepTarget target, DescriptionTemplate template)
    {
        // 级别 ③：结构化兜底（窗口标题 + 控件类型 + 方位）
        bool hasStructure = !string.IsNullOrWhiteSpace(target.WindowTitle)
            || !string.IsNullOrWhiteSpace(target.LocalizedControlType)
            || !string.IsNullOrWhiteSpace(target.ControlType);

        if (hasStructure && target.ResolvedBy != ResolvedBy.Manual)
        {
            return Render(template.FallbackPattern, action, target);
        }

        // 级别 ④：占位
        return Render(template.PlaceholderPattern, action, target);
    }

    private static string Render(string pattern, CapturedAction action, StepTarget target)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(pattern);
        sb.Replace("{动词}", Verb(action.Type, target));
        sb.Replace("{元素名}", target.Name ?? string.Empty);
        sb.Replace("{控件类型}", ControlTypeText(target));
        sb.Replace("{窗口标题}", string.IsNullOrWhiteSpace(target.WindowTitle) ? "当前窗口" : target.WindowTitle!);
        sb.Replace("{进程名}", target.ProcessName ?? string.Empty);
        sb.Replace("{方位}", Orientation(action.Point, target));
        sb.Replace("{按键}", action.TypedHint ?? string.Empty);
        sb.Replace("{父级}", AncestorText(target));

        string text = sb.ToString();
        return Tidy(text);
    }

    /// <summary>动词选择：受控件类型影响（CheckBox → 勾选）。</summary>
    public static string Verb(StepType type, StepTarget target)
    {
        string? ct = target.ControlType;
        if (type is StepType.Click && !string.IsNullOrEmpty(ct))
        {
            if (ct.Equals("CheckBox", StringComparison.OrdinalIgnoreCase))
            {
                return "勾选";
            }

            if (ct.Equals("RadioButton", StringComparison.OrdinalIgnoreCase))
            {
                return "选择";
            }

            if (ct.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase))
            {
                return "点击";
            }

            if (ct.Equals("TreeItem", StringComparison.OrdinalIgnoreCase))
            {
                return "展开";
            }
        }

        return type switch
        {
            StepType.Click => "点击",
            StepType.RightClick => "右键点击",
            StepType.DoubleClick => "双击",
            StepType.Type => "输入",
            StepType.Scroll => "滚动",
            StepType.Hotkey => "按下",
            StepType.Drag => "拖动",
            StepType.WindowSwitch => "切换到",
            StepType.Text => string.Empty,
            StepType.Callout => string.Empty,
            _ => "操作",
        };
    }

    /// <summary>
    /// 控件类型文本：优先本地化名；ListItem / Text 等"说了反而啰嗦"的类型返回空串。
    /// </summary>
    public static string ControlTypeText(StepTarget target)
    {
        string? ct = target.ControlType;
        if (!string.IsNullOrWhiteSpace(ct))
        {
            // PRD 示例：双击 Name="config.json" ControlType=ListItem → 双击「config.json」（不带类型）
            if (ct.Equals("ListItem", StringComparison.OrdinalIgnoreCase)
                || ct.Equals("TreeItem", StringComparison.OrdinalIgnoreCase)
                || ct.Equals("DataItem", StringComparison.OrdinalIgnoreCase)
                || ct.Equals("Text", StringComparison.OrdinalIgnoreCase)
                || ct.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase)
                || ct.Equals("CheckBox", StringComparison.OrdinalIgnoreCase)
                || ct.Equals("RadioButton", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }
        }

        if (!string.IsNullOrWhiteSpace(target.LocalizedControlType))
        {
            return target.LocalizedControlType!;
        }

        if (string.IsNullOrWhiteSpace(ct))
        {
            return string.Empty;
        }

        return LocalizeControlType(ct!);
    }

    public static string LocalizeControlType(string controlType) => controlType.ToLowerInvariant() switch
    {
        "button" => "按钮",
        "edit" => "输入框",
        "checkbox" => "复选框",
        "radiobutton" => "单选框",
        "combobox" => "下拉框",
        "menuitem" => "菜单项",
        "menu" => "菜单",
        "tabitem" => "标签页",
        "listitem" => "列表项",
        "treeitem" => "树节点",
        "hyperlink" => "链接",
        "image" => "图片",
        "text" => "文本",
        "slider" => "滑块",
        "spinner" => "微调框",
        "document" => "文档区",
        "pane" => "面板",
        "window" => "窗口",
        "toolbar" => "工具栏",
        "table" => "表格",
        "datagrid" => "数据表",
        "custom" => "控件",
        _ => "控件",
    };

    /// <summary>
    /// 方位词：点击点相对所属窗口的九宫格位置。窗口矩形缺失时返回空串。
    /// </summary>
    public static string Orientation(PointI screenPoint, StepTarget target)
    {
        RectI win = target.WindowRect.IsEmpty ? target.BoundingRect : target.WindowRect;
        if (win.IsEmpty)
        {
            return string.Empty;
        }

        // 元素矩形存在时以元素中心为参考点，更贴近用户直觉
        PointI p = target.BoundingRect.IsEmpty ? screenPoint : target.BoundingRect.Center;

        double rx = (p.X - win.X) / (double)Math.Max(1, win.Width);
        double ry = (p.Y - win.Y) / (double)Math.Max(1, win.Height);

        string v = ry switch
        {
            < 0.33d => "顶部",
            > 0.67d => "底部",
            _ => "中部",
        };
        string h = rx switch
        {
            < 0.33d => "左侧",
            > 0.67d => "右侧",
            _ => "中间",
        };

        if (v == "顶部" && h == "左侧")
        {
            return "左上角";
        }

        if (v == "顶部" && h == "右侧")
        {
            return "右上角";
        }

        if (v == "底部" && h == "左侧")
        {
            return "左下角";
        }

        if (v == "底部" && h == "右侧")
        {
            return "右下角";
        }

        if (v == "中部" && h == "中间")
        {
            return "中央";
        }

        return v == "中部" ? h : v;
    }

    private static string AncestorText(StepTarget target)
    {
        if (target.AncestorNames.Count == 0)
        {
            return string.Empty;
        }

        string nearest = target.AncestorNames[0];
        return string.IsNullOrWhiteSpace(nearest) ? string.Empty : $"在『{nearest}』中";
    }

    /// <summary>清理模板替换后的空括号、空书名号与多余空格。</summary>
    private static string Tidy(string text)
    {
        string t = text
            .Replace("「」", string.Empty, StringComparison.Ordinal)
            .Replace("『』", string.Empty, StringComparison.Ordinal)
            .Replace("（）", string.Empty, StringComparison.Ordinal)
            .Replace("()", string.Empty, StringComparison.Ordinal);

        while (t.Contains("  ", StringComparison.Ordinal))
        {
            t = t.Replace("  ", " ", StringComparison.Ordinal);
        }

        return t.Trim();
    }
}
