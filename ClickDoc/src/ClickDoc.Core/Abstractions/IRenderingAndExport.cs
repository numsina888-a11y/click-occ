using ClickDoc.Core.Models;

namespace ClickDoc.Core.Abstractions;

/// <summary>
/// 单步渲染参数。<see cref="BurnAllRedactions"/> 是安全红线 R-2 的开关：
/// 编辑器预览只销毁 Permanent 的；导出一律 true，无条件销毁全部。
/// </summary>
public sealed class StepRenderOptions
{
    /// <summary>输出宽度（像素）。&lt;=0 表示不缩放。</summary>
    public int TargetWidth { get; set; } = 1280;

    public bool IncludeAnnotations { get; set; } = true;

    /// <summary>true = 无条件销毁全部打码区像素（导出路径必须为 true）。</summary>
    public bool BurnAllRedactions { get; set; }

    public string AccentColor { get; set; } = "#E8590C";

    public bool DrawCursor { get; set; }

    public BadgeStyle BadgeStyle { get; set; } = BadgeStyle.Circle;

    public static StepRenderOptions ForExport(int width, string accentColor) => new()
    {
        TargetWidth = width,
        IncludeAnnotations = true,
        BurnAllRedactions = true,
        AccentColor = accentColor,
    };

    public static StepRenderOptions ForPreview(int width, string accentColor) => new()
    {
        TargetWidth = width,
        IncludeAnnotations = true,
        BurnAllRedactions = false,
        AccentColor = accentColor,
    };

    public static StepRenderOptions ForThumbnail(int width) => new()
    {
        TargetWidth = width,
        IncludeAnnotations = true,
        BurnAllRedactions = true,
        AccentColor = "#E8590C",
    };
}

/// <summary>预渲染后的步骤，供各导出器共享。</summary>
public sealed class RenderedStep
{
    public Step Step { get; set; } = new();

    public int Index { get; set; }

    /// <summary>已烧录打码 + 标注的 PNG 文件绝对路径（位于导出临时目录）。</summary>
    public string ImagePath { get; set; } = string.Empty;

    public int ImageWidth { get; set; }

    public int ImageHeight { get; set; }

    /// <summary>EffectiveText() 的快照。</summary>
    public string Text { get; set; } = string.Empty;

    public string? Note { get; set; }

    public bool HasImage => !string.IsNullOrEmpty(ImagePath) && File.Exists(ImagePath);
}

/// <summary>
/// 标注渲染器。管线固定：载入 raw → 裁剪 → 打码销毁 → 绘制标注 → 缩放输出。
/// 顺序不可调整（缩放在后可防止马赛克被插值还原）。
/// </summary>
public interface IAnnotationRenderer
{
    Task<byte[]> RenderStepAsync(Guide guide, Step step, StepRenderOptions options, CancellationToken ct);

    Task<byte[]> RenderThumbnailAsync(Guide guide, Step step, int maxWidth, CancellationToken ct);

    /// <summary>
    /// 「永久应用打码」：改写 raw 原图并清空对应 Redaction。
    /// 这是唯一允许修改 raw 的路径，调用前 UI 必须二次确认。
    /// </summary>
    Task ApplyRedactionsToRawAsync(Guide guide, Step step, CancellationToken ct);

    /// <summary>解析资产相对路径为绝对路径的委托，由 DI 在构造时注入仓储实现。</summary>
    Func<Guide, string, string>? AssetResolver { get; set; }
}

/// <summary>导出上下文：一次导出内共享的预渲染结果与临时目录。</summary>
public interface IExportContext : IDisposable
{
    Guide Guide { get; }

    string GuideDir { get; }

    /// <summary>%TEMP%\ClickDoc\{guideId}\，导出结束必删。</summary>
    string WorkDir { get; }

    IReadOnlyList<RenderedStep> Steps { get; }

    Task PrepareAsync(ExportOptions options, IProgress<ExportProgress>? progress, CancellationToken ct);
}

/// <summary>单一格式渲染器。新增格式 = 新增一个实现，不动数据层。</summary>
public interface IExporter
{
    ExportFormat Format { get; }

    Task<ExportResult> ExportAsync(
        IExportContext context,
        ExportOptions options,
        IProgress<ExportProgress>? progress,
        CancellationToken ct);
}

public interface IExportService
{
    Task<ExportResult> ExportAsync(
        Guide guide,
        ExportOptions options,
        IProgress<ExportProgress>? progress,
        CancellationToken ct);

    /// <summary>体积预估（GIF >10MB 需预警）。返回字节数。</summary>
    Task<long> EstimateSizeAsync(Guide guide, ExportOptions options, CancellationToken ct);

    /// <summary>支持的格式集合。</summary>
    IReadOnlyList<ExportFormat> SupportedFormats { get; }
}

public sealed class DiagnosticsSnapshot
{
    public int TotalResolutions { get; set; }

    public int UiaHits { get; set; }

    public int OcrHits { get; set; }

    public int FallbackHits { get; set; }

    public int ManualHits { get; set; }

    public double AvgResolutionMs { get; set; }

    public long MaxResolutionMs { get; set; }

    public int HookHeartbeatOk { get; set; }

    public int HookHeartbeatFailed { get; set; }

    public DateTimeOffset? LastHookCallbackUtc { get; set; }

    public int ExportSuccess { get; set; }

    public int ExportFailed { get; set; }

    public Dictionary<string, int> ExportByFormat { get; set; } = new();

    public double UiaHitRate => TotalResolutions == 0 ? 0d : UiaHits * 100d / TotalResolutions;

    public double OcrRescueRate => TotalResolutions == 0 ? 0d : OcrHits * 100d / TotalResolutions;

    public double FallbackRate
        => TotalResolutions == 0 ? 0d : (FallbackHits + ManualHits) * 100d / TotalResolutions;

    public double ExportSuccessRate
    {
        get
        {
            int total = ExportSuccess + ExportFailed;
            return total == 0 ? 0d : ExportSuccess * 100d / total;
        }
    }
}

/// <summary>本地埋点。只写本地日志文件，绝不上报（软件无任何网络请求）。</summary>
public interface ISessionMetrics
{
    void RecordResolution(ResolvedBy by, long elapsedMs);

    void RecordHookHeartbeat(bool alive);

    void RecordHookCallback(DateTimeOffset utc);

    void RecordExport(ExportFormat format, bool ok, long elapsedMs);

    DiagnosticsSnapshot Snapshot();

    void Reset();
}
