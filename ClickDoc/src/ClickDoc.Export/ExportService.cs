using System.Diagnostics;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Core.Storage;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Export;

/// <summary>
/// 导出总调度。
///
/// <para>
/// 只做三件事：<b>建上下文 → 派发给对应 <see cref="IExporter"/> → 清临时目录</b>。
/// 新增一种格式 = 新增一个 <see cref="IExporter"/> 注册进 DI，本类一行都不用改。
/// </para>
///
/// <para>
/// 无论成功失败，<c>finally</c> 里都会 Dispose 上下文，
/// 即 <c>%TEMP%\ClickDoc\{guideId}\</c> 一定被删除 —— 预渲染图里含有已销毁打码的截图，
/// 但仍是用户屏幕内容，不能留在临时目录过夜。
/// </para>
/// </summary>
public sealed class ExportService : IExportService
{
    /// <summary>体积预估用的经验系数：PNG 截图约每像素 0.32 字节。</summary>
    private const double PngBytesPerPixel = 0.32d;

    /// <summary>base64 编码膨胀比。</summary>
    private const double Base64Inflation = 1.37d;

    private readonly Dictionary<ExportFormat, IExporter> _exporters;
    private readonly IAnnotationRenderer _renderer;
    private readonly IGuideRepository _repository;
    private readonly ISessionMetrics _metrics;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ExportService> _logger;

    public ExportService(
        IEnumerable<IExporter> exporters,
        IAnnotationRenderer renderer,
        IGuideRepository repository,
        ISessionMetrics metrics,
        ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(exporters);

        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<ExportService>();

        _exporters = new Dictionary<ExportFormat, IExporter>();
        foreach (IExporter exporter in exporters)
        {
            // 后注册的覆盖先注册的，方便测试替身
            _exporters[exporter.Format] = exporter;
        }

        var formats = new List<ExportFormat>(_exporters.Keys);
        formats.Sort();
        SupportedFormats = formats;
    }

    /// <inheritdoc />
    public IReadOnlyList<ExportFormat> SupportedFormats { get; }

    /// <inheritdoc />
    public async Task<ExportResult> ExportAsync(
        Guide guide,
        ExportOptions options,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(options);

        var sw = Stopwatch.StartNew();

        if (!_exporters.TryGetValue(options.Format, out IExporter? exporter))
        {
            string message = options.Format == ExportFormat.Docx
                ? "Word（.docx）导出计划在后续版本提供，当前版本请先导出 PDF 或 HTML。"
                : $"不支持的导出格式：{options.Format}。";

            _logger.LogWarning("{Message}", message);
            _metrics.RecordExport(options.Format, ok: false, sw.ElapsedMilliseconds);
            return ExportResult.Fail(options.Format, message);
        }

        if (string.IsNullOrWhiteSpace(options.OutputPath))
        {
            _metrics.RecordExport(options.Format, ok: false, sw.ElapsedMilliseconds);
            return ExportResult.Fail(options.Format, "未指定输出文件路径。");
        }

        if (guide.Steps.Count == 0)
        {
            _metrics.RecordExport(options.Format, ok: false, sw.ElapsedMilliseconds);
            return ExportResult.Fail(options.Format, "这份指南还没有任何步骤，无法导出。");
        }

        string guideDir = _repository.GetGuideDirectory(guide);
        ExportContextImpl? context = null;

        try
        {
            context = new ExportContextImpl(
                guide,
                guideDir,
                _renderer,
                _loggerFactory.CreateLogger<ExportContextImpl>());

            await context.PrepareAsync(options, progress, ct).ConfigureAwait(false);

            ExportResult result = await exporter
                .ExportAsync(context, options, progress, ct)
                .ConfigureAwait(false);

            sw.Stop();
            result.ElapsedMs = sw.ElapsedMilliseconds;
            _metrics.RecordExport(options.Format, result.Success, sw.ElapsedMilliseconds);

            if (result.Success)
            {
                _logger.LogInformation(
                    "导出成功：{Format} → {Path}（{Size} 字节，{Ms} ms）",
                    options.Format,
                    result.OutputPath,
                    result.FileSizeBytes,
                    sw.ElapsedMilliseconds);
            }
            else
            {
                _logger.LogWarning("导出失败：{Format} —— {Message}", options.Format, result.Message);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _metrics.RecordExport(options.Format, ok: false, sw.ElapsedMilliseconds);
            _logger.LogInformation("导出已取消：{Format}", options.Format);
            return ExportResult.Fail(options.Format, "导出已取消。");
        }
        catch (ExportBlockedException ex)
        {
            sw.Stop();
            _metrics.RecordExport(options.Format, ok: false, sw.ElapsedMilliseconds);
            _logger.LogWarning("导出被占位步骤阻断：{Message}", ex.Message);
            return ExportResult.Fail(options.Format, ex.Message);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _metrics.RecordExport(options.Format, ok: false, sw.ElapsedMilliseconds);
            _logger.LogError(ex, "导出异常：{Format}", options.Format);
            return ExportResult.Fail(options.Format, $"导出失败：{ex.Message}");
        }
        finally
        {
            // 临时帧目录必删，不留屏幕内容在 %TEMP%
            context?.Dispose();
        }
    }

    /// <summary>
    /// 体积预估。<b>是启发式估算，不是精确值</b>：真实渲染一遍才准确，
    /// 但导出面板需要在用户改参数时实时反馈，不能每次都跑全量渲染。
    ///
    /// <para>
    /// 做法：拿 raw 文件的真实体积当"画面复杂度"探针，
    /// 再按目标宽度的面积比缩放，最后套各格式的经验系数。
    /// GIF &gt; 10MB 的预警由调用方基于返回值判断。
    /// </para>
    /// </summary>
    public Task<long> EstimateSizeAsync(Guide guide, ExportOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guide);
        ArgumentNullException.ThrowIfNull(options);

        return Task.Run(() => EstimateCore(guide, options, ct), ct);
    }

