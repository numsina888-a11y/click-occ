using System.Text.Json.Serialization;

namespace ClickDoc.Core.Models;

public enum StepType
{
    Click,
    RightClick,
    DoubleClick,
    Type,
    Scroll,
    Hotkey,
    Drag,
    Text,
    Callout,
    WindowSwitch,
}

/// <summary>四级识别降级的落定结果。每一步都必须有值，不允许缺省推断。</summary>
public enum ResolvedBy
{
    Uia,
    Ocr,
    Fallback,
    Manual,
}

public enum FrameChoice
{
    Post,
    Pre,
}

public enum CalloutKind
{
    Info,
    Warning,
    Tip,
    Danger,
}

/// <summary>识别到的操作目标。坐标一律为图像坐标（已减去 MonitorOrigin）。</summary>
public sealed class StepTarget
{
    public string? Name { get; set; }

    public string? ControlType { get; set; }

    public string? LocalizedControlType { get; set; }

    public string? AutomationId { get; set; }

    public string? ClassName { get; set; }

    public string? ProcessName { get; set; }

    public string? WindowTitle { get; set; }

    /// <summary>元素矩形（图像坐标）。为 Empty 表示未取到，裁剪需退化为点击点 800×450。</summary>
    public RectI BoundingRect { get; set; } = RectI.Empty;

    /// <summary>所属窗口矩形（图像坐标），用于把裁剪框限制在窗口内。</summary>
    public RectI WindowRect { get; set; } = RectI.Empty;

    /// <summary>true 时 StepFactory 会强制追加不可删除的 Permanent 打码。</summary>
    public bool IsPassword { get; set; }

    /// <summary>目标窗口是否为提权进程（UIA 会因此失败，需提示用户以管理员身份重启）。</summary>
    public bool IsElevated { get; set; }

    /// <summary>必填：uia | ocr | fallback | manual。</summary>
    public ResolvedBy ResolvedBy { get; set; } = ResolvedBy.Fallback;

    /// <summary>父级链名称（最近 3 层），用于位置修饰："在『设置』面板中"。</summary>
    public List<string> AncestorNames { get; set; } = new();

    [JsonIgnore]
    public bool HasName => !string.IsNullOrWhiteSpace(Name);

    public StepTarget Clone() => new()
    {
        Name = Name,
        ControlType = ControlType,
        LocalizedControlType = LocalizedControlType,
        AutomationId = AutomationId,
        ClassName = ClassName,
        ProcessName = ProcessName,
        WindowTitle = WindowTitle,
        BoundingRect = BoundingRect,
        WindowRect = WindowRect,
        IsPassword = IsPassword,
        IsElevated = IsElevated,
        ResolvedBy = ResolvedBy,
        AncestorNames = new List<string>(AncestorNames),
    };
}

/// <summary>
/// 截图引用。<see cref="Raw"/> 永不修改（红线 R-3）；
/// <see cref="CropRect"/> 与标注/打码是相对 raw 的可逆图层；<see cref="Rendered"/> 可安全删除重建。
/// </summary>
public sealed class ScreenshotRef
{
    /// <summary>原始全屏 PNG 的相对路径，正斜杠，例如 assets/raw/001-full.png。</summary>
    public string Raw { get; set; } = string.Empty;

    /// <summary>点击前帧，可选。</summary>
    public string? Pre { get; set; }

    public FrameChoice UseFrame { get; set; } = FrameChoice.Post;

    /// <summary>裁剪框（图像坐标）。Empty 表示不裁剪，使用整图。</summary>
    public RectI CropRect { get; set; } = RectI.Empty;

    /// <summary>成品缓存相对路径。删除后可由 raw + 图层完整重建。</summary>
    public string? Rendered { get; set; }

    public int FullWidth { get; set; }

    public int FullHeight { get; set; }

    /// <summary>该 raw 图所属显示器在虚拟桌面中的原点。图像坐标 = 屏幕坐标 - MonitorOrigin。</summary>
    public PointI MonitorOrigin { get; set; } = PointI.Empty;

    /// <summary>该显示器的缩放比。多屏不同缩放时必须逐步骤记录。</summary>
    public double DpiScale { get; set; } = 1.0d;

    [JsonIgnore]
    public RectI FullBounds => new(0, 0, FullWidth, FullHeight);

