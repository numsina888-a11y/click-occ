using System.Runtime.InteropServices;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Models;

namespace ClickDoc.Capture.Screen;

/// <summary>一台显示器的物理像素信息。</summary>
public sealed class MonitorInfoEx
{
    public nint Handle { get; init; }

    /// <summary>显示器在虚拟桌面中的矩形（物理像素）。</summary>
    public RectI Bounds { get; init; }

    /// <summary>去掉任务栏后的工作区（物理像素）。</summary>
    public RectI WorkArea { get; init; }

    public bool IsPrimary { get; init; }

    /// <summary>有效缩放，例如 1.0 / 1.25 / 1.5 / 2.0。</summary>
    public double DpiScale { get; init; } = 1.0d;

    /// <summary>该显示器左上角在虚拟桌面里的原点，图像坐标换算的基准。</summary>
    public PointI Origin => new(Bounds.X, Bounds.Y);
}

/// <summary>
/// DPI / 坐标换算的**唯一入口**。
///
/// 约定（架构 §8）：
/// · 本进程清单声明 PerMonitorV2，所有 Win32 返回的坐标都是**物理像素**；
/// · 落盘的一切坐标都在"图像坐标系"里：image = screen - monitorOrigin；
/// · dpiScale 单独记录，只用于渲染层决定线宽 / 字号，不参与坐标换算。
/// </summary>
public static class DpiHelper
{
    private const uint MonitorInfoPrimary = 0x00000001;

    /// <summary>返回包含指定屏幕点的显示器信息；找不到时回落到主显示器。</summary>
    public static MonitorInfoEx GetMonitorAt(PointI screenPoint)
    {
        var pt = new POINT { X = screenPoint.X, Y = screenPoint.Y };
        nint hmon = NativeMethods.MonitorFromPoint(pt, NativeConstants.MONITOR_DEFAULTTONEAREST);
        return Describe(hmon);
    }

    /// <summary>返回指定窗口所在的显示器信息。</summary>
    public static MonitorInfoEx GetMonitorForWindow(nint hwnd)
    {
        nint hmon = NativeMethods.MonitorFromWindow(hwnd, NativeConstants.MONITOR_DEFAULTTONEAREST);
        return Describe(hmon);
    }

    /// <summary>把 HMONITOR 描述成托管对象。句柄为 0 时返回虚拟桌面兜底值。</summary>
    public static MonitorInfoEx Describe(nint hmon)
    {
        if (hmon == nint.Zero)
        {
            RectI virt = GetVirtualScreenBounds();
            return new MonitorInfoEx
            {
                Handle = nint.Zero,
                Bounds = virt,
                WorkArea = virt,
                IsPrimary = true,
                DpiScale = 1.0d,
            };
        }

        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfoW(hmon, ref mi))
        {
            RectI virt = GetVirtualScreenBounds();
            return new MonitorInfoEx
            {
                Handle = hmon,
                Bounds = virt,
                WorkArea = virt,
                IsPrimary = true,
                DpiScale = GetScaleForMonitor(hmon),
            };
        }

