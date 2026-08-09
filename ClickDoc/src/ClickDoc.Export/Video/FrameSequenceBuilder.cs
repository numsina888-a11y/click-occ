using System.Globalization;
using System.Text;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Rendering;
using SkiaSharp;

namespace ClickDoc.Export.Video;

/// <summary>帧序列中的一帧：磁盘上的 PNG + 该帧应停留的秒数。</summary>
public sealed record VideoFrame(string Path, double DurationSeconds);

/// <summary>帧序列构建结果。</summary>
public sealed class FrameSequence
{
    public IReadOnlyList<VideoFrame> Frames { get; init; } = Array.Empty<VideoFrame>();

    /// <summary>ffmpeg concat demuxer 的清单文件绝对路径。</summary>
    public string ConcatListPath { get; init; } = string.Empty;

    public int Width { get; init; }

    public int Height { get; init; }

    public double TotalSeconds { get; init; }

    public string FrameDirectory { get; init; } = string.Empty;
}

/// <summary>
/// GIF / MP4 共用的帧序列生成器。
///
/// <para><b>为什么不按帧率逐帧铺满磁盘：</b></para>
/// 20 步 × 1.8s × 30fps = 1080 张 PNG，轻松吃掉几百 MB 临时空间。
/// 这里改用 ffmpeg 的 <c>concat</c> demuxer：每个画面只落一份文件，
/// 停留时长写在清单里，由 ffmpeg 在编码时按目标帧率展开。
///
/// <para><b>Ken Burns（缓慢推近）：</b></para>
/// 用托管代码生成 <see cref="KenBurnsSteps"/> 张中间画面来实现，而不是 ffmpeg 的 zoompan 滤镜。
/// 滤镜表达式和 concat 组合时行为很微妙，出错还是静默的；托管实现逻辑透明、可单测。
///
/// <para><b>交叉淡入：</b></para>
/// 只在步骤切换处生成 N 张混合帧，每帧 1/fps 秒，成本可控。
/// </summary>
public static class FrameSequenceBuilder
{
    /// <summary>Ken Burns 每步生成的中间画面数量。12 张在 1.8s 内足够顺滑。</summary>
    public const int KenBurnsSteps = 12;

    /// <summary>Ken Burns 的最大放大倍率。</summary>
    private const float KenBurnsMaxZoom = 1.05f;

    /// <summary>画布高度上限系数，防止一张超高截图把整段视频撑成长条。</summary>
    private const double MaxAspect = 1.25d;

