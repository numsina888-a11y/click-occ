using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Core.Storage;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace ClickDoc.Export;

/// <summary>
/// 一次导出的共享上下文。
///
/// <para>
/// 职责边界很窄但很关键：<b>所有格式共用同一批预渲染图</b>。
/// MD / HTML / PDF / GIF / MP4 都从 <see cref="Steps"/> 取图，
/// 保证同一次导出的五种产物在视觉上完全一致，也避免同一张图被渲染五遍。
/// </para>
///
/// <para>
/// <b>红线 R-2：</b>这里的渲染一律 <c>BurnAllRedactions = true</c>，没有开关、没有例外。
/// 任何导出路径都不可能拿到未销毁像素的图。
/// </para>
///
/// <para>
/// <b>红线 R-3：</b>预渲染产物全部写在 <c>%TEMP%\ClickDoc\{guideId}\</c>，
/// 与指南目录完全隔离，<see cref="Dispose"/> 时整目录删除。raw 一个字节都不会被碰。
/// </para>
/// </summary>
public sealed class ExportContextImpl : IExportContext
{
    private readonly IAnnotationRenderer _renderer;
    private readonly ILogger _logger;
    private readonly List<RenderedStep> _steps = new();

    private bool _prepared;
    private bool _disposed;

    public ExportContextImpl(
        Guide guide,
        string guideDir,
        IAnnotationRenderer renderer,
        ILogger<ExportContextImpl> logger)
    {
        Guide = guide ?? throw new ArgumentNullException(nameof(guide));
        GuideDir = guideDir ?? throw new ArgumentNullException(nameof(guideDir));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        WorkDir = GuidePaths.TempWorkDirectory(guide.Id);
    }

    /// <inheritdoc />
    public Guide Guide { get; }

    /// <inheritdoc />
    public string GuideDir { get; }

    /// <inheritdoc />
    public string WorkDir { get; }

    /// <inheritdoc />
    public IReadOnlyList<RenderedStep> Steps => _steps;

    /// <summary>封面图路径（可能为空）。取 <see cref="Guide.CoverStepId"/>，否则第一张有图的步骤。</summary>
    public string? CoverImagePath
    {
        get
        {
            if (Guide.CoverStepId != Guid.Empty)
            {
                RenderedStep? pinned = _steps.Find(s => s.Step.Id == Guide.CoverStepId);
                if (pinned is not null && pinned.HasImage)
                {
                    return pinned.ImagePath;
                }
            }

            return _steps.Find(s => s.HasImage)?.ImagePath;
        }
    }

    /// <inheritdoc />
    public async Task PrepareAsync(ExportOptions options, IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_prepared)
        {
            return;
        }

        // 1) 占位符闸门。默认阻断，避免把「[请填写]」导进正式文档
        if (!options.AllowPlaceholders)
        {
            IReadOnlyList<int> placeholders = Guide.FindPlaceholderIndices();
            if (placeholders.Count > 0)
            {
                throw new ExportBlockedException(placeholders);
            }
        }

        // 2) 干净的临时目录
        ResetWorkDir();

        // 3) 逐步预渲染
        int targetWidth = ResolveTargetWidth(options);
        int total = Guide.Steps.Count;
        int done = 0;

        progress?.Report(new ExportProgress(0, total, "准备渲染"));

        foreach (Step step in Guide.Steps)
        {
            ct.ThrowIfCancellationRequested();
            done++;

            var rendered = new RenderedStep
            {
                Step = step,
                Index = step.Index > 0 ? step.Index : done,
                Text = step.EffectiveText(),
                Note = string.IsNullOrWhiteSpace(step.Note) ? null : step.Note,
            };

            if (step.HasScreenshot)
            {
                try
                {
                    var renderOptions = new StepRenderOptions
                    {
                        TargetWidth = targetWidth,
                        IncludeAnnotations = true,

                        // 红线 R-2：导出路径无条件销毁全部打码像素
                        BurnAllRedactions = true,
                        AccentColor = Guide.Theme.AccentColor,
                        BadgeStyle = Guide.Theme.BadgeStyle,
                        DrawCursor = false,
                    };

                    byte[] png = await _renderer
                        .RenderStepAsync(Guide, step, renderOptions, ct)
                        .ConfigureAwait(false);

                    string file = Path.Combine(WorkDir, $"step-{rendered.Index:D3}.png");
                    await File.WriteAllBytesAsync(file, png, ct).ConfigureAwait(false);

                    (int w, int h) = ReadPngSize(png);

                    rendered.ImagePath = file;
                    rendered.ImageWidth = w;
                    rendered.ImageHeight = h;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 单步渲染失败不该毁掉整份导出：留空图，正文照出
                    _logger.LogWarning(
                        ex,
                        "步骤 {Index} 预渲染失败，本步将不带配图导出。",
                        rendered.Index);
                }
            }

            _steps.Add(rendered);
            progress?.Report(new ExportProgress(done, total, $"渲染步骤 {done}/{total}"));
        }

        _prepared = true;
        progress?.Report(new ExportProgress(total, total, "渲染完成"));
    }

    /// <summary>视频格式用视频宽度，其余用图片最大宽度。最小 320，最大 3840。</summary>
    private static int ResolveTargetWidth(ExportOptions options)
    {
        VideoOptions? video = options.VideoOptionsForFormat();
        int width = video?.Width ?? options.ImageMaxWidth;
        return Math.Clamp(width <= 0 ? 1280 : width, 320, 3840);
    }

    /// <summary>只读 PNG 头，不做全量解码。</summary>
    private static (int Width, int Height) ReadPngSize(byte[] png)
    {
        try
        {
            using var stream = new MemoryStream(png, writable: false);
            using SKCodec? codec = SKCodec.Create(stream);
            if (codec is not null)
            {
                return (codec.Info.Width, codec.Info.Height);
            }
        }
        catch (Exception)
        {
            // 落到下面的兜底解码
        }

        try
        {
            using SKBitmap? bitmap = SKBitmap.Decode(png);
            return bitmap is null ? (0, 0) : (bitmap.Width, bitmap.Height);
        }
        catch (Exception)
        {
            return (0, 0);
        }
    }

    private void ResetWorkDir()
    {
        TryDeleteWorkDir();
        Directory.CreateDirectory(WorkDir);
    }

    private void TryDeleteWorkDir()
    {
        try
        {
            if (Directory.Exists(WorkDir))
            {
                Directory.Delete(WorkDir, recursive: true);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "临时目录清理失败：{Dir}", WorkDir);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "临时目录清理被拒绝：{Dir}", WorkDir);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _steps.Clear();
        TryDeleteWorkDir();
    }
}

/// <summary>
/// 导出被占位步骤阻断。UI 捕获后应把 <see cref="StepIndices"/> 高亮出来，引导用户补全。
/// </summary>
public sealed class ExportBlockedException : InvalidOperationException
{
    public ExportBlockedException(IReadOnlyList<int> stepIndices)
        : base(BuildMessage(stepIndices))
    {
        StepIndices = stepIndices ?? Array.Empty<int>();
    }

    public IReadOnlyList<int> StepIndices { get; }

    private static string BuildMessage(IReadOnlyList<int> indices)
    {
        if (indices is null || indices.Count == 0)
        {
            return "存在未填写的步骤，导出已阻断。";
        }

        string list = string.Join("、", indices);
        return $"第 {list} 步仍是「{Step.PlaceholderToken}」占位文本，请补全后再导出。";
    }
}
