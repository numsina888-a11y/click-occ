using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;

namespace ClickDoc.Core.Pipeline;

/// <summary>
/// 六条降噪规则的纯状态机（双击合并 / 连续输入合并 / 滚动合并 / 无效点击过滤 / 拖拽识别 / 重复去重）。
/// 不依赖 Windows、不做 IO —— 这是为了能 100% 单测。
/// </summary>
public sealed class EventNoiseFilter : IEventNoiseFilter
{
    public const int DoubleClickWindowMs = 400;
    public const int DoubleClickRadiusPx = 8;
    public const int TypingMergeIdleMs = 900;
    public const int ScrollMergeWindowMs = 1500;
    /// <summary>
    /// 拖拽识别阈值（物理像素）：按下与抬起位移超过该值视为有意拖拽。
    /// 出厂 22px，足以覆盖正常人手点击时的轻微抖动；旧版 10px 经常误把"想点但手抖了一下"判成拖拽步骤。
    /// </summary>
    public const int DragThresholdPx = 22;

    /// <summary>同元素重复点击压制窗口的出厂值（毫秒）。实际值由 <see cref="DuplicateSuppressMs"/> 控制。</summary>
    public const int DefaultDuplicateSuppressMs = 3000;

    /// <summary>
    /// 同元素重复点击压制窗口（毫秒）。0 = 关闭压制，每次点击都独立成步（连续录制模式）。
    /// 由 CaptureService 在每次录制开始时按设置写入；本类自身默认 0（连续）。
    /// </summary>
    public int DuplicateSuppressMs { get; set; }

    // 挂起的单击（等待判断是否升级为双击）
    private CapturedAction? _pendingClick;

    // 挂起的连续输入
    private CapturedAction? _pendingTyping;
    private long _lastTypingMs;

    // 挂起的滚动
    private CapturedAction? _pendingScroll;
    private long _scrollStartMs;

    // 按下位置，用于拖拽识别
    private PointI _mouseDownPoint = PointI.Empty;
    private long _mouseDownMs;
    private bool _leftDown;

    // 重复去重
    private string _lastSignature = string.Empty;
    private long _lastSignatureMs = long.MinValue;

    public Func<PointI, bool>? IsIgnoredPoint { get; set; }

    public Func<PointI, string>? ElementSignature { get; set; }

    /// <summary>最近一次被去重压制的动作数量，仅用于诊断展示。</summary>
    public int SuppressedDuplicates { get; private set; }

    public bool TryAccept(RawInputEvent e, out CapturedAction? action)
    {
        action = null;

        // 注入事件（自动化脚本、远程控制）不记录
        if (e.IsInjected)
        {
            return false;
        }

        switch (e.Kind)
        {
            case InputEventKind.MouseLeftDown:
                _leftDown = true;
                _mouseDownPoint = e.Point;
                _mouseDownMs = e.TimestampMs;
                // 按下时先把挂起的输入/滚动吐出来（焦点已切换）
                action = FlushTypingAndScroll(e.TimestampMs);
                return action is not null;

            case InputEventKind.MouseLeftUp:
                return HandleLeftUp(e, out action);

            case InputEventKind.MouseRightUp:
                return HandleRightUp(e, out action);

            case InputEventKind.MouseWheel:
                return HandleWheel(e, out action);

            case InputEventKind.KeyDown:
                return HandleKeyDown(e, out action);

            case InputEventKind.MouseRightDown:
            case InputEventKind.MouseMiddleDown:
            case InputEventKind.MouseMiddleUp:
            case InputEventKind.KeyUp:
            default:
                return false;
        }
    }

    private bool HandleLeftUp(RawInputEvent e, out CapturedAction? action)
    {
        action = null;
        bool wasDown = _leftDown;
        _leftDown = false;

        if (!wasDown)
        {
            return false;
        }

        // 规则五：拖拽识别 —— 按下与抬起位移 > 10px
        double distance = _mouseDownPoint.DistanceTo(e.Point);
        if (distance > DragThresholdPx)
        {
            if (IsIgnored(_mouseDownPoint))
            {
                return false;
            }

            // 拖拽落定前先清掉挂起的单击
            var flushed = FlushPendingClickInternal();
            var drag = new CapturedAction
            {
                Type = StepType.Drag,
                Point = _mouseDownPoint,
                EndPoint = e.Point,
                TimestampMs = _mouseDownMs,
                MergedCount = 1,
            };

            // 若同时有挂起单击待落定，优先吐出它，拖拽转为挂起
            if (flushed is not null)
            {
                _pendingClick = drag;
                action = flushed;
                return true;
            }

            action = drag;
            return true;
        }

        // 规则四：无效点击过滤（桌面空白 / 自身窗口）
        if (IsIgnored(e.Point))
        {
            return false;
        }

        // 规则一：双击合并 —— 400ms 内同位置两次单击
        if (_pendingClick is not null
            && _pendingClick.Type == StepType.Click
            && e.TimestampMs - _pendingClick.TimestampMs <= DoubleClickWindowMs
            && _pendingClick.Point.DistanceTo(e.Point) <= DoubleClickRadiusPx)
        {
            _pendingClick.Type = StepType.DoubleClick;
            _pendingClick.MergedCount = 2;
            action = _pendingClick;
            _pendingClick = null;
            RememberSignature(action);
            return true;
        }

        // 规则六：3s 内相同元素重复点击 → 压制
        if (IsDuplicate(e.Point, e.TimestampMs))
        {
            SuppressedDuplicates++;
            // 仍需把上一次挂起的单击落定
            action = FlushPendingClickInternal();
            return action is not null;
        }

        var previous = FlushPendingClickInternal();
        _pendingClick = new CapturedAction
        {
            Type = StepType.Click,
            Point = e.Point,
            TimestampMs = e.TimestampMs,
            MergedCount = 1,
        };

        action = previous;
        return action is not null;
    }

