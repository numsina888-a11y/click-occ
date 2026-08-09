using System.Collections.Concurrent;
using System.Diagnostics;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Models;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Recognition;

/// <summary>UIA 命中结果。坐标为**屏幕坐标**，由 RecognitionService 统一换算到图像坐标。</summary>
public sealed class UiaHit
{
    public string? Name { get; init; }

    public string? ControlType { get; init; }

    public string? LocalizedControlType { get; init; }

    public string? AutomationId { get; init; }

    public string? ClassName { get; init; }

    public string? ProcessName { get; init; }

    public string? WindowTitle { get; init; }

    public RectI BoundingRectScreen { get; init; } = RectI.Empty;

    public RectI WindowRectScreen { get; init; } = RectI.Empty;

    public bool IsPassword { get; init; }

    public nint WindowHandle { get; init; }

    public List<string> AncestorNames { get; init; } = new();
}

/// <summary>
/// UIA 元素解析（四级降级的第一级）。
///
/// 两条硬约束：
/// 1. **专用 MTA 线程**——UIA 的 COM 调用在 STA 上极易与被测程序的消息泵互相等待，
///    WPF 的 UI 线程是 STA，直接在上面调 UIA 迟早卡死；
/// 2. **放弃式超时（默认 800ms）**——目标程序无响应时 UIA 会一直阻塞。
///    超时后我们不去"取消"（COM 调用取消不了），而是**放弃这个线程**、
///    立刻另起一个干净的 MTA 线程给后续请求用，卡住的老线程等它自己解开再退出。
///    宁可漏掉一次识别，也不能让整条录制管线陪着卡住。
/// </summary>
public sealed class UiaElementResolver : IDisposable
{
    private const int MaxAncestorNames = 3;

    private readonly ILogger<UiaElementResolver> _logger;
    private readonly object _workerGate = new();

    private MtaWorker? _worker;
    private bool _disposed;

