using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace ClickDoc.Capture.Recognition;

/// <summary>OCR 命中的一行文字。<see cref="Rect"/> 为图像坐标。</summary>
public sealed class OcrLineHit
{
    public string Text { get; init; } = string.Empty;

    public RectI Rect { get; init; } = RectI.Empty;
}

/// <summary>
/// 系统 OCR（四级降级的第二级）。
///
/// 用 <c>Windows.Media.Ocr</c>——完全离线、随系统语言包提供，不联网、不需要额外模型文件。
/// 若系统未装中文识别语言包，会显式降级并在诊断页写明原因，而不是悄悄给空结果。
///
/// 用途有两个：
/// · 点击点周围 200×80 取文字，作为 UIA 拿不到 Name 时的元素名；
/// · 对将要导出的区域做文字识别，交给 <c>SensitivePatternScanner</c> 做敏感信息预警。
/// </summary>
public sealed class OcrTextResolver
{
    private readonly ILogger<OcrTextResolver> _logger;
    private readonly object _gate = new();

    private OcrEngine? _engine;
    private bool _initialized;

    public OcrTextResolver(ILogger<OcrTextResolver> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>OCR 是否可用。首次访问会尝试初始化引擎。</summary>
    public bool IsAvailable => EnsureEngine(null) is not null;

    /// <summary>实际使用的识别语言标签（诊断页展示）。</summary>
    public string? LanguageTag { get; private set; }

    /// <summary>不可用时的原因（诊断页展示）。</summary>
    public string? UnavailableReason { get; private set; }

    /// <summary>系统装了哪些 OCR 语言包。</summary>
    public IReadOnlyList<string> AvailableLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "枚举 OCR 语言失败");
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// 识别点击点周围的一小块区域，返回最靠近点击点的一行文字。
    /// </summary>
    public async Task<OcrLineHit?> RecognizeAroundAsync(
        CapturedFrame frame,
        PointI imagePoint,
        int regionWidth,
        int regionHeight,
        string? preferredLanguage,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int w = Math.Clamp(regionWidth, 40, 1200);
        int h = Math.Clamp(regionHeight, 20, 800);
        var region = new RectI(imagePoint.X - (w / 2), imagePoint.Y - (h / 2), w, h)
            .ClampTo(frame.Bounds);

        if (region.IsEmpty)
        {
            return null;
        }

        IReadOnlyList<OcrLineHit> lines = await RecognizeRegionAsync(frame, region, preferredLanguage, ct)
            .ConfigureAwait(false);
        if (lines.Count == 0)
        {
            return null;
        }

        // 取中心距离点击点最近的一行
        OcrLineHit? best = null;
        double bestDistance = double.MaxValue;
        foreach (OcrLineHit line in lines)
        {
            PointI center = line.Rect.Center;
            double dx = center.X - imagePoint.X;
            double dy = center.Y - imagePoint.Y;
            double distance = (dx * dx) + (dy * dy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = line;
            }
        }

        return best;
    }

    /// <summary>识别图像中的一块区域，返回所有行（坐标已换算回图像坐标）。</summary>
    public async Task<IReadOnlyList<OcrLineHit>> RecognizeRegionAsync(
        CapturedFrame frame,
        RectI imageRect,
        string? preferredLanguage,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(frame);

        OcrEngine? engine = EnsureEngine(preferredLanguage);
        if (engine is null || frame.IsEmpty)
        {
            return Array.Empty<OcrLineHit>();
        }

        RectI region = imageRect.IsEmpty ? frame.Bounds : imageRect.ClampTo(frame.Bounds);
        if (region.Width < 8 || region.Height < 8)
        {
            return Array.Empty<OcrLineHit>();
        }

        try
        {
            ct.ThrowIfCancellationRequested();

            using SoftwareBitmap? bitmap = await DecodeRegionAsync(frame.Png, region, ct).ConfigureAwait(false);
            if (bitmap is null)
            {
                return Array.Empty<OcrLineHit>();
            }

            OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
            var hits = new List<OcrLineHit>(result.Lines.Count);

            foreach (OcrLine line in result.Lines)
            {
                string text = line.Text?.Trim() ?? string.Empty;
                if (text.Length == 0)
                {
                    continue;
                }

                RectI rect = UnionOfWords(line, region);
                hits.Add(new OcrLineHit { Text = text, Rect = rect });
            }

            return hits;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OCR 识别失败（区域 {Rect}）", region);
            return Array.Empty<OcrLineHit>();
        }
    }