    private bool HandleRightUp(RawInputEvent e, out CapturedAction? action)
    {
        action = null;
        if (IsIgnored(e.Point))
        {
            return false;
        }

        var flushed = FlushPendingClickInternal() ?? FlushTypingAndScroll(e.TimestampMs);
        var rc = new CapturedAction
        {
            Type = StepType.RightClick,
            Point = e.Point,
            TimestampMs = e.TimestampMs,
            MergedCount = 1,
        };

        if (flushed is not null)
        {
            _pendingClick = rc;
            action = flushed;
            return true;
        }

        RememberSignature(rc);
        action = rc;
        return true;
    }

    private bool HandleWheel(RawInputEvent e, out CapturedAction? action)
    {
        action = null;

        // 规则三：1.5s 内连续滚轮合并为一步
        if (_pendingScroll is not null && e.TimestampMs - _scrollStartMs <= ScrollMergeWindowMs)
        {
            _pendingScroll.MergedCount++;
            _pendingScroll.ScrollDelta += e.WheelDelta;
            return false;
        }

        var previous = _pendingScroll;
        _pendingScroll = new CapturedAction
        {
            Type = StepType.Scroll,
            Point = e.Point,
            TimestampMs = e.TimestampMs,
            MergedCount = 1,
            ScrollDelta = e.WheelDelta,
        };
        _scrollStartMs = e.TimestampMs;

        // 滚动开始意味着之前的单击已落定
        var click = FlushPendingClickInternal();
        action = previous ?? click;
        return action is not null;
    }

    private bool HandleKeyDown(RawInputEvent e, out CapturedAction? action)
    {
        action = null;

        bool isModifierCombo = IsCombination(e.VirtualKey);
        if (isModifierCombo)
        {
            var flushed = FlushTypingAndScroll(e.TimestampMs) ?? FlushPendingClickInternal();
            var hotkey = new CapturedAction
            {
                Type = StepType.Hotkey,
                Point = e.Point,
                TimestampMs = e.TimestampMs,
                TypedHint = DescribeKey(e.VirtualKey),
                MergedCount = 1,
            };

            if (flushed is not null)
            {
                _pendingClick = hotkey;
                action = flushed;
                return true;
            }

            action = hotkey;
            return true;
        }

        if (!IsTextKey(e.VirtualKey))
        {
            return false;
        }

        // 规则二：同一输入框内连续按键合并为一步
        if (_pendingTyping is not null && e.TimestampMs - _lastTypingMs <= TypingMergeIdleMs)
        {
            _pendingTyping.MergedCount++;
            _lastTypingMs = e.TimestampMs;
            return false;
        }

        var pendingOut = _pendingTyping;
        _pendingTyping = new CapturedAction
        {
            Type = StepType.Type,
            // 输入步骤的目标沿用最近一次点击的位置（焦点元素）
            Point = _pendingClick?.Point ?? e.Point,
            TimestampMs = e.TimestampMs,
            TypedHint = "输入内容",
            MergedCount = 1,
        };
        _lastTypingMs = e.TimestampMs;

        // 开始输入意味着之前的单击已落定
        var clickOut = FlushPendingClickInternal();
        action = pendingOut ?? clickOut;
        return action is not null;
    }

    public CapturedAction? Tick(long nowMs)
    {
        if (_pendingClick is not null
            && _pendingClick.Type == StepType.Click
            && nowMs - _pendingClick.TimestampMs > DoubleClickWindowMs)
        {
            return FlushPendingClickInternal();
        }

        if (_pendingClick is not null
            && _pendingClick.Type != StepType.Click
            && nowMs - _pendingClick.TimestampMs > DoubleClickWindowMs)
        {
            return FlushPendingClickInternal();
        }

        if (_pendingTyping is not null && nowMs - _lastTypingMs > TypingMergeIdleMs)
        {
            var t = _pendingTyping;
            _pendingTyping = null;
            RememberSignature(t);
            return t;
        }

        if (_pendingScroll is not null && nowMs - _scrollStartMs > ScrollMergeWindowMs)
        {
            var s = _pendingScroll;
            _pendingScroll = null;
            return s;
        }

        return null;
    }

