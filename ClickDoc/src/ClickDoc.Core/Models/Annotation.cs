using System.Text.Json.Serialization;

namespace ClickDoc.Core.Models;

public enum AnnotationKind
{
    Badge,
    Highlight,
    Arrow,
    Rect,
    Ellipse,
    Line,
    Text,
    Marker,
    Pen,
    Callout,
}

public enum RedactionKind
{
    Blur,
    Pixelate,
    Solid,
}

public enum RiskKind
{
    Phone,
    IdCard,
    BankCard,
    Email,
    Custom,
}

/// <summary>
/// 标注图层。以图层形式存储、不烧录进原图，因此永远可调整、可关闭（红线 R-3）。
/// 所有坐标均为「图像坐标」（raw 全屏 PNG 的像素坐标系）。
/// </summary>
public sealed class Annotation
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public AnnotationKind Kind { get; set; } = AnnotationKind.Highlight;

    public RectI Rect { get; set; } = RectI.Empty;

    public PointI From { get; set; } = PointI.Empty;

    public PointI To { get; set; } = PointI.Empty;

    public string? Text { get; set; }

    /// <summary>#RRGGBB 大写。null 表示使用主题强调色。</summary>
    public string? Color { get; set; }

    public double StrokeWidth { get; set; } = 2d;

    public double FontSize { get; set; } = 16d;

    public int ZIndex { get; set; }

    /// <summary>自由画笔（Pen）的轨迹点，raw 图像坐标。其它类型忽略。</summary>
    public List<PointI> Points { get; set; } = new();

    /// <summary>半透明高亮填充（"高亮"工具）。仅对 Rect 生效，true 时填充而非仅描边。</summary>
    public bool Filled { get; set; }

    /// <summary>填充不透明度 0–1，默认 0.35。</summary>
    public double FillOpacity { get; set; } = 0.35d;

    public Annotation Clone() => new()
    {
        Id = Guid.NewGuid(),
        Kind = Kind,
        Rect = Rect,
        From = From,
        To = To,
        Text = Text,
        Color = Color,
        StrokeWidth = StrokeWidth,
        FontSize = FontSize,
        ZIndex = ZIndex,
        Points = new List<PointI>(Points),
        Filled = Filled,
        FillOpacity = FillOpacity,
    };

    public static Annotation Badge(RectI targetRect, int number, int zIndex = 100)
    {
        // 徽章放在元素矩形左上角外侧
        const int size = 30;
        var rect = new RectI(targetRect.X - (size / 2) - 2, targetRect.Y - (size / 2) - 2, size, size);
        return new Annotation
        {
            Kind = AnnotationKind.Badge,
            Rect = rect,
            Text = number.ToString(),
            ZIndex = zIndex,
        };
    }

    public static Annotation Highlight(RectI targetRect, int zIndex = 10) => new()
    {
        Kind = AnnotationKind.Highlight,
        Rect = targetRect,
        StrokeWidth = 2d,
        ZIndex = zIndex,
    };
}

/// <summary>
/// 打码区域。<see cref="Permanent"/> 为 true 时编辑器预览也会销毁像素；
/// 导出时（BurnAllRedactions=true）无条件全部销毁 —— 红线 R-2。
/// </summary>
public sealed class Redaction
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public RedactionKind Kind { get; set; } = RedactionKind.Blur;

    public RectI Rect { get; set; } = RectI.Empty;

    /// <summary>密码框自动打码默认 true；true 的打码在 UI 上不可删除，只能调整范围。</summary>
    public bool Permanent { get; set; } = true;

    /// <summary>模糊 sigma / 像素化块大小。默认 18，最小 10（保证信息真正丢失）。</summary>
    public int Intensity { get; set; } = 18;

    /// <summary>由 IsPassword 自动生成的打码，UI 上不允许删除。</summary>
    public bool IsSystemGenerated { get; set; }

    public Redaction Clone() => new()
    {
        Id = Guid.NewGuid(),
        Kind = Kind,
        Rect = Rect,
        Permanent = Permanent,
        Intensity = Intensity,
        IsSystemGenerated = IsSystemGenerated,
    };

    public static Redaction ForPasswordField(RectI rect) => new()
    {
        Kind = RedactionKind.Blur,
        Rect = rect,
        Permanent = true,
        Intensity = 24,
        IsSystemGenerated = true,
    };
}

/// <summary>正则扫描到的敏感信息提示。仅提示，不自动打码（除密码框外）。</summary>
public sealed class RiskHint
{
    public RiskKind Kind { get; set; } = RiskKind.Custom;

    /// <summary>脱敏样本，例如 138****1234。禁止写入完整敏感串。</summary>
    public string Sample { get; set; } = string.Empty;

    public RectI Rect { get; set; } = RectI.Empty;

    public bool Acknowledged { get; set; }

    [JsonIgnore]
    public string DisplayName => Kind switch
    {
        RiskKind.Phone => "手机号",
        RiskKind.IdCard => "身份证号",
        RiskKind.BankCard => "银行卡号",
        RiskKind.Email => "邮箱地址",
        _ => "敏感信息",
    };
}
