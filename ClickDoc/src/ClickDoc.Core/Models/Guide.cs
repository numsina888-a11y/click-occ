using System.Linq;
using System.Text.Json.Serialization;

namespace ClickDoc.Core.Models;

public enum RecordingMode
{
    /// <summary>v0.1 唯一实装模式：截图序列。</summary>
    Snapshot,

    /// <summary>二期高保真录屏，枚举先行预留。</summary>
    FullVideo,
}

public enum BadgeStyle
{
    Circle,
    RoundedSquare,
    Pill,
}

public sealed class GuideContext
{
    public string Os { get; set; } = string.Empty;

    public string PrimaryApp { get; set; } = string.Empty;

    public string ScreenResolution { get; set; } = string.Empty;

    /// <summary>主屏参考缩放值，仅作展示，不参与任何坐标换算。</summary>
    public double DpiScale { get; set; } = 1.0d;

    public string AppVersion { get; set; } = "0.1.0";
}

public sealed class GuideTheme
{
    /// <summary>#RRGGBB 大写，默认与原型一致的品牌橙。</summary>
    public string AccentColor { get; set; } = "#E8590C";

    public string? LogoPath { get; set; }

    public BadgeStyle BadgeStyle { get; set; } = BadgeStyle.Circle;

    public string Language { get; set; } = "zh-CN";
}

/// <summary>库列表用的轻量摘要，避免为了列表加载全部步骤。</summary>
public sealed class GuideSummary
{
    public Guid Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Directory { get; set; } = string.Empty;

    public int StepCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string PrimaryApp { get; set; } = string.Empty;

    /// <summary>封面图的绝对路径（可能不存在）。</summary>
    public string? CoverImagePath { get; set; }

    public List<string> Tags { get; set; } = new();

    public bool Pinned { get; set; }

    /// <summary>存在 .clickdoc-lock，说明上次录制未正常结束。</summary>
    public bool HasUnfinishedLock { get; set; }
}

/// <summary>
/// 一份指南 = 一个目录 = 一份 guide.json。这是唯一真相源。
/// </summary>
public sealed class Guide
{
    /// <summary>从第一天就有，为未来 schema 迁移留路。</summary>
    public int SchemaVersion { get; set; } = 1;

    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>v0.1 恒为 Snapshot。</summary>
    public RecordingMode RecordingMode { get; set; } = RecordingMode.Snapshot;

    public GuideContext Context { get; set; } = new();

    public GuideTheme Theme { get; set; } = new();

    public List<Step> Steps { get; set; } = new();

    public List<string> Tags { get; set; } = new();

    public bool Pinned { get; set; }

    /// <summary>封面所用步骤 Id。Guid.Empty 表示取第一步。</summary>
    public Guid CoverStepId { get; set; } = Guid.Empty;

    [JsonIgnore]
    public int StepCount => Steps.Count;

    /// <summary>
    /// 重排 Index（从 1 起）。注意：不重命名已有资产文件，避免大量 IO。
    /// 同时把画在图像上的序号徽章（Badge 标注）文字同步为新序号，
    /// 否则删除 / 重排步骤后，图上徽章数字会与原生列表序号脱节、出现不连续。
    /// </summary>
    public void Reindex()
    {
        for (int i = 0; i < Steps.Count; i++)
        {
            Steps[i].Index = i + 1;
            Annotation? badge = Steps[i].Annotations.FirstOrDefault(a => a.Kind == AnnotationKind.Badge);
            if (badge is not null)
            {
                badge.Text = (i + 1).ToString();
            }
        }
    }

    public Step? FindById(Guid id) => Steps.Find(s => s.Id == id);

    public int IndexOf(Guid id) => Steps.FindIndex(s => s.Id == id);

    public Step? CoverStep()
    {
        if (Steps.Count == 0)
        {
            return null;
        }

        if (CoverStepId != Guid.Empty)
        {
            var found = FindById(CoverStepId);
            if (found is not null)
            {
                return found;
            }
        }

        return Steps.Find(s => s.HasScreenshot) ?? Steps[0];
    }

    /// <summary>移动步骤到新位置并重排索引。越界会被夹紧。</summary>
    public bool MoveStep(Guid id, int newIndexZeroBased)
    {
        int old = IndexOf(id);
        if (old < 0)
        {
            return false;
        }

        int target = Math.Clamp(newIndexZeroBased, 0, Steps.Count - 1);
        if (target == old)
        {
            return false;
        }

        var step = Steps[old];
        Steps.RemoveAt(old);
        Steps.Insert(target, step);
        Reindex();
        Touch();
        return true;
    }

    public bool RemoveStep(Guid id)
    {
        int idx = IndexOf(id);
        if (idx < 0)
        {
            return false;
        }

        Steps.RemoveAt(idx);
        Reindex();
        Touch();
        return true;
    }

    public void InsertStep(int zeroBasedIndex, Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        int target = Math.Clamp(zeroBasedIndex, 0, Steps.Count);
        Steps.Insert(target, step);
        Reindex();
        Touch();
    }

    public void AddStep(Step step)
    {
        ArgumentNullException.ThrowIfNull(step);
        Steps.Add(step);
        Reindex();
        Touch();
    }

    /// <summary>导出前的占位检查：返回仍未填写的步骤序号列表。</summary>
    public IReadOnlyList<int> FindPlaceholderIndices()
    {
        var result = new List<int>();
        foreach (var s in Steps)
        {
            if (s.IsPlaceholder())
            {
                result.Add(s.Index);
            }
        }

        return result;
    }

    public void Touch() => UpdatedAt = DateTimeOffset.Now;

    public GuideSummary ToSummary(string directory, string? coverImagePath, bool hasLock) => new()
    {
        Id = Id,
        Title = Title,
        Directory = directory,
        StepCount = Steps.Count,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        PrimaryApp = Context.PrimaryApp,
        CoverImagePath = coverImagePath,
        Tags = new List<string>(Tags),
        Pinned = Pinned,
        HasUnfinishedLock = hasLock,
    };
}
