using System.Runtime.InteropServices;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Hooks;

public sealed class HotkeyPressedEventArgs : EventArgs
{
    public HotkeyId Id { get; }

    public HotkeyPressedEventArgs(HotkeyId id)
    {
        Id = id;
    }
}

/// <summary>
/// 全局热键管理。
///
/// 关键约束：
/// 1. RegisterHotKey / UnregisterHotKey 必须与接收 WM_HOTKEY 的线程是同一个线程，
///    因此全部操作都通过 <see cref="LowLevelInputHook.InvokeOnHookThread"/> 投递到钩子线程；
/// 2. **禁止静默失败**——注册失败（多半是被别的软件占用）必须以 <see cref="HotkeyConflict"/>
///    列表返回给 UI 展示，让用户改键，而不是"按了没反应"。
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    /// <summary>Win32：热键已被占用。</summary>
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private readonly LowLevelInputHook _hook;
    private readonly ILogger<HotkeyManager> _logger;
    private readonly object _gate = new();
    private readonly HashSet<int> _registeredIds = new();

    private HotkeySettings? _desired;
    private IReadOnlyList<HotkeyConflict> _lastConflicts = Array.Empty<HotkeyConflict>();
    private bool _disposed;

    public HotkeyManager(LowLevelInputHook hook, ILogger<HotkeyManager> logger)
    {
        _hook = hook ?? throw new ArgumentNullException(nameof(hook));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _hook.HotkeyMessage += OnHotkeyMessage;
        _hook.HookThreadReady += OnHookThreadReady;
    }

    /// <summary>热键被按下（在钩子线程上触发，订阅者需自行切回 UI 线程）。</summary>
    public event EventHandler<HotkeyPressedEventArgs>? HotkeyPressed;

    /// <summary>最近一次 <see cref="Apply"/> 产生的冲突列表，供设置页/诊断页展示。</summary>
    public IReadOnlyList<HotkeyConflict> LastConflicts
    {
        get
        {
            lock (_gate)
            {
                return _lastConflicts;
            }
        }
    }

    /// <summary>
    /// 应用一份热键配置：先全部注销，再逐条注册。
    /// 返回注册失败的条目（空列表表示全部成功）。
    /// </summary>
    public IReadOnlyList<HotkeyConflict> Apply(HotkeySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        settings.EnsureComplete();

        lock (_gate)
        {
            _desired = settings;
        }

        var conflicts = new List<HotkeyConflict>();

        // 同一份配置内部的重复绑定，属于用户配置错误，先于系统注册暴露出来
        conflicts.AddRange(DetectInternalDuplicates(settings));

        using var done = new ManualResetEventSlim(false);
        _hook.InvokeOnHookThread(() =>
        {
            try
            {
                UnregisterAllOnHookThread();
                foreach (HotkeyBinding binding in settings.Bindings)
                {
                    if (!binding.Enabled || binding.VirtualKey == 0)
                    {
                        continue;
                    }

                    // 内部重复的那几条已经报过冲突，仍然尝试注册第一条即可；
                    // 第二条会被系统拒绝，正好落进下面的失败分支。
                    if (!TryRegisterOnHookThread(binding, out HotkeyConflict? conflict) && conflict is not null)
                    {
                        conflicts.Add(conflict);
                    }
                }
            }
            finally
            {
                done.Set();
            }
        });

        if (!done.Wait(TimeSpan.FromSeconds(3)))
        {
            _logger.LogWarning("热键注册在钩子线程上超时，可能钩子线程未启动");
            conflicts.Add(new HotkeyConflict(
                HotkeyId.StartStop,
                "-",
                "钩子线程未就绪，热键暂未生效。请重启软件后再试。"));
        }

        IReadOnlyList<HotkeyConflict> result = conflicts;
        lock (_gate)
        {
            _lastConflicts = result;
        }

        if (result.Count > 0)
        {
            foreach (HotkeyConflict c in result)
            {
                _logger.LogWarning("热键冲突：{Id} {Combination} —— {Reason}", c.Id, c.Combination, c.Reason);
            }
        }
        else
        {
            _logger.LogInformation("全部 {Count} 组热键注册成功", settings.Bindings.Count);
        }

        return result;
    }

    /// <summary>
    /// 设置页用的「探测」：在当前线程（UI 线程）注册一遍以检测冲突，随后立即全部注销，
    /// **不会**把热键留在 UI 线程上（真正的常驻注册发生在录制开始时，走钩子线程）。
    /// 返回检测到的冲突（内部重复 + 被占用）。
    /// </summary>
    public IReadOnlyList<HotkeyConflict> Probe(IReadOnlyList<HotkeyBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        // 录制进行中（钩子线程已持有这些热键）→ 不再重复探测，冲突会在录制开始 Apply 时暴露
        if (_hook.IsRunning)
        {
            return Array.Empty<HotkeyConflict>();
        }

        var settings = new HotkeySettings { Bindings = bindings.ToList() };
        settings.EnsureComplete();

        var conflicts = new List<HotkeyConflict>(DetectInternalDuplicates(settings));
        var localIds = new List<int>();

        try
        {
            foreach (HotkeyBinding binding in bindings)
            {
                if (!binding.Enabled || binding.VirtualKey == 0)
                {
                    continue;
                }

                int id = (int)binding.Id;
                uint modifiers = ToWin32Modifiers(binding.Modifiers) | NativeConstants.MOD_NOREPEAT;

                if (NativeMethods.RegisterHotKey(nint.Zero, id, modifiers, (uint)binding.VirtualKey))
                {
                    localIds.Add(id);
                }
                else
                {
                    int err = Marshal.GetLastWin32Error();
                    conflicts.Add(new HotkeyConflict(
                        binding.Id,
                        binding.ToDisplayString(),
                        err == ErrorHotkeyAlreadyRegistered
                            ? "该组合键已被其它软件占用，请换一个组合。"
                            : $"注册失败（Win32 错误码 {err}），请换一个组合。"));
                }
            }
        }
        finally
        {
            foreach (int id in localIds)
            {
                NativeMethods.UnregisterHotKey(nint.Zero, id);
            }
        }

        return conflicts;
    }

    /// <summary>注销全部热键（幂等）。</summary>
    public void UnregisterAll()
    {
        if (_disposed)
        {
            return;
        }

        using var done = new ManualResetEventSlim(false);
        _hook.InvokeOnHookThread(() =>
        {
            try
            {
                UnregisterAllOnHookThread();
            }
            finally
            {
                done.Set();
            }
        });

        done.Wait(TimeSpan.FromSeconds(2));
    }

    /// <summary>检测同一份配置里是否有两条绑定用了同一个组合键。</summary>
    public static IReadOnlyList<HotkeyConflict> DetectInternalDuplicates(HotkeySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var seen = new Dictionary<(HotkeyModifiers, int), HotkeyBinding>();
        var conflicts = new List<HotkeyConflict>();

        foreach (HotkeyBinding binding in settings.Bindings)
        {
            if (!binding.Enabled || binding.VirtualKey == 0)
            {
                continue;
            }

            var key = (binding.Modifiers, binding.VirtualKey);
            if (seen.TryGetValue(key, out HotkeyBinding? first))
            {
                conflicts.Add(new HotkeyConflict(
                    binding.Id,
                    binding.ToDisplayString(),
                    $"与「{first.DisplayName}」使用了相同的组合键，请修改其中一个。"));
            }
            else
            {
                seen[key] = binding;
            }
        }

        return conflicts;
    }

    private void OnHookThreadReady(object? sender, EventArgs e)
    {
        HotkeySettings? desired;
        lock (_gate)
        {
            desired = _desired;
        }

        if (desired is null)
        {
            return;
        }

        // 钩子线程重启后（例如录制重启）自动补注册，此调用本身已在钩子线程上
        UnregisterAllOnHookThread();
        foreach (HotkeyBinding binding in desired.Bindings)
        {
            if (binding.Enabled && binding.VirtualKey != 0)
            {
                TryRegisterOnHookThread(binding, out _);
            }
        }
    }

    private bool TryRegisterOnHookThread(HotkeyBinding binding, out HotkeyConflict? conflict)
    {
        conflict = null;
        int id = (int)binding.Id;
        uint modifiers = ToWin32Modifiers(binding.Modifiers) | NativeConstants.MOD_NOREPEAT;

        bool ok = NativeMethods.RegisterHotKey(nint.Zero, id, modifiers, (uint)binding.VirtualKey);
        if (ok)
        {
            _registeredIds.Add(id);
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        string reason = err == ErrorHotkeyAlreadyRegistered
            ? "该组合键已被其它软件占用，请在设置中换一个组合。"
            : $"注册失败（Win32 错误码 {err}），请在设置中换一个组合。";

        conflict = new HotkeyConflict(binding.Id, binding.ToDisplayString(), reason);
        return false;
    }

    private void UnregisterAllOnHookThread()
    {
        foreach (int id in _registeredIds)
        {
            NativeMethods.UnregisterHotKey(nint.Zero, id);
        }

        _registeredIds.Clear();
    }

    private void OnHotkeyMessage(object? sender, HotkeyMessageEventArgs e)
    {
        if (!Enum.IsDefined(typeof(HotkeyId), e.HotkeyId))
        {
            return;
        }

        var id = (HotkeyId)e.HotkeyId;
        try
        {
            HotkeyPressed?.Invoke(this, new HotkeyPressedEventArgs(id));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "热键 {Id} 的处理器抛出异常", id);
        }
    }

    private static uint ToWin32Modifiers(HotkeyModifiers modifiers)
    {
        uint result = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            result |= NativeConstants.MOD_ALT;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Control))
        {
            result |= NativeConstants.MOD_CONTROL;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            result |= NativeConstants.MOD_SHIFT;
        }

        if (modifiers.HasFlag(HotkeyModifiers.Win))
        {
            result |= NativeConstants.MOD_WIN;
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hook.HotkeyMessage -= OnHotkeyMessage;
        _hook.HookThreadReady -= OnHookThreadReady;

        // 钩子线程可能已经退出，这里不再投递，直接尝试本线程注销（失败无副作用）
        foreach (int id in _registeredIds)
        {
            NativeMethods.UnregisterHotKey(nint.Zero, id);
        }

        _registeredIds.Clear();
    }
}
