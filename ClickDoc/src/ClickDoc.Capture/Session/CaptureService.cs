using System.Collections.Concurrent;
using System.Diagnostics;
using ClickDoc.Capture.Diagnostics;
using ClickDoc.Capture.Hooks;
using ClickDoc.Capture.Interop;
using ClickDoc.Capture.Screen;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Geometry;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Session;

/// <summary>
/// 录制会话编排：把「钩子 → 无锁队列 → 降噪 → 截图 → 识别 → 生成描述 → 逐步落盘」串成一条流水线。
///
/// 三条架构红线在这里的落点：
/// · R-1：本类**从不**在钩子回调里做任何事，只从 <see cref="LowLevelInputHook.Reader"/> 消费；
/// · R-2：密码框自动追加 <see cref="Redaction.Permanent"/> 打码，导出时会真正销毁像素；
/// · R-3：raw 全屏 PNG 写入后再不修改，裁剪框 / 标注 / 打码全部以图层形式记录在 guide.json 里。
///
/// 线程模型：
/// · 读事件与推进超时窗口各跑一个循环，两者都要先抢 <c>_sessionGate</c> 才能碰降噪状态机与 Guide，
///   因此 <see cref="EventNoiseFilter"/> 这个非线程安全的纯状态机始终只被一个线程触碰；
/// · 一次步骤处理（延时 + 截图 + 识别 + 落盘）约 300–1000ms，期间事件在 Channel 里排队，不会丢关键动作。
/// </summary>
public sealed class CaptureService : ICaptureService
{
    /// <summary>推进降噪超时窗口的轮询周期。双击窗口 400ms，100ms 足够精确。</summary>
    private const int TickIntervalMs = 100;

    /// <summary>撤销 / 备注等同步操作等待流水线让出的最长时间。</summary>
    private const int SyncOperationTimeoutMs = 2500;

    /// <summary>点击点周围没有元素矩形时，给徽标一个最小锚点。</summary>
    private const int ClickAnchorSize = 36;

    private readonly LowLevelInputHook _hook;
    private readonly HookWatchdog _watchdog;
    private readonly IScreenCapture _screen;
    private readonly IRecognitionService _recognition;
    private readonly IGuideRepository _repository;
    private readonly IDescriptionGenerator _descriptions;
    private readonly IEventNoiseFilter _filter;
    private readonly WindowGuard _windowGuard;
    private readonly EnvironmentProbe _probe;
    private readonly ISessionMetrics _metrics;
    private readonly ILogger<CaptureService> _logger;
    private readonly HotkeyManager _hotkeyManager;

    // 热键动作队列：HotkeyPressed 在钩子线程触发，只入队，由 Tick 循环在会话线程上消费（红线 R-1 精神）
    private readonly ConcurrentQueue<HotkeyId> _hotkeyQueue = new();
    private IReadOnlyList<HotkeyConflict> _lastHotkeyConflicts = Array.Empty<HotkeyConflict>();
    private readonly object _hotkeyGate = new();

    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _stateGate = new();
    private readonly ConcurrentDictionary<nint, string> _processNameCache = new();
    private readonly HashSet<string> _blacklist = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _readerTask;
    private Task? _tickTask;
    private Guide? _guide;
    private AppSettings _settings = AppSettings.CreateDefault();
    private RecordingStartOptions _options = new();
    private RecordingState _state = RecordingState.Idle;
    private string _baseTitle = string.Empty;
    private int _segmentIndex = 1;
    private long _sessionStartMs;
    private long _pausedAccumMs;
    private long _pauseStartedMs;
    private bool _disposed;

    public CaptureService(
        LowLevelInputHook hook,
        HookWatchdog watchdog,
        IScreenCapture screen,
        IRecognitionService recognition,
        IGuideRepository repository,
        IDescriptionGenerator descriptions,
        IEventNoiseFilter filter,
        WindowGuard windowGuard,
        EnvironmentProbe probe,
        ISessionMetrics metrics,
        ILogger<CaptureService> logger,
        HotkeyManager hotkeyManager)
    {
        _hook = hook ?? throw new ArgumentNullException(nameof(hook));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _screen = screen ?? throw new ArgumentNullException(nameof(screen));
        _recognition = recognition ?? throw new ArgumentNullException(nameof(recognition));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _descriptions = descriptions ?? throw new ArgumentNullException(nameof(descriptions));
        _filter = filter ?? throw new ArgumentNullException(nameof(filter));
        _windowGuard = windowGuard ?? throw new ArgumentNullException(nameof(windowGuard));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hotkeyManager = hotkeyManager ?? throw new ArgumentNullException(nameof(hotkeyManager));
    }

