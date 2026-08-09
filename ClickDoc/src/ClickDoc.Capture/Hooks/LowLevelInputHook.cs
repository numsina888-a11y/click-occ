using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Core.Pipeline;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Hooks;

/// <summary>
/// 低级输入钩子。架构红线 R-1 的唯一落地点。
///
/// 回调内**只做两件事**：把 struct 塞进无锁 Channel、CallNextHookEx。
/// 绝不在此做截图 / UIA / OCR / 文件 IO —— 超过 LowLevelHooksTimeout(默认 300ms)
/// 系统会静默摘钩，表现为"用一会儿就不录了"。
///
/// 钩子必须注册在一个**跑着消息循环的专用线程**上，否则回调不会被派发。
/// </summary>
public sealed class LowLevelInputHook : IDisposable
{
    private readonly ILogger<LowLevelInputHook> _logger;
    private readonly ISessionMetrics _metrics;
    private readonly Channel<RawInputEvent> _channel;

    // 委托必须由托管侧持有强引用，否则会被 GC 回收导致回调地址失效（经典崩溃点）
    private readonly HookProc _mouseProc;
    private readonly HookProc _keyboardProc;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _mouseHook;
    private nint _keyboardHook;
    private long _lastCallbackTicks;
    private volatile bool _running;
    private readonly ManualResetEventSlim _startedGate = new(false);
    private readonly ConcurrentQueue<Action> _threadActions = new();
    private nint _messageWindow = nint.Zero;