    public static FrameSequence Build(
        IExportContext context,
        VideoOptions video,
        bool kenBurns,
        int crossfadeFrames,
        int fps,
        string frameDirectory,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(video);
        ArgumentException.ThrowIfNullOrWhiteSpace(frameDirectory);

        Directory.CreateDirectory(frameDirectory);

        int safeFps = Math.Clamp(fps <= 0 ? 10 : fps, 1, 60);
        int crossfade = Math.Clamp(crossfadeFrames, 0, 30);

        SKColor background = RenderTheme.ParseColor(video.BackgroundColor, SKColor.Parse("#1F2430"));
        var theme = RenderTheme.FromGuide(context.Guide.Theme);

        (int canvasW, int contentH, int barH) = MeasureCanvas(context, video);
        int canvasH = SkiaImageIo.ToEven(contentH + barH);

        var frames = new List<VideoFrame>(context.Steps.Count * 4);
        int fileIndex = 0;
        double totalSeconds = 0d;

        double holdSeconds = Math.Max(0.2d, video.FrameDurationMs / 1000d);
        double lastHoldSeconds = Math.Max(0d, video.LastFrameHoldMs / 1000d);

        SKBitmap? previousLast = null;

        int total = Math.Max(1, context.Steps.Count);
        int done = 0;

        try
        {
            for (int i = 0; i < context.Steps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                RenderedStep step = context.Steps[i];
                bool isLast = i == context.Steps.Count - 1;

                double stepSeconds = holdSeconds + (isLast ? lastHoldSeconds : 0d);

                List<SKBitmap> composites = BuildComposites(
                    step,
                    canvasW,
                    canvasH,
                    contentH,
                    barH,
                    background,
                    theme,
                    kenBurns,
                    video.ShowTextBar);

                try
                {
                    // ---- 与上一步之间的交叉淡入 ----
                    if (previousLast is not null && crossfade > 0)
                    {
                        double fadeFrameSeconds = 1d / safeFps;

                        for (int f = 1; f <= crossfade; f++)
                        {
                            ct.ThrowIfCancellationRequested();

                            float t = f / (float)(crossfade + 1);
                            using SKBitmap blended = Blend(previousLast, composites[0], t, background);

                            string path = WriteFrame(frameDirectory, ++fileIndex, blended);
                            frames.Add(new VideoFrame(path, fadeFrameSeconds));
                            totalSeconds += fadeFrameSeconds;
                        }
                    }

                    // ---- 本步的画面 ----
                    double each = stepSeconds / composites.Count;
                    foreach (SKBitmap composite in composites)
                    {
                        ct.ThrowIfCancellationRequested();

                        string path = WriteFrame(frameDirectory, ++fileIndex, composite);
                        frames.Add(new VideoFrame(path, each));
                        totalSeconds += each;
                    }

                    // 留住最后一张给下一轮做淡入，其余立刻释放
                    previousLast?.Dispose();
                    previousLast = composites[^1];

                    for (int k = 0; k < composites.Count - 1; k++)
                    {
                        composites[k].Dispose();
                    }
                }
                catch
                {
                    foreach (SKBitmap b in composites)
                    {
                        b.Dispose();
                    }

                    throw;
                }

                done++;
                progress?.Report(new ExportProgress(done, total, $"合成画面 {done}/{total}"));
            }
        }
        finally
        {
            previousLast?.Dispose();
        }

        string listPath = WriteConcatList(frames, Path.Combine(frameDirectory, "frames.txt"));

        return new FrameSequence
        {
            Frames = frames,
            ConcatListPath = listPath,
            Width = canvasW,
            Height = canvasH,
            TotalSeconds = totalSeconds,
            FrameDirectory = frameDirectory,
        };
    }

    /// <summary>
    /// 写 ffmpeg concat demuxer 清单。
    /// 末尾要把最后一个文件再写一遍（不带 duration）—— 这是 concat demuxer 的已知行为：
    /// 否则最后一条 duration 会被忽略，视频少掉最后一段停留。
    /// </summary>
    public static string WriteConcatList(IReadOnlyList<VideoFrame> frames, string listPath)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentException.ThrowIfNullOrWhiteSpace(listPath);

        var sb = new StringBuilder(frames.Count * 96);

        foreach (VideoFrame frame in frames)
        {
            sb.Append("file '").Append(EscapeConcatPath(frame.Path)).Append("'\n");
            sb.Append("duration ")
              .Append(frame.DurationSeconds.ToString("0.####", CultureInfo.InvariantCulture))
              .Append('\n');
        }

        if (frames.Count > 0)
        {
            sb.Append("file '").Append(EscapeConcatPath(frames[^1].Path)).Append("'\n");
        }

