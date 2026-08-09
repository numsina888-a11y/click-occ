using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Capture.Screen;
using ClickDoc.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace ClickDoc.App.ViewModels;

/// <summary>
/// 主窗口视图模型。承担两段职责：
/// 1) 录制会话：订阅 <see cref="ICaptureService.StepCaptured"/> 实时刷新步骤列表，提供 开始/停止/导出。
/// 2) 录制后编辑：停止后切换为编辑模式，左侧选步骤、右侧画布添加标注图形、改文字/类型/备注、增删与调序步骤。
///
/// <para>跨线程安全：录制流水线在后台线程抛事件，统一 Post 回 UI 同步上下文再改集合。</para>
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ICaptureService _capture;
    private readonly IExportService _export;
    private readonly IDialogService _dialog;
    private readonly IAnnotationRenderer _renderer;
    private readonly IGuideRepository _repository;
    private readonly SettingsStore _settingsStore;
    private readonly SynchronizationContext _syncContext;
    private Guide? _currentGuide;

    /// <summary>编辑画布渲染宽度（像素）。坐标映射据此把显示坐标反算回 raw 图像坐标。</summary>
    private const int RenderTargetWidth = 960;

    /// <summary>当前选中步骤生效的裁剪框（raw 图像坐标），供坐标映射。</summary>
    private RectI _currentCrop;

    /// <summary>渲染缩放比 = RenderTargetWidth / 裁剪框宽。</summary>
    private double _renderScale = 1d;

    private Step? _selectedStep;

    // ---------- 录制态属性 ----------

    [ObservableProperty]
    private bool _isRecording;

    [ObservableProperty]
    private string _statusText = "就绪";

    [ObservableProperty]
    private int _stepCount;

    [ObservableProperty]
    private ExportFormat _selectedFormat = ExportFormat.Pdf;

    [ObservableProperty]
    private string _exportResultText = string.Empty;

    [ObservableProperty]
    private ObservableCollection<Step> _steps = new();

    [ObservableProperty]
    private IReadOnlyList<ExportFormat> _supportedFormats = Array.Empty<ExportFormat>();

    // ---------- 帧率 ----------

    /// <summary>当前显示设备支持的最大刷新率（Hz），作为帧率选择器上限。</summary>
    public int MaxRefreshRate { get; }

    /// <summary>可选帧率列表（含设备最大刷新率）。</summary>
    public IReadOnlyList<int> AvailableFrameRates { get; }

    [ObservableProperty]
    private int _selectedFrameRate = 30;

    // ---------- 录制区域 ----------

    /// <summary>固定录制框（屏幕坐标物理像素）；非空时所有步骤裁剪到该框。</summary>
    [ObservableProperty]
    private RectI? _captureRegion;

    /// <summary>每步裁剪框跟随当前操作窗口。</summary>
    [ObservableProperty]
    private bool _followWindow;

    /// <summary>录制区域状态摘要，展示在工具栏。</summary>
    public string RegionSummary
    {
        get
        {
            if (_captureRegion is { } r)
            {
                return $"已选区域 {r.Width}×{r.Height}";
            }

            return _followWindow ? "跟随窗口" : "全屏";
        }
    }

    partial void OnFollowWindowChanged(bool value)
    {
        if (value)
        {
            CaptureRegion = null;
        }

        OnPropertyChanged(nameof(RegionSummary));
    }

    partial void OnCaptureRegionChanged(RectI? value) => OnPropertyChanged(nameof(RegionSummary));

    // ---------- 编辑态属性 ----------

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private BitmapSource? _selectedStepImage;

    [ObservableProperty]
    private EditorTool _activeTool = EditorTool.Select;

    [ObservableProperty]
    private string _annotationColor = "#E8590C";

    [ObservableProperty]
    private double _annotationStrokeWidth = 4d;

    /// <summary>编辑画布缩放比（1=原始；0.5~4）。纯视觉变换，不影响坐标映射。</summary>
    [ObservableProperty]
    private double _zoom = 1d;

    [RelayCommand]
    private void ZoomIn() => Zoom = Math.Min(4d, Math.Round(Zoom + 0.25, 2));

    [RelayCommand]
    private void ZoomOut() => Zoom = Math.Max(0.5, Math.Round(Zoom - 0.25, 2));

    [RelayCommand]
    private void ZoomReset() => Zoom = 1d;

    public bool IsIdle => !IsRecording && !IsEditing;

    public bool CanEditStep => SelectedStep is not null;

    public Step? SelectedStep
    {
        get => _selectedStep;
        set
        {
            if (_selectedStep == value)
            {
                return;
            }

            _selectedStep = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EditedText));
            OnPropertyChanged(nameof(EditedNote));
            OnPropertyChanged(nameof(SelectedStepType));
            OnPropertyChanged(nameof(CanEditStep));
            _ = RenderSelectedStepAsync();
        }
    }

    /// <summary>步骤描述（用户改写优先于自动生成）。双向绑定到编辑卡文本框。</summary>
    public string EditedText
    {
        get => SelectedStep?.EffectiveText() ?? string.Empty;
        set
        {
            if (SelectedStep is null)
            {
                return;
            }

            SelectedStep.UserText = string.IsNullOrWhiteSpace(value) ? null : value;
            OnPropertyChanged();
            _ = PersistAsync();
        }
    }

    public string EditedNote
    {
        get => SelectedStep?.Note ?? string.Empty;
        set
        {
            if (SelectedStep is null)
            {
                return;
            }

            SelectedStep.Note = value;
            OnPropertyChanged();
            _ = PersistAsync();
        }
    }

    public StepType SelectedStepType
    {
        get => SelectedStep?.Type ?? StepType.Click;
        set
        {
            if (SelectedStep is null || SelectedStep.Type == value)
            {
                return;
            }

            SelectedStep.Type = value;
            OnPropertyChanged();
            _ = PersistAsync();
        }
    }

    public IReadOnlyList<string> AnnotationColors { get; } = new[]
    {
        "#E8590C", "#E5484D", "#1C6DD0", "#1F9D57",
        "#F2B100", "#7048E8", "#1F2430", "#FFFFFF",
    };

    public IReadOnlyList<double> StrokeWidths { get; } = new[] { 2d, 4d, 8d };

    public IReadOnlyList<StepType> StepTypes { get; } = Enum.GetValues<StepType>().ToList();

    public bool CanStart => !IsRecording;

    public bool CanStop => IsRecording;

    public bool CanExport => !IsRecording && StepCount > 0;

    public MainViewModel(
        ICaptureService capture,
        IExportService export,
        IDialogService dialog,
        IAnnotationRenderer renderer,
        IGuideRepository repository,
        SettingsStore settingsStore,
        ILogger<MainViewModel> logger)
    {
        _capture = capture ?? throw new ArgumentNullException(nameof(capture));
        _export = export ?? throw new ArgumentNullException(nameof(export));
        _dialog = dialog ?? throw new ArgumentNullException(nameof(dialog));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _ = logger; // 预留：后续诊断页/埋点使用
        _syncContext = SynchronizationContext.Current ?? new SynchronizationContext();

        SupportedFormats = export.SupportedFormats;

        // 自动探测设备最大刷新率，构建帧率候选（含该最大值），默认取设置里的 Mp4Fps
        MaxRefreshRate = DpiHelper.GetMaxRefreshRateHz();
        AvailableFrameRates = BuildFrameRates(MaxRefreshRate);
        int preferred = _settingsStore.Settings.ExportDefaults.Mp4Fps;
        SelectedFrameRate = AvailableFrameRates.Contains(preferred) ? preferred : Math.Min(30, MaxRefreshRate);

        SelectedFormat = SupportedFormats.Contains(ExportFormat.Pdf)
            ? ExportFormat.Pdf
            : SupportedFormats.Count > 0 ? SupportedFormats[0] : ExportFormat.Pdf;

        _capture.StepCaptured += OnStepCaptured;
        _capture.RecordingToggleRequested += OnRecordingToggleRequested;
        _capture.QuickNoteRequested += OnQuickNoteRequested;
        _capture.HotkeyConflictsReported += OnHotkeyConflictsReported;
    }

    partial void OnIsRecordingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanExport));
        OnPropertyChanged(nameof(IsIdle));
    }

    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsIdle));
    }

    partial void OnStepCountChanged(int value)
    {
        OnPropertyChanged(nameof(CanExport));
    }

    private void OnStepCaptured(object? sender, StepCapturedEventArgs e)
    {
        _syncContext.Post(_ =>
        {
            Steps.Add(e.Step);
            StepCount = e.TotalSteps;
            StatusText = $"● 录制中 · {e.TotalSteps} 步";
        }, null);
    }

    /// <summary>「开始 / 停止」热键：在 UI 线程上切换录制态（开始需要本 VM 提供的标题与设置）。</summary>
    private void OnRecordingToggleRequested(object? sender, EventArgs e)
    {
        _syncContext.Post(_ =>
        {
            if (_capture.State == RecordingState.Recording || _capture.State == RecordingState.Paused)
            {
                _ = StopRecordingAsync();
            }
            else
            {
                _ = StartRecordingAsync();
            }
        }, null);
    }

    /// <summary>「加备注」热键：弹输入框，回写到当前步骤。</summary>
    private void OnQuickNoteRequested(object? sender, EventArgs e)
    {
        _syncContext.Post(async _ =>
        {
            string? note = await _dialog.PromptTextAsync("给当前步骤加备注", "输入备注内容（可空）");
            if (note is not null)
            {
                _capture.AnnotateLastStep(note);
            }
        }, null);
    }

    /// <summary>录制开始时若热键注册冲突，提示用户改键（禁止静默失败）。</summary>
    private void OnHotkeyConflictsReported(object? sender, HotkeyConflictsEventArgs e)
    {
        if (e.Conflicts.Count == 0)
        {
            return;
        }

        _syncContext.Post(_ =>
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("以下快捷键无法注册（可能被其它软件占用或重复），录制中这些快捷键将不生效：");
            foreach (HotkeyConflict c in e.Conflicts)
            {
                sb.AppendLine($"· {c.Combination}：{c.Reason}");
            }

            _dialog.ShowMessage(sb.ToString());
        }, null);
    }

    // ============================================================
    //  录制命令
    // ============================================================

    [RelayCommand]
    private async Task StartRecordingAsync()
    {
        if (_capture.State == RecordingState.Recording)
        {
            return;
        }

        IsEditing = false;
        Steps.Clear();
        StepCount = 0;
        IsRecording = true;
        StatusText = "● 录制中…";

        try
        {
            var options = new RecordingStartOptions
            {
                Title = $"ClickDoc 录制 {DateTime.Now:yyyyMMdd-HHmmss}",
                // 把用户设置（识别开关 / OCR 语言 / 模板等）带入录制，使设置面板即时生效
                Settings = _settingsStore.Settings.Clone(),
                // 录制框：固定区域优先，其次跟随窗口
                CaptureRegion = _captureRegion,
                FollowWindow = _followWindow,
            };
            // 不传 ConfigureAwait：这是 UI 层 ViewModel，必须在 Dispatcher 线程上继续，
            // 否则后续触碰 Steps / IsRecording 等绑定属性会抛 "CollectionView 不支持跨线程修改 SourceCollection"。
            await _capture.StartAsync(options, CancellationToken.None);
        }
        catch (Exception ex)
        {
            IsRecording = false;
            StatusText = $"启动失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task StopRecordingAsync()
    {
        if (_capture.State != RecordingState.Recording)
        {
            return;
        }

        IsRecording = false;
        StatusText = "正在停止…";

        try
        {
            // 保持捕获 SynchronizationContext：SyncSteps() 等要改 Steps 集合，必须回到 UI 线程
            _currentGuide = await _capture.StopAsync(CancellationToken.None);
            StepCount = _currentGuide?.Steps.Count ?? 0;

            if (_currentGuide is null)
            {
                StatusText = "已停止";
                return;
            }

            SyncSteps();
            IsEditing = true;
            SelectedStep = Steps.FirstOrDefault();
            StatusText = $"已停止 · {_currentGuide.Steps.Count} 步，可编辑";
            await PersistAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"停止失败：{ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PickRegionAsync()
    {
        RectI? region = await _dialog.PickRegionAsync();
        if (region is not null)
        {
            CaptureRegion = region;
            FollowWindow = false;
        }
    }

    [RelayCommand]
    private void UseFullScreen()
    {
        CaptureRegion = null;
        FollowWindow = false;
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (_currentGuide is null || _currentGuide.Steps.Count == 0)
        {
            ExportResultText = "没有可导出的步骤，请先录制。";
            return;
        }

        string? path;
        if (SelectedFormat is ExportFormat.Png or ExportFormat.Jpeg)
        {
            // 图片是批量导出，用户选一个文件夹，按 step-NNN.png / .jpg 落盘
            path = await _dialog.PickFolderAsync();
        }
        else
        {
            path = await _dialog.PickSaveFileAsync(
                DefaultFileName(_currentGuide), FilterFor(SelectedFormat));
        }

        if (path is null)
        {
            return;
        }

        var options = new ExportOptions
        {
            Format = SelectedFormat,
            OutputPath = path,
        };

        ApplyFrameRate(options);

        var progress = new Progress<ExportProgress>(p =>
            _syncContext.Post(_ =>
                ExportResultText = $"导出中 {p.Percent:0}% · {p.Stage}", null));

        ExportResult result = await _export
            .ExportAsync(_currentGuide, options, progress, CancellationToken.None);

        ExportResultText = result.Success
            ? $"✅ 已导出：{result.OutputPath}（{result.FileSizeBytes / 1024} KB）"
            : $"❌ 导出失败：{result.Message}";
    }

    /// <summary>把当前选中的帧率套用到导出选项（MP4 直接设 fps；GIF 换算成帧间隔），并持久化默认值。</summary>
    private void ApplyFrameRate(ExportOptions options)
    {
        if (options.Format == ExportFormat.Mp4)
        {
            options.Mp4.Fps = Math.Clamp(SelectedFrameRate, 1, 120);
            _settingsStore.Settings.ExportDefaults.Mp4Fps = options.Mp4.Fps;
        }
        else if (options.Format == ExportFormat.Gif)
        {
            int dur = Math.Clamp(1000 / SelectedFrameRate, 50, 4000);
            options.Gif.FrameDurationMs = dur;
            _settingsStore.Settings.ExportDefaults.GifFrameDurationMs = dur;
        }

        _settingsStore.Save();
    }

    /// <summary>以常见帧率为底，并入设备最大刷新率，去重排序，上限 120fps。</summary>
    private static IReadOnlyList<int> BuildFrameRates(int maxHz)
    {
        var set = new SortedSet<int> { 5, 10, 12, 15, 20, 24, 25, 30, 48, 60 };
        set.Add(maxHz);
        var cap = Math.Max(maxHz, 120);
        var result = new List<int>();
        foreach (int r in set)
        {
            if (r <= cap)
            {
                result.Add(r);
            }
        }

        return result;
    }

    /// <summary>
    /// 从「历史记录」窗口载入一份已保存的指南进入编辑模式（双击历史项时调用）。
    /// </summary>
    public async Task LoadExistingGuideAsync(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        try
        {
            IsRecording = false;
            IsEditing = false;
            _currentGuide = await _repository.LoadAsync(directory, CancellationToken.None);
            StepCount = _currentGuide.Steps.Count;
            SyncSteps();
            IsEditing = true;
            SelectedStep = Steps.FirstOrDefault();
            StatusText = $"已载入 · {_currentGuide.Steps.Count} 步，可编辑";
        }
        catch (Exception ex)
        {
            StatusText = $"载入失败：{ex.Message}";
        }
    }

    // ============================================================
    //  编辑命令
    // ============================================================

    [RelayCommand]
    private void SetTool(EditorTool tool) => ActiveTool = tool;

    [RelayCommand]
    private void SetFrame(FrameChoice frame)
    {
        if (SelectedStep?.Screenshot is null)
        {
            return;
        }

        SelectedStep.Screenshot.UseFrame = frame;
        _ = RenderSelectedStepAsync();
        _ = PersistAsync();
    }

    [RelayCommand]
    private void DeleteStep()
    {
        Step? s = SelectedStep;
        if (s is null || _currentGuide is null)
        {
            return;
        }

        _currentGuide.RemoveStep(s.Id);
        SyncSteps();
        SelectedStep = Steps.FirstOrDefault();
        _ = PersistAsync();
    }

    [RelayCommand]
    private void MoveUp() => MoveStep(-1);

    [RelayCommand]
    private void MoveDown() => MoveStep(1);

    private void MoveStep(int delta)
    {
        Step? s = SelectedStep;
        if (s is null || _currentGuide is null)
        {
            return;
        }

        int idx = _currentGuide.IndexOf(s.Id);
        int target = idx + delta;
        if (idx < 0 || target < 0 || target >= _currentGuide.Steps.Count)
        {
            return;
        }

        _currentGuide.MoveStep(s.Id, target);
        SyncSteps();
        SelectedStep = _currentGuide.FindById(s.Id);
        _ = PersistAsync();
    }

    [RelayCommand]
    private async Task DeleteLastAnnotationAsync()
    {
        Step? s = SelectedStep;
        if (s?.Screenshot is null)
        {
            return;
        }

        // 逐级回退：删最后一个非「序号徽章」标注（含自动框选框，按用户要求可删）；
        // 标注清空后再删最后一个非系统生成的打码（密码框自动打码不可删）。
        Annotation? lastAnn = s.Annotations.LastOrDefault(a => a.Kind != AnnotationKind.Badge);
        if (lastAnn is not null)
        {
            s.Annotations.Remove(lastAnn);
        }
        else if (s.Redactions.Count > 0)
        {
            Redaction? lastRed = s.Redactions.LastOrDefault(r => !r.IsSystemGenerated);
            if (lastRed is not null)
            {
                s.Redactions.Remove(lastRed);
            }
            else
            {
                return; // 只剩系统生成的打码，无可撤回
            }
        }
        else
        {
            return; // 没有可撤回的内容
        }

        await RenderSelectedStepAsync();
        await PersistAsync();
    }

    [RelayCommand]
    private async Task SaveGuideAsync()
    {
        await PersistAsync();
    }

    /// <summary>
    /// 画布松开时由 View（MainWindow.xaml.cs）调用：传入已换算到 raw 图像坐标的起止点。
    /// Select 工具放行；Text 会弹窗要文字；Rect/Ellipse 用矩形，Line/Arrow 用端点。
    /// </summary>
    public async Task AddShapeAsync(EditorTool tool, PointI start, PointI end)
    {
        Step? step = SelectedStep;
        if (step?.Screenshot is null || tool == EditorTool.Select)
        {
            return;
        }

        AnnotationKind kind = tool switch
        {
            EditorTool.Rect => AnnotationKind.Rect,
            EditorTool.Ellipse => AnnotationKind.Ellipse,
            EditorTool.Line => AnnotationKind.Line,
            EditorTool.Arrow => AnnotationKind.Arrow,
            EditorTool.Text => AnnotationKind.Text,
            EditorTool.Highlight => AnnotationKind.Rect,
            _ => AnnotationKind.Rect,
        };

        if (tool == EditorTool.Text)
        {
            string? text = await _dialog.PromptTextAsync("输入标注文字", "在此说明");
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            step.Annotations.Add(new Annotation
            {
                Kind = AnnotationKind.Text,
                Text = text,
                Color = AnnotationColor,
                StrokeWidth = AnnotationStrokeWidth,
                FontSize = 18,
                Rect = new RectI(start.X, start.Y, 240, 60),
                ZIndex = NextZ(step),
            });
        }
        else if (tool is EditorTool.Rect or EditorTool.Ellipse or EditorTool.Highlight)
        {
            int x = Math.Min(start.X, end.X);
            int y = Math.Min(start.Y, end.Y);
            int w = Math.Abs(end.X - start.X);
            int h = Math.Abs(end.Y - start.Y);
            if (w < 4 || h < 4)
            {
                return; // 误点，忽略
            }

            var ann = new Annotation
            {
                Kind = kind,
                Color = AnnotationColor,
                StrokeWidth = AnnotationStrokeWidth,
                Rect = new RectI(x, y, w, h),
                ZIndex = NextZ(step),
            };

            // "高亮"工具 = 半透明填充的矩形（区别于普通描边框选）
            if (tool == EditorTool.Highlight)
            {
                ann.Filled = true;
                ann.FillOpacity = 0.35d;
            }

            step.Annotations.Add(ann);
        }
        else // Line / Arrow
        {
            if (start == end)
            {
                return;
            }

            step.Annotations.Add(new Annotation
            {
                Kind = kind,
                Color = AnnotationColor,
                StrokeWidth = AnnotationStrokeWidth,
                From = start,
                To = end,
                ZIndex = NextZ(step),
            });
        }

        await RenderSelectedStepAsync();
        await PersistAsync();
    }

    /// <summary>自由画笔：把已换算到 raw 坐标的轨迹点写入 Pen 标注。</summary>
    public async Task AddFreehandAsync(IReadOnlyList<PointI> points)
    {
        Step? step = SelectedStep;
        if (step?.Screenshot is null || points is not { Count: >= 2 })
        {
            return;
        }

        step.Annotations.Add(new Annotation
        {
            Kind = AnnotationKind.Pen,
            Points = new List<PointI>(points),
            Color = AnnotationColor,
            StrokeWidth = AnnotationStrokeWidth,
            ZIndex = NextZ(step),
        });

        await RenderSelectedStepAsync();
        await PersistAsync();
    }

    /// <summary>气泡标注：拖出的框作为文本框，起点作为尾巴锚点，弹窗输入文字。</summary>
    public async Task AddCalloutAsync(PointI start, PointI end)
    {
        Step? step = SelectedStep;
        if (step?.Screenshot is null)
        {
            return;
        }

        int x = Math.Min(start.X, end.X);
        int y = Math.Min(start.Y, end.Y);
        int w = Math.Abs(end.X - start.X);
        int h = Math.Abs(end.Y - start.Y);
        if (w < 8 || h < 8)
        {
            return;
        }

        string? text = await _dialog.PromptTextAsync("气泡文字", "在此说明");
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        step.Annotations.Add(new Annotation
        {
            Kind = AnnotationKind.Callout,
            Rect = new RectI(x, y, w, h),
            From = start,
            Text = text,
            Color = AnnotationColor,
            StrokeWidth = AnnotationStrokeWidth,
            FontSize = 18,
            ZIndex = NextZ(step),
        });

        await RenderSelectedStepAsync();
        await PersistAsync();
    }

    /// <summary>模糊打码：在 raw 副本上预览（可逆），仅导出 / 应用到 raw 才真正销毁像素（红线 R-2）。</summary>
    public async Task AddRedactionAsync(PointI start, PointI end)
    {
        Step? step = SelectedStep;
        if (step?.Screenshot is null)
        {
            return;
        }

        int x = Math.Min(start.X, end.X);
        int y = Math.Min(start.Y, end.Y);
        int w = Math.Abs(end.X - start.X);
        int h = Math.Abs(end.Y - start.Y);
        if (w < 4 || h < 4)
        {
            return;
        }

        step.Redactions.Add(new Redaction
        {
            Kind = RedactionKind.Blur,
            Rect = new RectI(x, y, w, h),
            Permanent = false,
            Intensity = 18,
        });

        await RenderSelectedStepAsync();
        await PersistAsync();
    }

    /// <summary>
    /// 画布坐标（渲染图像素）反算回 raw 图像坐标，供 <see cref="AddShapeAsync"/> 落库。
    /// 渲染图是把裁剪框缩放到 RenderTargetWidth 后的结果，offset 为裁剪框左上角。
    /// </summary>
    public PointI DisplayToRawPoint(double renderedX, double renderedY)
    {
        int x = (int)Math.Round(renderedX / _renderScale + _currentCrop.X);
        int y = (int)Math.Round(renderedY / _renderScale + _currentCrop.Y);
        return new PointI(x, y);
    }

    // ============================================================
    //  内部工具
    // ============================================================

    private static int NextZ(Step step)
        => step.Annotations.Count == 0 ? 1 : step.Annotations.Max(a => a.ZIndex) + 1;

    private void SyncSteps()
    {
        if (_currentGuide is null)
        {
            return;
        }

        Steps.Clear();
        foreach (var s in _currentGuide.Steps)
        {
            Steps.Add(s);
        }
    }

    private async Task RenderSelectedStepAsync()
    {
        Step? step = SelectedStep;
        if (step?.Screenshot is null || _currentGuide is null)
        {
            SelectedStepImage = null;
            return;
        }

        var options = new StepRenderOptions
        {
            TargetWidth = RenderTargetWidth,
            IncludeAnnotations = true,
            // 预览期把打码也画出来：working 位图是 raw 的副本，模糊只发生在副本上，raw 原图不受影响（红线 R-2 的不可逆销毁仅在导出 / ApplyRedactionsToRaw 时发生）。
            BurnAllRedactions = true,
            DrawCursor = false,
            AccentColor = _currentGuide.Theme.AccentColor,
            BadgeStyle = _currentGuide.Theme.BadgeStyle,
        };

        try
        {
            byte[] png = await _renderer
                .RenderStepAsync(_currentGuide, step, options, CancellationToken.None);

            RectI crop = step.Screenshot.EffectiveCrop();
            _currentCrop = crop.IsEmpty ? step.Screenshot.FullBounds : crop;
            _renderScale = _currentCrop.Width > 0
                ? RenderTargetWidth / (double)_currentCrop.Width
                : 1d;

            SelectedStepImage = ToBitmapSource(png);
        }
        catch (Exception ex)
        {
            SelectedStepImage = null;
            StatusText = $"渲染失败：{ex.Message}";
        }
    }

    private async Task PersistAsync()
    {
        if (_currentGuide is null)
        {
            return;
        }

        try
        {
            await _repository.SaveAsync(_currentGuide, CancellationToken.None);
            StatusText = "已保存";
        }
        catch (Exception ex)
        {
            StatusText = $"保存失败：{ex.Message}";
        }
    }

    private static BitmapSource? ToBitmapSource(byte[] png)
    {
        try
        {
            using var ms = new MemoryStream(png);
            var decoder = PngBitmapDecoder.Create(
                ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            frame.Freeze();
            return frame;
        }
        catch
        {
            return null;
        }
    }

    private static string DefaultFileName(Guide guide) =>
        string.IsNullOrWhiteSpace(guide.Title) ? "ClickDoc指南" : guide.Title;

    private static string FilterFor(ExportFormat format) => format switch
    {
        ExportFormat.Pdf => "PDF 文件|*.pdf",
        ExportFormat.Markdown => "Markdown 文件|*.md",
        ExportFormat.Html => "HTML 文件|*.html",
        ExportFormat.Gif => "GIF 文件|*.gif",
        ExportFormat.Mp4 => "MP4 视频|*.mp4",
        ExportFormat.Png => "PNG 文件|*.png",
        ExportFormat.Jpeg => "JPEG 文件|*.jpg",
        _ => "所有文件|*.*",
    };
}
