using System.Globalization;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace ClickDoc.Export.Templates;

/// <summary>
/// PDF 排版模板（QuestPDF <see cref="IDocument"/> 实现）。
///
/// <para>
/// 版式：封面页 → 目录页 → 分步图文页。每页步骤数由
/// <see cref="PdfOptions.StepsPerPage"/> 控制（1–4），图片高度按份额自动收敛，
/// 保证「一页 N 步」是真的 N 步，而不是靠自然流溢出。
/// </para>
///
/// <para>
/// 中文字体：默认 <c>Microsoft YaHei</c>。QuestPDF 走 SkiaSharp 取系统字体，
/// 找不到时会回退到默认字体（可能出现方块），因此设置页允许用户改字体名。
/// </para>
/// </summary>
public sealed class PdfDocumentTemplate : IDocument
{
    // 与 clickdoc-editor.html 同源的色板
    private const string ColorInk = "#1F2430";
    private const string ColorText2 = "#6B7280";
    private const string ColorText3 = "#9CA3AF";
    private const string ColorBorder = "#ECEFF3";
    private const string ColorSurface2 = "#FAFBFC";
    private const string ColorWhite = "#FFFFFF";

    private readonly Guide _guide;
    private readonly IReadOnlyList<RenderedStep> _steps;
    private readonly ExportOptions _options;
    private readonly string? _coverImagePath;
    private readonly string _accent;
    private readonly string _accentTint;
    private readonly float _maxImageHeight;

    public PdfDocumentTemplate(
        Guide guide,
        IReadOnlyList<RenderedStep> steps,
        ExportOptions options,
        string? coverImagePath)
    {
        _guide = guide ?? throw new ArgumentNullException(nameof(guide));
        _steps = steps ?? throw new ArgumentNullException(nameof(steps));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _coverImagePath = coverImagePath;

        _accent = NormalizeHex(guide.Theme.AccentColor, "#E8590C");
        _accentTint = "#FFF3EC";
        _maxImageHeight = ComputeMaxImageHeight(options);
    }

    /// <inheritdoc />
    public DocumentMetadata GetMetadata() => new()
    {
        Title = string.IsNullOrWhiteSpace(_guide.Title) ? "未命名指南" : _guide.Title,
        Author = "点录 ClickDoc",
        Creator = "点录 ClickDoc " + _guide.Context.AppVersion,
        Subject = _guide.Description,
        Keywords = string.Join(", ", _guide.Tags),
    };

    /// <inheritdoc />
    public DocumentSettings GetSettings() => DocumentSettings.Default;

    /// <inheritdoc />
    public void Compose(IDocumentContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        PdfOptions pdf = _options.Pdf;
        string font = string.IsNullOrWhiteSpace(pdf.FontFamily) ? "Microsoft YaHei" : pdf.FontFamily;

        container.Page(page =>
        {
            page.Size(pdf.PageSize == PdfPageSize.Letter ? PageSizes.Letter : PageSizes.A4);
            page.Margin(1.6f, Unit.Centimetre);
            page.PageColor(ColorWhite);
            page.DefaultTextStyle(x => x
                .FontFamily(font)
                .FontSize(10.5f)
                .FontColor(ColorInk)
                .LineHeight(1.5f));

            if (pdf.ShowHeader)
            {
                page.Header().Element(ComposeHeader);
            }

            page.Content().Element(ComposeBody);

            if (pdf.ShowFooter)
            {
                page.Footer().Element(ComposeFooter);
            }
        });
    }

    // ============================================================
    //  页眉 / 页脚
    // ============================================================

    private void ComposeHeader(IContainer container)
    {
        container
            .PaddingBottom(8)
            .BorderBottom(1)
            .BorderColor(ColorBorder)
            .Row(row =>
            {
                row.ConstantItem(16)
                   .Height(16)
                   .Background(_accent)
                   .AlignCenter()
                   .AlignMiddle()
                   .Text("点")
                   .FontSize(9)
                   .Bold()
                   .FontColor(ColorWhite);

                row.RelativeItem()
                   .PaddingLeft(8)
                   .AlignMiddle()
                   .Text(_guide.Title)
                   .FontSize(9.5f)
                   .SemiBold()
                   .FontColor(ColorText2);

                row.AutoItem()
                   .AlignMiddle()
                   .Text("点录 ClickDoc")
                   .FontSize(9)
                   .FontColor(ColorText3);
            });
    }

