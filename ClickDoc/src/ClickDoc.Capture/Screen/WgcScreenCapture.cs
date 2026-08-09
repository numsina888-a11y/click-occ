using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ClickDoc.Capture.Interop;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using Microsoft.Extensions.Logging;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace ClickDoc.Capture.Screen;

/// <summary>
/// GraphicsCaptureItem 的经典 COM 互操作接口。
/// WinRT 侧只暴露"让用户挑窗口"的 Picker，要按 HMONITOR/HWND 直接建 item 必须走这个接口。
/// </summary>
[ComImport]
[Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphicsCaptureItemInterop
{
    nint CreateForWindow(nint window, ref Guid iid);

    nint CreateForMonitor(nint monitor, ref Guid iid);
}

/// <summary>
/// Windows Graphics Capture 截图——主选实现。
///
/// 相对 GDI 的好处：走 DWM 合成结果，硬件加速窗口不会黑屏；
/// 配合 <c>WDA_EXCLUDEFROMCAPTURE</c> 能真正把自己的悬浮条从画面里抹掉。
///
/// 设计要点：
/// · 每台显示器缓存一个常驻会话（item + framePool + session），避免每次点击都重建（重建约 30–60ms）；
/// · <c>IsCursorCaptureEnabled = false</c>：鼠标指针由渲染层按 <see cref="Annotation"/> 自己画，
///   这样导出时指针位置永远和高亮徽标对得上；
/// · 任何一步失败都**静默降级**到构造时传入的 GDI 实现，并把 HardwareAccelerated 置 false，
///   诊断页据此显示"截图已降级"。
/// </summary>
public sealed class WgcScreenCapture : IScreenCapture
{
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidDxgiDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

    private const int D3DDriverTypeHardware = 1;
    private const int D3DDriverTypeWarp = 5;
    private const uint D3D11CreateDeviceBgraSupport = 0x00000020;
    private const uint D3D11SdkVersion = 7;
    private const int FrameWaitMs = 1200;

    private readonly ILogger<WgcScreenCapture> _logger;
    private readonly IScreenCapture _fallback;
    private readonly IDirect3DDevice _device;
    private readonly ConcurrentDictionary<nint, MonitorSession> _sessions = new();
    private readonly FrameRingBuffer _ring = new();
    private readonly PreFrameRecorder _recorder;
    private readonly SemaphoreSlim _captureGate = new(1, 1);

    private bool _disposed;
    private long _degradedCount;

    private WgcScreenCapture(ILogger<WgcScreenCapture> logger, IScreenCapture fallback, IDirect3DDevice device)
    {
        _logger = logger;
        _fallback = fallback;
        _device = device;
        _recorder = new PreFrameRecorder(_ring, CaptureAtCursorAsync);
    }

    /// <summary>本机是否支持 WGC。Win10 1903 以下、部分虚拟机/远程桌面会返回 false。</summary>
    public static bool IsSupportedOnThisMachine()
    {
        try
        {
            return GraphicsCaptureSession.IsSupported();
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 尝试创建 WGC 截图器。任何一步失败都返回 null，调用方直接用 GDI 实现。
    /// </summary>
    public static WgcScreenCapture? TryCreate(ILogger<WgcScreenCapture> logger, IScreenCapture fallback)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(fallback);

        if (!IsSupportedOnThisMachine())
        {
            logger.LogWarning("本机不支持 Windows Graphics Capture，截图将使用 GDI 降级路径");
            return null;
        }

        IDirect3DDevice? device = TryCreateDirect3DDevice(logger);
        if (device is null)
        {
            logger.LogWarning("Direct3D 设备创建失败，截图将使用 GDI 降级路径");
            return null;
        }

        logger.LogInformation("Windows Graphics Capture 已启用（硬件加速截图）");
        return new WgcScreenCapture(logger, fallback, device);
    }

    public bool IsHardwareAccelerated => Interlocked.Read(ref _degradedCount) == 0;

    public async Task<CapturedFrame?> CaptureAtAsync(PointI screenPoint, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        MonitorInfoEx monitor = DpiHelper.GetMonitorAt(screenPoint);
        CapturedFrame? frame = await TryCaptureMonitorAsync(monitor, ct).ConfigureAwait(false);
        if (frame is not null)
        {
            return frame;
        }

        Interlocked.Increment(ref _degradedCount);
        _logger.LogWarning("WGC 捕获失败，本次改用 GDI 降级");
        return await _fallback.CaptureAtAsync(screenPoint, ct).ConfigureAwait(false);
    }

    public CapturedFrame? TryGetPreFrame(long timestampMs) => _ring.Nearest(timestampMs);

    public void ExcludeWindow(nint hwnd)
    {
        if (hwnd == nint.Zero)
        {
            return;
        }

        NativeMethods.SetWindowDisplayAffinity(hwnd, NativeConstants.WDA_EXCLUDEFROMCAPTURE);
        _fallback.ExcludeWindow(hwnd);
    }

    public void StartPreFrameBuffer(int bufferSize) => _recorder.Start(bufferSize);

    public void StopPreFrameBuffer() => _recorder.Stop();

    private async Task<CapturedFrame?> CaptureAtCursorAsync(CancellationToken ct)
    {
        PointI point = TryGetCursorPosition();
        MonitorInfoEx monitor = DpiHelper.GetMonitorAt(point);
        return await TryCaptureMonitorAsync(monitor, ct).ConfigureAwait(false);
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

    private async Task<CapturedFrame?> TryCaptureMonitorAsync(MonitorInfoEx monitor, CancellationToken ct)
    {
        if (monitor.Handle == nint.Zero || monitor.Bounds.Width <= 0 || monitor.Bounds.Height <= 0)
        {
            return null;
        }

        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            MonitorSession? session = GetOrCreateSession(monitor);
            if (session is null)
            {
                return null;
            }

            Direct3D11CaptureFrame? frame = await AcquireFrameAsync(session, ct).ConfigureAwait(false);
            if (frame is null)
            {
                return null;
            }

            try
            {
                return await ConvertFrameAsync(frame, monitor).ConfigureAwait(false);
            }
            finally
            {
                frame.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WGC 捕获显示器 0x{Handle:X} 时异常", monitor.Handle);
            DropSession(monitor.Handle);
            return null;
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private async Task<CapturedFrame?> ConvertFrameAsync(Direct3D11CaptureFrame frame, MonitorInfoEx monitor)
    {
        SoftwareBitmap raw = await SoftwareBitmap
            .CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Premultiplied)
            .AsTask()
            .ConfigureAwait(false);

        SoftwareBitmap? converted = null;
        try
        {
            // 统一成 Bgra8 / Straight：PngWriter 只认这一种排布，也避免预乘 alpha 让打码块发灰
            converted = SoftwareBitmap.Convert(raw, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);

            int surfaceWidth = converted.PixelWidth;
            int surfaceHeight = converted.PixelHeight;
            if (surfaceWidth <= 0 || surfaceHeight <= 0)
            {
                return null;
            }

            var buffer = new Windows.Storage.Streams.Buffer((uint)(surfaceWidth * surfaceHeight * 4));
            converted.CopyToBuffer(buffer);

            var pixels = new byte[buffer.Length];
            using (var reader = DataReader.FromBuffer(buffer))
            {
                reader.ReadBytes(pixels);
            }

            // WGC 的纹理宽度可能因对齐而大于显示器实际宽度，按显示器尺寸裁掉右/下多余部分
            int width = Math.Min(surfaceWidth, monitor.Bounds.Width);
            int height = Math.Min(surfaceHeight, monitor.Bounds.Height);
            int stride = surfaceWidth * 4;

            byte[] png = PngWriter.EncodeBgra32(pixels, width, height, stride);

            return new CapturedFrame
            {
                Png = png,
                Width = width,
                Height = height,
                MonitorOrigin = monitor.Origin,
                DpiScale = monitor.DpiScale,
                TimestampMs = Environment.TickCount64,
                HardwareAccelerated = true,
            };
        }
        finally
        {
            converted?.Dispose();
            raw.Dispose();
        }
    }

    private async Task<Direct3D11CaptureFrame?> AcquireFrameAsync(MonitorSession session, CancellationToken ct)
    {
        Direct3D11CaptureFrame? latest = DrainLatest(session.Pool);
        if (latest is not null)
        {
            return latest;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnFrameArrived(Direct3D11CaptureFramePool sender, object args) => tcs.TrySetResult(true);

        var handler = new TypedEventHandler<Direct3D11CaptureFramePool, object>(OnFrameArrived);
        session.Pool.FrameArrived += handler;
        try
        {
            await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(FrameWaitMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("WGC 等待帧超时（{Ms}ms）", FrameWaitMs);
            return null;
        }
        finally
        {
            session.Pool.FrameArrived -= handler;
        }

        return DrainLatest(session.Pool);
    }

    /// <summary>把帧池里排队的帧全部取出，只保留最新一帧（旧帧立即释放，否则池会饿死）。</summary>
    private static Direct3D11CaptureFrame? DrainLatest(Direct3D11CaptureFramePool pool)
    {
        Direct3D11CaptureFrame? latest = null;
        while (true)
        {
            Direct3D11CaptureFrame? next = pool.TryGetNextFrame();
            if (next is null)
            {
                return latest;
            }

            latest?.Dispose();
            latest = next;
        }
    }

    private MonitorSession? GetOrCreateSession(MonitorInfoEx monitor)
    {
        if (_sessions.TryGetValue(monitor.Handle, out MonitorSession? existing))
        {
            if (existing.Width == monitor.Bounds.Width && existing.Height == monitor.Bounds.Height)
            {
                return existing;
            }

            // 分辨率变了（切换显示模式 / 远程桌面重连），必须重建
            DropSession(monitor.Handle);
        }

        MonitorSession? created = CreateSession(monitor);
        if (created is null)
        {
            return null;
        }

        return _sessions.GetOrAdd(monitor.Handle, created);
    }

    private MonitorSession? CreateSession(MonitorInfoEx monitor)
    {
        GraphicsCaptureItem? item = TryCreateItemForMonitor(monitor.Handle);
        if (item is null)
        {
            return null;
        }

        try
        {
            var size = new SizeInt32 { Width = monitor.Bounds.Width, Height = monitor.Bounds.Height };
            Direct3D11CaptureFramePool pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                size);

            GraphicsCaptureSession session = pool.CreateCaptureSession(item);

            // 指针交给渲染层画，捕获里不要它
            TrySet(() => session.IsCursorCaptureEnabled = false, "IsCursorCaptureEnabled");

            // Win11 会给被捕获窗口加黄色边框，关掉（老系统没有这个属性，忽略异常）
            TrySetIsBorderRequired(session);

            session.StartCapture();

            return new MonitorSession(monitor.Handle, item, pool, session, monitor.Bounds.Width, monitor.Bounds.Height);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "创建 WGC 会话失败（显示器 0x{Handle:X}）", monitor.Handle);
            return null;
        }
    }

    private void TrySet(Action action, string propertyName)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "当前系统不支持 GraphicsCaptureSession.{Property}，已忽略", propertyName);
        }
    }

    private void TrySetIsBorderRequired(GraphicsCaptureSession session)
    {
        // IsBorderRequired 仅在 Win11 (build 22000+) 的 GraphicsCaptureSession 上提供，
        // 而本项目目标框架为 net8.0-windows10.0.19041.0（Win10），引用程序集中编译期不存在该属性。
        // 故用反射设置：Win10 上 GetProperty 返回 null 直接跳过，Win11 上正常关闭捕获黄边。
        var prop = typeof(GraphicsCaptureSession).GetProperty("IsBorderRequired");
        if (prop is null)
        {
            return;
        }

        TrySet(() => prop.SetValue(session, false), "IsBorderRequired");
    }

    private GraphicsCaptureItem? TryCreateItemForMonitor(nint hmon)
    {
        nint factoryPtr = NativeMethods.TryGetActivationFactory(
            "Windows.Graphics.Capture.GraphicsCaptureItem", IidGraphicsCaptureItemInterop);
        if (factoryPtr == nint.Zero)
        {
            _logger.LogWarning("取 IGraphicsCaptureItemInterop 激活工厂失败");
            return null;
        }

        try
        {
            object rcw = Marshal.GetObjectForIUnknown(factoryPtr);
            if (rcw is not IGraphicsCaptureItemInterop interop)
            {
                return null;
            }

            Guid iid = IidGraphicsCaptureItem;
            nint itemPtr = interop.CreateForMonitor(hmon, ref iid);
            if (itemPtr == nint.Zero)
            {
                return null;
            }

            try
            {
                return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
            }
            finally
            {
                Marshal.Release(itemPtr);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "为显示器 0x{Handle:X} 创建 GraphicsCaptureItem 失败", hmon);
            return null;
        }
        finally
        {
            Marshal.Release(factoryPtr);
        }
    }

    private void DropSession(nint handle)
    {
        if (_sessions.TryRemove(handle, out MonitorSession? session))
        {
            session.Dispose();
        }
    }

    private static IDirect3DDevice? TryCreateDirect3DDevice(ILogger logger)
    {
        foreach (int driverType in new[] { D3DDriverTypeHardware, D3DDriverTypeWarp })
        {
            nint d3dDevice = nint.Zero;
            nint context = nint.Zero;
            nint dxgiDevice = nint.Zero;
            nint inspectable = nint.Zero;

            try
            {
                int hr = NativeMethods.D3D11CreateDevice(
                    nint.Zero,
                    driverType,
                    nint.Zero,
                    D3D11CreateDeviceBgraSupport,
                    nint.Zero,
                    0,
                    D3D11SdkVersion,
                    out d3dDevice,
                    out _,
                    out context);

                if (hr < 0 || d3dDevice == nint.Zero)
                {
                    logger.LogDebug("D3D11CreateDevice(driverType={Type}) 返回 0x{Hr:X8}", driverType, hr);
                    continue;
                }

                Guid dxgiIid = IidDxgiDevice;
                hr = Marshal.QueryInterface(d3dDevice, ref dxgiIid, out dxgiDevice);
                if (hr < 0 || dxgiDevice == nint.Zero)
                {
                    continue;
                }

                hr = NativeMethods.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out inspectable);
                if (hr < 0 || inspectable == nint.Zero)
                {
                    continue;
                }

                return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "创建 D3D 设备失败（driverType={Type}）", driverType);
            }
            finally
            {
                if (inspectable != nint.Zero)
                {
                    Marshal.Release(inspectable);
                }

                if (dxgiDevice != nint.Zero)
                {
                    Marshal.Release(dxgiDevice);
                }

                if (context != nint.Zero)
                {
                    Marshal.Release(context);
                }

                if (d3dDevice != nint.Zero)
                {
                    Marshal.Release(d3dDevice);
                }
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _recorder.Dispose();

        foreach (MonitorSession session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
        _ring.Clear();
        _captureGate.Dispose();

        try
        {
            _device.Dispose();
        }
        catch (Exception)
        {
            // 设备释放失败不影响退出
        }

        _fallback.Dispose();
    }

    /// <summary>一台显示器上的常驻捕获会话。</summary>
    private sealed class MonitorSession : IDisposable
    {
        public MonitorSession(
            nint handle,
            GraphicsCaptureItem item,
            Direct3D11CaptureFramePool pool,
            GraphicsCaptureSession session,
            int width,
            int height)
        {
            Handle = handle;
            Item = item;
            Pool = pool;
            Session = session;
            Width = width;
            Height = height;
        }

        public nint Handle { get; }

        public GraphicsCaptureItem Item { get; }

        public Direct3D11CaptureFramePool Pool { get; }

        public GraphicsCaptureSession Session { get; }

        public int Width { get; }

        public int Height { get; }

        public void Dispose()
        {
            try
            {
                Session.Dispose();
            }
            catch (Exception)
            {
                // 忽略
            }

            try
            {
                Pool.Dispose();
            }
            catch (Exception)
            {
                // 忽略
            }
        }
    }
}
