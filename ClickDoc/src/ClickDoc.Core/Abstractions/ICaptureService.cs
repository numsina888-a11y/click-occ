using ClickDoc.Core.Models;

namespace ClickDoc.Core.Abstractions;

/// <summary>一帧屏幕图像。Png 为已编码字节，避免跨层携带平台位图类型。</summary>
public sealed class CapturedFrame
{
    public byte[] Png { get; set; } = Array.Empty<byte>();

    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>该帧所属显示器在虚拟桌面中的原点（屏幕坐标）。</summary>
    public PointI MonitorOrigin { get; set; } = PointI.Empty;

    public double DpiScale { get; set; } = 1.0d;

    public long TimestampMs { get; set; }

    /// <summary>false 表示由 GDI 降级路径产生（诊断页需标注"已降级"）。</summary>
    public bool HardwareAccelerated { get; set; } = true;

    public bool IsEmpty => Png.Length == 0 || Width <= 0 || Height <= 0;

    public RectI Bounds => new(0, 0, Width, Height);
}

/// <summary>屏幕捕获能力。实现：WgcScreenCapture（主选）/ GdiScreenCapture（降级）。</summary>
public interface IScreenCapture : IDisposable
{
    bool IsHardwareAccelerated { get; }

    /// <summary>捕获包含指定屏幕点的那台显示器的全屏画面。</summary>
    Task<CapturedFrame?> CaptureAtAsync(PointI screenPoint, CancellationToken ct);

    /// <summary>从滚动缓存里取最接近给定时间戳的"点击前帧"。无缓存时返回 null。</summary>
    CapturedFrame? TryGetPreFrame(long timestampMs);

    /// <summary>把自身窗口排除出捕获（WDA_EXCLUDEFROMCAPTURE）。</summary>
    void ExcludeWindow(nint hwnd);

    /// <summary>开始/停止前帧滚动缓存。</summary>
    void StartPreFrameBuffer(int bufferSize);

    void StopPreFrameBuffer();
}

public sealed class RecordingStateChangedEventArgs : EventArgs
{
    public RecordingState OldState { get; }

    public RecordingState NewState { get; }

    public RecordingStateChangedEventArgs(RecordingState oldState, RecordingState newState)
    {
        OldState = oldState;
        NewState = newState;
    }
}

public sealed class StepCapturedEventArgs : EventArgs
{
    public Step Step { get; }

    public int TotalSteps { get; }

    public StepCapturedEventArgs(Step step, int totalSteps)
    {
        Step = step;
        TotalSteps = totalSteps;
    }
}

public sealed class SegmentBreakEventArgs : EventArgs
{
    public Guide CompletedSegment { get; }

    public SegmentBreakEventArgs(Guide completedSegment)
    {
        CompletedSegment = completedSegment;
    }
}

/// <summary>录制会话编排。UI 只与该接口交互。</summary>
public interface ICaptureService : IDisposable
{
    RecordingState State { get; }

    /// <summary>当前会话已捕获步数。</summary>
    int StepCount { get; }

    /// <summary>当前会话已进行的毫秒数。</summary>
    long ElapsedMs { get; }

    event EventHandler<RecordingStateChangedEventArgs>? StateChanged;

    event EventHandler<StepCapturedEventArgs>? StepCaptured;

    event EventHandler<SegmentBreakEventArgs>? SegmentCompleted;

    /// <summary>热键注册冲突（被其它软件占用）。录制开始时若非空需提示用户改键。</summary>
    event EventHandler<HotkeyConflictsEventArgs>? HotkeyConflictsReported;

    /// <summary>「加备注」热键被按下，由 UI 弹输入框后回写。</summary>
    event EventHandler? QuickNoteRequested;

    /// <summary>「开始 / 停止」热键被按下。由 UI 负责切换录制态（需要 UI 提供的录制参数）。</summary>
    event EventHandler? RecordingToggleRequested;

    Task StartAsync(RecordingStartOptions options, CancellationToken ct);

    /// <summary>停止并返回落盘后的 Guide。</summary>
    Task<Guide?> StopAsync(CancellationToken ct);

    void Pause();

    void Resume();

    /// <summary>撤销最近一步（含其 raw 截图文件）。</summary>
    bool UndoLastStep();

    /// <summary>不依赖点击，直接把当前屏幕记为一步。</summary>
    Task CaptureManualStepAsync(CancellationToken ct);

    void AnnotateLastStep(string note);

    /// <summary>把后续步骤归入新的指南。</summary>
    Task InsertSegmentBreakAsync(CancellationToken ct);

    /// <summary>紧急终止：立即停止并删除本次录制的全部数据（隐私保险丝）。</summary>
    Task DiscardAsync(CancellationToken ct);
}