    /// <summary>当前生效的图像相对路径（受 UseFrame 影响；Pre 缺失时回退 Raw）。</summary>
    public string EffectiveSource()
        => UseFrame == FrameChoice.Pre && !string.IsNullOrWhiteSpace(Pre) ? Pre! : Raw;

    /// <summary>有效裁剪框：为空或越界时回退整图。</summary>
    public RectI EffectiveCrop()
    {
        var full = FullBounds;
        if (full.IsEmpty)
        {
            return CropRect;
        }

        if (CropRect.IsEmpty)
        {
            return full;
        }

        var clipped = CropRect.Intersect(full);
        return clipped.IsEmpty ? full : clipped;
    }

    public ScreenshotRef Clone() => new()
    {
        Raw = Raw,
        Pre = Pre,
        UseFrame = UseFrame,
        CropRect = CropRect,
        Rendered = Rendered,
        FullWidth = FullWidth,
        FullHeight = FullHeight,
        MonitorOrigin = MonitorOrigin,
        DpiScale = DpiScale,
    };
}

/// <summary>
/// 一个操作步骤。<see cref="GeneratedText"/> 与 <see cref="UserText"/> 严格分离：
/// 重新生成只覆盖 GeneratedText，用户改写过的文本永不丢失。
/// </summary>
public sealed class Step
{
    /// <summary>稳定 GUID，删除/重排步骤后依然可靠引用。</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>从 1 开始的展示序号，由 Guide.Reindex() 维护。</summary>
    public int Index { get; set; }

    public StepType Type { get; set; } = StepType.Click;

    /// <summary>相对会话起点的毫秒数。</summary>
    public long TimestampMs { get; set; }

    /// <summary>自动生成的描述。regenerate 只覆盖这里。</summary>
    public string GeneratedText { get; set; } = string.Empty;

    /// <summary>用户改写后的描述，优先级高于 GeneratedText。</summary>
    public string? UserText { get; set; }

    public string? Note { get; set; }

    public CalloutKind Callout { get; set; } = CalloutKind.Info;

    public StepTarget? Target { get; set; }

    public ScreenshotRef? Screenshot { get; set; }

    public List<Annotation> Annotations { get; set; } = new();

    public List<Redaction> Redactions { get; set; } = new();

    public List<RiskHint> Risks { get; set; } = new();

    /// <summary>占位文本常量：导出前若仍存在则阻断导出。</summary>
    public const string PlaceholderToken = "[请填写]";

    /// <summary>最终展示/导出使用的文本。绝不序列化。</summary>
    public string EffectiveText()
        => string.IsNullOrWhiteSpace(UserText) ? GeneratedText : UserText!;

    /// <summary>是否仍是四级降级里的「占位」步骤。绝不序列化。</summary>
    public bool IsPlaceholder()
    {
        var text = EffectiveText();
        return string.IsNullOrWhiteSpace(text) || text.Contains(PlaceholderToken, StringComparison.Ordinal);
    }

    [JsonIgnore]
    public bool HasScreenshot => Screenshot is not null && !string.IsNullOrWhiteSpace(Screenshot.Raw);

    [JsonIgnore]
    public bool HasUnacknowledgedRisk => Risks.Exists(r => !r.Acknowledged);

    public Step Clone() => new()
    {
        Id = Guid.NewGuid(),
        Index = Index,
        Type = Type,
        TimestampMs = TimestampMs,
        GeneratedText = GeneratedText,
        UserText = UserText,
        Note = Note,
        Callout = Callout,
        Target = Target?.Clone(),
        Screenshot = Screenshot?.Clone(),
        Annotations = Annotations.ConvertAll(a => a.Clone()),
        Redactions = Redactions.ConvertAll(r => r.Clone()),
        Risks = Risks.ConvertAll(r => new RiskHint
        {
            Kind = r.Kind,
            Sample = r.Sample,
            Rect = r.Rect,
            Acknowledged = r.Acknowledged,
        }),
    };

    /// <summary>纯文字步骤（用户在编辑器中手工插入）。</summary>
    public static Step CreateTextStep(string text) => new()
    {
        Type = StepType.Text,
        GeneratedText = text,
        Target = new StepTarget { ResolvedBy = ResolvedBy.Manual },
    };

    /// <summary>提示块步骤。</summary>
    public static Step CreateCallout(string text, CalloutKind kind) => new()
    {
        Type = StepType.Callout,
        Callout = kind,
        GeneratedText = text,
        Target = new StepTarget { ResolvedBy = ResolvedBy.Manual },
    };
}
