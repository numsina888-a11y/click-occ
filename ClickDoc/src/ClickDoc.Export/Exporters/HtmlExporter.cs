using System.Diagnostics;
using System.Globalization;
using System.Text;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Export.Templates;
using Markdig;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Export.Exporters;

/// <summary>
/// HTML 导出。骨架与内联样式来自 <see cref="HtmlTemplate"/>，视觉对齐软件本体。
///
/// <para>
/// 用户可能在「简介 / 备注」里写 Markdown，这两处交给 Markdig 渲染；
/// 步骤标题则一律按纯文本 HTML 转义 —— 标题被意外解析成列表/标题会毁掉版式。
/// </para>
///
/// <para>
/// Markdig 管线显式 <c>DisableHtml()</c>：即使用户在备注里粘了 <c>&lt;script&gt;</c>，
/// 也只会被当成文本输出。导出的 HTML 保证零脚本、零外链、可离线打开。
/// </para>
/// </summary>
public sealed class HtmlExporter : IExporter
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAutoLinks()
        .UseEmphasisExtras()
        .UsePipeTables()
        .UseTaskLists()
        .DisableHtml()
        .Build();

    private readonly ILogger<HtmlExporter> _logger;

    public HtmlExporter(ILogger<HtmlExporter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public ExportFormat Format => ExportFormat.Html;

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

        Guide guide = context.Guide;
        HtmlOptions html = options.Html;

        string outputPath = Path.GetFullPath(options.OutputPath);
        string outputDir = Path.GetDirectoryName(outputPath)
                           ?? throw new InvalidOperationException($"无法解析输出目录：{outputPath}");
        Directory.CreateDirectory(outputDir);

        string assetFolder = SanitizeFolder(html.AssetFolderName);
        string assetDir = Path.Combine(outputDir, assetFolder);
        if (!html.SingleFile)
        {
            Directory.CreateDirectory(assetDir);
        }

        int total = context.Steps.Count + 1;
        int done = 0;
        progress?.Report(new ExportProgress(done, total, "生成 HTML"));

        // ---------- 目录 ----------
        var toc = new StringBuilder();
        if (options.IncludeToc)
        {
            foreach (RenderedStep s in context.Steps)
            {
                toc.Append(HtmlTemplate.BuildTocItem(
                    s.Index,
                    MarkdownExporter.FirstLine(s.Text),
                    options.IncludeStepNumbers));
            }
        }

        done++;
        progress?.Report(new ExportProgress(done, total, "写入正文"));

        // ---------- 步骤 ----------
        var steps = new StringBuilder(64 * 1024);
        foreach (RenderedStep s in context.Steps)
        {
            ct.ThrowIfCancellationRequested();

            string? src = null;
            if (s.HasImage)
            {
                src = await MaterializeAsync(s, assetDir, assetFolder, html.SingleFile, ct)
                    .ConfigureAwait(false);
            }

            string titleHtml = HtmlTemplate.Escape(MarkdownExporter.FirstLine(s.Text));
            string? noteHtml = string.IsNullOrWhiteSpace(s.Note)
                ? null
                : Markdown.ToHtml(s.Note!, Pipeline);

            steps.Append(HtmlTemplate.BuildStepCard(
                s.Index,
                titleHtml,
                src,
                noteHtml,
                options.IncludeStepNumbers));

            done++;
            progress?.Report(new ExportProgress(done, total, $"写入步骤 {s.Index}"));
        }

        // ---------- 封面 ----------
        string? coverSrc = null;
        if (options.IncludeCover)
        {
            RenderedStep? cover = MarkdownExporter.FindCover(context);
            if (cover is not null)
            {
                coverSrc = await MaterializeAsync(cover, assetDir, assetFolder, html.SingleFile, ct)
                    .ConfigureAwait(false);
            }
        }

        // ---------- 组装 ----------
        var model = new HtmlTemplateModel
        {
            Title = string.IsNullOrWhiteSpace(guide.Title) ? "未命名指南" : guide.Title,
            DescriptionHtml = string.IsNullOrWhiteSpace(guide.Description)
                ? string.Empty
                : Markdown.ToHtml(guide.Description, Pipeline),
            AccentColor = guide.Theme.AccentColor,
            DarkMode = html.DarkMode,
            CoverSrc = coverSrc,
            PrimaryApp = guide.Context.PrimaryApp,
            OsInfo = guide.Context.Os,
            ScreenInfo = guide.Context.ScreenResolution,
            StepCount = guide.Steps.Count,
            CreatedAt = guide.CreatedAt,
            UpdatedAt = guide.UpdatedAt,
            TocHtml = toc.ToString(),
            StepsHtml = steps.ToString(),
            AppVersion = guide.Context.AppVersion,
        };

        string document = HtmlTemplate.Build(model);

        // HTML 带 BOM 更保险：部分浏览器在 file:// 下会忽略 meta charset
        await File.WriteAllTextAsync(outputPath, document, new UTF8Encoding(true), ct).ConfigureAwait(false);

        sw.Stop();
        long size = new FileInfo(outputPath).Length;

        _logger.LogInformation(
            "HTML 导出完成：{Path}（{Size} 字节，单文件={Single}，{Ms} ms）",
            outputPath,
            size,
            html.SingleFile,
            sw.ElapsedMilliseconds);

        progress?.Report(new ExportProgress(total, total, "完成"));
        return ExportResult.Ok(ExportFormat.Html, outputPath, size, sw.ElapsedMilliseconds);
    }

    private static async Task<string> MaterializeAsync(
        RenderedStep step,
        string assetDir,
        string assetFolder,
        bool singleFile,
        CancellationToken ct)
    {
        byte[] bytes = await File.ReadAllBytesAsync(step.ImagePath, ct).ConfigureAwait(false);

        if (singleFile)
        {
            return "data:image/png;base64," + Convert.ToBase64String(bytes);
        }

        string fileName = $"{step.Index.ToString("D3", CultureInfo.InvariantCulture)}.png";
        string dest = Path.Combine(assetDir, fileName);
        await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);
        return $"./{assetFolder}/{fileName}";
    }

    private static string SanitizeFolder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "assets";
        }

        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
            {
                sb.Append(c);
            }
        }

        return sb.Length == 0 ? "assets" : sb.ToString();
    }
}
