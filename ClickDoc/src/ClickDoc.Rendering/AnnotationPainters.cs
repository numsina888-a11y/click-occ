using ClickDoc.Core.Models;
using SkiaSharp;

namespace ClickDoc.Rendering;

/// <summary>
/// 八种标注的绘制实现。
///
/// 输入坐标是**整图图像坐标**，绘制前统一减去 <c>offset</c>（裁剪框左上角）转到画布坐标。
/// 所有绘制都发生在缩放**之前**，因此线宽/字号用的是原图像素单位，
/// 缩放后视觉比例自动保持一致。
/// </summary>
public static class AnnotationPainters
{
    /// <summary>按 ZIndex 升序绘制一组标注。</summary>
    public static void PaintAll(
        SKCanvas canvas,
        IEnumerable<Annotation> annotations,
        RenderTheme theme,
        PointI offset,
        float unit)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(theme);
        if (annotations is null)
        {
            return;
        }

        var ordered = new List<Annotation>(annotations);
        ordered.RemoveAll(a => a is null);
        ordered.Sort(static (a, b) => a.ZIndex.CompareTo(b.ZIndex));

        foreach (Annotation a in ordered)
        {
            Paint(canvas, a, theme, offset, unit);
        }
    }

    public static void Paint(
        SKCanvas canvas,
        Annotation annotation,
        RenderTheme theme,
        PointI offset,
        float unit)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(annotation);
        ArgumentNullException.ThrowIfNull(theme);

        SKColor color = theme.ColorOf(annotation);
        SKRect rect = Shift(annotation.Rect, offset);
        SKPoint from = Shift(annotation.From, offset);
        SKPoint to = Shift(annotation.To, offset);

        switch (annotation.Kind)
        {
            case AnnotationKind.Badge:
                PaintBadge(canvas, annotation, theme, rect, color, unit);
                break;

            case AnnotationKind.Highlight:
                PaintHighlight(canvas, annotation, theme, rect, color, unit);
                break;

            case AnnotationKind.Arrow:
                PaintArrow(canvas, annotation, theme, from, to, color, unit);
                break;

            case AnnotationKind.Rect:
                PaintRect(canvas, annotation, theme, rect, color, unit);
                break;

            case AnnotationKind.Ellipse:
                PaintEllipse(canvas, annotation, theme, rect, color, unit);
                break;

            case AnnotationKind.Line:
                PaintLine(canvas, annotation, theme, from, to, color, unit);
                break;

            case AnnotationKind.Text:
                PaintText(canvas, annotation, theme, rect, color, unit);
                break;

            case AnnotationKind.Pen:
                PaintPen(canvas, annotation, theme, offset, color, unit);
                break;

            case AnnotationKind.Callout:
                PaintCallout(canvas, annotation, theme, rect, from, color, unit);
                break;

            case AnnotationKind.Marker:
            default:
                PaintMarker(canvas, annotation, theme, rect, color, unit);
                break;
        }
    }

    // ============================================================
    //  各类型实现
    // ============================================================

    /// <summary>序号徽章：实心底 + 白字 + 轻投影，支持圆形 / 圆角方 / 胶囊三种造型。</summary>
    private static void PaintBadge(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKColor color, float unit)
    {
        string text = string.IsNullOrWhiteSpace(a.Text) ? "1" : a.Text!;

        float size = rect.Width > 1f ? rect.Width : theme.BadgeSize * unit;
        float height = rect.Height > 1f ? rect.Height : size;

        // 胶囊要按文字长度加宽（两位数以上序号不能被挤压）
        float fontSize = Math.Max(8f, size * theme.BadgeFontRatio);
        using var textPaint = new SKPaint
        {
            Color = theme.BadgeForeground,
            IsAntialias = true,
            TextSize = fontSize,
            Typeface = theme.Bold,
            TextAlign = SKTextAlign.Center,
            SubpixelText = true,
        };

        float textWidth = textPaint.MeasureText(text);
        float width = theme.BadgeStyle == BadgeStyle.Pill
            ? Math.Max(size, textWidth + (fontSize * 1.2f))
            : size;

        var shape = SKRect.Create(rect.Left, rect.Top, width, height);

        // 投影
        using (var shadow = new SKPaint
        {
            Color = theme.ShadowColor,
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            ImageFilter = SKImageFilter.CreateDropShadowOnly(
                0f, 1.5f * unit, 2f * unit, 2f * unit, theme.ShadowColor),
        })
        {
            DrawBadgeShape(canvas, shape, theme.BadgeStyle, shadow);
            shadow.ImageFilter?.Dispose();
        }

        // 实心底
        using (var fill = new SKPaint { Color = color, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            DrawBadgeShape(canvas, shape, theme.BadgeStyle, fill);
        }

        // 白色描边，保证在深色截图上也有分界
        using (var ring = new SKPaint
        {
            Color = SKColors.White.WithAlpha(210),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, unit),
        })
        {
            DrawBadgeShape(canvas, shape, theme.BadgeStyle, ring);
        }

        // 文字基线：中心 + 半个 cap height
        SKFontMetrics metrics = textPaint.FontMetrics;
        float baseline = shape.MidY - ((metrics.Ascent + metrics.Descent) / 2f);
        canvas.DrawText(text, shape.MidX, baseline, textPaint);
    }

    private static void DrawBadgeShape(SKCanvas canvas, SKRect rect, BadgeStyle style, SKPaint paint)
    {
        switch (style)
        {
            case BadgeStyle.RoundedSquare:
                canvas.DrawRoundRect(rect, rect.Width * 0.28f, rect.Height * 0.28f, paint);
                break;

            case BadgeStyle.Pill:
                canvas.DrawRoundRect(rect, rect.Height / 2f, rect.Height / 2f, paint);
                break;

            case BadgeStyle.Circle:
            default:
                canvas.DrawOval(rect, paint);
                break;
        }
    }

    /// <summary>元素高亮：外发光 + 清晰圆角描边。这是"这里点了一下"的主视觉。</summary>
    private static void PaintHighlight(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKColor color, float unit)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        float stroke = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.HighlightStroke) * unit;
        float radius = theme.HighlightCornerRadius * unit;

        // 外发光
        using (var glow = new SKPaint
        {
            Color = color.WithAlpha(theme.AccentGlow.Alpha),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke * 2.4f,
            ImageFilter = SKImageFilter.CreateBlur(theme.GlowSigma * unit, theme.GlowSigma * unit),
        })
        {
            canvas.DrawRoundRect(rect, radius, radius, glow);
            glow.ImageFilter?.Dispose();
        }

        // 主描边
        using (var line = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke,
        })
        {
            canvas.DrawRoundRect(rect, radius, radius, line);
        }
    }

    /// <summary>箭头：主干 + 实心三角箭头，末端带白色描边提高对比。</summary>
    private static void PaintArrow(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKPoint from, SKPoint to, SKColor color, float unit)
    {
        float dx = to.X - from.X;
        float dy = to.Y - from.Y;
        float length = (float)Math.Sqrt((dx * dx) + (dy * dy));
        if (length < 1f)
        {
            return;
        }

        float stroke = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.ArrowStroke) * unit;
        float head = Math.Min(theme.ArrowHeadLength * unit, length * 0.45f);

        float ux = dx / length;
        float uy = dy / length;

        // 主干缩短一个箭头长度，避免被三角覆盖后显得过粗
        var shaftEnd = new SKPoint(to.X - (ux * head * 0.8f), to.Y - (uy * head * 0.8f));

        using (var outline = new SKPaint
        {
            Color = SKColors.White.WithAlpha(190),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke + (2f * unit),
            StrokeCap = SKStrokeCap.Round,
        })
        {
            canvas.DrawLine(from, shaftEnd, outline);
        }

        using (var shaft = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke,
            StrokeCap = SKStrokeCap.Round,
        })
        {
            canvas.DrawLine(from, shaftEnd, shaft);
        }

        // 三角箭头
        float halfWidth = head * 0.42f;
        var left = new SKPoint(to.X - (ux * head) - (uy * halfWidth), to.Y - (uy * head) + (ux * halfWidth));
        var right = new SKPoint(to.X - (ux * head) + (uy * halfWidth), to.Y - (uy * head) - (ux * halfWidth));

        using var path = new SKPath();
        path.MoveTo(to);
        path.LineTo(left);
        path.LineTo(right);
        path.Close();

        using (var headOutline = new SKPaint
        {
            Color = SKColors.White.WithAlpha(190),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 2f * unit,
            StrokeJoin = SKStrokeJoin.Round,
        })
        {
            canvas.DrawPath(path, headOutline);
        }

        using (var headFill = new SKPaint { Color = color, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            canvas.DrawPath(path, headFill);
        }
    }

    private static void PaintRect(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKColor color, float unit)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        // 半透明高亮填充（"高亮"工具）
        if (a.Filled)
        {
            byte alpha = (byte)Math.Clamp((int)(a.FillOpacity * 255d), 0, 255);
            using (var fill = new SKPaint
            {
                Color = color.WithAlpha(alpha),
                IsAntialias = true,
                Style = SKPaintStyle.Fill,
            })
            {
                canvas.DrawRect(rect, fill);
            }
        }

        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.ShapeStroke) * unit,
        };

        canvas.DrawRect(rect, paint);
    }

    /// <summary>自由画笔：把轨迹点连成平滑折线。轨迹点为 raw 图像坐标，需整体减 offset。</summary>
    private static void PaintPen(
        SKCanvas canvas, Annotation a, RenderTheme theme, PointI offset, SKColor color, float unit)
    {
        if (a.Points is not { Count: >= 2 })
        {
            return;
        }

        float stroke = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.ShapeStroke) * unit;

        using var path = new SKPath();
        path.MoveTo(a.Points[0].X - offset.X, a.Points[0].Y - offset.Y);
        for (int i = 1; i < a.Points.Count; i++)
        {
            path.LineTo(a.Points[i].X - offset.X, a.Points[i].Y - offset.Y);
        }

        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = stroke,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
        };

        canvas.DrawPath(path, paint);
    }

    /// <summary>
    /// 标注气泡（Callout）：圆角文本框 + 指向锚点（From）的尾巴。
    /// 文本框样式与文字标注一致（深色底 + 白字 + 品牌色竖条），尾巴用强调色细线。
    /// </summary>
    private static void PaintCallout(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKPoint from, SKColor color, float unit)
    {
        string text = a.Text ?? string.Empty;
        float fontSize = (float)(a.FontSize > 0d ? a.FontSize : theme.DefaultFontSize) * unit;
        using var textPaint = new SKPaint
        {
            Color = theme.TextForeground,
            IsAntialias = true,
            TextSize = fontSize,
            Typeface = theme.Regular,
            TextAlign = SKTextAlign.Left,
            SubpixelText = true,
        };

        SKFontMetrics metrics = textPaint.FontMetrics;
        float lineHeight = metrics.Descent - metrics.Ascent;
        float padding = theme.TextPadding * unit;

        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.None);
        float maxWidth = 0f;
        foreach (string line in lines)
        {
            maxWidth = Math.Max(maxWidth, textPaint.MeasureText(line));
        }

        float boxW = Math.Max(rect.Width, maxWidth + (padding * 2f));
        float boxH = Math.Max(rect.Height, (lineHeight * lines.Length) + (padding * 2f));
        var box = SKRect.Create(rect.Left, rect.Top, boxW, boxH);

        // 1) 文本框底
        using (var bg = new SKPaint
        {
            Color = theme.TextBackground,
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
        })
        {
            canvas.DrawRoundRect(box, theme.TextCornerRadius * unit, theme.TextCornerRadius * unit, bg);
        }

        // 2) 尾巴：从文本框底边中点指向锚点 From（已平移到画布坐标）
        SKPoint anchor = from;
        SKPoint tailStart = new SKPoint(box.MidX, box.Bottom);
        using (var tail = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(2f, strokeOf(a, theme) * 0.6f * unit),
            StrokeCap = SKStrokeCap.Round,
        })
        {
            canvas.DrawLine(tailStart, anchor, tail);
        }

        // 3) 品牌色竖条（呼应文字标注）
        using (var bar = new SKPaint { Color = color, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            var barRect = SKRect.Create(box.Left, box.Top, 3f * unit, box.Height);
            canvas.DrawRoundRect(barRect, 1.5f * unit, 1.5f * unit, bar);
        }

        // 4) 文字
        float baseline = box.Top + padding - metrics.Ascent;
        foreach (string line in lines)
        {
            canvas.DrawText(line, box.Left + padding + (3f * unit), baseline, textPaint);
            baseline += lineHeight;
        }
    }

    private static float strokeOf(Annotation a, RenderTheme theme)
        => (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.ShapeStroke);

    private static void PaintEllipse(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKColor color, float unit)
    {
        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.ShapeStroke) * unit,
        };

        canvas.DrawOval(rect, paint);
    }

    private static void PaintLine(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKPoint from, SKPoint to, SKColor color, float unit)
    {
        using var paint = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : theme.ShapeStroke) * unit,
            StrokeCap = SKStrokeCap.Round,
        };

        canvas.DrawLine(from, to, paint);
    }

    /// <summary>文字标注：深色圆角底 + 白字，保证任何截图背景下都可读。</summary>
    private static void PaintText(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKColor color, float unit)
    {
        string text = a.Text ?? string.Empty;
        if (text.Length == 0)
        {
            return;
        }

        float fontSize = (float)(a.FontSize > 0d ? a.FontSize : theme.DefaultFontSize) * unit;
        using var textPaint = new SKPaint
        {
            Color = theme.TextForeground,
            IsAntialias = true,
            TextSize = fontSize,
            Typeface = theme.Regular,
            TextAlign = SKTextAlign.Left,
            SubpixelText = true,
        };

        SKFontMetrics metrics = textPaint.FontMetrics;
        float lineHeight = metrics.Descent - metrics.Ascent;
        float padding = theme.TextPadding * unit;

        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.None);

        float maxWidth = 0f;
        foreach (string line in lines)
        {
            maxWidth = Math.Max(maxWidth, textPaint.MeasureText(line));
        }

        float boxW = maxWidth + (padding * 2f);
        float boxH = (lineHeight * lines.Length) + (padding * 2f);

        float left = rect.Left;
        float top = rect.Top;
        var box = SKRect.Create(left, top, boxW, boxH);

        using (var bg = new SKPaint
        {
            Color = theme.TextBackground,
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
        })
        {
            canvas.DrawRoundRect(box, theme.TextCornerRadius * unit, theme.TextCornerRadius * unit, bg);
        }

        // 左侧品牌色竖条，呼应原型里的提示块样式
        using (var bar = new SKPaint { Color = color, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            var barRect = SKRect.Create(box.Left, box.Top, 3f * unit, box.Height);
            canvas.DrawRoundRect(barRect, 1.5f * unit, 1.5f * unit, bar);
        }

        float baseline = box.Top + padding - metrics.Ascent;
        foreach (string line in lines)
        {
            canvas.DrawText(line, box.Left + padding + (3f * unit), baseline, textPaint);
            baseline += lineHeight;
        }
    }

    /// <summary>点击标记：半透明填充圆 + 实色圆环，表示"手指落点"。</summary>
    private static void PaintMarker(
        SKCanvas canvas, Annotation a, RenderTheme theme, SKRect rect, SKColor color, float unit)
    {
        float radius = rect.Width > 1f
            ? Math.Max(rect.Width, rect.Height) / 2f
            : 18f * unit;

        SKPoint center = rect.Width > 1f
            ? new SKPoint(rect.MidX, rect.MidY)
            : new SKPoint(rect.Left, rect.Top);

        using (var fill = new SKPaint
        {
            Color = color.WithAlpha(theme.MarkerFill.Alpha),
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
        })
        {
            canvas.DrawCircle(center, radius, fill);
        }

        using (var ring = new SKPaint
        {
            Color = color,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = (float)(a.StrokeWidth > 0d ? a.StrokeWidth : 2.5d) * unit,
        })
        {
            canvas.DrawCircle(center, radius, ring);
        }

        // 中心小实点
        using (var dot = new SKPaint { Color = color, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            canvas.DrawCircle(center, Math.Max(1.5f, radius * 0.16f), dot);
        }
    }

    // ============================================================
    //  坐标平移
    // ============================================================

    private static SKRect Shift(RectI rect, PointI offset)
        => SKRect.Create(rect.X - offset.X, rect.Y - offset.Y, rect.Width, rect.Height);

    private static SKPoint Shift(PointI point, PointI offset)
        => new(point.X - offset.X, point.Y - offset.Y);
}
