using System.Diagnostics;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Export.Templates;
using Microsoft.Extensions.Logging;
using QuestPDF.Fluent;
using QuestPDF.Infrastructure;

namespace ClickDoc.Export.Exporters;

/// <summary>
/// PDF 导出（QuestPDF）。
///
/// <para>
/// QuestPDF 采用 Community 许可（免费、可商用、无水印），
/// 必须在首次生成前设置 <c>QuestPDF.Settings.License</c>，否则会抛授权异常。
/// 这里用静态构造保证进程内只设置一次。
/// </para>
///
/// <para>
/// <c>CheckIfAllTextGlyphsAreAvailable = false</c> 是中文场景的必需项：
/// 用户可能把字体改成一个不含中文字形的英文字体，默认设置下 QuestPDF 会直接抛异常终止导出，
/// 关掉之后退化为"显示豆腐块"，至少产物还在，用户能自己回去换字体。
/// </para>
/// </summary>
public sealed class PdfExporter : IExporter
{
    private static readonly object LicenseGate = new();
    private static bool _licenseApplied;

    private readonly ILogger<PdfExporter> _logger;

    public PdfExporter(ILogger<PdfExporter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        EnsureLicense();
    }

    /// <inheritdoc />
    public ExportFormat Format => ExportFormat.Pdf;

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

        var sw = Stopwatch.StartNew();

        string outputPath = Path.GetFullPath(options.OutputPath);
        string outputDir = Path.GetDirectoryName(outputPath)
                           ?? throw new InvalidOperationException($"无法解析输出目录：{outputPath}");
        Directory.CreateDirectory(outputDir);

        progress?.Report(new ExportProgress(0, 2, "排版 PDF"));

        string? coverPath = options.IncludeCover
            ? MarkdownExporter.FindCover(context)?.ImagePath
            : null;

        var template = new PdfDocumentTemplate(context.Guide, context.Steps, options, coverPath);

        ct.ThrowIfCancellationRequested();

        // QuestPDF 的排版与渲染是同步阻塞的 CPU 密集操作，丢到线程池
        await Task.Run(
            () =>
            {
                ct.ThrowIfCancellationRequested();
                template.GeneratePdf(outputPath);
            },
            ct).ConfigureAwait(false);

        progress?.Report(new ExportProgress(1, 2, "写入文件"));

        sw.Stop();
        long size = new FileInfo(outputPath).Length;

        _logger.LogInformation(
            "PDF 导出完成：{Path}（{Size} 字节，{Steps} 步 / 每页 {PerPage} 步，{Ms} ms）",
            outputPath,
            size,
            context.Steps.Count,
            options.Pdf.StepsPerPage,
            sw.ElapsedMilliseconds);

        progress?.Report(new ExportProgress(2, 2, "完成"));
        return ExportResult.Ok(ExportFormat.Pdf, outputPath, size, sw.ElapsedMilliseconds);
    }

    private static void EnsureLicense()
    {
        if (_licenseApplied)
        {
            return;
        }

        lock (LicenseGate)
        {
            if (_licenseApplied)
            {
                return;
            }

            QuestPDF.Settings.License = LicenseType.Community;

            // 中文字体缺字形时不抛异常，退化为占位字形
            QuestPDF.Settings.CheckIfAllTextGlyphsAreAvailable = false;

            _licenseApplied = true;
        }
    }
}
