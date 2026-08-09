using System.Runtime.InteropServices;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Screen;

/// <summary>
/// GDI BitBlt 截图——降级实现。
///
/// 什么时候会用到：Windows Graphics Capture 不可用（系统版本低、D3D 设备创建失败、
/// 显卡驱动异常、被安全软件拦截）。此时诊断页会标注"截图已降级"。
///
/// 已知局限（必须让用户知道，不能假装无事发生）：
/// · 对使用硬件叠加层的窗口（部分播放器、少数游戏）可能截出黑块；
/// · 无法把自身窗口排除在外——WDA_EXCLUDEFROMCAPTURE 只对 WGC/DWM 捕获生效，
///   因此录制悬浮条在 GDI 路径下由上层负责临时隐藏。
/// </summary>
public sealed class GdiScreenCapture : IScreenCapture
{
    private readonly ILogger<GdiScreenCapture> _logger;
    private readonly FrameRingBuffer _ring = new();
    private readonly PreFrameRecorder _recorder;
    private readonly HashSet<nint> _excluded = new();
    private readonly object _excludeGate = new();

    private bool _disposed;

    public GdiScreenCapture(ILogger<GdiScreenCapture> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _recorder = new PreFrameRecorder(_ring, CaptureAtCursorAsync);
    }

    public bool IsHardwareAccelerated => false;

    public Task<CapturedFrame?> CaptureAtAsync(PointI screenPoint, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => CaptureCore(screenPoint), ct);
    }

    public CapturedFrame? TryGetPreFrame(long timestampMs) => _ring.Nearest(timestampMs);

    public void ExcludeWindow(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return;
        }

        lock (_excludeGate)
        {
            _excluded.Add(hwnd);
        }

        // 对 GDI 路径无效，但设置它不会有副作用，且一旦上层切回 WGC 立刻生效
        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeConstants.WDA_EXCLUDEFROMCAPTURE);
    }

    public void StartPreFrameBuffer(int bufferSize) => _recorder.Start(bufferSize);

    public void StopPreFrameBuffer() => _recorder.Stop();

    private Task<CapturedFrame?> CaptureAtCursorAsync(CancellationToken ct)
    {
        PointI point = TryGetCursorPosition();
        return Task.Run(() => CaptureCore(point), ct);
    }

    private static PointI TryGetCursorPosition()
    {
        if (NativeMethods.GetCursorPos(out POINT pt))
        {
            return new PointI(pt.X, pt.Y);
        }

        RectI virt = DpiHelper.GetVirtualScreenBounds();
        return new PointI(virt.X + (virt.Width / 2), virt.Y + (virt.Height / 2));
    }

    private CapturedFrame? CaptureCore(PointI screenPoint)
    {
        MonitorInfoEx monitor = DpiHelper.GetMonitorAt(screenPoint);
        RectI bounds = monitor.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            _logger.LogWarning("显示器矩形非法，放弃截图：{Bounds}", bounds);
            return null;
        }

        byte[]? pixels = BitBltMonitor(bounds, out int stride);
        if (pixels is null)
        {
            return null;
        }

        byte[] png;
        try
        {
            png = PngWriter.EncodeBgra32(pixels, bounds.Width, bounds.Height, stride);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PNG 编码失败（{W}×{H}）", bounds.Width, bounds.Height);
            return null;
        }

        return new CapturedFrame
        {
            Png = png,
            Width = bounds.Width,
            Height = bounds.Height,
            MonitorOrigin = monitor.Origin,
            DpiScale = monitor.DpiScale,
            TimestampMs = Environment.TickCount64,
            HardwareAccelerated = false,
        };
    }

    /// <summary>把一台显示器的画面 BitBlt 到内存位图并取出 BGRA 像素。失败返回 null。</summary>
    private byte[]? BitBltMonitor(RectI bounds, out int stride)
    {
        stride = bounds.Width * 4;

        nint screenDc = nint.Zero;
        nint memDc = nint.Zero;
        nint bitmap = nint.Zero;
        nint oldBitmap = nint.Zero;

        try
        {
            screenDc = NativeMethods.GetDC(nint.Zero);
            if (screenDc == nint.Zero)
            {
                _logger.LogError("GetDC 失败，Win32Error={Err}", Marshal.GetLastWin32Error());
                return null;
            }

            memDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memDc == nint.Zero)
            {
                _logger.LogError("CreateCompatibleDC 失败");
                return null;
            }

            bitmap = NativeMethods.CreateCompatibleBitmap(screenDc, bounds.Width, bounds.Height);
            if (bitmap == nint.Zero)
            {
                _logger.LogError("CreateCompatibleBitmap 失败（{W}×{H}）", bounds.Width, bounds.Height);
                return null;
            }

            oldBitmap = NativeMethods.SelectObject(memDc, bitmap);

            bool ok = NativeMethods.BitBlt(
                memDc, 0, 0, bounds.Width, bounds.Height,
                screenDc, bounds.X, bounds.Y,
                unchecked((uint)(NativeConstants.SRCCOPY | NativeConstants.CAPTUREBLT)));

            // GetDIBits 要求位图不在任何 DC 中被选中
            if (oldBitmap != nint.Zero)
            {
                NativeMethods.SelectObject(memDc, oldBitmap);
                oldBitmap = nint.Zero;
            }

            if (!ok)
            {
                _logger.LogError("BitBlt 失败，Win32Error={Err}", Marshal.GetLastWin32Error());
                return null;
            }

            var header = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = bounds.Width,
                biHeight = -bounds.Height, // 负数 = 自上而下，省一次翻转
                biPlanes = 1,
                biBitCount = 32,
                biCompression = NativeConstants.BI_RGB,
                biSizeImage = 0,
                biXPelsPerMeter = 0,
                biYPelsPerMeter = 0,
                biClrUsed = 0,
                biClrImportant = 0,
            };
            var info = new BITMAPINFO { bmiHeader = header, bmiColors = 0 };

            var buffer = new byte[(long)stride * bounds.Height];
            int scanned = NativeMethods.GetDIBits(
                memDc, bitmap, 0, (uint)bounds.Height, buffer, ref info, NativeConstants.DIB_RGB_COLORS);

            if (scanned == 0)
            {
                _logger.LogError("GetDIBits 失败");
                return null;
            }

            return buffer;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "GDI 截图异常");
            return null;
        }
        finally
        {
            if (oldBitmap != nint.Zero)
            {
                NativeMethods.SelectObject(memDc, oldBitmap);
            }

            if (bitmap != nint.Zero)
            {
                NativeMethods.DeleteObject(bitmap);
            }

            if (memDc != nint.Zero)
            {
                NativeMethods.DeleteDC(memDc);
            }

            if (screenDc != nint.Zero)
            {
                NativeMethods.ReleaseDC(nint.Zero, screenDc);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _recorder.Dispose();
        _ring.Clear();

        lock (_excludeGate)
        {
            _excluded.Clear();
        }
    }
}