    public UiaElementResolver(ILogger<UiaElementResolver> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>累计放弃（超时）的次数，诊断页展示。</summary>
    public long AbandonedCount { get; private set; }

    /// <summary>
    /// 解析屏幕点下的元素。超时或失败返回 null，**不抛异常**。
    /// </summary>
    public async Task<UiaHit?> ResolveAsync(PointI screenPoint, int timeoutMs, CancellationToken ct)
    {
        if (_disposed)
        {
            return null;
        }

        int timeout = Math.Clamp(timeoutMs, 100, 5000);
        MtaWorker worker = GetWorker();

        Task<UiaHit?> work = worker.EnqueueAsync(() => ResolveOnMtaThread(worker, screenPoint));

        try
        {
            return await work.WaitAsync(TimeSpan.FromMilliseconds(timeout), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            AbandonedCount++;
            _logger.LogWarning("UIA 解析超时（{Ms}ms），放弃该线程并重建", timeout);
            RecycleWorker(worker);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "UIA 解析失败");
            return null;
        }
    }

    private UiaHit? ResolveOnMtaThread(MtaWorker worker, PointI screenPoint)
    {
        UIA3Automation automation = worker.GetAutomation();
        AutomationElement? element = automation.FromPoint(new System.Drawing.Point(screenPoint.X, screenPoint.Y));
        if (element is null)
        {
            return null;
        }

        string? name = SafeString(() => element.Properties.Name.ValueOrDefault);
        string? automationId = SafeString(() => element.Properties.AutomationId.ValueOrDefault);
        string? className = SafeString(() => element.Properties.ClassName.ValueOrDefault);
        string? localized = SafeString(() => element.Properties.LocalizedControlType.ValueOrDefault);

        ControlType controlType = ControlType.Custom;
        try
        {
            controlType = element.Properties.ControlType.ValueOrDefault;
        }
        catch (Exception)
        {
            // 某些自绘控件不提供该属性
        }

        bool isPassword = false;
        try
        {
            isPassword = element.Properties.IsPassword.ValueOrDefault;
        }
        catch (Exception)
        {
        }

        RectI bounds = RectI.Empty;
        try
        {
            System.Drawing.Rectangle r = element.Properties.BoundingRectangle.ValueOrDefault;
            if (r.Width > 0 && r.Height > 0)
            {
                bounds = new RectI(r.X, r.Y, r.Width, r.Height);
            }
        }
        catch (Exception)
        {
        }

        // 关键点：很多按钮 / 自定义控件的「最深层子元素」Name 为空（按钮里的文字块、Pane），
        // 直接拿它会导致描述退化成窗口标题、裁剪框也错位。向上攀爬取最近一个有名字的祖先元素。
        string? ancestorControlType = null;
        if (string.IsNullOrWhiteSpace(name))
        {
            (string? aName, RectI aBounds, string? aCt, string? aLoc) = FindNamedAncestor(element);
            if (!string.IsNullOrWhiteSpace(aName))
            {
                name = aName.Trim();
                if (aBounds.Width > 0 && aBounds.Height > 0)
                {
                    bounds = aBounds;
                }

                if (string.IsNullOrWhiteSpace(localized))
                {
                    localized = aLoc;
                }

                ancestorControlType = aCt;
            }
        }

        nint hwnd = FindWindowHandle(element);
        RectI windowRect = RectI.Empty;
        string windowTitle = string.Empty;
        if (hwnd != nint.Zero && NativeMethods.GetWindowRect(hwnd, out RECT wr))
        {
            windowRect = new RectI(wr.Left, wr.Top, wr.Width, wr.Height);
            windowTitle = NativeMethods.GetWindowTitle(hwnd);
        }

        string? processName = ResolveProcessName(element, hwnd);
        List<string> ancestors = CollectAncestorNames(element);

        // 密码框判定：UIA 的 IsPassword 之外，再认一次经典 Win32 密码框类名
        if (!isPassword && !string.IsNullOrEmpty(className))
        {
            isPassword = className.Contains("PasswordBox", StringComparison.OrdinalIgnoreCase);
        }

        return new UiaHit
        {
            Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
            ControlType = (controlType == ControlType.Custom && !string.IsNullOrWhiteSpace(ancestorControlType))
                ? ancestorControlType
                : controlType.ToString(),
            LocalizedControlType = string.IsNullOrWhiteSpace(localized) ? null : localized,
            AutomationId = string.IsNullOrWhiteSpace(automationId) ? null : automationId,
            ClassName = string.IsNullOrWhiteSpace(className) ? null : className,
            ProcessName = processName,
            WindowTitle = string.IsNullOrWhiteSpace(windowTitle) ? null : windowTitle,
            BoundingRectScreen = bounds,
            WindowRectScreen = windowRect,
            IsPassword = isPassword,
            WindowHandle = hwnd,
            AncestorNames = ancestors,
        };
    }

    /// <summary>
    /// 向上爬最多 4 层，找到第一个有非空 Name 的祖先元素，返回它的名字 / 矩形 / 控件类型 / 本地化类型。
    /// 用于修复"按钮 Name 在子元素上为空白"导致的描述退化成窗口标题、裁剪框错位问题。
    /// </summary>
    private static (string? Name, RectI Bounds, string? ControlType, string? Localized) FindNamedAncestor(
        AutomationElement element)
    {
        AutomationElement? current;
        try
        {
            current = element.Parent;
        }
        catch (Exception)
        {
            return (null, RectI.Empty, null, null);
        }

        for (int depth = 0; depth < 4 && current is not null; depth++)
        {
            string? aName = SafeString(() => current!.Properties.Name.ValueOrDefault);
            if (!string.IsNullOrWhiteSpace(aName))
            {
                RectI rect = RectI.Empty;
                try
                {
                    System.Drawing.Rectangle r = current.Properties.BoundingRectangle.ValueOrDefault;
                    if (r.Width > 0 && r.Height > 0)
                    {
                        rect = new RectI(r.X, r.Y, r.Width, r.Height);
                    }
                }
                catch (Exception)
                {
                }

                string? ct = null;
                try
                {
                    ct = current.Properties.ControlType.ValueOrDefault.ToString();
                }
                catch (Exception)
                {
                }

                string? loc = SafeString(() => current.Properties.LocalizedControlType.ValueOrDefault);
                return (aName.Trim(), rect, ct, loc);
            }

            try
            {
                current = current.Parent;
            }
            catch (Exception)
            {
                break;
            }
        }

        return (null, RectI.Empty, null, null);
    }

    private static nint FindWindowHandle(AutomationElement element)
    {
        AutomationElement? current = element;
        for (int depth = 0; depth < 12 && current is not null; depth++)
        {
            try
            {
                nint handle = current.Properties.NativeWindowHandle.ValueOrDefault;
                if (handle != nint.Zero)
                {
                    nint root = NativeMethods.GetAncestor(handle, NativeMethods.GA_ROOT);
                    return root != nint.Zero ? root : handle;
                }
            }
            catch (Exception)
            {
                return nint.Zero;
            }

            try
            {
                current = current.Parent;
            }
            catch (Exception)
            {
                return nint.Zero;
            }
        }

        return nint.Zero;
    }

    private static string? ResolveProcessName(AutomationElement element, nint hwnd)
    {
        int pid = 0;
        try
        {
            pid = element.Properties.ProcessId.ValueOrDefault;
        }
        catch (Exception)
        {
        }

        if (pid <= 0 && hwnd != nint.Zero)
        {
            pid = (int)NativeMethods.GetProcessIdFromWindow(hwnd);
        }

        if (pid <= 0)
        {
            return null;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.ProcessName + ".exe";
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<string> CollectAncestorNames(AutomationElement element)
    {
        var names = new List<string>(MaxAncestorNames);
        AutomationElement? current;
        try
        {
            current = element.Parent;
        }
        catch (Exception)
        {
            return names;
        }

        int guard = 0;
        while (current is not null && names.Count < MaxAncestorNames && guard++ < 10)
        {
            string? name = SafeString(() => current!.Properties.Name.ValueOrDefault);
            if (!string.IsNullOrWhiteSpace(name) && name!.Length <= 40)
            {
                names.Add(name.Trim());
            }

            try
            {
                current = current.Parent;
            }
            catch (Exception)
            {
                break;
            }
        }

        return names;
    }

    private static string? SafeString(Func<string?> getter)
    {
        try
        {
            return getter();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private MtaWorker GetWorker()
    {
        lock (_workerGate)
        {
            _worker ??= new MtaWorker(_logger);
            return _worker;
        }
    }

    private void RecycleWorker(MtaWorker stuck)
    {
        lock (_workerGate)
        {
            if (!ReferenceEquals(_worker, stuck))
            {
                return;
            }

            _worker = null;
        }

        // 不 Join：它可能还卡在 COM 调用里，标记退出后让它自生自灭
        stuck.RequestShutdown();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        MtaWorker? worker;
        lock (_workerGate)
        {
            worker = _worker;
            _worker = null;
        }

        worker?.RequestShutdown();
    }

    /// <summary>专用 MTA 工作线程 + 串行队列。UIA3Automation 实例常驻其上，只在该线程被访问。</summary>
    private sealed class MtaWorker
    {
        private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());
        private readonly ILogger _logger;
        private readonly Thread _thread;

        private UIA3Automation? _automation;
        private volatile bool _shutdown;

        public MtaWorker(ILogger logger)
        {
            _logger = logger;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "ClickDoc.UiaWorker",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        /// <summary>只允许在本工作线程上调用。</summary>
        public UIA3Automation GetAutomation() => _automation ??= new UIA3Automation();

        public Task<UiaHit?> EnqueueAsync(Func<UiaHit?> work)
        {
            var tcs = new TaskCompletionSource<UiaHit?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_shutdown)
            {
                tcs.TrySetResult(null);
                return tcs.Task;
            }

            try
            {
                _queue.Add(() =>
                {
                    try
                    {
                        tcs.TrySetResult(work());
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });
            }
            catch (Exception)
            {
                // 队列已关闭
                tcs.TrySetResult(null);
            }

            return tcs.Task;
        }

        public void RequestShutdown()
        {
            _shutdown = true;
            try
            {
                _queue.CompleteAdding();
            }
            catch (Exception)
            {
            }
        }

        private void Run()
        {
            try
            {
                foreach (Action action in _queue.GetConsumingEnumerable())
                {
                    if (_shutdown)
                    {
                        break;
                    }

                    action();
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "UIA 工作线程退出");
            }
            finally
            {
                try
                {
                    _automation?.Dispose();
                }
                catch (Exception)
                {
                }

                _automation = null;
                _queue.Dispose();
            }
        }
    }
}
