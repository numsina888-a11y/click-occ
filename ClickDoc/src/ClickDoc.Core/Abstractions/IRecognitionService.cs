using ClickDoc.Core.Models;

namespace ClickDoc.Core.Abstractions;

public sealed class RecognitionRequest
{
    /// <summary>屏幕坐标（物理像素）。</summary>
    public PointI ScreenPoint { get; set; } = PointI.Empty;

    public CapturedFrame? Frame { get; set; }

    public StepType ActionType { get; set; } = StepType.Click;

    public RecognitionSettings Settings { get; set; } = new();

    public PrivacySettings Privacy { get; set; } = new();
}

public sealed class RecognitionResult
{
    /// <summary>永不为 null：最差情况也会给出 ResolvedBy=Manual 的占位 Target。</summary>
    public StepTarget Target { get; set; } = new() { ResolvedBy = ResolvedBy.Manual };

    public ResolvedBy ResolvedBy { get; set; } = ResolvedBy.Manual;

    public string? OcrText { get; set; }

    public List<RiskHint> Risks { get; set; } = new();

    public long ElapsedMs { get; set; }

    /// <summary>降级原因（诊断页展示），例如 "UIA 超时 800ms"。</summary>
    public string? DegradeReason { get; set; }

    public static RecognitionResult Placeholder(string? reason = null) => new()
    {
        Target = new StepTarget { ResolvedBy = ResolvedBy.Manual },
        ResolvedBy = ResolvedBy.Manual,
        DegradeReason = reason,
    };
}

/// <summary>四级识别降级编排：UIA → OCR → 结构化兜底 → 占位。</summary>
public interface IRecognitionService
{
    Task<RecognitionResult> ResolveAsync(RecognitionRequest request, CancellationToken ct);
}

/// <summary>描述模板引擎。纯函数，无副作用，单测重点。</summary>
public interface IDescriptionGenerator
{
    string Generate(CapturedAction action, StepTarget target, DescriptionTemplate template);
}

/// <summary>
/// 事件降噪状态机（六条规则）。纯 Core 逻辑，不依赖 Windows。
/// </summary>
public interface IEventNoiseFilter
{
    /// <summary>
    /// 喂入一个原始事件。返回 true 表示产出了一个可记录的动作。
    /// 注意：有些动作要等下一个事件或 <see cref="FlushPending"/> 才会落定（如双击、连续输入）。
    /// </summary>
    bool TryAccept(RawInputEvent e, out CapturedAction? action);

    /// <summary>结束/暂停时把挂起的合并动作吐出来。</summary>
    CapturedAction? FlushPending();

    /// <summary>基于当前时间推进超时（合并窗口到期即落定）。轮询调用。</summary>
    CapturedAction? Tick(long nowMs);

    void Reset();

    /// <summary>
    /// 同元素重复点击压制窗口（毫秒）。0 = 关闭压制，每次点击都独立成步（连续录制模式）。
    /// 由 CaptureService 在每次录制开始时按设置写入。
    /// </summary>
    int DuplicateSuppressMs { get; set; }

    /// <summary>由外部注入"这个点属于本软件自身窗口 / 桌面空白"的判定，用于无效点击过滤。</summary>
    Func<PointI, bool>? IsIgnoredPoint { get; set; }

    /// <summary>由外部注入"这个点对应的元素签名"，用于 3s 重复点击去重。</summary>
    Func<PointI, string>? ElementSignature { get; set; }
}

/// <summary>指南仓储（文件系统实现）。</summary>
public interface IGuideRepository
{
    /// <summary>创建目录骨架 + 空 guide.json，并写入 .clickdoc-lock。</summary>
    Task<Guide> CreateAsync(string title, GuideContext context, CancellationToken ct);

    /// <summary>数据根目录。设置里修改数据目录后由 App 层写 setter。</summary>
    string RootDirectory { get; set; }

    Task<Guide> LoadAsync(string guideDir, CancellationToken ct);

    /// <summary>原子保存（tmp → File.Replace）。</summary>
    Task SaveAsync(Guide guide, CancellationToken ct);

    /// <summary>列出指南。<paramref name="since"/> 非空时仅返回 <c>UpdatedAt</c> 不早于此时间的项。</summary>
    Task<IReadOnlyList<GuideSummary>> ListAsync(string? keyword, DateTimeOffset? since = null, CancellationToken ct = default);

    Task DeleteAsync(string guideDir, bool toRecycleBin, CancellationToken ct);

    string GetGuideDirectory(Guide guide);

    /// <summary>相对路径 → 绝对路径。禁止在别处手写字符串拼接。</summary>
    string ResolveAsset(Guide guide, string relativePath);

    /// <summary>写 raw 帧，返回正斜杠相对路径（assets/raw/001-full.png）。</summary>
    Task<string> SaveRawFrameAsync(Guide guide, int index, string suffix, byte[] png, CancellationToken ct);

    /// <summary>写 rendered 成品缓存，返回相对路径。</summary>
    Task<string> SaveRenderedAsync(Guide guide, int index, byte[] png, CancellationToken ct);

    /// <summary>扫描存在 .clickdoc-lock 的目录（崩溃恢复）。</summary>
    Task<IReadOnlyList<string>> FindUnfinishedAsync(CancellationToken ct);

    void WriteLock(Guide guide);

    void ClearLock(Guide guide);

    /// <summary>把已经登记到 Guide 的目录纳入内存映射（Load 之外的路径需要显式登记）。</summary>
    void RegisterDirectory(Guide guide, string directory);

    /// <summary>重命名指南（同时重命名目录）。返回新目录。</summary>
    Task<string> RenameAsync(Guide guide, string newTitle, CancellationToken ct);
}
