using System.Diagnostics;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace ClickDoc.Export.Exporters;

/// <summary>
/// 图片批量导出（PNG / JPEG）。把预渲染好的每步 PNG 原样复制（PNG）或重编码为 JPEG，
/// 输出到用户选定的目录，文件名 <c>step-001.png</c> / <c>step-001.jpg</c>。
///
/// <para>与所有导出器一致：预渲染图已无条件销毁打码像素（红线 R-2），不可能泄露敏感内容。</para>
/// </summary>
public sealed class ImageExporter : IExporter
{
    /// <summary>JPEG 编码质量（0–100）。</summary>
    private const int JpegQuality = 90;

    private readonly ExportFormat _format;
    private readonly ILogger<ImageExporter> _logger;

    public ImageExporter(ExportFormat format, ILogger<ImageExporter> logger)
    {
        if (format is not (ExportFormat.Png or ExportFormat.Jpeg))
        {
            throw new ArgumentOutOfRangeException(nameof(format), format, "ImageExporter 仅支持 Png / Jpeg。");
        }

        _format = format;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public ExportFormat Format => _format;

    /// <inheritdoc />
    public async Task<ExportResult> ExportAsync(
        IExportContext context,
        ExportOptions options,
        IProgress<ExportProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputPath);

        string outDir = Path.GetFullPath(options.OutputPath);
        Directory.CreateDirectory(outDir);

        IReadOnlyList<RenderedStep> steps = context.Steps;
        int total = steps.Count(s => s.HasImage);
        if (total == 0)
        {
            return ExportResult.Fail(_format, "这份指南没有任何可导出的截图。");
        }

        var sw = Stopwatch.StartNew();
        string ext = _format == ExportFormat.Jpeg ? "jpg" : "png";
        long totalBytes = 0;
        int done = 0;

        progress?.Report(new ExportProgress(0, total, "导出图片"));

        foreach (RenderedStep step in steps)
        {
            ct.ThrowIfCancellationRequested();
            if (!step.HasImage)
            {
                continue;
            }

            string dest = Path.Combine(outDir, $"step-{step.Index:D3}.{ext}");

            try
            {
                if (_format == ExportFormat.Png)
                {
                    File.Copy(step.ImagePath, dest, overwrite: true);
                }
                else
                {
                    await EncodeJpegAsync(step.ImagePath, dest, ct).ConfigureAwait(false);
                }

                totalBytes += new FileInfo(dest).Length;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "步骤 {Index} 图片导出失败，已跳过。", step.Index);
            }

            done++;
            progress?.Report(new ExportProgress(done, total, $"导出图片 {done}/{total}"));
        }

        sw.Stop();

        if (done == 0)
        {
            return ExportResult.Fail(_format, "所有步骤的图片导出均失败。");
        }

        _logger.LogInformation(
            "图片导出完成：{Format} → {Dir}（{Count} 张，{Bytes} 字节，{Ms} ms）",
            _format, outDir, done, totalBytes, sw.ElapsedMilliseconds);

        progress?.Report(new ExportProgress(total, total, "完成"));
        return ExportResult.Ok(_format, outDir, totalBytes, sw.ElapsedMilliseconds);
    }

    /// <summary>SkiaSharp 无原生异步 API：包一层 Task 避免阻塞导出线程。</summary>
    private static async Task EncodeJpegAsync(string srcPng, string dest, CancellationToken ct)
    {
        byte[] bytes = await Task.Run(() =>
        {
            using var bitmap = SKBitmap.Decode(srcPng);
            if (bitmap is null)
            {
                throw new InvalidOperationException($"无法解码图片：{srcPng}");
            }

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
            return data.ToArray();
        }, ct).ConfigureAwait(false);

        await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);
    }
}
