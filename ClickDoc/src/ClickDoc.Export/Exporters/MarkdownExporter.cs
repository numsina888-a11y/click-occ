using System.Diagnostics;
using System.Globalization;
using System.Text;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Export.Exporters;

/// <summary>
/// Markdown 导出。
///
/// <para>两种资源模式：</para>
/// <list type="bullet">
///   <item><b>分离资源</b>（默认）：图片拷进 <c>{输出目录}/{AssetFolderName}/</c>，正文用 <c>./assets/001.png</c> 相对路径引用 —— 整个文件夹可以直接拖进 Git / 知识库。</item>
///   <item><b>base64 内嵌</b>：产出单个 .md 文件，代价是体积膨胀约 37%，适合发 IM / 贴进 Notion。</item>
/// </list>
///
/// <para>
/// 图片来自 <see cref="IExportContext.Steps"/>，已在预渲染阶段无条件销毁全部打码像素（红线 R-2）。
/// </para>
/// </summary>
public sealed class MarkdownExporter : IExporter
{
    private readonly ILogger<MarkdownExporter> _logger;

    public MarkdownExporter(ILogger<MarkdownExporter> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public ExportFormat Format => ExportFormat.Markdown;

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
        MarkdownOptions md = options.Markdown;

        string outputPath = Path.GetFullPath(options.OutputPath);
        string outputDir = Path.GetDirectoryName(outputPath)
                           ?? throw new InvalidOperationException($"无法解析输出目录：{outputPath}");
        Directory.CreateDirectory(outputDir);

        string assetFolder = SanitizeFolder(md.AssetFolderName);
        string assetDir = Path.Combine(outputDir, assetFolder);

        if (!md.EmbedBase64)
        {
            Directory.CreateDirectory(assetDir);
        }

        int total = context.Steps.Count + 1;
        int done = 0;
        progress?.Report(new ExportProgress(done, total, "生成 Markdown"));

        var sb = new StringBuilder(32 * 1024);

        // ---------- YAML front matter ----------
        if (md.YamlFrontMatter)
        {
            sb.Append("---\n");
            AppendYaml(sb, "title", guide.Title);
            AppendYaml(sb, "created", guide.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            AppendYaml(sb, "updated", guide.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            AppendYaml(sb, "steps", guide.Steps.Count.ToString(CultureInfo.InvariantCulture));
            AppendYaml(sb, "app", guide.Context.PrimaryApp);
            AppendYaml(sb, "os", guide.Context.Os);
            AppendYaml(sb, "resolution", guide.Context.ScreenResolution);
            AppendYaml(sb, "generator", "点录 ClickDoc " + guide.Context.AppVersion);

            if (guide.Tags.Count > 0)
            {
                sb.Append("tags:\n");
                foreach (string tag in guide.Tags)
                {
                    sb.Append("  - ").Append(YamlScalar(tag)).Append('\n');
                }
            }

            sb.Append("---\n\n");
        }

        // ---------- 标题与简介 ----------
        sb.Append("# ").Append(EscapeInline(guide.Title)).Append("\n\n");

        if (!string.IsNullOrWhiteSpace(guide.Description))
        {
            sb.Append(guide.Description.Trim()).Append("\n\n");
        }

        AppendMetaLine(sb, guide);

        // ---------- 封面 ----------
        if (options.IncludeCover)
        {
            RenderedStep? cover = FindCover(context);
            if (cover is not null)
            {
                string src = await MaterializeAsync(cover, assetDir, assetFolder, md.EmbedBase64, ct)
                    .ConfigureAwait(false);
                sb.Append("![封面](").Append(src).Append(")\n\n");
            }
        }

        // ---------- 目录 ----------
        if (options.IncludeToc && context.Steps.Count > 0)
        {
            sb.Append("## 操作步骤\n\n");
            foreach (RenderedStep s in context.Steps)
            {
                string label = FirstLine(s.Text);
                sb.Append("- [")
                  .Append(options.IncludeStepNumbers ? $"{s.Index}. {EscapeInline(label)}" : EscapeInline(label))
                  .Append("](#")
                  .Append(AnchorOf(s.Index))
                  .Append(")\n");
            }

            sb.Append('\n');
        }

        done++;
        progress?.Report(new ExportProgress(done, total, "写入正文"));

        // ---------- 步骤正文 ----------
        foreach (RenderedStep s in context.Steps)
        {
            ct.ThrowIfCancellationRequested();

            string heading = options.IncludeStepNumbers
                ? $"{s.Index}. {EscapeInline(FirstLine(s.Text))}"
                : EscapeInline(FirstLine(s.Text));

            // 显式锚点：中文标题在各家 Markdown 渲染器里的自动锚点规则不一致，
            // 自己插一个 <a id> 才能保证目录点得动。
            sb.Append("<a id=\"").Append(AnchorOf(s.Index)).Append("\"></a>\n\n");
            sb.Append("## ").Append(heading).Append("\n\n");

            if (s.HasImage)
            {
                string src = await MaterializeAsync(s, assetDir, assetFolder, md.EmbedBase64, ct)
                    .ConfigureAwait(false);
                sb.Append("![步骤 ").Append(s.Index.ToString(CultureInfo.InvariantCulture))
                  .Append("](").Append(src).Append(")\n\n");
            }

            if (!string.IsNullOrWhiteSpace(s.Note))
            {
                foreach (string line in SplitLines(s.Note!))
                {
                    sb.Append("> ").Append(line).Append('\n');
                }

                sb.Append('\n');
            }

            done++;
            progress?.Report(new ExportProgress(done, total, $"写入步骤 {s.Index}"));
        }

        // ---------- 页脚 ----------
        sb.Append("---\n\n");
        sb.Append("*由「点录 ClickDoc」于 ")
          .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
          .Append(" 生成 · 全程本地处理，本软件无任何网络请求。*\n");

        // UTF-8 无 BOM：绝大多数 Markdown 工具链对 BOM 不友好
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        await File.WriteAllTextAsync(outputPath, sb.ToString(), utf8NoBom, ct).ConfigureAwait(false);

        sw.Stop();
        long size = new FileInfo(outputPath).Length;

        _logger.LogInformation(
            "Markdown 导出完成：{Path}（{Size} 字节，{Ms} ms）",
            outputPath,
            size,
            sw.ElapsedMilliseconds);

        progress?.Report(new ExportProgress(total, total, "完成"));
        return ExportResult.Ok(ExportFormat.Markdown, outputPath, size, sw.ElapsedMilliseconds);
    }

    // ============================================================
    //  内部工具
    // ============================================================

    /// <summary>把预渲染图落到导出目录（或转 base64），返回 Markdown 里可直接用的 src。</summary>
    private static async Task<string> MaterializeAsync(
        RenderedStep step,
        string assetDir,
        string assetFolder,
        bool embedBase64,
        CancellationToken ct)
    {
        byte[] bytes = await File.ReadAllBytesAsync(step.ImagePath, ct).ConfigureAwait(false);

        if (embedBase64)
        {
            return "data:image/png;base64," + Convert.ToBase64String(bytes);
        }

        string fileName = $"{step.Index:D3}.png";
        string dest = Path.Combine(assetDir, fileName);
        await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);

        // 相对路径统一正斜杠，跨平台 / 各家渲染器都认
        return $"./{assetFolder}/{fileName}";
    }

    internal static RenderedStep? FindCover(IExportContext context)
    {
        Guid coverId = context.Guide.CoverStepId;
        if (coverId != Guid.Empty)
        {
            foreach (RenderedStep s in context.Steps)
            {
                if (s.Step.Id == coverId && s.HasImage)
                {
                    return s;
                }
            }
        }

        foreach (RenderedStep s in context.Steps)
        {
            if (s.HasImage)
            {
                return s;
            }
        }

        return null;
    }

    internal static string AnchorOf(int index)
        => "clickdoc-step-" + index.ToString(CultureInfo.InvariantCulture);

    internal static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "（未填写）";
        }