    public LowLevelInputHook(ILogger<LowLevelInputHook> logger, ISessionMetrics metrics)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));

        // 有界队列 + DropOldest：宁可丢最老的事件，也绝不让钩子回调阻塞
        _channel = Channel.CreateBounded<RawInputEvent>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

        _mouseProc = MouseProc;
        _keyboardProc = KeyboardProc;
    }

    public ChannelReader<RawInputEvent> Reader => _channel.Reader;

    public bool IsRunning => _running;

    /// <summary>钩子线程 Id，HotkeyManager 需要它来投递 WM_HOTKEY 相关的线程消息。</summary>
    public uint HookThreadId => _hookThreadId;

    /// <summary>最近一次回调的 UTC 时间，诊断页展示，也是 Watchdog 的判据之一。</summary>
    public DateTimeOffset LastCallbackUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastCallbackTicks);
            return ticks == 0 ? DateTimeOffset.MinValue : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>钩子句柄是否仍然有效。Windows 没有"查询钩子是否在链上"的 API，只能靠句柄 + 周期重注册。</summary>
    public bool IsAlive() => _running && _mouseHook != nint.Zero && _keyboardHook != nint.Zero;

    /// <summary>WM_HOTKEY 到达钩子线程时触发（由 HotkeyManager 订阅）。</summary>
    public event EventHandler<HotkeyMessageEventArgs>? HotkeyMessage;

    /// <summary>钩子线程启动后触发一次，用于 HotkeyManager 在正确线程上注册热键。</summary>
    public event EventHandler? HookThreadReady;

    public void Start()
    {
        if (_running)
        {
            return;
        }

        _running = true;
        _startedGate.Reset();

        _hookThread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "ClickDoc.HookThread",
            Priority = ThreadPriority.AboveNormal,
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();

        if (!_startedGate.Wait(TimeSpan.FromSeconds(5)))
        {
            _running = false;
            throw new InvalidOperationException("钩子线程启动超时，无法开始录制。");
        }

        if (_mouseHook == nint.Zero || _keyboardHook == nint.Zero)
        {
            _running = false;
            throw new InvalidOperationException(
                "低级输入钩子注册失败。请确认本程序未被安全软件拦截，必要时以管理员身份重启。");
        }

        _logger.LogInformation("低级输入钩子已启动，线程 Id={ThreadId}", _hookThreadId);
    }

    public void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        if (_hookThreadId != 0)
        {
            NativeMethods.PostThreadMessageW(_hookThreadId, NativeConstants.WM_QUIT, 0, 0);
        }

        _hookThread?.Join(TimeSpan.FromSeconds(3));
        _hookThread = null;
        _hookThreadId = 0;
        _logger.LogInformation("低级输入钩子已停止");
    }

    /// <summary>由 HookWatchdog 调用：请求钩子线程幂等重注册。</summary>
    public void RequestReattach()
    {
        if (!_running || _hookThreadId == 0)
        {
            return;
        }

        NativeMethods.PostThreadMessageW(_hookThreadId, NativeConstants.WM_APP_REATTACH, 0, 0);
    }

    /// <summary>
    /// 在钩子线程上执行一个委托。
    /// RegisterHotKey/UnregisterHotKey 必须由同一个线程完成，且 WM_HOTKEY 只会投递到该线程队列，
    /// 因此 HotkeyManager 的所有增删都要走这里。
    /// 若钩子线程尚未启动则同步执行（此时还没有跨线程问题）。
    /// </summary>
    public void InvokeOnHookThread(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!_running || _hookThreadId == 0)
        {
            action();
            return;
        }

        if (NativeMethods.GetCurrentThreadId() == _hookThreadId)
        {
            action();
            return;
        }

        _threadActions.Enqueue(action);
        NativeMethods.PostThreadMessageW(_hookThreadId, NativeConstants.WM_APP_RUN_ACTION, 0, 0);
    }

    private void DrainThreadActions()
    {
        while (_threadActions.TryDequeue(out Action? action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "钩子线程委托执行失败");
            }
        }
    }

    private void MessageLoop()
    {
        _hookThreadId = NativeMethods.GetCurrentThreadId();
        _messageWindow = nint.Zero;

        AttachHooks();
        _startedGate.Set();

        try
        {
            HookThreadReady?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "HookThreadReady 处理器抛出异常");
        }

        while (_running)
        {
            int result = NativeMethods.GetMessageW(out MSG msg, nint.Zero, 0, 0);
            if (result == 0 || result == -1)
            {
                break;
            }

            switch (msg.message)
            {
                case NativeConstants.WM_APP_REATTACH:
                    ReattachIfNeeded();
                    break;

                case NativeConstants.WM_APP_RUN_ACTION:
                    DrainThreadActions();
                    break;

                case NativeConstants.WM_HOTKEY:
                    RaiseHotkey((int)msg.wParam);
                    break;

                default:
                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessageW(ref msg);
                    break;
            }
        }

        DrainThreadActions();
        DetachHooks();
    }

    private void RaiseHotkey(int hotkeyId)
    {
        try
        {
            HotkeyMessage?.Invoke(this, new HotkeyMessageEventArgs(hotkeyId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "热键处理器抛出异常 id={Id}", hotkeyId);
        }
    }

    private void AttachHooks()
    {
        // hMod 传 0 + dwThreadId 传 0：全局低级钩子在 .NET 中的正确用法
        _mouseHook = NativeMethods.SetWindowsHookExW(
            NativeConstants.WH_MOUSE_LL, _mouseProc, nint.Zero, 0);
        if (_mouseHook == nint.Zero)
        {
            _logger.LogError("WH_MOUSE_LL 注册失败，Win32Error={Err}", Marshal.GetLastWin32Error());
        }

        _keyboardHook = NativeMethods.SetWindowsHookExW(
            NativeConstants.WH_KEYBOARD_LL, _keyboardProc, nint.Zero, 0);
        if (_keyboardHook == nint.Zero)
        {
            _logger.LogError("WH_KEYBOARD_LL 注册失败，Win32Error={Err}", Marshal.GetLastWin32Error());
        }
    }

    private void DetachHooks()
    {
        if (_mouseHook != nint.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = nint.Zero;
        }

        if (_keyboardHook != nint.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = nint.Zero;
        }
    }

    /// <summary>
    /// 幂等重注册。Windows 摘钩时不会通知我们，周期性重注册是唯一可靠手段。
    /// 必须在钩子线程上执行（SetWindowsHookEx 的钩子归属注册线程）。
    /// </summary>
    private void ReattachIfNeeded()
    {
        bool needed = _mouseHook == nint.Zero || _keyboardHook == nint.Zero;

        // 即使句柄非空，也做一次"先摘后挂"，以覆盖被系统静默摘掉但句柄未失效的情形
        DetachHooks();
        AttachHooks();

        bool ok = _mouseHook != nint.Zero && _keyboardHook != nint.Zero;
        _metrics.RecordHookHeartbeat(ok);
        if (!ok)
        {
            _logger.LogWarning("钩子重注册失败（needed={Needed}）", needed);
        }
    }

    // ============================================================
    //  以下两个方法运行在系统钩子回调上下文中。
    //  ⚠ 硬约束：不分配堆对象、不加锁、不做 IO、不抛异常。目标 <1ms。
    // ============================================================

    private nint MouseProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                int msg = (int)wParam;
                bool injected = (data.flags & NativeConstants.LLMHF_INJECTED) != 0;

                InputEventKind? kind = msg switch
                {
                    NativeConstants.WM_LBUTTONDOWN => InputEventKind.MouseLeftDown,
                    NativeConstants.WM_LBUTTONUP => InputEventKind.MouseLeftUp,
                    NativeConstants.WM_RBUTTONDOWN => InputEventKind.MouseRightDown,
                    NativeConstants.WM_RBUTTONUP => InputEventKind.MouseRightUp,
                    NativeConstants.WM_MBUTTONDOWN => InputEventKind.MouseMiddleDown,
                    NativeConstants.WM_MBUTTONUP => InputEventKind.MouseMiddleUp,
                    NativeConstants.WM_MOUSEWHEEL => InputEventKind.MouseWheel,
                    _ => null,
                };

                if (kind.HasValue)
                {
                    int wheel = kind.Value == InputEventKind.MouseWheel
                        ? (short)((data.mouseData >> 16) & 0xFFFF)
                        : 0;

                    var evt = new RawInputEvent(
                        kind.Value,
                        data.pt.X,
                        data.pt.Y,
                        Environment.TickCount64,
                        virtualKey: 0,
                        wheelDelta: wheel,
                        isInjected: injected);

                    // TryWrite 对 BoundedChannel + DropOldest 是无阻塞的
                    _channel.Writer.TryWrite(evt);
                    Interlocked.Exchange(ref _lastCallbackTicks, DateTime.UtcNow.Ticks);
                }
            }
            catch
            {
                // 回调内绝不允许异常逃逸到非托管栈，否则进程直接崩溃。
            }
        }

        return NativeMethods.CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    private nint KeyboardProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int msg = (int)wParam;
                bool injected = (data.flags & NativeConstants.LLKHF_INJECTED) != 0;

                InputEventKind? kind = msg switch
                {
                    NativeConstants.WM_KEYDOWN or NativeConstants.WM_SYSKEYDOWN => InputEventKind.KeyDown,
                    NativeConstants.WM_KEYUP or NativeConstants.WM_SYSKEYUP => InputEventKind.KeyUp,
                    _ => null,
                };

                if (kind.HasValue)
                {
                    // 在 vk 上打修饰键标记位：降噪层据此区分"文本输入"与"组合快捷键"。
                    // 注意：这里不记录明文按键内容，只记录 vk 与修饰位。
                    int vk = (int)data.vkCode;
                    int flagged = vk;
                    if (kind.Value == InputEventKind.KeyDown)
                    {
                        bool ctrl = IsKeyPressed(NativeConstants.VK_CONTROL);
                        bool alt = IsKeyPressed(NativeConstants.VK_MENU);
                        bool shift = IsKeyPressed(NativeConstants.VK_SHIFT);

                        if (ctrl)
                        {
                            flagged |= EventNoiseFilter.CtrlFlag;
                        }

                        if (alt)
                        {
                            flagged |= EventNoiseFilter.AltFlag;
                        }

                        if (shift)
                        {
                            flagged |= EventNoiseFilter.ShiftFlag;
                        }

                        // Ctrl / Alt / Win 参与才算组合键；单独 Shift+字母仍是文本输入
                        if (ctrl || alt)
                        {
                            flagged |= EventNoiseFilter.CombinationFlag;
                        }
                    }

                    var evt = new RawInputEvent(
                        kind.Value,
                        0,
                        0,
                        Environment.TickCount64,
                        virtualKey: flagged,
                        wheelDelta: 0,
                        isInjected: injected);

                    _channel.Writer.TryWrite(evt);
                    Interlocked.Exchange(ref _lastCallbackTicks, DateTime.UtcNow.Ticks);
                }
            }
            catch
            {
                // 同上：吞掉一切。
            }
        }

        return NativeMethods.CallNextHookEx(nint.Zero, nCode, wParam, lParam);
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private static bool IsKeyPressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        Stop();
        _channel.Writer.TryComplete();
        _startedGate.Dispose();
    }
}

public sealed class HotkeyMessageEventArgs : EventArgs
{
    public int HotkeyId { get; }

    public HotkeyMessageEventArgs(int hotkeyId)
    {
        HotkeyId = hotkeyId;
    }
}
