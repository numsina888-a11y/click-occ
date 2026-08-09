using ClickDoc.Core.Models;
using SkiaSharp;

namespace ClickDoc.Rendering;

/// <summary>
/// 渲染主题。品牌视觉的唯一常量来源，可被 <see cref="GuideTheme"/> 覆盖。
///
/// 所有尺寸都是「1× 基准值」，实际绘制时乘以 <see cref="UnitFor"/> 得到的系数，
/// 保证 4K / 150% 缩放下的描边和字号看起来一致。
/// </summary>
public sealed class RenderTheme
{
    /// <summary>品牌橙。与原型 clickdoc-editor.html 中的 --accent 完全一致。</summary>
    public const string DefaultAccent = "#E8590C";

    /// <summary>letterbox / 纯色打码的深色底。</summary>
    public const string DefaultInk = "#1F2430";

    private static readonly string[] PreferredFonts =
    {
        "Microsoft YaHei UI",
        "Microsoft YaHei",
        "微软雅黑",
        "Segoe UI",
        "Arial",
    };

    private static SKTypeface? _cachedRegular;
    private static SKTypeface? _cachedBold;
    private static readonly object FontGate = new();

    // ---------- 颜色 ----------

    public SKColor Accent { get; init; } = SKColor.Parse(DefaultAccent);

    /// <summary>高亮框的柔光颜色（Accent 的半透明版）。</summary>
    public SKColor AccentGlow { get; init; } = SKColor.Parse(DefaultAccent).WithAlpha(90);

    /// <summary>点击涟漪 / Marker 的填充色。</summary>
    public SKColor MarkerFill { get; init; } = SKColor.Parse(DefaultAccent).WithAlpha(56);

    public SKColor BadgeForeground { get; init; } = SKColors.White;

    public SKColor TextForeground { get; init; } = SKColors.White;

    public SKColor TextBackground { get; init; } = SKColor.Parse(DefaultInk).WithAlpha(225);

    public SKColor Ink { get; init; } = SKColor.Parse(DefaultInk);

    public SKColor ShadowColor { get; init; } = new(0, 0, 0, 70);

    // ---------- 尺寸（1× 基准）----------

    public BadgeStyle BadgeStyle { get; init; } = BadgeStyle.Circle;

    public float BadgeSize { get; init; } = 30f;

    /// <summary>徽章字号 = BadgeSize × 该比例。</summary>
    public float BadgeFontRatio { get; init; } = 0.56f;

    public float HighlightStroke { get; init; } = 3f;

    public float HighlightCornerRadius { get; init; } = 6f;

    /// <summary>高亮框外发光的高斯 sigma。</summary>
    public float GlowSigma { get; init; } = 7f;

    public float ArrowStroke { get; init; } = 4f;

    public float ArrowHeadLength { get; init; } = 22f;

    public float ShapeStroke { get; init; } = 3f;

    public float DefaultFontSize { get; init; } = 18f;

    public float TextPadding { get; init; } = 10f;

    public float TextCornerRadius { get; init; } = 6f;

    public string FontFamily { get; init; } = "Microsoft YaHei";

    // ---------- 构造 ----------

    public static RenderTheme Default => new();

    /// <summary>
    /// 从指南主题构造。<paramref name="accentOverride"/> 优先级最高（导出面板可临时改色）。
    /// </summary>
    public static RenderTheme FromGuide(GuideTheme? guideTheme, string? accentOverride = null)
    {
        string accentText = !string.IsNullOrWhiteSpace(accentOverride)
            ? accentOverride!
            : !string.IsNullOrWhiteSpace(guideTheme?.AccentColor)
                ? guideTheme!.AccentColor
                : DefaultAccent;

        SKColor accent = ParseColor(accentText, SKColor.Parse(DefaultAccent));

        return new RenderTheme
        {
            Accent = accent,
            AccentGlow = accent.WithAlpha(90),
            MarkerFill = accent.WithAlpha(56),
            BadgeStyle = guideTheme?.BadgeStyle ?? BadgeStyle.Circle,
        };
    }

    /// <summary>
    /// 由 <see cref="StepRenderOptions"/> 构造：强调色来自导出选项，徽章样式来自选项。
    /// </summary>
    public static RenderTheme FromOptions(GuideTheme? guideTheme, string? accentColor, BadgeStyle badgeStyle)
    {
        RenderTheme baseTheme = FromGuide(guideTheme, accentColor);
        return new RenderTheme
        {
            Accent = baseTheme.Accent,
            AccentGlow = baseTheme.AccentGlow,
            MarkerFill = baseTheme.MarkerFill,
            BadgeStyle = badgeStyle,
        };
    }

    /// <summary>
    /// 绘制单位。以 96 DPI 为 1×，同时对超大截图做温和放大，
    /// 保证 4K 截图缩到 1280 宽后标注依然清晰可见。
    /// </summary>
    public static float UnitFor(double dpiScale, int imageWidth)
    {
        float byDpi = (float)Math.Clamp(dpiScale <= 0d ? 1d : dpiScale, 1d, 3d);
        float byWidth = imageWidth <= 0 ? 1f : Math.Clamp(imageWidth / 1920f, 1f, 2.5f);
        return Math.Max(byDpi, byWidth);
    }

    public static SKColor ParseColor(string? text, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        return SKColor.TryParse(text, out SKColor parsed) ? parsed : fallback;
    }

    /// <summary>标注自带颜色优先，否则用主题强调色。</summary>
    public SKColor ColorOf(Annotation annotation)
        => annotation is null ? Accent : ParseColor(annotation.Color, Accent);

    // ---------- 字体 ----------

    public SKTypeface Regular => ResolveTypeface(bold: false);

    public SKTypeface Bold => ResolveTypeface(bold: true);

    private SKTypeface ResolveTypeface(bool bold)
    {
        lock (FontGate)
        {
            SKTypeface? cached = bold ? _cachedBold : _cachedRegular;
            if (cached is not null)
            {
                return cached;
            }

            SKFontStyle style = bold ? SKFontStyle.Bold : SKFontStyle.Normal;

            SKTypeface? found = null;
            if (!string.IsNullOrWhiteSpace(FontFamily))
            {
                found = TryFont(FontFamily, style);
            }

            if (found is null)
            {
                foreach (string family in PreferredFonts)
                {
                    found = TryFont(family, style);
                    if (found is not null)
                    {
                        break;
                    }
                }
            }

            // 一个都没有时用 Skia 默认字体，绝不返回 null 让上层 NRE
            found ??= SKTypeface.Default;

            if (bold)
            {
                _cachedBold = found;
            }
            else
            {
                _cachedRegular = found;
            }

            return found;
        }
    }

    private static SKTypeface? TryFont(string family, SKFontStyle style)
    {
        try
        {
            SKTypeface? tf = SKTypeface.FromFamilyName(family, style);

            // FromFamilyName 找不到时可能返回默认字体，用族名比对过滤掉
            if (tf is not null &&
                string.Equals(tf.FamilyName, family, StringComparison.OrdinalIgnoreCase))
            {
                return tf;
            }

            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
