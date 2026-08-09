using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Screen;

/// <summary>
/// 自我排除守卫。
///
/// 解决两个"录自己"的尴尬：
/// 1. 截图里出现录制悬浮条 —— 用 WDA_EXCLUDEFROMCAPTURE 让 DWM 在捕获时跳过本程序窗口；
/// 2. 用户点悬浮条上的"暂停"按钮，结果被记成一个步骤 —— 用 <see cref="IsSelfWindow"/> 过滤掉。
///
/// 注意 WDA_EXCLUDEFROMCAPTURE 需要 Windows 10 2004（build 19041）及以上；
/// 更老的系统只能退到 WDA_MONITOR（窗口会变黑块），再老就只能靠上层临时隐藏窗口。
/// </summary>
public sealed class WindowGuard
{
    private readonly ILogger<WindowGuard> _logger;
    private readonly ConcurrentDictionary<nint, byte> _selfWindows = new();
    private readonly uint _selfProcessId;

    public WindowGuard(ILogger<WindowGuard> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _selfProcessId = (uint)Environment.ProcessId;
    }

    public IReadOnlyCollection<nint> RegisteredWindows => _selfWindows.Keys.ToArray();

    /// <summary>登记一个自身窗口并尝试把它排除出捕获。返回是否成功设置排除属性。</summary>
    public bool Register(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return false;
        }

        _selfWindows[hwnd] = 1;
        return ApplyExclusion(hwnd);
    }

    public void Unregister(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return;
        }

        _selfWindows.TryRemove(hwnd, out _);
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeConstants.WDA_NONE);
    }

    /// <summary>窗口可能被重建（WPF 某些场景），录制开始时重新套一遍。</summary>
    public void ReapplyAll()
    {
        foreach (nint hwnd in _selfWindows.Keys)
        {
            if (!NativeMethods.IsWindow(hwnd))
            {
                _selfWindows.TryRemove(hwnd, out _);
                continue;
            }

            ApplyExclusion(hwnd);
        }
    }

    /// <summary>该窗口（或其根窗口）是否属于本程序。用于丢弃"点到自己界面"的事件。</summary>
    public bool IsSelfWindow(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return false;
        }

        if (_selfWindows.ContainsKey(hwnd))
        {
            return true;
        }

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        if (root != nint.Zero && _selfWindows.ContainsKey(root))
        {
            return true;
        }

        // 兜底：托盘菜单、ToolTip 等是运行时才产生的窗口，来不及登记，用进程号判断
        uint pid = NativeMethods.GetProcessIdFromWindow(root == nint.Zero ? hwnd : root);
        return pid != 0 && pid == _selfProcessId;
    }

    /// <summary>屏幕点是否落在本程序窗口上。</summary>
    public bool IsSelfPoint(PointI screenPoint)
    {
        var pt = new POINT { X = screenPoint.X, Y = screenPoint.Y };
        nint hwnd = NativeMethods.WindowFromPoint(pt);
        return IsSelfWindow(hwnd);
    }

    /// <summary>查询某窗口当前的显示亲和性，诊断页用。</summary>
    public bool IsExcludedFromCapture(nint hwnd)
        => NativeMethods.GetWindowDisplayAffinity(hwnd, out uint affinity)
           && affinity == NativeConstants.WDA_EXCLUDEFROMCAPTURE;

    private bool ApplyExclusion(nint hwnd)
    {
        if (NativeMethods.SetWindowDisplayAffinity(hwnd, NativeConstants.WDA_EXCLUDEFROMCAPTURE))
        {
            return true;
        }

        int err = Marshal.GetLastWin32Error();
        _logger.LogWarning(
            "WDA_EXCLUDEFROMCAPTURE 设置失败（hwnd=0x{Hwnd:X}, Win32Error={Err}），改用 WDA_MONITOR 兜底",
            hwnd,
            err);

        if (NativeMethods.SetWindowDisplayAffinity(hwnd, NativeConstants.WDA_MONITOR))
        {
            return true;
        }

        _logger.LogWarning("WDA_MONITOR 也失败，录制时悬浮条可能出现在截图里");
        return false;
    }
}
