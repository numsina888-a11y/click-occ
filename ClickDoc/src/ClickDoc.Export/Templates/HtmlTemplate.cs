using System.Globalization;
using System.Text;

namespace ClickDoc.Export.Templates;

/// <summary>HTML 导出模板的数据入参。</summary>
public sealed class HtmlTemplateModel
{
    public string Title { get; set; } = string.Empty;

    /// <summary>已渲染为 HTML 的简介（可为空）。</summary>
    public string DescriptionHtml { get; set; } = string.Empty;

    /// <summary>#RRGGBB 品牌色。</summary>
    public string AccentColor { get; set; } = "#E8590C";

    public bool DarkMode { get; set; }

    /// <summary>封面图 src（base64 或相对路径），为空则不渲染封面。</summary>
    public string? CoverSrc { get; set; }

    public string? PrimaryApp { get; set; }

    public string? OsInfo { get; set; }

    public string? ScreenInfo { get; set; }

    public int StepCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>已渲染好的目录 HTML（为空则不输出目录区块）。</summary>
    public string TocHtml { get; set; } = string.Empty;

    /// <summary>已渲染好的步骤列表 HTML。</summary>
    public string StepsHtml { get; set; } = string.Empty;

    public string AppVersion { get; set; } = "0.1.0";
}

/// <summary>
/// 导出 HTML 的骨架 + 内联 CSS。
///
/// <para>
/// 设计取值全部对齐高保真原型 <c>clickdoc-editor.html</c> 的 CSS 变量
/// （<c>--primary #E8590C</c> / <c>--bg #F1F3F6</c> / <c>--surface #FFFFFF</c> /
/// <c>--border #ECEFF3</c> / <c>--text #1F2430</c>、圆角 8/12/16），
/// 让导出的网页和软件本身是同一套视觉语言。
/// </para>
///
/// <para>
/// CSS 全部内联、不引任何 CDN、不带任何 <c>&lt;script src&gt;</c>：
/// 导出的 HTML 双击即可离线打开，与"本软件无任何网络请求"的承诺一致。
/// </para>
/// </summary>
public static class HtmlTemplate
{
    public const string DefaultAccent = "#E8590C";

    /// <summary>组装完整 HTML 文档。</summary>
    public static string Build(HtmlTemplateModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        string accent = NormalizeColor(model.AccentColor, DefaultAccent);
        var sb = new StringBuilder(16 * 1024);

        sb.Append("<!DOCTYPE html>\n");
        sb.Append("<html lang=\"zh-CN\">\n<head>\n");
        sb.Append("<meta charset=\"utf-8\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        sb.Append("<meta name=\"generator\" content=\"点录 ClickDoc ")
          .Append(Escape(model.AppVersion))
          .Append("\">\n");
        sb.Append("<title>").Append(Escape(model.Title)).Append("</title>\n");
        sb.Append("<style>\n").Append(BuildCss(accent, model.DarkMode)).Append("\n</style>\n");
        sb.Append("</head>\n<body>\n");

        sb.Append("<div class=\"page\">\n");

        // ---------- 头部 ----------
        sb.Append("<header class=\"doc-head\">\n");
        sb.Append("  <div class=\"brand\"><span class=\"brand__mark\">点</span><span class=\"brand__name\">点录 ClickDoc</span></div>\n");
        sb.Append("  <h1 class=\"doc-title\">").Append(Escape(model.Title)).Append("</h1>\n");

        sb.Append("  <div class=\"meta\">\n");
        AppendMeta(sb, "步骤", model.StepCount.ToString(CultureInfo.InvariantCulture) + " 步");
        AppendMeta(sb, "应用", model.PrimaryApp);
        AppendMeta(sb, "系统", model.OsInfo);
        AppendMeta(sb, "分辨率", model.ScreenInfo);
        AppendMeta(sb, "更新", model.UpdatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.Append("  </div>\n");

        if (!string.IsNullOrWhiteSpace(model.DescriptionHtml))
        {
            sb.Append("  <div class=\"doc-desc\">").Append(model.DescriptionHtml).Append("</div>\n");
        }

        sb.Append("</header>\n");

        // ---------- 封面 ----------
        if (!string.IsNullOrWhiteSpace(model.CoverSrc))
        {
            sb.Append("<figure class=\"cover\"><img src=\"")
              .Append(Escape(model.CoverSrc!))
              .Append("\" alt=\"封面\"></figure>\n");
        }

        // ---------- 目录 ----------
        if (!string.IsNullOrWhiteSpace(model.TocHtml))
        {
            sb.Append("<nav class=\"toc\">\n  <div class=\"toc__title\">操作步骤</div>\n");
            sb.Append(model.TocHtml);
            sb.Append("</nav>\n");
        }

        // ---------- 正文 ----------
        sb.Append("<main class=\"steps\">\n").Append(model.StepsHtml).Append("</main>\n");

        // ---------- 页脚 ----------
        sb.Append("<footer class=\"doc-foot\">\n");
        sb.Append("  <span class=\"pill\">免费 · 本地</span>\n");
        sb.Append("  <span>由「点录 ClickDoc」于 ")
          .Append(Escape(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))
          .Append(" 生成 · 全程本地处理，本软件无任何网络请求</span>\n");
        sb.Append("</footer>\n");

        sb.Append("</div>\n</body>\n</html>\n");
        return sb.ToString();
    }

    /// <summary>单个步骤卡片。<paramref name="imgSrc"/> 为空时只出文字。</summary>
    public static string BuildStepCard(
        int index,
        string titleHtml,
        string? imgSrc,
        string? noteHtml,
        bool showNumber)
    {
        var sb = new StringBuilder(1024);
        sb.Append("<section class=\"step\" id=\"step-")
          .Append(index.ToString(CultureInfo.InvariantCulture))
          .Append("\">\n");

        sb.Append("  <div class=\"step__head\">\n");
        if (showNumber)
        {
            sb.Append("    <span class=\"step__badge\">")
              .Append(index.ToString(CultureInfo.InvariantCulture))
              .Append("</span>\n");
        }

        sb.Append("    <h2 class=\"step__title\">").Append(titleHtml).Append("</h2>\n");
        sb.Append("  </div>\n");

        if (!string.IsNullOrWhiteSpace(imgSrc))
        {
            sb.Append("  <figure class=\"step__shot\"><img loading=\"lazy\" src=\"")
              .Append(Escape(imgSrc!))
              .Append("\" alt=\"步骤 ")
              .Append(index.ToString(CultureInfo.InvariantCulture))
              .Append("\"></figure>\n");
        }

        if (!string.IsNullOrWhiteSpace(noteHtml))
        {
            sb.Append("  <div class=\"step__note\">").Append(noteHtml).Append("</div>\n");
        }

        sb.Append("</section>\n");
        return sb.ToString();
    }

    /// <summary>目录条目。</summary>
    public static string BuildTocItem(int index, string text, bool showNumber)
    {
        string num = showNumber
            ? $"<span class=\"toc__num\">{index.ToString(CultureInfo.InvariantCulture)}</span>"
            : string.Empty;

        return $"  <a class=\"toc__item\" href=\"#step-{index.ToString(CultureInfo.InvariantCulture)}\">{num}<span>{Escape(text)}</span></a>\n";
    }

    public static string Escape(string? text)
        => string.IsNullOrEmpty(text) ? string.Empty : System.Net.WebUtility.HtmlEncode(text);

    // ============================================================
    //  CSS
    // ============================================================

    private static void AppendMeta(StringBuilder sb, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        sb.Append("    <span class=\"meta__item\"><b>")
          .Append(Escape(label))
          .Append("</b>")
          .Append(Escape(value))
          .Append("</span>\n");
    }

    private static string NormalizeColor(string? color, string fallback)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return fallback;
        }