    private long EstimateCore(Guide guide, ExportOptions options, CancellationToken ct)
    {
        VideoOptions? video = options.VideoOptionsForFormat();
        int targetWidth = Math.Clamp(
            (video?.Width ?? options.ImageMaxWidth) <= 0 ? 1280 : (video?.Width ?? options.ImageMaxWidth),
            320,
            3840);

        long imageBytes = 0;
        int imageCount = 0;
        double totalPixels = 0d;

        foreach (Step step in guide.Steps)
        {
            ct.ThrowIfCancellationRequested();

            if (!step.HasScreenshot || step.Screenshot is null)
            {
                continue;
            }

            ScreenshotRef shot = step.Screenshot;
            RectI crop = shot.EffectiveCrop();
            int srcW = crop.Width > 0 ? crop.Width : Math.Max(1, shot.FullWidth);
            int srcH = crop.Height > 0 ? crop.Height : Math.Max(1, shot.FullHeight);

            if (srcW <= 0 || srcH <= 0)
            {
                continue;
            }

            double scale = targetWidth / (double)srcW;
            double outW = targetWidth;
            double outH = Math.Max(1d, srcH * scale);

            imageCount++;
            totalPixels += outW * outH;

            // 用 raw 的实际字节数当复杂度探针；取不到就退回纯面积估算
            long rawBytes = TryFileLength(guide, shot);
            if (rawBytes > 0 && shot.FullWidth > 0 && shot.FullHeight > 0)
            {
                double areaRatio = (outW * outH) / ((double)shot.FullWidth * shot.FullHeight);
                imageBytes += (long)(rawBytes * Math.Clamp(areaRatio, 0.01d, 1.5d));
            }
            else
            {
                imageBytes += (long)(outW * outH * PngBytesPerPixel);
            }
        }

        long textBytes = 2_048L + (guide.Steps.Count * 320L);

        return options.Format switch
        {
            ExportFormat.Markdown => options.Markdown.EmbedBase64
                ? textBytes + (long)(imageBytes * Base64Inflation)
                : textBytes,

            ExportFormat.Html => options.Html.SingleFile
                ? textBytes + 14_336L + (long)(imageBytes * Base64Inflation)
                : textBytes + 14_336L,

            // PDF 内部按 JPEG 重编码，通常显著小于 PNG
            ExportFormat.Pdf => textBytes + 24_576L + (long)(imageBytes * 0.45d),

            ExportFormat.Gif => EstimateGif(imageCount, totalPixels, options.Gif),

            ExportFormat.Mp4 => EstimateMp4(imageCount, options.Mp4),

            _ => textBytes + imageBytes,
        };
    }

    /// <summary>
    /// GIF：调色板量化后每像素约 0.22 字节，帧间差分再打个 0.55 折；
    /// 交叉淡入帧会显著推高体积（差分失效），单独计入。
    /// </summary>
    private static long EstimateGif(int imageCount, double totalPixels, GifOptions gif)
    {
        if (imageCount <= 0)
        {
            return 8_192L;
        }

        double avgPixels = totalPixels / imageCount;
        double keyFrames = imageCount;
        double fadeFrames = Math.Max(0, gif.CrossfadeFrames) * Math.Max(0, imageCount - 1);

        double bytes = (keyFrames * avgPixels * 0.22d)
                       + (fadeFrames * avgPixels * 0.22d * 0.55d);

        return (long)Math.Max(8_192d, bytes) + 4_096L;
    }

    /// <summary>MP4：按时长 × 经验码率估算（CRF 20 的幻灯片类内容约 0.9–1.6 Mbps）。</summary>
    private static long EstimateMp4(int imageCount, Mp4Options mp4)
    {
        if (imageCount <= 0)
        {
            return 16_384L;
        }

        double seconds = (imageCount * Math.Max(200, mp4.FrameDurationMs) / 1000d)
                         + (Math.Max(0, mp4.LastFrameHoldMs) / 1000d);

        // 宽度越大码率越高，800p ≈ 1.2Mbps，线性外推并夹住范围
        double mbps = Math.Clamp(mp4.Width / 800d * 1.2d, 0.4d, 6d);
        double bytes = seconds * mbps * 1_000_000d / 8d;

        return (long)Math.Max(16_384d, bytes);
    }

    private long TryFileLength(Guide guide, ScreenshotRef shot)
    {
        try
        {
            string relative = shot.EffectiveSource();
            if (string.IsNullOrWhiteSpace(relative))
            {
                return 0L;
            }

            string path = _repository.ResolveAsset(guide, relative);
            if (string.IsNullOrEmpty(path))
            {
                return 0L;
            }

            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0L;
        }
        catch (Exception)
        {
            return 0L;
        }
    }

    /// <summary>
    /// 清理所有残留的导出临时目录（<c>%TEMP%\ClickDoc\</c>）。
    /// 由 App 在启动时调用一次，兜底上次崩溃留下的帧序列。
    /// </summary>
    public void CleanupOrphanedTempDirectories()
    {
        string root = Path.Combine(Path.GetTempPath(), GuidePaths.AppFolderName);

        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (string dir in Directory.EnumerateDirectories(root))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (IOException)
                {
                    // 可能正被另一个实例占用，跳过
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理导出临时目录失败：{Root}", root);
        }
    }
}
