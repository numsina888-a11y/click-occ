using ClickDoc.Core.Geometry;

namespace ClickDoc.Core.Models;

public enum InputEventKind
{
    MouseLeftDown,
    MouseLeftUp,
    MouseRightDown,
    MouseRightUp,
    MouseMiddleDown,
    MouseMiddleUp,
    MouseWheel,
    KeyDown,
    KeyUp,
}

public enum RecordingState
{
    Idle,
    Recording,
    Paused,
    Stopping,
}

/// <summary>
/// 钩子回调唯一允许构造的对象：值类型 struct，零分配入队，回调 &lt;1ms（红线 R-1）。
/// </summary>
public readonly struct RawInputEvent
{
    public InputEventKind Kind { get; init; }

    /// <summary>虚拟桌面屏幕坐标（物理像素），可为负。</summary>
    public int X { get; init; }

    public int Y { get; init; }

    /// <summary>Environment.TickCount64 口径的毫秒时间戳。</summary>
    public long TimestampMs { get; init; }

    public int VirtualKey { get; init; }

    public int WheelDelta { get; init; }

    /// <summary>LLMHF_INJECTED：由程序注入的事件，录制时应忽略。</summary>
    public bool IsInjected { get; init; }

    public RawInputEvent(
        InputEventKind kind,
        int x,
        int y,
        long timestampMs,
        int virtualKey = 0,
        int wheelDelta = 0,
        bool isInjected = false)
    {
        Kind = kind;
        X = x;
        Y = y;
        TimestampMs = timestampMs;
        VirtualKey = virtualKey;
        WheelDelta = wheelDelta;
        IsInjected = isInjected;
    }

    public PointI Point => new(X, Y);

    public bool IsMouseDown => Kind is InputEventKind.MouseLeftDown
        or InputEventKind.MouseRightDown
        or InputEventKind.MouseMiddleDown;

    public bool IsMouseUp => Kind is InputEventKind.MouseLeftUp
        or InputEventKind.MouseRightUp
        or InputEventKind.MouseMiddleUp;
}

/// <summary>降噪后产出的「值得记一步」的动作。</summary>
public sealed class CapturedAction
{
    public StepType Type { get; set; } = StepType.Click;

    /// <summary>屏幕坐标（物理像素）。</summary>
    public PointI Point { get; set; } = PointI.Empty;

    /// <summary>拖拽终点，仅 Drag 有效。</summary>
    public PointI EndPoint { get; set; } = PointI.Empty;

    public long TimestampMs { get; set; }

    /// <summary>输入类步骤的提示（如 "输入内容"、"Ctrl+S"），不含明文按键。</summary>
    public string? TypedHint { get; set; }

    /// <summary>被合并的原始事件数（双击=2、连续输入=N）。</summary>
    public int MergedCount { get; set; } = 1;

    /// <summary>滚动方向：正为向上。</summary>
    public int ScrollDelta { get; set; }

    public override string ToString()
        => $"{Type}@{Point} t={TimestampMs} merged={MergedCount}";
}

/// <summary>开始一次录制会话的参数。</summary>
public sealed class RecordingStartOptions
{
    public string Title { get; set; } = string.Empty;

    /// <summary>指南目录的父目录（数据根目录）。</summary>
    public string RootDirectory { get; set; } = string.Empty;

    /// <summary>鼠标按下到截图之间的延时，0–500ms，默认 120ms。</summary>
    public int ScreenshotDelayMs { get; set; } = 120;

    public bool CapturePreFrame { get; set; } = true;

    public bool PlaySound { get; set; }

    /// <summary>永不截图的进程名（小写，含 .exe）。</summary>
    public List<string> BlacklistProcesses { get; set; } = new();

    public RecordingMode Mode { get; set; } = RecordingMode.Snapshot;

    /// <summary>固定录制框（虚拟桌面屏幕坐标，物理像素）。非空时所有步骤裁剪到该框，忽略元素自动裁剪。</summary>
    public RectI? CaptureRegion { get; set; }

    /// <summary>每步裁剪框自动跟随当前操作窗口（窗口移动时框随之移动）。与 <see cref="CaptureRegion"/> 互斥，后者优先。</summary>
    public bool FollowWindow { get; set; }

    public AppSettings? Settings { get; set; }
}