        string c = color.Trim();
        if (c.Length is not (4 or 7) || c[0] != '#')
        {
            return fallback;
        }

        for (int i = 1; i < c.Length; i++)
        {
            if (!Uri.IsHexDigit(c[i]))
            {
                return fallback;
            }
        }

        return c;
    }

    private static string BuildCss(string accent, bool dark)
    {
        // 亮/暗两套令牌，其余规则完全共用
        string tokens = dark
            ? $$"""
                  --primary: {{accent}};
                  --primary-tint: rgba(232,89,12,.14);
                  --bg: #14171D;
                  --surface: #1B1F27;
                  --surface-2: #212630;
                  --border: #2A303B;
                  --border-2: #333A47;
                  --text: #E8EAEE;
                  --text-2: #A0A7B4;
                  --text-3: #767E8C;
                """
            : $$"""
                  --primary: {{accent}};
                  --primary-tint: #FFF3EC;
                  --bg: #F1F3F6;
                  --surface: #FFFFFF;
                  --surface-2: #FAFBFC;
                  --border: #ECEFF3;
                  --border-2: #E2E6EC;
                  --text: #1F2430;
                  --text-2: #6B7280;
                  --text-3: #9CA3AF;
                """;

        return $$"""
                 :root {
                 {{tokens}}
                   --r-sm: 8px;
                   --r-md: 12px;
                   --r-lg: 16px;
                   --r-pill: 999px;
                   --sh-sm: 0 1px 2px rgba(20,28,46,.05), 0 2px 6px rgba(20,28,46,.04);
                   --sh-md: 0 6px 20px rgba(20,28,46,.10), 0 2px 6px rgba(20,28,46,.05);
                 }
                 * { box-sizing: border-box; }
                 html, body { margin: 0; padding: 0; }
                 body {
                   background: var(--bg);
                   color: var(--text);
                   font-family: "Microsoft YaHei UI", "Microsoft YaHei", -apple-system, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif;
                   font-size: 15px;
                   line-height: 1.75;
                   -webkit-font-smoothing: antialiased;
                 }
                 .page { max-width: 940px; margin: 0 auto; padding: 36px 20px 72px; }

                 /* ---------- head ---------- */
                 .doc-head {
                   background: var(--surface); border: 1px solid var(--border);
                   border-radius: var(--r-lg); box-shadow: var(--sh-sm);
                   padding: 26px 28px 22px; margin-bottom: 20px;
                 }
                 .brand { display: flex; align-items: center; gap: 9px; margin-bottom: 14px; }
                 .brand__mark {
                   width: 26px; height: 26px; border-radius: var(--r-sm);
                   background: linear-gradient(135deg, var(--primary), #FF9A4D);
                   color: #fff; font-size: 14px; font-weight: 700;
                   display: inline-grid; place-items: center;
                 }
                 .brand__name { font-size: 13px; font-weight: 600; color: var(--text-2); }
                 .doc-title { margin: 0 0 14px; font-size: 27px; line-height: 1.35; font-weight: 700; letter-spacing: -.3px; }
                 .meta { display: flex; flex-wrap: wrap; gap: 8px; }
                 .meta__item {
                   font-size: 12.5px; color: var(--text-2); background: var(--surface-2);
                   border: 1px solid var(--border); border-radius: var(--r-pill); padding: 3px 12px;
                 }
                 .meta__item b { font-weight: 600; color: var(--text-3); margin-right: 6px; }
                 .doc-desc { margin-top: 16px; color: var(--text-2); font-size: 14.5px; }
                 .doc-desc p:first-child { margin-top: 0; }
                 .doc-desc p:last-child { margin-bottom: 0; }

                 /* ---------- cover ---------- */
                 .cover { margin: 0 0 20px; }
                 .cover img {
                   width: 100%; display: block; border-radius: var(--r-lg);
                   border: 1px solid var(--border); box-shadow: var(--sh-md);
                 }

                 /* ---------- toc ---------- */
                 .toc {
                   background: var(--surface); border: 1px solid var(--border);
                   border-radius: var(--r-lg); box-shadow: var(--sh-sm);
                   padding: 18px 22px; margin-bottom: 20px;
                 }
                 .toc__title { font-size: 13px; font-weight: 700; color: var(--text-3); letter-spacing: .5px; margin-bottom: 10px; }
                 .toc__item {
                   display: flex; align-items: flex-start; gap: 10px;
                   padding: 6px 8px; border-radius: var(--r-sm);
                   color: var(--text); text-decoration: none; font-size: 14px;
                 }
                 .toc__item:hover { background: var(--surface-2); color: var(--primary); }
                 .toc__num {
                   flex: 0 0 auto; min-width: 22px; height: 22px; padding: 0 6px;
                   border-radius: var(--r-pill); background: var(--primary-tint);
                   color: var(--primary); font-size: 12px; font-weight: 700;
                   display: inline-grid; place-items: center; margin-top: 2px;
                 }

                 /* ---------- steps ---------- */
                 .step {
                   background: var(--surface); border: 1px solid var(--border);
                   border-radius: var(--r-lg); box-shadow: var(--sh-sm);
                   padding: 22px 24px; margin-bottom: 18px;
                 }
                 .step__head { display: flex; align-items: flex-start; gap: 12px; }
                 .step__badge {
                   flex: 0 0 auto; width: 28px; height: 28px; border-radius: 50%;
                   background: var(--primary); color: #fff;
                   font-size: 13.5px; font-weight: 700;
                   display: inline-grid; place-items: center; margin-top: 3px;
                   box-shadow: 0 3px 10px rgba(232,89,12,.28);
                 }
                 .step__title { margin: 0; font-size: 17px; font-weight: 600; line-height: 1.6; }
                 .step__shot { margin: 16px 0 0; }
                 .step__shot img {
                   width: 100%; display: block; border-radius: var(--r-md);
                   border: 1px solid var(--border-2);
                 }
                 .step__note {
                   margin-top: 14px; padding: 12px 14px;
                   background: var(--primary-tint); border-left: 3px solid var(--primary);
                   border-radius: var(--r-sm); color: var(--text-2); font-size: 14px;
                 }
                 .step__note p:first-child { margin-top: 0; }
                 .step__note p:last-child { margin-bottom: 0; }
                 .step code, .doc-desc code {
                   background: var(--surface-2); border: 1px solid var(--border);
                   border-radius: 5px; padding: 1px 6px; font-size: 13px;
                   font-family: Consolas, "Cascadia Mono", monospace;
                 }

                 /* ---------- foot ---------- */
                 .doc-foot {
                   display: flex; align-items: center; gap: 10px; flex-wrap: wrap;
                   margin-top: 28px; padding-top: 18px;
                   border-top: 1px solid var(--border);
                   font-size: 12.5px; color: var(--text-3);
                 }
                 .pill {
                   background: var(--primary-tint); color: var(--primary);
                   border-radius: var(--r-pill); padding: 2px 10px;
                   font-weight: 600; font-size: 12px;
                 }

                 /* ---------- print ---------- */
                 @media print {
                   body { background: #fff; }
                   .page { max-width: none; padding: 0; }
                   .step, .toc, .doc-head { box-shadow: none; break-inside: avoid; }
                   .toc__item { color: var(--text); }
                 }
                 """;
    }
}
