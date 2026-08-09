using ClickDoc.Core.Models;
using SkiaSharp;

namespace ClickDoc.Rendering;

/// <summary>
/// Skia 位图的编解码与几何变换工具。
///
/// 约定：所有返回 <see cref="SKBitmap"/> 的方法都返回**新对象**，调用方负责 Dispose；
/// 传入的位图一律不被修改（唯一的例外是 <see cref="RedactionPainter"/>，那是刻意为之）。
/// </summary>
public static class SkiaImageIo
{
    /// <summary>PNG 编码质量参数（PNG 无损，该值只影响压缩级别选择）。</summary>
    private const int PngQuality = 100;

    public static SKBitmap Decode(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length == 0)
        {
            throw new ArgumentException("图像字节为空，无法解码。", nameof(png));
        }

        SKBitmap? bitmap = SKBitmap.Decode(png);
        return bitmap ?? throw new InvalidOperationException("图像解码失败：数据不是受支持的图片格式。");
    }

    public static SKBitmap DecodeFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("图像路径为空。", nameof(path));
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"截图文件不存在：{path}", path);
        }

        SKBitmap? bitmap = SKBitmap.Decode(path);
        return bitmap ?? throw new InvalidOperationException($"图像解码失败：{path}");
    }

    public static byte[] EncodePng(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Png, PngQuality)
            ?? throw new InvalidOperationException("PNG 编码失败。");
        return data.ToArray();
    }

    public static byte[] EncodeJpeg(SKBitmap bitmap, int quality = 88)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        using SKData data = bitmap.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100))
            ?? throw new InvalidOperationException("JPEG 编码失败。");
        return data.ToArray();
    }

    /// <summary>把 PNG 字节写入文件（先写 tmp 再 File.Replace，避免半截文件）。</summary>
    public static void WritePngAtomic(string path, byte[] png)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(png);

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, png);

        if (File.Exists(path))
        {
            File.Replace(tmp, path, null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmp, path);
        }
    }

    /// <summary>
    /// 裁剪。<paramref name="rect"/> 会被夹进图像范围；
    /// 夹完为空时返回整图副本（绝不返回 0 尺寸位图）。
    /// </summary>
    public static SKBitmap Crop(SKBitmap source, RectI rect)
    {
        ArgumentNullException.ThrowIfNull(source);

        var full = new RectI(0, 0, source.Width, source.Height);
        RectI clipped = rect.IsEmpty ? full : rect.Intersect(full);
        if (clipped.IsEmpty)
        {
            clipped = full;
        }

        var target = new SKBitmap(clipped.Width, clipped.Height, source.ColorType, source.AlphaType);
        using (var canvas = new SKCanvas(target))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.None, IsAntialias = false })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(
                source,
                ToSkRect(clipped),
                SKRect.Create(0, 0, clipped.Width, clipped.Height),
                paint);
        }

        return target;
    }

    /// <summary>
    /// 等比缩放到指定宽度。<paramref name="targetWidth"/> &lt;= 0 或与原宽相同时返回副本。
    /// </summary>
    public static SKBitmap ScaleToWidth(SKBitmap source, int targetWidth)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (targetWidth <= 0 || source.Width <= 0 || targetWidth == source.Width)
        {
            return Copy(source);
        }

        int targetHeight = Math.Max(1, (int)Math.Round(source.Height * (targetWidth / (double)source.Width)));
        return ResizeTo(source, targetWidth, targetHeight, SKFilterQuality.High);
    }

    /// <summary>等比缩放，使长边不超过 <paramref name="maxEdge"/>。图已足够小则返回副本。</summary>
    public static SKBitmap FitWithin(SKBitmap source, int maxEdge)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxEdge <= 0)
        {
            return Copy(source);
        }

        int longest = Math.Max(source.Width, source.Height);
        if (longest <= maxEdge)
        {
            return Copy(source);
        }

        double factor = maxEdge / (double)longest;
        int w = Math.Max(1, (int)Math.Round(source.Width * factor));
        int h = Math.Max(1, (int)Math.Round(source.Height * factor));
        return ResizeTo(source, w, h, SKFilterQuality.High);
    }

    /// <summary>缩略图：宽度上限 + 高度上限（超高图会被顶部对齐裁掉，避免列表里出现细长条）。</summary>
    public static SKBitmap Thumbnail(SKBitmap source, int maxWidth, int maxHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(source);

        using SKBitmap scaled = ScaleToWidth(source, maxWidth <= 0 ? source.Width : maxWidth);
        if (maxHeight <= 0 || scaled.Height <= maxHeight)
        {
            return Copy(scaled);
        }

        return Crop(scaled, new RectI(0, 0, scaled.Width, maxHeight));
    }

    /// <summary>
    /// 定尺画布 + 居中等比缩放 + 补边。GIF / MP4 要求所有帧尺寸一致，靠它统一。
    /// </summary>
    public static SKBitmap Letterbox(SKBitmap source, int width, int height, SKColor background)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "letterbox 目标尺寸必须为正数。");
        }

        var target = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(target))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
        {
            canvas.Clear(background);

            if (source.Width > 0 && source.Height > 0)
            {
                double factor = Math.Min(width / (double)source.Width, height / (double)source.Height);
                float w = (float)(source.Width * factor);
                float h = (float)(source.Height * factor);
                float x = (width - w) / 2f;
                float y = (height - h) / 2f;
                canvas.DrawBitmap(source, SKRect.Create(x, y, w, h), paint);
            }
        }

        return target;
    }

    /// <summary>ffmpeg 的 libx264 要求宽高为偶数，向下取偶。</summary>
    public static int ToEven(int value) => value % 2 == 0 ? value : value - 1;

    public static SKBitmap Copy(SKBitmap source)
    {
        ArgumentNullException.ThrowIfNull(source);
        SKBitmap? copy = source.Copy();
        if (copy is not null)
        {
            return copy;
        }

        // Copy() 在极少数颜色类型下会失败，退化为画布重绘
        var fallback = new SKBitmap(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(fallback))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(source, 0, 0);
        }

        return fallback;
    }

    /// <summary>指定尺寸缩放。Resize 返回 null 时退化为画布重绘，保证永不返回 null。</summary>
    public static SKBitmap ResizeTo(SKBitmap source, int width, int height, SKFilterQuality quality)
    {
        ArgumentNullException.ThrowIfNull(source);
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        SKBitmap? resized = source.Resize(info, quality);
        if (resized is not null)
        {
            return resized;
        }

        var fallback = new SKBitmap(info);
        using (var canvas = new SKCanvas(fallback))
        using (var paint = new SKPaint { FilterQuality = quality, IsAntialias = quality != SKFilterQuality.None })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(source, SKRect.Create(0, 0, w, h), paint);
        }

        return fallback;
    }

    public static SKRect ToSkRect(RectI rect)
        => SKRect.Create(rect.X, rect.Y, rect.Width, rect.Height);

    public static SKRectI ToSkRectI(RectI rect)
        => SKRectI.Create(rect.X, rect.Y, rect.Width, rect.Height);

    public static RectI ToRectI(SKRect rect)
        => new(
            (int)Math.Floor(rect.Left),
            (int)Math.Floor(rect.Top),
            (int)Math.Ceiling(rect.Width),
            (int)Math.Ceiling(rect.Height));

    public static SKPoint ToSkPoint(PointI point) => new(point.X, point.Y);
}