        File.WriteAllText(listPath, sb.ToString(), new UTF8Encoding(false));
        return listPath;
    }

    // ============================================================
    //  画面合成
    // ============================================================

    /// <summary>画布宽 / 图像区高 / 文字条高。全部对齐到偶数由调用方处理。</summary>
    private static (int Width, int ContentHeight, int BarHeight) MeasureCanvas(
        IExportContext context, VideoOptions video)
    {
        int width = SkiaImageIo.ToEven(Math.Clamp(video.Width <= 0 ? 800 : video.Width, 320, 3840));

        double maxH = 0d;
        foreach (RenderedStep s in context.Steps)
        {
            if (s.ImageWidth <= 0 || s.ImageHeight <= 0)
            {
                continue;
            }

            double scaled = s.ImageHeight * (width / (double)s.ImageWidth);
            maxH = Math.Max(maxH, scaled);
        }

        if (maxH <= 0d)
        {
            // 全是纯文字步骤，给个 16:10 的空画布
            maxH = width * 0.625d;
        }

        int contentH = (int)Math.Round(Math.Min(maxH, width * MaxAspect));
        contentH = Math.Max(180, contentH);

        int barH = video.ShowTextBar
            ? Math.Clamp((int)Math.Round(width * 0.085d), 44, 120)
            : 0;

        return (width, contentH, barH);
    }

    private static List<SKBitmap> BuildComposites(
        RenderedStep step,
        int canvasW,
        int canvasH,
        int contentH,
        int barH,
        SKColor background,
        RenderTheme theme,
        bool kenBurns,
        bool showTextBar)
    {
        var result = new List<SKBitmap>(kenBurns ? KenBurnsSteps : 1);

        SKBitmap? source = null;
        if (step.HasImage)
        {
            try
            {
                source = SkiaImageIo.DecodeFile(step.ImagePath);
            }
            catch (Exception)
            {
                source = null;
            }
        }

        try
        {
            int count = kenBurns && source is not null ? KenBurnsSteps : 1;

            for (int i = 0; i < count; i++)
            {
                float zoom = count <= 1
                    ? 1f
                    : 1f + ((KenBurnsMaxZoom - 1f) * (i / (float)(count - 1)));

                result.Add(Compose(
                    source,
                    step,
                    canvasW,
                    canvasH,
                    contentH,
                    barH,
                    background,
                    theme,
                    zoom,
                    showTextBar));
            }
        }
        finally
        {
            source?.Dispose();
        }

        return result;
    }

    private static SKBitmap Compose(
        SKBitmap? source,
        RenderedStep step,
        int canvasW,
        int canvasH,
        int contentH,
        int barH,
        SKColor background,
        RenderTheme theme,
        float zoom,
        bool showTextBar)
    {
        var bitmap = new SKBitmap(canvasW, canvasH, SKColorType.Bgra8888, SKAlphaType.Premul);

        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(background);

            // ---- 图像区（letterbox + Ken Burns 中心推近）----
            if (source is not null && source.Width > 0 && source.Height > 0)
            {
                double fit = Math.Min(canvasW / (double)source.Width, contentH / (double)source.Height);
                float w = (float)(source.Width * fit * zoom);
                float h = (float)(source.Height * fit * zoom);
                float x = (canvasW - w) / 2f;
                float y = (contentH - h) / 2f;

                canvas.Save();
                canvas.ClipRect(SKRect.Create(0, 0, canvasW, contentH));

                using var paint = new SKPaint
                {
                    FilterQuality = SKFilterQuality.High,
                    IsAntialias = true,
                };

                canvas.DrawBitmap(source, SKRect.Create(x, y, w, h), paint);
                canvas.Restore();
            }

            // ---- 底部文字条 ----
            if (showTextBar && barH > 0)
            {
                DrawTextBar(canvas, step, canvasW, contentH, barH, theme);
            }
        }

        return bitmap;
    }

    private static void DrawTextBar(
        SKCanvas canvas,
        RenderedStep step,
        int canvasW,
        int top,
        int barH,
        RenderTheme theme)
    {
        // 条底：比背景更沉一点，保证白字始终可读
        using (var bg = new SKPaint { Color = new SKColor(0x14, 0x17, 0x1D, 0xFF), Style = SKPaintStyle.Fill })
        {
            canvas.DrawRect(SKRect.Create(0, top, canvasW, barH), bg);
        }

        float unit = RenderTheme.UnitFor(1d, canvasW);
        float padding = 14f * unit;
        float badgeSize = Math.Min(barH * 0.52f, 30f * unit);
        float centerY = top + (barH / 2f);

        // 序号徽章
        using (var badge = new SKPaint { Color = theme.Accent, IsAntialias = true, Style = SKPaintStyle.Fill })
        {
            canvas.DrawCircle(padding + (badgeSize / 2f), centerY, badgeSize / 2f, badge);
        }

        using (var badgeText = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
            Typeface = theme.Bold,
            TextSize = badgeSize * 0.56f,
            TextAlign = SKTextAlign.Center,
        })
        {
            SKFontMetrics metrics = badgeText.FontMetrics;
            float baseline = centerY - ((metrics.Ascent + metrics.Descent) / 2f);
            canvas.DrawText(
                step.Index.ToString(CultureInfo.InvariantCulture),
                padding + (badgeSize / 2f),
                baseline,
                badgeText);
        }

        // 正文（最多两行，超出省略）
        float textLeft = padding + badgeSize + (12f * unit);
        float textRight = canvasW - padding;
        float maxWidth = Math.Max(40f, textRight - textLeft);

        using var textPaint = new SKPaint
        {
            Color = SKColors.White,
            IsAntialias = true,
            Typeface = theme.Regular,
            TextSize = Math.Min(barH * 0.34f, 20f * unit),
            SubpixelText = true,
        };

        List<string> lines = WrapText(textPaint, FirstLine(step.Text), maxWidth, maxLines: 2);

        float lineHeight = textPaint.TextSize * 1.32f;
        float blockHeight = lineHeight * lines.Count;
        float firstBaseline = centerY - (blockHeight / 2f) + textPaint.TextSize;

        for (int i = 0; i < lines.Count; i++)
        {
            canvas.DrawText(lines[i], textLeft, firstBaseline + (i * lineHeight), textPaint);
        }
    }

    /// <summary>按字符测量换行（中文没有空格，按词换行不可行）。</summary>
    internal static List<string> WrapText(SKPaint paint, string text, float maxWidth, int maxLines)
    {
        var lines = new List<string>(maxLines);

        if (string.IsNullOrEmpty(text) || maxWidth <= 0f)
        {
            lines.Add(string.Empty);
            return lines;
        }

        var current = new StringBuilder(64);

        foreach (char c in text)
        {
            current.Append(c);

            if (paint.MeasureText(current.ToString()) <= maxWidth)
            {
                continue;
            }

            // 超宽，把最后一个字符退回去开新行
            current.Length--;

            if (current.Length == 0)
            {
                // 单个字符就超宽（极端窄画布），硬塞进去避免死循环
                current.Append(c);
                lines.Add(current.ToString());
                current.Clear();
                continue;
            }

            lines.Add(current.ToString());
            current.Clear();
            current.Append(c);

            if (lines.Count >= maxLines)
            {
                break;
            }
        }

        if (lines.Count < maxLines && current.Length > 0)
        {
            lines.Add(current.ToString());
            current.Clear();
        }

        // 还有剩余内容说明被截断了，给最后一行加省略号
        if (current.Length > 0 && lines.Count > 0)
        {
            lines[^1] = Ellipsize(paint, lines[^1], maxWidth);
        }

        if (lines.Count == 0)
        {
            lines.Add(string.Empty);
        }

        return lines;
    }

    private static string Ellipsize(SKPaint paint, string line, float maxWidth)
    {
        const string ellipsis = "…";
        float ellipsisWidth = paint.MeasureText(ellipsis);
        int count = line.Length;

        while (count > 0 && paint.MeasureText(line[..count]) + ellipsisWidth > maxWidth)
        {
            count--;
        }

        return count <= 0 ? ellipsis : line[..count] + ellipsis;
    }

    private static SKBitmap Blend(SKBitmap from, SKBitmap to, float t, SKColor background)
    {
        int w = Math.Max(from.Width, to.Width);
        int h = Math.Max(from.Height, to.Height);

        var result = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

        using (var canvas = new SKCanvas(result))
        {
            canvas.Clear(background);
            canvas.DrawBitmap(from, 0, 0);

            byte alpha = (byte)Math.Clamp((int)Math.Round(t * 255f), 0, 255);
            using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
            canvas.DrawBitmap(to, 0, 0, paint);
        }

        return result;
    }

    private static string WriteFrame(string dir, int index, SKBitmap bitmap)
    {
        string path = Path.Combine(dir, $"f-{index:D5}.png");
        File.WriteAllBytes(path, SkiaImageIo.EncodePng(bitmap));
        return path;
    }

    /// <summary>concat 清单里路径统一用正斜杠，单引号需要转义成 <c>'\''</c>。</summary>
    private static string EscapeConcatPath(string path)
        => path.Replace('\\', '/').Replace("'", @"'\''", StringComparison.Ordinal);

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        int idx = text.IndexOfAny(new[] { '\r', '\n' });
        string line = idx < 0 ? text : text[..idx];
        return line.Trim();
    }
}