    public event EventHandler<RecordingStateChangedEventArgs>? StateChanged;

    public event EventHandler<StepCapturedEventArgs>? StepCaptured;

    public event EventHandler<SegmentBreakEventArgs>? SegmentCompleted;

    public event EventHandler<HotkeyConflictsEventArgs>? HotkeyConflictsReported;

    public event EventHandler? QuickNoteRequested;

    /// <summary>「开始 / 停止」热键被按下，由 UI 负责切换录制态（需要 UI 提供的录制参数）。</summary>
    public event EventHandler? RecordingToggleRequested;

    /// <summary>最近一次录制启动时热键注册的冲突列表（UI 用来提示用户改键）。</summary>
    public IReadOnlyList<HotkeyConflict> LastHotkeyConflicts
    {
        get
        {
            lock (_hotkeyGate)
            {
                return _lastHotkeyConflicts;
            }
        }
    }

    public RecordingState State
    {
        get
        {
            lock (_stateGate)
            {
                return _state;
            }
        }
    }

    public int StepCount => _guide?.Steps.Count ?? 0;

    public long ElapsedMs
    {
        get
        {
            lock (_stateGate)
            {
                if (_state == RecordingState.Idle)
                {
                    return 0;
                }

                long now = Environment.TickCount64;
                long paused = _pausedAccumMs
                    + (_state == RecordingState.Paused ? now - _pauseStartedMs : 0);
                return Math.Max(0, now - _sessionStartMs - paused);
            }
        }
    }

    /// <summary>当前正在录制的指南。UI 需要实时展示步骤列表时使用，未录制时为 null。</summary>
    public Guide? CurrentGuide => _guide;

    /// <summary>本次会话被黑名单拦下的步骤数，诊断页展示。</summary>
    public int BlacklistedSkips { get; private set; }

    // ============================================================
    //  生命周期
    // ============================================================

    public async Task StartAsync(RecordingStartOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (State != RecordingState.Idle)
        {
            throw new InvalidOperationException("已有录制会话正在进行，请先停止当前录制。");
        }

        _options = options;
        _settings = options.Settings?.Clone() ?? AppSettings.CreateDefault();
        _settings.Normalize();

        // 数据根目录由 RecordingStartOptions 覆盖（设置页可临时改目录）
        if (!string.IsNullOrWhiteSpace(options.RootDirectory)
            && _repository is Core.Storage.FileSystemGuideRepository fsRepo)
        {
            fsRepo.RootDirectory = options.RootDirectory;
        }

        _blacklist.Clear();
        foreach (string p in _settings.Privacy.BlacklistProcesses)
        {
            _blacklist.Add(p.Trim());
        }

        foreach (string p in options.BlacklistProcesses)
        {
            _blacklist.Add(p.Trim());
        }

        _processNameCache.Clear();
        BlacklistedSkips = 0;
        _segmentIndex = 1;
        _baseTitle = string.IsNullOrWhiteSpace(options.Title)
            ? $"未命名指南 {DateTimeOffset.Now:MM-dd HH:mm}"
            : options.Title;

        GuideContext context = _probe.BuildGuideContext();
        _guide = await _repository.CreateAsync(_baseTitle, context, ct).ConfigureAwait(false);
        _guide.RecordingMode = RecordingMode.Snapshot;

        ResetFilter();

        // 悬浮条 / 主窗口在录制期间必须从截图里消失
        _windowGuard.ReapplyAll();

        if (_settings.Capture.CapturePreFrame && options.CapturePreFrame)
        {
            _screen.StartPreFrameBuffer(_settings.Capture.PreFrameBufferSize);
        }

        _hook.Start();
        _watchdog.Start();

        // 录制开始时把用户设置里的快捷键注册进系统（WM_HOTKEY 由钩子线程派发）。
        // 冲突（被别的软件占用）必须上报，禁止静默失败。
        IReadOnlyList<HotkeyConflict> conflicts = _hotkeyManager.Apply(_settings.Hotkeys);
        lock (_hotkeyGate)
        {
            _lastHotkeyConflicts = conflicts;
        }
        _hotkeyManager.HotkeyPressed += OnHotkeyPressed;
        if (conflicts.Count > 0)
        {
            HotkeyConflictsReported?.Invoke(this, new HotkeyConflictsEventArgs(conflicts));
        }

        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        lock (_stateGate)
        {
            _sessionStartMs = Environment.TickCount64;
            _pausedAccumMs = 0;
            _pauseStartedMs = 0;
        }

        SetState(RecordingState.Recording);

        _readerTask = Task.Run(() => ReaderLoopAsync(token), CancellationToken.None);
        _tickTask = Task.Run(() => TickLoopAsync(token), CancellationToken.None);

        _logger.LogInformation(
            "录制已开始：{Title}（延时 {Delay}ms，前帧缓存 {Pre}）",
            _guide.Title,
            _settings.Capture.ScreenshotDelayMs,
            _settings.Capture.CapturePreFrame);
    }

