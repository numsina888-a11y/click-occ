using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using SkiaSharp;

namespace ClickDoc.Rendering;

/// <summary>
/// 标注渲染器 —— 红线 R-2 / R-3 的共同落地点。
///
/// <para><b>管线顺序固定，任何情况下都不得调整：</b></para>
/// <list type="number">
///   <item>载入 raw（只读打开，绝不回写）</item>
///   <item>按 <see cref="ScreenshotRef.CropRect"/> 裁剪</item>
///   <item><see cref="RedactionPainter"/> 销毁式打码</item>
///   <item><see cref="AnnotationPainters"/> 绘制标注图层</item>
///   <item>最后才缩放输出</item>
/// </list>
///
/// <para>
/// 缩放必须在打码之后：如果先缩放再打码，马赛克块会随插值被平滑，
/// 理论上可通过超分还原；反过来则原始高频信息在降采样时就已物理丢失。
/// </para>
///
/// <para>
/// 除 <see cref="ApplyRedactionsToRawAsync"/> 之外，本类的任何路径都不会写 raw 文件（红线 R-3）。
/// </para>
/// </summary>
public sealed class AnnotationRenderer : IAnnotationRenderer
{
    /// <summary>没有裁剪框时，占位图的兜底尺寸。</summary>
    private const int PlaceholderWidth = 1280;

    private const int PlaceholderHeight = 720;

    /// <summary>缩略图的高宽比上限（4:3），超高的截图顶部对齐裁掉。</summary>
    private const double ThumbnailAspect = 3d / 4d;

    private readonly IGuideRepository _repository;

