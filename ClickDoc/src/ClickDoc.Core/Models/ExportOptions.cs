namespace ClickDoc.Core.Models;

public enum ExportFormat
{
    Markdown,
    Html,
    Pdf,
    Gif,
    Mp4,
    Png,
    Jpeg,

    /// <summary>v0.1 不实现，枚举预留（与 PRD P1 一致）。</summary>
    Docx,
}

public enum PdfPageSize
{
    A4,
    Letter,
}

public sealed class MarkdownOptions
{
    /// <summary>true 时图片以 base64 内嵌，产出单文件 .md。</summary>
    public bool EmbedBase64 { get; set; }

    public bool YamlFrontMatter { get; set; } = true;

    /// <summary>相对图片目录名，导出目录下会创建该子目录。</summary>
    public string AssetFolderName { get; set; } = "assets";
}

public sealed class HtmlOptions
{
    /// <summary>true = 单文件（图片 base64 内联）；false = 分离资源目录。</summary>
    public bool SingleFile { get; set; } = true;

    public string AssetFolderName { get; set; } = "assets";

    public bool DarkMode { get; set; }
}

public sealed class PdfOptions
{
    public PdfPageSize PageSize { get; set; } = PdfPageSize.A4;

    /// <summary>每页步骤数，1–4。</summary>
    public int StepsPerPage { get; set; } = 2;

    public bool ShowHeader { get; set; } = true;

    public bool ShowFooter { get; set; } = true;

    /// <summary>中文字体名。缺失时 QuestPDF 会回退到系统字体。</summary>
    public string FontFamily { get; set; } = "Microsoft YaHei";
}

/// <summary>GIF/MP4 共用的视频参数基类。</summary>
public abstract class VideoOptions
{
    public int Width { get; set; } = 800;

    /// <summary>每帧停留毫秒。</summary>
    public int FrameDurationMs { get; set; } = 1800;

    /// <summary>最后一帧额外停留毫秒。</summary>
    public int LastFrameHoldMs { get; set; } = 3000;

    public bool ShowTextBar { get; set; } = true;

    /// <summary>#RRGGBB letterbox 补边色。</summary>
    public string BackgroundColor { get; set; } = "#1F2430";
}

public sealed class GifOptions : VideoOptions
{
    /// <summary>0 = 无限循环。</summary>
    public int LoopCount { get; set; }

    /// <summary>帧间交叉淡入帧数，0 = 关闭。</summary>
    public int CrossfadeFrames { get; set; }

    public int Fps { get; set; } = 10;
}

public sealed class Mp4Options : VideoOptions
{
    public int Fps { get; set; } = 30;

    /// <summary>Ken Burns 缓慢推近，提升"演示视频"观感。</summary>
    public bool KenBurns { get; set; } = true;

    public int CrossfadeFrames { get; set; } = 8;

    /// <summary>libx264 CRF，越小越清晰。</summary>
    public int Crf { get; set; } = 20;
}

public sealed class ExportOptions
{
    public ExportFormat Format { get; set; } = ExportFormat.Markdown;

    /// <summary>输出文件的绝对路径（GIF/MP4/PDF/MD/HTML 均为文件路径）。</summary>
    public string OutputPath { get; set; } = string.Empty;

    public bool IncludeCover { get; set; } = true;

    public bool IncludeToc { get; set; } = true;

    public bool IncludeStepNumbers { get; set; } = true;

    /// <summary>渲染图的最大宽度（像素）。</summary>
    public int ImageMaxWidth { get; set; } = 1280;

    /// <summary>存在占位步骤时是否仍继续导出。默认 false = 阻断并提示。</summary>
    public bool AllowPlaceholders { get; set; }

    public MarkdownOptions Markdown { get; set; } = new();

    public HtmlOptions Html { get; set; } = new();

    public PdfOptions Pdf { get; set; } = new();

    public GifOptions Gif { get; set; } = new();

    public Mp4Options Mp4 { get; set; } = new();

    /// <summary>ffmpeg 可执行文件路径（由 AppSettings 注入，供 FFmpegLocator 优先使用）。</summary>
    public string? FFMpegPath { get; set; }

    public ExportOptions Clone() => new()
    {
        Format = Format,
        OutputPath = OutputPath,
        IncludeCover = IncludeCover,
        IncludeToc = IncludeToc,
        IncludeStepNumbers = IncludeStepNumbers,
        ImageMaxWidth = ImageMaxWidth,
        AllowPlaceholders = AllowPlaceholders,
        FFMpegPath = FFMpegPath,
        Markdown = new MarkdownOptions
        {
            EmbedBase64 = Markdown.EmbedBase64,
            YamlFrontMatter = Markdown.YamlFrontMatter,
            AssetFolderName = Markdown.AssetFolderName,
        },
        Html = new HtmlOptions
        {
            SingleFile = Html.SingleFile,
            AssetFolderName = Html.AssetFolderName,
            DarkMode = Html.DarkMode,
        },
        Pdf = new PdfOptions
        {
            PageSize = Pdf.PageSize,
            StepsPerPage = Pdf.StepsPerPage,
            ShowHeader = Pdf.ShowHeader,
            ShowFooter = Pdf.ShowFooter,
            FontFamily = Pdf.FontFamily,
        },
        Gif = new GifOptions
        {
            Width = Gif.Width,
            FrameDurationMs = Gif.FrameDurationMs,
            LastFrameHoldMs = Gif.LastFrameHoldMs,
            ShowTextBar = Gif.ShowTextBar,
            BackgroundColor = Gif.BackgroundColor,
            LoopCount = Gif.LoopCount,
            CrossfadeFrames = Gif.CrossfadeFrames,
            Fps = Gif.Fps,
        },
        Mp4 = new Mp4Options
        {
            Width = Mp4.Width,
            FrameDurationMs = Mp4.FrameDurationMs,
            LastFrameHoldMs = Mp4.LastFrameHoldMs,
            ShowTextBar = Mp4.ShowTextBar,
            BackgroundColor = Mp4.BackgroundColor,
            Fps = Mp4.Fps,
            KenBurns = Mp4.KenBurns,
            CrossfadeFrames = Mp4.CrossfadeFrames,
            Crf = Mp4.Crf,
        },
    };

    /// <summary>取当前格式对应的视频参数（非视频格式返回 null）。</summary>
    public VideoOptions? VideoOptionsForFormat() => Format switch
    {
        ExportFormat.Gif => Gif,
        ExportFormat.Mp4 => Mp4,
        _ => null,
    };
}

public sealed class ExportResult
{
    public bool Success { get; set; }

    public string OutputPath { get; set; } = string.Empty;

    public long FileSizeBytes { get; set; }

    public long ElapsedMs { get; set; }

    public ExportFormat Format { get; set; }

    public string? Message { get; set; }

    public static ExportResult Ok(ExportFormat format, string path, long bytes, long elapsedMs) => new()
    {
        Success = true,
        Format = format,
        OutputPath = path,
        FileSizeBytes = bytes,
        ElapsedMs = elapsedMs,
    };

    public static ExportResult Fail(ExportFormat format, string message) => new()
    {
        Success = false,
        Format = format,
        Message = message,
    };
}

public sealed class ExportProgress
{
    public int Current { get; set; }

    public int Total { get; set; }

    public string Stage { get; set; } = string.Empty;

    public ExportProgress()
    {
    }

    public ExportProgress(int current, int total, string stage)
    {
        Current = current;
        Total = total;
        Stage = stage;
    }

    public double Percent => Total <= 0 ? 0d : Math.Clamp(Current * 100d / Total, 0d, 100d);
}