    private void ComposeFooter(IContainer container)
    {
        container
            .PaddingTop(8)
            .BorderTop(1)
            .BorderColor(ColorBorder)
            .Row(row =>
            {
                row.RelativeItem()
                   .Text("免费 · 本地 · 本软件无任何网络请求")
                   .FontSize(8.5f)
                   .FontColor(ColorText3);

                row.AutoItem().Text(text =>
                {
                    text.DefaultTextStyle(s => s.FontSize(8.5f).FontColor(ColorText3));
                    text.CurrentPageNumber();
                    text.Span(" / ");
                    text.TotalPages();
                });
            });
    }

    // ============================================================
    //  正文
    // ============================================================

    private void ComposeBody(IContainer container)
    {
        container.PaddingVertical(10).Column(column =>
        {
            column.Spacing(0);

            bool needBreak = false;

            if (_options.IncludeCover)
            {
                column.Item().Element(ComposeCover);
                needBreak = true;
            }

            if (_options.IncludeToc && _steps.Count > 0)
            {
                if (needBreak)
                {
                    column.Item().PageBreak();
                }

                column.Item().Element(ComposeToc);
                needBreak = true;
            }

            if (_steps.Count == 0)
            {
                return;
            }

            if (needBreak)
            {
                column.Item().PageBreak();
            }

            int perPage = Math.Clamp(_options.Pdf.StepsPerPage, 1, 4);

            for (int i = 0; i < _steps.Count; i++)
            {
                RenderedStep step = _steps[i];
                column.Item().PaddingBottom(14).Element(c => ComposeStep(c, step));

                bool lastOnPage = (i + 1) % perPage == 0;
                bool isLast = i == _steps.Count - 1;

                if (lastOnPage && !isLast)
                {
                    column.Item().PageBreak();
                }
            }
        });
    }