    /// <summary>钩子线程回调：只入队，绝不在钩子线程做任何业务动作（红线 R-1）。</summary>
    private void OnHotkeyPressed(object? sender, HotkeyPressedEventArgs e)
    {
        _hotkeyQueue.Enqueue(e.Id);
    }

    public async Task<Guide?> StopAsync(CancellationToken ct)
    {
        if (State == RecordingState.Idle)
        {
            return _guide;
        }

        SetState(RecordingState.Stopping);
        await ShutdownPipelineAsync().ConfigureAwait(false);

        Guide? guide = _guide;
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 停止瞬间可能还有一个挂起的单击/输入没落定，补一步
            CapturedAction? pending = _filter.FlushPending();
            if (pending is not null && guide is not null)
            {
                await ProcessActionSafeAsync(pending, ct).ConfigureAwait(false);
            }

            if (guide is not null)
            {
                await _repository.SaveAsync(guide, ct).ConfigureAwait(false);
                _repository.ClearLock(guide);
            }
        }
        finally
        {
            _sessionGate.Release();
        }

        SetState(RecordingState.Idle);
        _logger.LogInformation("录制已停止，共 {Count} 步", guide?.Steps.Count ?? 0);
        return guide;
    }

    public void Pause()
    {
        lock (_stateGate)
        {
            if (_state != RecordingState.Recording)
            {
                return;
            }

            _pauseStartedMs = Environment.TickCount64;
        }

        // 暂停 = 完全不看屏幕。前帧缓存必须停掉，否则"暂停"名不副实。
        _screen.StopPreFrameBuffer();
        SetState(RecordingState.Paused);
        _logger.LogInformation("录制已暂停");
    }

    public void Resume()
    {
        lock (_stateGate)
        {
            if (_state != RecordingState.Paused)
            {
                return;
            }

            _pausedAccumMs += Environment.TickCount64 - _pauseStartedMs;
            _pauseStartedMs = 0;
        }

        // 暂停期间用户很可能切换了窗口，挂起的合并动作已失去意义
        if (_sessionGate.Wait(SyncOperationTimeoutMs))
        {
            try
            {
                _filter.Reset();
            }
            finally
            {
                _sessionGate.Release();
            }
        }

        if (_settings.Capture.CapturePreFrame && _options.CapturePreFrame)
        {
            _screen.StartPreFrameBuffer(_settings.Capture.PreFrameBufferSize);
        }

        SetState(RecordingState.Recording);
        _logger.LogInformation("录制已继续");
    }

    // ============================================================
    //  手动操作（热键触发）
    // ============================================================

    public bool UndoLastStep()
    {
        Guide? guide = _guide;
        if (guide is null || guide.Steps.Count == 0)
        {
            return false;
        }

        if (!_sessionGate.Wait(SyncOperationTimeoutMs))
        {
            _logger.LogWarning("撤销失败：流水线繁忙");
            return false;
        }

        Step removed;
        try
        {
            if (guide.Steps.Count == 0)
            {
                return false;
            }

            removed = guide.Steps[^1];
            guide.RemoveStep(removed.Id);
        }
        finally
        {
            _sessionGate.Release();
        }

        DeleteStepAssets(guide, removed);

        // 落盘失败不影响内存状态，下一步或停止时会再存一次
        _ = PersistInBackgroundAsync(guide);
        _logger.LogInformation("已撤销第 {Index} 步", removed.Index);
        return true;
    }

    public async Task CaptureManualStepAsync(CancellationToken ct)
    {
        if (State != RecordingState.Recording || _guide is null)
        {
            return;
        }

        PointI cursor = TryGetCursorPosition();
        var action = new CapturedAction
        {
            // 手动补拍不是点击：用 Text 类型，描述交由用户确认，避免生成"点击了某某"的假话
            Type = StepType.Text,
            Point = cursor,
            TimestampMs = Environment.TickCount64,
            MergedCount = 1,
        };

        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ProcessActionSafeAsync(action, ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public void AnnotateLastStep(string note)
    {
        Guide? guide = _guide;
        if (guide is null || guide.Steps.Count == 0)
        {
            return;
        }

        if (!_sessionGate.Wait(SyncOperationTimeoutMs))
        {
            _logger.LogWarning("写备注失败：流水线繁忙");
            return;
        }

        try
        {
            Step last = guide.Steps[^1];
            last.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            guide.Touch();
        }
        finally
        {
            _sessionGate.Release();
        }

        _ = PersistInBackgroundAsync(guide);
    }

    public async Task InsertSegmentBreakAsync(CancellationToken ct)
    {
        if (State is not (RecordingState.Recording or RecordingState.Paused) || _guide is null)
        {
            return;
        }

        Guide completed;
        Guide next;

        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            CapturedAction? pending = _filter.FlushPending();
            if (pending is not null)
            {
                await ProcessActionSafeAsync(pending, ct).ConfigureAwait(false);
            }

            completed = _guide;
            await _repository.SaveAsync(completed, ct).ConfigureAwait(false);
            _repository.ClearLock(completed);

            _segmentIndex++;
            GuideContext context = _probe.BuildGuideContext();
            next = await _repository
                .CreateAsync($"{_baseTitle} - {_segmentIndex}", context, ct)
                .ConfigureAwait(false);
            next.RecordingMode = RecordingMode.Snapshot;
            _guide = next;

            ResetFilter();
        }
        finally
        {
            _sessionGate.Release();
        }

        _logger.LogInformation(
            "已插入分段点：《{Old}》{Count} 步已保存，后续步骤写入《{New}》",
            completed.Title,
            completed.Steps.Count,
            next.Title);

        SegmentCompleted?.Invoke(this, new SegmentBreakEventArgs(completed));
    }

    public async Task DiscardAsync(CancellationToken ct)
    {
        // 隐私保险丝：先把采集全停掉，再删数据。顺序不能反。
        if (State != RecordingState.Idle)
        {
            SetState(RecordingState.Stopping);
            await ShutdownPipelineAsync().ConfigureAwait(false);
        }

        Guide? guide = _guide;
        _guide = null;

        if (guide is not null)
        {
            string dir = _repository.GetGuideDirectory(guide);
            try
            {
                // 紧急丢弃必须真删：进回收站等于没删干净
                await _repository.DeleteAsync(dir, toRecycleBin: false, ct).ConfigureAwait(false);
                _logger.LogWarning("紧急终止：本次录制的全部数据已删除（{Dir}）", dir);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "紧急终止时删除目录失败：{Dir}", dir);
            }
        }

        SetState(RecordingState.Idle);
    }

    // ============================================================
    //  流水线
    // ============================================================

    private async Task ReaderLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (RawInputEvent e in _hook.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (_filter.TryAccept(e, out CapturedAction? action) && action is not null)
                    {
                        await ProcessActionSafeAsync(action, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _sessionGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "录制流水线读取循环异常退出");
        }
    }

    private async Task TickLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                // 热键在任意录制态（录制中 / 暂停中 / 停止态由 UI 接管）都需在会话线程上响应。
                // 必须放在状态判断之前，否则暂停期间的热键会被跳过。
                DrainHotkeyQueue(ct);

                if (State != RecordingState.Recording)
                {
                    continue;
                }

                await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    CapturedAction? action = _filter.Tick(Environment.TickCount64);
                    if (action is not null)
                    {
                        await ProcessActionSafeAsync(action, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _sessionGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "录制流水线超时循环异常退出");
        }
    }

    /// <summary>在会话线程上消费热键队列（钩子线程只入队）。</summary>
    private void DrainHotkeyQueue(CancellationToken ct)
    {
        while (_hotkeyQueue.TryDequeue(out HotkeyId id))
        {
            DispatchHotkey(id, ct);
        }
    }

    /// <summary>把一条热键动作映射到对应的录制会话方法。</summary>
    private void DispatchHotkey(HotkeyId id, CancellationToken ct)
    {
        switch (id)
        {
            case HotkeyId.StartStop:
                // 开始需要 UI 提供的参数（标题 / 设置），交给 UI 切换录制态
                RecordingToggleRequested?.Invoke(this, EventArgs.Empty);
                break;

            case HotkeyId.PauseResume:
                if (State == RecordingState.Recording)
                {
                    Pause();
                }
                else if (State == RecordingState.Paused)
                {
                    Resume();
                }

                break;

            case HotkeyId.UndoStep:
                UndoLastStep();
                break;

            case HotkeyId.ManualCapture:
                _ = CaptureManualStepAsync(ct);
                break;

            case HotkeyId.QuickNote:
                QuickNoteRequested?.Invoke(this, EventArgs.Empty);
                break;

            case HotkeyId.SegmentBreak:
                _ = InsertSegmentBreakAsync(ct);
                break;

            case HotkeyId.EmergencyDiscard:
                _ = DiscardAsync(ct);
                break;
        }
    }

    /// <summary>包一层异常隔离：单步失败绝不能让整条流水线停摆。</summary>
    private async Task ProcessActionSafeAsync(CapturedAction action, CancellationToken ct)
    {
        try
        {
            await ProcessActionAsync(action, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理动作失败，已跳过该步：{Action}", action);
        }
    }

    private async Task ProcessActionAsync(CapturedAction action, CancellationToken ct)
    {
        Guide? guide = _guide;
        if (guide is null)
        {
            return;
        }

        if (State is not (RecordingState.Recording or RecordingState.Stopping))
        {
            return;
        }

        // ---------- 隐私闸门：黑名单进程绝不截图 ----------
        nint hwnd = ResolveRootWindow(action.Point);
        if (_windowGuard.IsSelfWindow(hwnd))
        {
            return;
        }

        string processName = GetProcessName(hwnd);
        if (processName.Length > 0 && _blacklist.Contains(processName))
        {
            BlacklistedSkips++;
            _logger.LogInformation("命中隐私黑名单，已跳过该步（进程 {Process}）", processName);
            return;
        }

        // ---------- 截图 ----------
        int delay = Math.Clamp(_settings.Capture.ScreenshotDelayMs, 0, 500);
        if (delay > 0)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }

        CapturedFrame? frame = await _screen.CaptureAtAsync(action.Point, ct).ConfigureAwait(false);
        if (frame is null || frame.IsEmpty)
        {
            _logger.LogWarning("截图失败，已跳过该步（{Point}）", action.Point);
            return;
        }

        CapturedFrame? preFrame = null;
        if (_settings.Capture.CapturePreFrame && _options.CapturePreFrame)
        {
            preFrame = _screen.TryGetPreFrame(action.TimestampMs);
            if (preFrame is not null && preFrame.IsEmpty)
            {
                preFrame = null;
            }
        }

        // ---------- 识别（四级降级） ----------
        var request = new RecognitionRequest
        {
            ScreenPoint = action.Point,
            Frame = frame,
            ActionType = action.Type,
            Settings = _settings.Recognition,
            Privacy = _settings.Privacy,
        };

        RecognitionResult result = await _recognition.ResolveAsync(request, ct).ConfigureAwait(false);
        StepTarget target = result.Target;

        if (string.IsNullOrWhiteSpace(target.ProcessName) && processName.Length > 0)
        {
            target.ProcessName = processName;
        }

        if (result.DegradeReason is not null)
        {
            _logger.LogDebug(
                "第 {Index} 步识别降级：resolvedBy={By}，原因={Reason}",
                guide.Steps.Count + 1,
                target.ResolvedBy,
                result.DegradeReason);
        }

        // ---------- 落盘 raw（写入即冻结，红线 R-3） ----------
        int index = guide.Steps.Count + 1;
        string rawRelative = await _repository
            .SaveRawFrameAsync(guide, index, "full", frame.Png, ct)
            .ConfigureAwait(false);

        string? preRelative = null;
        if (preFrame is not null)
        {
            preRelative = await _repository
                .SaveRawFrameAsync(guide, index, "pre", preFrame.Png, ct)
                .ConfigureAwait(false);
        }

        // ---------- 组装 Step ----------
        PointI imagePoint = DpiHelper.ToImageSpace(action.Point, frame.MonitorOrigin);
        // 默认展示点击前帧：pre-frame 缓冲已常开（CapturePreFrame 默认 true），
        // 这样读者看到的是"点击之前"的画面，不会被随后弹出的菜单/跳转的页面干扰。
        // 拖拽/滚动展示后帧更有意义。pre-frame 缺失时 ScreenshotRef.EffectiveSource 会自动回退 Raw。
        FrameChoice useFrame = action.Type is StepType.Drag or StepType.Scroll
            ? FrameChoice.Post
            : FrameChoice.Pre;

        var screenshot = new ScreenshotRef
        {
            Raw = rawRelative,
            Pre = preRelative,
            UseFrame = useFrame,
            FullWidth = frame.Width,
            FullHeight = frame.Height,
            MonitorOrigin = frame.MonitorOrigin,
            DpiScale = frame.DpiScale,
        };

        // ---------- 录制框：固定区域 / 跟随窗口 优先于元素自动裁剪 ----------
        if (_options.CaptureRegion is { } fixedRegion)
        {
            // 用户画的固定框（屏幕坐标）→ 图像坐标，限在整图内
            screenshot.CropRect = DpiHelper
                .ToImageSpace(fixedRegion, frame.MonitorOrigin)
                .Intersect(frame.Bounds);
        }
        else if (_options.FollowWindow)
        {
            RectI winRect = ResolveWindowRect(action.Point, frame.MonitorOrigin);
            screenshot.CropRect = winRect.IsEmpty
                ? CropCalculator.Calculate(target.BoundingRect, imagePoint, target.WindowRect, frame.Bounds, _settings.Capture)
                : winRect.Intersect(frame.Bounds);
        }
        else
        {
            screenshot.CropRect = CropCalculator.Calculate(
                target.BoundingRect,
                imagePoint,
                target.WindowRect,
                frame.Bounds,
                _settings.Capture);
        }

        var step = new Step
        {
            Id = Guid.NewGuid(),
            Index = index,
            Type = action.Type,
            TimestampMs = Math.Max(0, action.TimestampMs - _sessionStartMs),
            Target = target,
            Screenshot = screenshot,
            Risks = result.Risks,
        };

        step.GeneratedText = action.Type == StepType.Text
            ? BuildManualText(target)
            : _descriptions.Generate(action, target, _settings.Recognition.Template);

        RectI anchor = target.BoundingRect.IsEmpty
            ? RectI.FromCenter(imagePoint, ClickAnchorSize, ClickAnchorSize)
            : target.BoundingRect.Intersect(frame.Bounds);

        if (anchor.IsEmpty)
        {
            anchor = RectI.FromCenter(imagePoint, ClickAnchorSize, ClickAnchorSize);
        }

        AddDefaultAnnotations(step, anchor, imagePoint, target, action.Type);
        ApplyPasswordRedaction(step, target, frame.Bounds);

        guide.AddStep(step);
        await _repository.SaveAsync(guide, ct).ConfigureAwait(false);

        StepCaptured?.Invoke(this, new StepCapturedEventArgs(step, guide.Steps.Count));
    }

    /// <summary>
    /// 默认标注图层：序号徽章 + 元素高亮（拿不到元素矩形时退化为点击点标记）。
    /// 全部是可逆图层，不写进 raw 图。
    /// </summary>
    private static void AddDefaultAnnotations(
        Step step, RectI anchor, PointI imagePoint, StepTarget target, StepType type)
    {
        if (type is StepType.Text or StepType.Callout)
        {
            // 手动补拍/说明步骤不加"第 N 步点这里"的框选，避免误导
            return;
        }

        // 默认步骤框选：无论能否识别元素，都给一个清晰的有边框选框（红线 R-3，可逆图层）。
        // 识别到元素时用元素矩形；未识别时用点击点处的默认框（ClickAnchorSize）。
        step.Annotations.Add(new Annotation
        {
            Kind = AnnotationKind.Rect,
            Rect = anchor,
            Color = null, // 使用主题强调色，与序号徽章一致
            StrokeWidth = 3d,
            ZIndex = 10,
        });

        step.Annotations.Add(Annotation.Badge(anchor, step.Index));

        if (type == StepType.Drag)
        {
            step.Annotations.Add(new Annotation
            {
                Kind = AnnotationKind.Arrow,
                From = imagePoint,
                To = imagePoint,
                StrokeWidth = 3d,
                ZIndex = 20,
            });
        }
    }

    /// <summary>
    /// 红线 R-2 的第一道闸门：密码框在**录制时**就落一条 Permanent 打码，
    /// 用户即使没进编辑器直接导出，密码也不会出现在成品里。
    /// </summary>
    private void ApplyPasswordRedaction(Step step, StepTarget target, RectI imageBounds)
    {
        if (!target.IsPassword || !_settings.Privacy.AutoRedactPasswordFields)
        {
            return;
        }

        RectI rect = target.BoundingRect.IsEmpty
            ? RectI.Empty
            : target.BoundingRect.Inflate(6, 6).Intersect(imageBounds);

        if (rect.IsEmpty)
        {
            // 连矩形都没有时不能瞎打码，改为标一个风险提示，编辑器会红条提醒
            step.Risks.Add(new RiskHint
            {
                Kind = RiskKind.Custom,
                Sample = "疑似密码输入框（未取到位置，请手工打码）",
                Rect = RectI.Empty,
            });
            return;
        }

        step.Redactions.Add(Redaction.ForPasswordField(rect));
    }

    /// <summary>手动补拍步骤的描述：有什么写什么，什么都没有才落占位。</summary>
    private static string BuildManualText(StepTarget target)
    {
        if (target.HasName)
        {
            return $"（补拍）「{target.Name}」的当前状态";
        }

        if (!string.IsNullOrWhiteSpace(target.WindowTitle))
        {
            return $"（补拍）『{target.WindowTitle}』窗口的当前状态";
        }

        return "（补拍）" + Step.PlaceholderToken;
    }

    // ============================================================
    //  降噪状态机的外部依赖注入
    // ============================================================

    private void ResetFilter()
    {
        _filter.Reset();

        // 连续录制模式：默认关闭同元素重复点击压制（0 = 关），每次点击都独立成步。
        // 设为 >0 可重新开启"N 秒内重复点击只保留一步"。
        _filter.DuplicateSuppressMs = _settings.Capture.SuppressDuplicateClicksMs;

        _filter.IsIgnoredPoint = IsIgnoredPoint;
        _filter.ElementSignature = BuildElementSignature;
    }

    /// <summary>
    /// 无效点击过滤。必须**很快**：它跑在降噪状态机里，每个 MouseUp 都会问一次。
    /// 因此只用 Win32 窗口查询，绝不碰 UIA。
    /// </summary>
    private bool IsIgnoredPoint(PointI screenPoint)
    {
        nint hwnd = ResolveRootWindow(screenPoint);
        if (hwnd == nint.Zero)
        {
            return true;
        }

        if (_windowGuard.IsSelfWindow(hwnd))
        {
            return true;
        }

        // 桌面空白处（Progman / WorkerW）不值得记一步；桌面图标是 SysListView32，不在此列
        string className = NativeMethods.GetWindowClassName(hwnd);
        if (className.Equals("Progman", StringComparison.OrdinalIgnoreCase)
            || className.StartsWith("WorkerW", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_blacklist.Count > 0)
        {
            string process = GetProcessName(hwnd);
            if (process.Length > 0 && _blacklist.Contains(process))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 3s 重复点击去重用的"元素签名"。
    /// 同样必须很快：用「根窗口句柄 + 类名 + 16px 网格坐标」近似代表一个元素，
    /// 足以区分"连点同一个按钮"和"点了旁边另一个按钮"。
    /// </summary>
    private string BuildElementSignature(PointI screenPoint)
    {
        nint hwnd = ResolveRootWindow(screenPoint);
        if (hwnd == nint.Zero)
        {
            return string.Empty;
        }

        string className = NativeMethods.GetWindowClassName(hwnd);
        int cellX = screenPoint.X / 16;
        int cellY = screenPoint.Y / 16;
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{hwnd}|{className}|{cellX}x{cellY}");
    }

    private static nint ResolveRootWindow(PointI screenPoint)
    {
        var pt = new POINT { X = screenPoint.X, Y = screenPoint.Y };
        nint hwnd = NativeMethods.WindowFromPoint(pt);
        if (hwnd == nint.Zero)
        {
            return nint.Zero;
        }

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return root == nint.Zero ? hwnd : root;
    }

    /// <summary>取点击点所在根窗口的屏幕矩形，换算到图像坐标（自动跟进录制框用）。</summary>
    private RectI ResolveWindowRect(PointI screenPoint, PointI monitorOrigin)
    {
        nint hwnd = ResolveRootWindow(screenPoint);
        if (hwnd == nint.Zero || _windowGuard.IsSelfWindow(hwnd))
        {
            return RectI.Empty;
        }

        if (NativeMethods.GetWindowRect(hwnd, out RECT r) && r.Width > 0 && r.Height > 0)
        {
            var screenRect = new RectI(r.Left, r.Top, r.Width, r.Height);
            return DpiHelper.ToImageSpace(screenRect, monitorOrigin);
        }

        return RectI.Empty;
    }

    private string GetProcessName(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return string.Empty;
        }

        if (_processNameCache.TryGetValue(hwnd, out string? cached))
        {
            return cached;
        }

        uint pid = NativeMethods.GetProcessIdFromWindow(hwnd);
        if (pid == 0)
        {
            return string.Empty;
        }

        string name = string.Empty;
        try
        {
            using Process process = Process.GetProcessById((int)pid);
            name = process.ProcessName + ".exe";
        }
        catch (ArgumentException)
        {
            // 进程已退出
        }
        catch (InvalidOperationException)
        {
        }

        // 句柄会被复用，缓存不能无限长
        if (_processNameCache.Count > 512)
        {
            _processNameCache.Clear();
        }

        _processNameCache[hwnd] = name;
        return name;
    }

    private static PointI TryGetCursorPosition()
    {
        if (NativeMethods.GetCursorPos(out POINT pt))
        {
            return new PointI(pt.X, pt.Y);
        }

        RectI virt = DpiHelper.GetVirtualScreenBounds();
        return virt.Center;
    }

    // ============================================================
    //  收尾
    // ============================================================

    private async Task ShutdownPipelineAsync()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _watchdog.Stop();
        _screen.StopPreFrameBuffer();

        // 注销全局热键必须走钩子线程，因此要在 _hook.Stop() 之前完成，否则 2s 超时后才放弃
        _hotkeyManager.HotkeyPressed -= OnHotkeyPressed;
        _hotkeyManager.UnregisterAll();

        _hook.Stop();

        Task[] tasks = new[] { _readerTask, _tickTask }
            .Where(static t => t is not null)
            .Select(static t => t!)
            .ToArray();

        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("流水线循环未在 5s 内退出，已放弃等待");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "等待流水线退出时出现异常");
            }
        }

        _readerTask = null;
        _tickTask = null;

        _cts?.Dispose();
        _cts = null;
    }

    private void DeleteStepAssets(Guide guide, Step step)
    {
        if (step.Screenshot is null)
        {
            return;
        }

        foreach (string? relative in new[]
                 {
                     step.Screenshot.Raw,
                     step.Screenshot.Pre,
                     step.Screenshot.Rendered,
                 })
        {
            if (string.IsNullOrWhiteSpace(relative))
            {
                continue;
            }

            try
            {
                string abs = _repository.ResolveAsset(guide, relative);
                if (File.Exists(abs))
                {
                    File.Delete(abs);
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "删除撤销步骤的截图失败：{Path}", relative);
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "删除撤销步骤的截图被拒绝：{Path}", relative);
            }
        }
    }

    private async Task PersistInBackgroundAsync(Guide guide)
    {
        try
        {
            await _repository.SaveAsync(guide, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "后台保存 guide.json 失败，将在下一步或停止时重试");
        }
    }

    private void SetState(RecordingState next)
    {
        RecordingState old;
        lock (_stateGate)
        {
            if (_state == next)
            {
                return;
            }

            old = _state;
            _state = next;
        }

        _metrics.RecordHookCallback(_hook.LastCallbackUtc);
        StateChanged?.Invoke(this, new RecordingStateChangedEventArgs(old, next));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            ShutdownPipelineAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "释放录制会话时出现异常");
        }

        _sessionGate.Dispose();
    }
}