        int idx = text.IndexOfAny(new[] { '\r', '\n' });
        string line = idx < 0 ? text : text[..idx];
        return line.Trim();
    }

    internal static IEnumerable<string> SplitLines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal)
               .Replace('\r', '\n')
               .Split('\n');

    private static void AppendMetaLine(StringBuilder sb, Guide guide)
    {
        var parts = new List<string>(4);

        if (!string.IsNullOrWhiteSpace(guide.Context.PrimaryApp))
        {
            parts.Add($"**应用**：{EscapeInline(guide.Context.PrimaryApp)}");
        }

        if (!string.IsNullOrWhiteSpace(guide.Context.Os))
        {
            parts.Add($"**系统**：{EscapeInline(guide.Context.Os)}");
        }

        if (!string.IsNullOrWhiteSpace(guide.Context.ScreenResolution))
        {
            parts.Add($"**分辨率**：{EscapeInline(guide.Context.ScreenResolution)}");
        }

        parts.Add($"**步骤**：{guide.Steps.Count.ToString(CultureInfo.InvariantCulture)} 步");

        sb.Append(string.Join(" · ", parts)).Append("\n\n");
    }

    private static void AppendYaml(StringBuilder sb, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        sb.Append(key).Append(": ").Append(YamlScalar(value!)).Append('\n');
    }

    /// <summary>YAML 标量：一律双引号包裹并转义，规避冒号/井号/中文引号带来的解析歧义。</summary>
    private static string YamlScalar(string value)
    {
        string escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

        return "\"" + escaped + "\"";
    }

    /// <summary>转义会破坏行内结构的 Markdown 字符（标题/目录用，正文段落不动）。</summary>
    private static string EscapeInline(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            if (c is '[' or ']' or '*' or '_' or '`' or '<' or '>' or '|' or '\\')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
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