    private void ComposeCover(IContainer container)
    {
        container.Column(column =>
        {
            column.Spacing(10);

            column.Item()
                  .Text(string.IsNullOrWhiteSpace(_guide.Title) ? "未命名指南" : _guide.Title)
                  .FontSize(24)
                  .Bold()
                  .FontColor(ColorInk);

            if (!string.IsNullOrWhiteSpace(_guide.Description))
            {
                column.Item()
                      .Text(_guide.Description)
                      .FontSize(11)
                      .FontColor(ColorText2);
            }

            column.Item().Row(row =>
            {
                row.Spacing(8);
                AddChip(row, "步骤", _guide.Steps.Count.ToString(CultureInfo.InvariantCulture) + " 步");
                AddChip(row, "应用", _guide.Context.PrimaryApp);
                AddChip(row, "系统", _guide.Context.Os);
                AddChip(row, "分辨率", _guide.Context.ScreenResolution);
                row.RelativeItem();
            });

            column.Item()
                  .Text("更新于 " + _guide.UpdatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                  .FontSize(9.5f)
                  .FontColor(ColorText3);

            byte[]? cover = TryReadImage(_coverImagePath);
            if (cover is not null)
            {
                column.Item()
                      .PaddingTop(6)
                      .MaxHeight(340)
                      .Image(cover)
                      .FitArea();
            }
        });
    }

    private void ComposeToc(IContainer container)
    {
        container.Column(column =>
        {
            column.Spacing(4);

            column.Item()
                  .PaddingBottom(6)
                  .Text("操作步骤")
                  .FontSize(15)
                  .Bold()
                  .FontColor(ColorInk);

            foreach (RenderedStep step in _steps)
            {
                column.Item().Row(row =>
                {
                    if (_options.IncludeStepNumbers)
                    {
                        row.ConstantItem(24)
                           .Text(step.Index.ToString(CultureInfo.InvariantCulture) + ".")
                           .FontSize(10)
                           .SemiBold()
                           .FontColor(_accent);
                    }

                    row.RelativeItem()
                       .Text(FirstLine(step.Text))
                       .FontSize(10)
                       .FontColor(ColorText2);
                });
            }
        });
    }

    private void ComposeStep(IContainer container, RenderedStep step)
    {
        container.Column(column =>
        {
            column.Spacing(8);

            // ---- 标题行 ----
            column.Item().Row(row =>
            {
                if (_options.IncludeStepNumbers)
                {
                    row.ConstantItem(20)
                       .Height(20)
                       .Background(_accent)
                       .AlignCenter()
                       .AlignMiddle()
                       .Text(step.Index.ToString(CultureInfo.InvariantCulture))
                       .FontSize(10)
                       .Bold()
                       .FontColor(ColorWhite);

                    row.ConstantItem(9);
                }

                row.RelativeItem()
                   .AlignMiddle()
                   .Text(FirstLine(step.Text))
                   .FontSize(12.5f)
                   .SemiBold()
                   .FontColor(ColorInk);
            });

            // ---- 配图 ----
            byte[]? image = step.HasImage ? TryReadImage(step.ImagePath) : null;
            if (image is not null)
            {
                column.Item()
                      .MaxHeight(_maxImageHeight)
                      .Border(1)
                      .BorderColor(ColorBorder)
                      .Background(ColorSurface2)
                      .Image(image)
                      .FitArea();
            }

            // ---- 备注 ----
            if (!string.IsNullOrWhiteSpace(step.Note))
            {
                column.Item()
                      .Background(_accentTint)
                      .BorderLeft(3)
                      .BorderColor(_accent)
                      .PaddingVertical(7)
                      .PaddingHorizontal(10)
                      .Text(step.Note!)
                      .FontSize(10)
                      .FontColor(ColorText2);
            }
        });
    }

    // ============================================================
    //  工具
    // ============================================================

    private void AddChip(RowDescriptor row, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        row.AutoItem()
           .Background(ColorSurface2)
           .Border(1)
           .BorderColor(ColorBorder)
           .PaddingVertical(3)
           .PaddingHorizontal(9)
           .Text(text =>
           {
               text.DefaultTextStyle(s => s.FontSize(9));
               text.Span(label + " ").FontColor(ColorText3);
               text.Span(value!).FontColor(ColorText2).SemiBold();
           });
    }

    /// <summary>
    /// 按「每页步骤数」反推单张图的高度上限。
    /// A4/Letter 内容区高度减去页眉页脚与标题/备注的固定开销，再均分。
    /// </summary>
    private static float ComputeMaxImageHeight(ExportOptions options)
    {
        PdfOptions pdf = options.Pdf;

        // 1cm ≈ 28.35pt，页边距上下各 1.6cm
        float pageHeight = pdf.PageSize == PdfPageSize.Letter ? 792f : 842f;
        float margins = 2f * 1.6f * 28.35f;
        float chrome = (pdf.ShowHeader ? 30f : 0f) + (pdf.ShowFooter ? 26f : 0f) + 20f;

        float usable = pageHeight - margins - chrome;
        int perPage = Math.Clamp(pdf.StepsPerPage, 1, 4);

        // 每步除图片外还要放标题（约 24pt）、备注余量（约 34pt）和间距（约 22pt）
        float perStep = usable / perPage;
        float forImage = perStep - 80f;

        return Math.Clamp(forImage, 110f, 620f);
    }

    private static byte[]? TryReadImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return File.ReadAllBytes(path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "（未填写）";
        }

        int idx = text.IndexOfAny(new[] { '\r', '\n' });
        string line = idx < 0 ? text : text[..idx];
        return line.Trim();
    }

    private static string NormalizeHex(string? color, string fallback)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return fallback;
        }

        string c = color.Trim();
        if (c.Length != 7 || c[0] != '#')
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
}