    public CapturedAction? FlushPending()
    {
        var click = FlushPendingClickInternal();
        if (click is not null)
        {
            return click;
        }

        if (_pendingTyping is not null)
        {
            var t = _pendingTyping;
            _pendingTyping = null;
            return t;
        }

        if (_pendingScroll is not null)
        {
            var s = _pendingScroll;
            _pendingScroll = null;
            return s;
        }

        return null;
    }

    public void Reset()
    {
        _pendingClick = null;
        _pendingTyping = null;
        _pendingScroll = null;
        _mouseDownPoint = PointI.Empty;
        _mouseDownMs = 0;
        _leftDown = false;
        _lastSignature = string.Empty;
        _lastSignatureMs = long.MinValue;
        _scrollStartMs = 0;
        _lastTypingMs = 0;
        SuppressedDuplicates = 0;
    }

    private CapturedAction? FlushPendingClickInternal()
    {
        if (_pendingClick is null)
        {
            return null;
        }

        var a = _pendingClick;
        _pendingClick = null;
        RememberSignature(a);
        return a;
    }

    private CapturedAction? FlushTypingAndScroll(long nowMs)
    {
        if (_pendingTyping is not null)
        {
            var t = _pendingTyping;
            _pendingTyping = null;
            return t;
        }

        if (_pendingScroll is not null && nowMs - _scrollStartMs > 0)
        {
            var s = _pendingScroll;
            _pendingScroll = null;
            return s;
        }

        return null;
    }

    private bool IsIgnored(PointI p) => IsIgnoredPoint?.Invoke(p) ?? false;

    private bool IsDuplicate(PointI p, long nowMs)
    {
        if (ElementSignature is null)
        {
            return false;
        }

        string sig = ElementSignature(p);
        if (string.IsNullOrEmpty(sig))
        {
            return false;
        }

        // 0 = 关闭压制：连续录制模式下每次点击都独立成步，不丢步
        if (DuplicateSuppressMs <= 0)
        {
            _lastSignature = sig;
            _lastSignatureMs = nowMs;
            return false;
        }

        bool dup = sig == _lastSignature && nowMs - _lastSignatureMs <= DuplicateSuppressMs;
        _lastSignature = sig;
        _lastSignatureMs = nowMs;
        return dup;
    }

    private void RememberSignature(CapturedAction action)
    {
        if (ElementSignature is null)
        {
            return;
        }

        _lastSignature = ElementSignature(action.Point);
        _lastSignatureMs = action.TimestampMs;
    }

    /// <summary>可产生可见文本的按键（不含功能键/方向键/修饰键）。</summary>
    private static bool IsTextKey(int vk)
        => vk is (>= 0x30 and <= 0x39)      // 0-9
            or (>= 0x41 and <= 0x5A)        // A-Z
            or (>= 0x60 and <= 0x69)        // 小键盘 0-9
            or 0x20                         // Space
            or 0xBA or 0xBB or 0xBC or 0xBD or 0xBE or 0xBF  // ;=,-./
            or 0xC0 or 0xDB or 0xDC or 0xDD or 0xDE;         // `[\]'

    /// <summary>被 HotkeyManager 之外识别为"组合键步骤"的按键。VirtualKey 带高位标记。</summary>
    private static bool IsCombination(int vk) => (vk & CombinationFlag) != 0;

    /// <summary>钩子层在 vk 上打的标记位：表示当时按住了 Ctrl/Alt/Win。</summary>
    public const int CombinationFlag = 0x1000000;

    public const int CtrlFlag = 0x2000000;
    public const int AltFlag = 0x4000000;
    public const int ShiftFlag = 0x8000000;

    /// <summary>把带标记的 vk 描述成 "Ctrl+S" 这样的可读文本。绝不记录明文内容。</summary>
    public static string DescribeKey(int flaggedVk)
    {
        var parts = new List<string>(4);
        if ((flaggedVk & CtrlFlag) != 0)
        {
            parts.Add("Ctrl");
        }

        if ((flaggedVk & AltFlag) != 0)
        {
            parts.Add("Alt");
        }

        if ((flaggedVk & ShiftFlag) != 0)
        {
            parts.Add("Shift");
        }

        int raw = flaggedVk & 0xFFFF;
        parts.Add(HotkeyBinding.VirtualKeyName(raw));
        return string.Join("+", parts);
    }
}