        return new MonitorInfoEx
        {
            Handle = hmon,
            Bounds = ToRect(mi.rcMonitor),
            WorkArea = ToRect(mi.rcWork),
            IsPrimary = (mi.dwFlags & MonitorInfoPrimary) != 0,
            DpiScale = GetScaleForMonitor(hmon),
        };
    }

    /// <summary>枚举全部显示器。多屏诊断与导出时判断跨屏用。</summary>
    public static IReadOnlyList<MonitorInfoEx> EnumerateMonitors()
    {
        var result = new List<MonitorInfoEx>(4);

        bool Callback(nint hMonitor, nint hdc, ref RECT rect, nint data)
        {
            result.Add(Describe(hMonitor));
            return true;
        }

        var proc = new NativeMethods.MonitorEnumProc(Callback);
        if (!NativeMethods.EnumDisplayMonitors(nint.Zero, nint.Zero, proc, nint.Zero) || result.Count == 0)
        {
            result.Add(Describe(nint.Zero));
        }

        GC.KeepAlive(proc);
        return result;
    }

    /// <summary>点所在显示器的缩放系数。</summary>
    public static double GetScaleForPoint(PointI screenPoint) => GetMonitorAt(screenPoint).DpiScale;

    /// <summary>窗口所在显示器的缩放系数。优先用 GetDpiForWindow（PMv2 下最准）。</summary>
    public static double GetScaleForWindow(nint hwnd)
    {
        if (hwnd != nint.Zero)
        {
            try
            {
                uint dpi = NativeMethods.GetDpiForWindow(hwnd);
                if (dpi > 0)
                {
                    return dpi / (double)NativeConstants.USER_DEFAULT_SCREEN_DPI;
                }
            }
            catch (EntryPointNotFoundException)
            {
                // 老系统没有该 API，落到下面的显示器查询
            }
        }

        return GetMonitorForWindow(hwnd).DpiScale;
    }

    /// <summary>显示器的缩放系数。shcore 不可用时返回 1.0，绝不抛异常打断截图。</summary>
    public static double GetScaleForMonitor(nint hmon)
    {
        if (hmon == nint.Zero)
        {
            return 1.0d;
        }

        try
        {
            int hr = NativeMethods.GetDpiForMonitor(hmon, NativeConstants.MDT_EFFECTIVE_DPI, out uint dpiX, out _);
            if (hr >= 0 && dpiX > 0)
            {
                return dpiX / (double)NativeConstants.USER_DEFAULT_SCREEN_DPI;
            }
        }
        catch (DllNotFoundException)
        {
            // Win7 无 shcore
        }
        catch (EntryPointNotFoundException)
        {
        }

        return 1.0d;
    }

    /// <summary>整个虚拟桌面的物理像素矩形（可能带负坐标，副屏在左/上时）。</summary>
    public static RectI GetVirtualScreenBounds()
    {
        int x = NativeMethods.GetSystemMetrics(NativeConstants.SM_XVIRTUALSCREEN);
        int y = NativeMethods.GetSystemMetrics(NativeConstants.SM_YVIRTUALSCREEN);
        int w = NativeMethods.GetSystemMetrics(NativeConstants.SM_CXVIRTUALSCREEN);
        int h = NativeMethods.GetSystemMetrics(NativeConstants.SM_CYVIRTUALSCREEN);
        if (w <= 0 || h <= 0)
        {
            // 极端兜底：至少给一个 1080p，免得下游除零
            return new RectI(0, 0, 1920, 1080);
        }

        return new RectI(x, y, w, h);
    }

    // ============================================================
    //  坐标换算：以下四个方法是屏幕坐标 ↔ 图像坐标的唯一通道
    // ============================================================

    /// <summary>屏幕坐标 → raw 图图像坐标。</summary>
    public static PointI ToImageSpace(PointI screenPoint, PointI monitorOrigin)
        => new(screenPoint.X - monitorOrigin.X, screenPoint.Y - monitorOrigin.Y);

    /// <summary>屏幕矩形 → raw 图图像坐标。</summary>
    public static RectI ToImageSpace(RectI screenRect, PointI monitorOrigin)
        => new(screenRect.X - monitorOrigin.X, screenRect.Y - monitorOrigin.Y, screenRect.Width, screenRect.Height);

    /// <summary>图像坐标 → 屏幕坐标（仅在需要回指真实屏幕时使用）。</summary>
    public static PointI ToScreenSpace(PointI imagePoint, PointI monitorOrigin)
        => new(imagePoint.X + monitorOrigin.X, imagePoint.Y + monitorOrigin.Y);

    /// <summary>图像矩形 → 屏幕坐标。</summary>
    public static RectI ToScreenSpace(RectI imageRect, PointI monitorOrigin)
        => new(imageRect.X + monitorOrigin.X, imageRect.Y + monitorOrigin.Y, imageRect.Width, imageRect.Height);

    private static RectI ToRect(RECT r) => new(r.Left, r.Top, r.Width, r.Height);

    /// <summary>当前显示设备支持的最大刷新率（Hz），用于帧率选择器上限。失败回退 60。</summary>
    public static int GetMaxRefreshRateHz() => NativeMethods.GetMaxRefreshRateHz();
}
