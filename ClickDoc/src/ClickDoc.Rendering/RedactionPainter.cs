using ClickDoc.Core.Models;
using SkiaSharp;

namespace ClickDoc.Rendering;

/// <summary>
/// 打码执行器 —— 架构红线 R-2 的落地点。
///
/// **这里做的是不可逆的像素销毁，不是叠加一层遮罩。**
/// 三种模式都遵循同一原则：先把区域降采样到远低于可读阈值，再放大回原尺寸，
/// 原始高频信息在降采样那一步就被物理丢弃了，任何后处理都无法还原。
///
/// 纯高斯模糊在数学上存在（病态的）反卷积可能，因此 <see cref="RedactionKind.Blur"/>
/// 也强制先经过一次降采样，再叠加高斯，双保险。
/// </summary>
public static class RedactionPainter
{
    /// <summary>强度下限。低于这个值信息可能仍可辨认，因此无条件抬高。</summary>
    public const int MinIntensity = 10;

    /// <summary>强度上限，防止手改 json 传入荒谬值导致除零。</summary>
    public const int MaxIntensity = 120;

    /// <summary>
    /// 就地销毁 <paramref name="bitmap"/> 上 <paramref name="redaction"/> 覆盖的像素。
    /// </summary>
    /// <param name="bitmap">会被**直接修改**的位图。</param>
    /// <param name="redaction">打码定义，Rect 为该位图自身的像素坐标。</param>
    /// <param name="solidColor">Solid 模式的填充色。</param>
    /// <returns>true 表示确实销毁了像素；false 表示矩形与图像无交集，什么都没做。</returns>
    public static bool BurnIn(SKBitmap bitmap, Redaction redaction, SKColor solidColor)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(redaction);

        var full = new RectI(0, 0, bitmap.Width, bitmap.Height);
        RectI area = redaction.Rect.Intersect(full);
        if (area.IsEmpty)
        {
            return false;
        }

        int intensity = Math.Clamp(redaction.Intensity, MinIntensity, MaxIntensity);

        switch (redaction.Kind)
        {
            case RedactionKind.Solid:
                FillSolid(bitmap, area, solidColor);
                return true;

            case RedactionKind.Pixelate:
                Downsample(bitmap, area, intensity, SKFilterQuality.None, blurSigma: 0f);
                return true;

            case RedactionKind.Blur:
            default:
                // 先降采样销毁信息，再高斯抹平块状边缘，视觉上是"模糊"，物理上不可逆
                Downsample(bitmap, area, intensity, SKFilterQuality.Medium, blurSigma: intensity / 2.5f);
                return true;
        }
    }

    /// <summary>
    /// 批量销毁。<paramref name="burnAll"/> 为 true 时（导出路径）无条件销毁全部；
    /// 为 false 时（编辑器预览）只销毁 <see cref="Redaction.Permanent"/> 的。
    /// </summary>
    /// <param name="offset">从整图坐标平移到当前位图坐标的偏移（通常是裁剪框左上角）。</param>
    public static int BurnAll(
        SKBitmap bitmap,
        IEnumerable<Redaction> redactions,
        bool burnAll,
        PointI offset,
        SKColor solidColor)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (redactions is null)
        {
            return 0;
        }

        int applied = 0;
        foreach (Redaction r in redactions)
        {
            if (r is null)
            {
                continue;
            }

            if (!burnAll && !r.Permanent)
            {
                continue;
            }

            // 平移到当前位图坐标系，Clone 一份避免改动调用方的模型对象
            var shifted = new Redaction
            {
                Id = r.Id,
                Kind = r.Kind,
                Rect = r.Rect.Offset(-offset.X, -offset.Y),
                Permanent = r.Permanent,
                Intensity = r.Intensity,
                IsSystemGenerated = r.IsSystemGenerated,
            };

            if (BurnIn(bitmap, shifted, solidColor))
            {
                applied++;
            }
        }

        return applied;
    }

    // ============================================================
    //  内部实现
    // ============================================================

    private static void FillSolid(SKBitmap bitmap, RectI area, SKColor color)
    {
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint
        {
            Color = color,
            Style = SKPaintStyle.Fill,
            IsAntialias = false,
            BlendMode = SKBlendMode.Src,
        };

        canvas.DrawRect(SkiaImageIo.ToSkRect(area), paint);
    }

    /// <summary>
    /// 降采样 → 放大回原尺寸 → （可选）高斯 → 以 Src 混合模式覆盖回原位。
    /// Src 而非 SrcOver：确保目标像素被**替换**，不留任何原始 alpha 混合痕迹。
    /// </summary>
    private static void Downsample(
        SKBitmap bitmap,
        RectI area,
        int intensity,
        SKFilterQuality upscaleQuality,
        float blurSigma)
    {
        // 1) 抠出区域
        using SKBitmap region = SkiaImageIo.Crop(bitmap, area);

        // 2) 降到"块"分辨率。intensity 就是块边长（像素），至少留 1×1
        int smallW = Math.Max(1, region.Width / intensity);
        int smallH = Math.Max(1, region.Height / intensity);

        using SKBitmap small = SkiaImageIo.ResizeTo(region, smallW, smallH, SKFilterQuality.Medium);

        // 3) 放大回原尺寸。Pixelate 用 None 得到硬边方块，Blur 用 Medium 得到柔和过渡
        using SKBitmap enlarged = SkiaImageIo.ResizeTo(small, region.Width, region.Height, upscaleQuality);

        // 4) 覆盖回原图
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint
        {
            BlendMode = SKBlendMode.Src,
            FilterQuality = upscaleQuality,
            IsAntialias = false,
        };

        if (blurSigma > 0.1f)
        {
            paint.ImageFilter = SKImageFilter.CreateBlur(blurSigma, blurSigma, SKShaderTileMode.Clamp);
        }

        // 高斯滤镜会向外扩散，必须裁剪到目标矩形内，避免污染相邻像素
        canvas.Save();
        canvas.ClipRect(SkiaImageIo.ToSkRect(area));
        canvas.DrawBitmap(enlarged, SkiaImageIo.ToSkRect(area), paint);
        canvas.Restore();

        paint.ImageFilter?.Dispose();
    }
}
