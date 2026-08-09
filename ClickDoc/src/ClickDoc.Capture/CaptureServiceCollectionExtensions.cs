using ClickDoc.Capture.Diagnostics;
using ClickDoc.Capture.Hooks;
using ClickDoc.Capture.Recognition;
using ClickDoc.Capture.Screen;
using ClickDoc.Capture.Session;
using ClickDoc.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture;

/// <summary>
/// Capture 层唯一的注册入口。App 层不 new 任何服务。
///
/// 依赖前提：调用方必须先调用 <c>AddClickDocCore()</c>，
/// 本层依赖其中的 <see cref="ISessionMetrics"/>、<see cref="IGuideRepository"/>、
/// <see cref="IEventNoiseFilter"/>、<see cref="IDescriptionGenerator"/>。
/// </summary>
public static class CaptureServiceCollectionExtensions
{
    /// <summary>
    /// 注册录制链路的全部服务。
    /// </summary>
    /// <param name="services">容器。</param>
    /// <param name="preferHardwareCapture">
    /// true = 优先尝试 Windows Graphics Capture（硬件加速），失败自动回落 GDI；
    /// false = 强制 GDI。仅在 WGC 明确出问题时才应传 false。
    /// </param>
    public static IServiceCollection AddClickDocCapture(
        this IServiceCollection services, bool preferHardwareCapture = true)
    {
        ArgumentNullException.ThrowIfNull(services);

        // ---------- 钩子 ----------
        // 全部单例：一个进程只允许存在一套低级钩子与一个钩子线程。
        services.TryAddSingleton<LowLevelInputHook>();
        services.TryAddSingleton<HookWatchdog>();
        services.TryAddSingleton<HotkeyManager>();

        // ---------- 窗口 / 提权 ----------
        services.TryAddSingleton<WindowGuard>();
        services.TryAddSingleton<ElevationService>();

        // ---------- 屏幕捕获 ----------
        // GDI 实例不单独注册：若 WGC 创建成功，它会作为 fallback 被 WGC 持有并在 Dispose 时一并释放，
        // 单独注册会造成容器与 WGC 双重释放。
        services.TryAddSingleton<IScreenCapture>(sp =>
        {
            var gdi = new GdiScreenCapture(sp.GetRequiredService<ILogger<GdiScreenCapture>>());
            if (!preferHardwareCapture)
            {
                return gdi;
            }

            WgcScreenCapture? wgc = WgcScreenCapture.TryCreate(
                sp.GetRequiredService<ILogger<WgcScreenCapture>>(), gdi);

            return wgc is not null ? wgc : gdi;
        });

        // ---------- 识别（四级降级）----------
        services.TryAddSingleton<UiaElementResolver>();
        services.TryAddSingleton<OcrTextResolver>();
        services.TryAddSingleton<RecognitionService>();
        services.TryAddSingleton<IRecognitionService>(sp => sp.GetRequiredService<RecognitionService>());

        // ---------- 环境探测 ----------
        services.TryAddSingleton<EnvironmentProbe>();

        // ---------- 会话编排 ----------
        // 单例：录制状态、锁文件生命周期、事件订阅都必须全进程唯一。
        services.TryAddSingleton<CaptureService>();
        services.TryAddSingleton<ICaptureService>(sp => sp.GetRequiredService<CaptureService>());

        return services;
    }
}