    public AnnotationRenderer(IGuideRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));

        // 默认解析器直接走仓储，DI 之后无需额外接线；
        // 单测可以覆盖 AssetResolver 指向临时目录。
        AssetResolver = (guide, relative) => _repository.ResolveAsset(guide, relative);
    }

    /// <inheritdoc />
    public Func<Guide, string, string>? AssetResolver { get; set; }

    // ============================================================
    //  对外能力
    // ============================================================

    /// <summary>
    /// 该步骤是否具备可渲染的图像（有截图记录且 raw 文件真实存在）。
    /// 纯文字 / 提示块步骤会返回 false，导出器据此跳过配图。
    /// </summary>
    public bool CanRender(Guide guide, Step step)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(step);

        if (!step.HasScreenshot || step.Screenshot is null)
        {
            return false;
        }

        try
        {
            string path = ResolveAsset(guide, step.Screenshot.EffectiveSource());
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<byte[]> RenderStepAsync(Guide guide, Step step, StepRenderOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(options);

        // 纯 CPU + 文件 IO，丢到线程池，绝不阻塞 UI 线程
        return Task.Run(() => RenderCore(guide, step, options, ct), ct);
    }

    /// <inheritdoc />
    public Task<byte[]> RenderThumbnailAsync(Guide guide, Step step, int maxWidth, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(step);

        int width = maxWidth <= 0 ? 320 : maxWidth;

        // 缩略图会出现在库列表这种"扫一眼"的场景，隐私要求最高：
        // 无条件销毁全部打码区（BurnAllRedactions = true）。
        var options = new StepRenderOptions
        {
            TargetWidth = width,
            IncludeAnnotations = true,
            BurnAllRedactions = true,
            AccentColor = guide.Theme.AccentColor,
            BadgeStyle = guide.Theme.BadgeStyle,
            DrawCursor = false,
        };

        return Task.Run(
            () =>
            {
                byte[] full = RenderCore(guide, step, options, ct);
                ct.ThrowIfCancellationRequested();

                using SKBitmap bitmap = SkiaImageIo.Decode(full);
                int maxHeight = Math.Max(1, (int)Math.Round(width * ThumbnailAspect));
                if (bitmap.Height <= maxHeight)
                {
                    return full;
                }

                using SKBitmap cropped = SkiaImageIo.Thumbnail(bitmap, width, maxHeight);
                return SkiaImageIo.EncodePng(cropped);
            },
            ct);
    }

    /// <summary>
    /// 「永久应用打码」：把打码像素真正烧进 raw 原图，然后清空 <see cref="Step.Redactions"/>。
    ///
    /// <para><b>这是整个解决方案里唯一允许改写 raw 的入口，调用前 UI 必须二次确认。</b></para>
    ///
    /// <para>
    /// post 帧和 pre 帧会一起烧录 —— 否则用户把 <see cref="ScreenshotRef.UseFrame"/> 切到 Pre
    /// 就能看到未打码的原图，等于打码形同虚设。
    /// </para>
    ///
    /// <para>本方法只改磁盘与内存模型，<c>guide.json</c> 的持久化由调用方负责（Repository.SaveAsync）。</para>
    /// </summary>
    public Task ApplyRedactionsToRawAsync(Guide guide, Step step, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(step);

        return Task.Run(() => ApplyRedactionsCore(guide, step, ct), ct);
    }

    // ============================================================
    //  管线实现
    // ============================================================

    private byte[] RenderCore(Guide guide, Step step, StepRenderOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        RenderTheme theme = BuildTheme(guide, options);

        // 无截图（纯文字 / 提示块步骤）：给一张干净的占位卡片，
        // 让导出器即使不做判空也不会炸，且产物一眼能看出"这一步没有配图"。
        if (step.Screenshot is null || string.IsNullOrWhiteSpace(step.Screenshot.Raw))
        {
            return RenderPlaceholder(step, theme, options.TargetWidth);
        }

        ScreenshotRef shot = step.Screenshot;
        string sourcePath = ResolveAsset(guide, shot.EffectiveSource());

        if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
        {
            // Pre 帧丢失时先退回 Raw，再不行才报错
            string fallbackRelative = shot.Raw;
            string fallbackPath = ResolveAsset(guide, fallbackRelative);
            if (string.IsNullOrEmpty(fallbackPath) || !File.Exists(fallbackPath))
            {
                throw new FileNotFoundException(
                    $"步骤 {step.Index} 的截图文件缺失：{shot.EffectiveSource()}。" +
                    "raw 目录被移动或删除后无法重建，请检查指南目录完整性。",
                    string.IsNullOrEmpty(fallbackPath) ? shot.EffectiveSource() : fallbackPath);
            }

            sourcePath = fallbackPath;
        }

        // 1) 载入 raw（Decode 只读，原文件不受影响）
        using SKBitmap source = SkiaImageIo.DecodeFile(sourcePath);
        ct.ThrowIfCancellationRequested();

        // 2) 裁剪。以**实际解码尺寸**为准夹紧，避免 guide.json 中 FullWidth 过期导致越界
        var actualFull = new RectI(0, 0, source.Width, source.Height);
        RectI crop = shot.EffectiveCrop().Intersect(actualFull);
        if (crop.IsEmpty)
        {
            crop = actualFull;
        }

        var offset = new PointI(crop.X, crop.Y);

        using SKBitmap working = crop == actualFull
            ? SkiaImageIo.Copy(source)
            : SkiaImageIo.Crop(source, crop);

        ct.ThrowIfCancellationRequested();

        // 3) 打码销毁（在缩放之前，不可逆）
        RedactionPainter.BurnAll(
            working,
            step.Redactions,
            burnAll: options.BurnAllRedactions,
            offset: offset,
            solidColor: theme.Ink);

        ct.ThrowIfCancellationRequested();

        // 4) 绘制标注图层
        float unit = RenderTheme.UnitFor(shot.DpiScale, working.Width);

        if (options.IncludeAnnotations && (step.Annotations.Count > 0 || options.DrawCursor))
        {
            using var canvas = new SKCanvas(working);

            if (step.Annotations.Count > 0)
            {
                AnnotationPainters.PaintAll(canvas, step.Annotations, theme, offset, unit);
            }

            if (options.DrawCursor)
            {
                Annotation? cursor = BuildCursorMarker(step);
                if (cursor is not null)
                {
                    AnnotationPainters.Paint(canvas, cursor, theme, offset, unit);
                }
            }

            canvas.Flush();
        }

        ct.ThrowIfCancellationRequested();

        // 5) 最后缩放
        if (options.TargetWidth > 0 && options.TargetWidth != working.Width)
        {
            using SKBitmap scaled = SkiaImageIo.ScaleToWidth(working, options.TargetWidth);
            return SkiaImageIo.EncodePng(scaled);
        }

        return SkiaImageIo.EncodePng(working);
    }

    private void ApplyRedactionsCore(Guide guide, Step step, CancellationToken ct)
    {
        if (step.Screenshot is null || step.Redactions.Count == 0)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();

        ScreenshotRef shot = step.Screenshot;
        var theme = RenderTheme.FromGuide(guide.Theme);

        // post 帧与 pre 帧都要烧，否则切换 UseFrame 即可看到未打码原图
        var targets = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(shot.Raw))
        {
            targets.Add(shot.Raw);
        }

        if (!string.IsNullOrWhiteSpace(shot.Pre) &&
            !string.Equals(shot.Pre, shot.Raw, StringComparison.OrdinalIgnoreCase))
        {
            targets.Add(shot.Pre!);
        }

        int burnedFiles = 0;

        foreach (string relative in targets)
        {
            ct.ThrowIfCancellationRequested();

            string path = ResolveAsset(guide, relative);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                // 缺文件不算致命：其余帧照烧，避免"一个 pre 丢了就整步无法打码"
                continue;
            }

            byte[] burned;
            using (SKBitmap bitmap = SkiaImageIo.DecodeFile(path))
            {
                // raw 是整图，坐标系与 Redaction.Rect 一致，偏移为 0
                int applied = RedactionPainter.BurnAll(
                    bitmap,
                    step.Redactions,
                    burnAll: true,
                    offset: PointI.Empty,
                    solidColor: theme.Ink);

                if (applied == 0)
                {
                    continue;
                }

                burned = SkiaImageIo.EncodePng(bitmap);
            }

            SkiaImageIo.WritePngAtomic(path, burned);
            burnedFiles++;
        }

        if (burnedFiles == 0)
        {
            // 一个文件都没改到，模型也不能动，否则会丢失打码定义
            return;
        }

        // 像素已销毁，图层定义随之清空（再保留就会二次打码）
        step.Redactions.Clear();

        // rendered 缓存已过期，删掉让它按新 raw 重建
        InvalidateRendered(guide, shot);

        guide.Touch();
    }

    // ============================================================
    //  内部工具
    // ============================================================

    /// <summary>
    /// 主题合成规则：
    /// 导出选项里的强调色为空或仍是品牌默认色时，视为"未显式指定"，沿用指南自身主题色；
    /// 用户在导出面板里真的改了色，才以选项为准。
    /// </summary>
    private static RenderTheme BuildTheme(Guide guide, StepRenderOptions options)
    {
        string? accent = options.AccentColor;
        bool accentIsExplicit =
            !string.IsNullOrWhiteSpace(accent) &&
            !string.Equals(accent, RenderTheme.DefaultAccent, StringComparison.OrdinalIgnoreCase);

        return RenderTheme.FromOptions(
            guide.Theme,
            accentIsExplicit ? accent : guide.Theme.AccentColor,
            options.BadgeStyle);
    }

    private string ResolveAsset(Guide guide, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return string.Empty;
        }

        Func<Guide, string, string> resolver =
            AssetResolver ?? throw new InvalidOperationException(
                "AssetResolver 未设置，无法把相对路径解析为绝对路径。");

        return resolver(guide, relativePath);
    }

    /// <summary>DrawCursor 用的合成标注：在目标元素中心画一个点击涟漪。</summary>
    private static Annotation? BuildCursorMarker(Step step)
    {
        RectI rect = step.Target?.BoundingRect ?? RectI.Empty;
        if (rect.IsEmpty)
        {
            return null;
        }

        const int radius = 18;
        PointI center = rect.Center;

        return new Annotation
        {
            Kind = AnnotationKind.Marker,
            Rect = new RectI(center.X - radius, center.Y - radius, radius * 2, radius * 2),
            ZIndex = int.MaxValue,
        };
    }

    private void InvalidateRendered(Guide guide, ScreenshotRef shot)
    {
        if (string.IsNullOrWhiteSpace(shot.Rendered))
        {
            return;
        }

        try
        {
            string renderedPath = ResolveAsset(guide, shot.Rendered!);
            if (!string.IsNullOrEmpty(renderedPath) && File.Exists(renderedPath))
            {
                File.Delete(renderedPath);
            }
        }
        catch (IOException)
        {
            // 删不掉只是缓存脏了，raw 已经烧录成功，不影响正确性
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }

        shot.Rendered = null;
    }

    /// <summary>纯文字 / 提示块步骤的占位图：浅灰底 + 品牌色竖条 + 步骤文本。</summary>
    private static byte[] RenderPlaceholder(Step step, RenderTheme theme, int targetWidth)
    {
        int width = targetWidth > 0 ? targetWidth : PlaceholderWidth;
        int height = Math.Max(120, (int)Math.Round(width * PlaceholderHeight / (double)PlaceholderWidth / 3d));

        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0xF6, 0xF7, 0xF9));

            float unit = RenderTheme.UnitFor(1d, width);

            using (var bar = new SKPaint { Color = theme.Accent, Style = SKPaintStyle.Fill, IsAntialias = true })
            {
                canvas.DrawRect(SKRect.Create(0, 0, 4f * unit, height), bar);
            }

            string text = step.EffectiveText();
            if (string.IsNullOrWhiteSpace(text))
            {
                text = step.Type == StepType.Callout ? "提示" : "文字步骤";
            }

            using var paint = new SKPaint
            {
                Color = theme.Ink,
                IsAntialias = true,
                Typeface = theme.Regular,
                TextSize = theme.DefaultFontSize * unit,
                SubpixelText = true,
            };

            float left = 20f * unit;
            float lineHeight = paint.TextSize * 1.5f;
            float y = (height / 2f) - (lineHeight / 2f) + (paint.TextSize / 2f);

            // 单行截断，占位图不需要复杂排版
            string line = Truncate(paint, text, width - (left * 2f));
            canvas.DrawText(line, left, y, paint);
        }

        return SkiaImageIo.EncodePng(bitmap);
    }

    private static string Truncate(SKPaint paint, string text, float maxWidth)
    {
        if (maxWidth <= 0f)
        {
            return text;
        }

        if (paint.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "…";
        float ellipsisWidth = paint.MeasureText(ellipsis);
        int count = text.Length;

        while (count > 0 && paint.MeasureText(text[..count]) + ellipsisWidth > maxWidth)
        {
            count--;
        }

        return count <= 0 ? ellipsis : text[..count] + ellipsis;
    }
}
