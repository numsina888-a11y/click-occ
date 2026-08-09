using ClickDoc.Core.Models;

namespace ClickDoc.Core.Geometry;

/// <summary>
/// 自动裁剪框算法。全部输入输出为「图像坐标」。
/// padding = max(元素宽高 × 系数, 最小 padding)；最小 640×360；最大屏幕 70%；限窗口内。
/// </summary>
public static class CropCalculator
{
    public const int MinWidth = 640;
    public const int MinHeight = 360;
    public const int NoRectFallbackWidth = 800;
    public const int NoRectFallbackHeight = 450;
    public const double MaxScreenRatio = 0.7d;

    /// <summary>元素占窗口面积超过该比例时，退化为窗口级截图。</summary>
    public const double DegradeToWindowAreaRatio = 0.6d;

    /// <summary>
    /// 计算裁剪框。
    /// </summary>
    /// <param name="elementRect">元素矩形（图像坐标），可为 Empty。</param>
    /// <param name="clickPoint">点击点（图像坐标），元素矩形缺失时作为中心。</param>
    /// <param name="windowRect">所属窗口矩形（图像坐标），可为 Empty。</param>
    /// <param name="imageBounds">整张 raw 图的边界。</param>
    /// <param name="settings">裁剪相关设置。</param>
    public static RectI Calculate(
        RectI elementRect,
        PointI clickPoint,
        RectI windowRect,
        RectI imageBounds,
        CaptureSettings? settings = null)
    {
        var s = settings ?? new CaptureSettings();

        if (imageBounds.IsEmpty)
        {
            return RectI.Empty;
        }

        int maxW = Math.Max(MinWidth, (int)Math.Round(imageBounds.Width * MaxScreenRatio));
        int maxH = Math.Max(MinHeight, (int)Math.Round(imageBounds.Height * MaxScreenRatio));

        RectI window = windowRect.IsEmpty ? imageBounds : windowRect.Intersect(imageBounds);
        if (window.IsEmpty)
        {
            window = imageBounds;
        }

        RectI baseRect;

        if (elementRect.IsEmpty)
        {
            // 无元素矩形 → 以点击点为中心取 800×450
            baseRect = RectI.FromCenter(clickPoint, NoRectFallbackWidth, NoRectFallbackHeight);
        }
        else if (!window.IsEmpty && elementRect.Area >= window.Area * DegradeToWindowAreaRatio)
        {
            // 元素本身已很大（点击整个面板）→ 退化为窗口级截图
            baseRect = window;
        }
        else
        {
            int padX = (int)Math.Round(Math.Max(elementRect.Width * s.CropPaddingFactor, s.MinPaddingPx));
            int padY = (int)Math.Round(Math.Max(elementRect.Height * s.CropPaddingFactor, s.MinPaddingPx));
            baseRect = elementRect.Inflate(padX, padY);
        }

        // 最小尺寸
        int w = Math.Max(baseRect.Width, MinWidth);
        int h = Math.Max(baseRect.Height, MinHeight);

        // 最大尺寸（不超过屏幕 70%）
        w = Math.Min(w, maxW);
        h = Math.Min(h, maxH);

        // 不超过整图
        w = Math.Min(w, imageBounds.Width);
        h = Math.Min(h, imageBounds.Height);

        // 宽高比约束
        (w, h) = ApplyAspectRatio(w, h, s.AspectRatio, imageBounds);

        PointI center = baseRect.IsEmpty ? clickPoint : baseRect.Center;
        var candidate = RectI.FromCenter(center, w, h);

        // 先尽量限制在窗口内（窗口足够大时），否则退回整图约束
        if (window.Width >= w && window.Height >= h)
        {
            candidate = candidate.ClampTo(window);
        }

        candidate = candidate.ClampTo(imageBounds);
        return candidate;
    }

    /// <summary>在不超过图像边界的前提下，把宽高调整为目标比例。</summary>
    public static (int Width, int Height) ApplyAspectRatio(
        int width, int height, CropAspectRatio ratio, RectI imageBounds)
    {
        if (ratio == CropAspectRatio.Free)
        {
            return (width, height);
        }

        double target = ratio == CropAspectRatio.Ratio16By9 ? 16d / 9d : 4d / 3d;
        double current = height <= 0 ? target : width / (double)height;

        int w = width;
        int h = height;

        if (current > target)
        {
            // 太宽 → 增高
            h = (int)Math.Round(w / target);
            if (h > imageBounds.Height)
            {
                h = imageBounds.Height;
                w = (int)Math.Round(h * target);
            }
        }
        else if (current < target)
        {
            // 太高 → 加宽
            w = (int)Math.Round(h * target);
            if (w > imageBounds.Width)
            {
                w = imageBounds.Width;
                h = (int)Math.Round(w / target);
            }
        }

        w = Math.Clamp(w, 1, imageBounds.Width);
        h = Math.Clamp(h, 1, imageBounds.Height);
        return (w, h);
    }

    /// <summary>为某一步重新计算裁剪框（编辑器"重置裁剪"用）。</summary>
    public static RectI RecalculateForStep(Step step, CaptureSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Screenshot is null)
        {
            return RectI.Empty;
        }

        var bounds = step.Screenshot.FullBounds;
        var target = step.Target;
        RectI element = target?.BoundingRect ?? RectI.Empty;
        RectI window = target?.WindowRect ?? RectI.Empty;
        PointI click = element.IsEmpty ? bounds.Center : element.Center;
        return Calculate(element, click, window, bounds, settings);
    }
}