    private static RectI UnionOfWords(OcrLine line, RectI region)
    {
        RectI union = RectI.Empty;
        foreach (OcrWord word in line.Words)
        {
            var wordRect = new RectI(
                region.X + (int)Math.Round(word.BoundingRect.X),
                region.Y + (int)Math.Round(word.BoundingRect.Y),
                (int)Math.Round(word.BoundingRect.Width),
                (int)Math.Round(word.BoundingRect.Height));

            union = union.IsEmpty ? wordRect : union.Union(wordRect);
        }

        return union;
    }

    /// <summary>把 PNG 字节里的一块区域解码成 SoftwareBitmap（Bgra8）。</summary>
    private static async Task<SoftwareBitmap?> DecodeRegionAsync(byte[] png, RectI region, CancellationToken ct)
    {
        if (png.Length == 0)
        {
            return null;
        }

        var stream = new InMemoryRandomAccessStream();
        try
        {
            var writer = new DataWriter(stream);
            try
            {
                writer.WriteBytes(png);
                await writer.StoreAsync().AsTask(ct).ConfigureAwait(false);
                await writer.FlushAsync().AsTask(ct).ConfigureAwait(false);
                writer.DetachStream();
            }
            finally
            {
                writer.Dispose();
            }

            stream.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);

            uint maxX = decoder.PixelWidth;
            uint maxY = decoder.PixelHeight;
            uint x = (uint)Math.Clamp(region.X, 0, (int)Math.Max(0, maxX - 1));
            uint y = (uint)Math.Clamp(region.Y, 0, (int)Math.Max(0, maxY - 1));
            uint w = (uint)Math.Clamp(region.Width, 1, (int)Math.Max(1, maxX - x));
            uint h = (uint)Math.Clamp(region.Height, 1, (int)Math.Max(1, maxY - y));

            var transform = new BitmapTransform
            {
                Bounds = new BitmapBounds { X = x, Y = y, Width = w, Height = h },
                InterpolationMode = BitmapInterpolationMode.Fant,
            };

            return await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage)
                .AsTask(ct)
                .ConfigureAwait(false);
        }
        finally
        {
            stream.Dispose();
        }
    }

    private OcrEngine? EnsureEngine(string? preferredLanguage)
    {
        lock (_gate)
        {
            if (_initialized)
            {
                return _engine;
            }

            _initialized = true;

            try
            {
                if (!string.IsNullOrWhiteSpace(preferredLanguage))
                {
                    var language = new Language(preferredLanguage);
                    if (OcrEngine.IsLanguageSupported(language))
                    {
                        _engine = OcrEngine.TryCreateFromLanguage(language);
                    }
                }

                _engine ??= OcrEngine.TryCreateFromUserProfileLanguages();

                if (_engine is null)
                {
                    IReadOnlyList<string> available = AvailableLanguages();
                    UnavailableReason = available.Count == 0
                        ? "系统未安装任何 OCR 语言包，文字识别已停用。可在「设置 → 时间和语言 → 语言」中添加中文语言包的「可选功能 → 光学字符识别」。"
                        : $"当前语言无法创建 OCR 引擎，可用语言：{string.Join('、', available)}";
                    _logger.LogWarning("OCR 不可用：{Reason}", UnavailableReason);
                    return null;
                }

                LanguageTag = _engine.RecognizerLanguage?.LanguageTag;
                _logger.LogInformation("OCR 引擎就绪，语言={Language}", LanguageTag ?? "(未知)");
                return _engine;
            }
            catch (Exception ex)
            {
                UnavailableReason = "初始化 OCR 引擎时出错：" + ex.Message;
                _logger.LogWarning(ex, "初始化 OCR 引擎失败");
                _engine = null;
                return null;
            }
        }
    }

    /// <summary>设置里改了 OCR 语言后调用，下次识别会重新挑引擎。</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _initialized = false;
            _engine = null;
            LanguageTag = null;
            UnavailableReason = null;
        }
    }
}
