using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using ClickDoc.Capture.Hooks;
using ClickDoc.Capture.Interop;
using ClickDoc.Capture.Recognition;
using ClickDoc.Capture.Screen;
using ClickDoc.Capture.Session;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Core.Storage;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Diagnostics;

/// <summary>单台显示器在诊断页的展示行。</summary>
public sealed class MonitorReport
{
    public int Index { get; init; }

    public bool IsPrimary { get; init; }

    /// <summary>物理像素矩形。</summary>
    public RectI Bounds { get; init; } = RectI.Empty;

    public double DpiScale { get; init; } = 1.0d;

    public string Resolution => string.Create(
        CultureInfo.InvariantCulture, $"{Bounds.Width}x{Bounds.Height}");

    public string OriginText => string.Create(
        CultureInfo.InvariantCulture, $"({Bounds.X}, {Bounds.Y})");

    public string ScaleText => string.Create(
        CultureInfo.InvariantCulture, $"{DpiScale * 100:0}%");

    public override string ToString()
        => $"#{Index}{(IsPrimary ? " 主屏" : string.Empty)} {Resolution} @{ScaleText} 原点{OriginText}";
}

/// <summary>
/// 环境自检报告。诊断页的唯一数据源。
///
/// 所有字段都在本机采集，**不含任何标识用户身份的信息，也绝不外发**。
/// </summary>
public sealed class EnvironmentReport
{
    public DateTimeOffset GeneratedAt { get; init; } = DateTimeOffset.Now;

    // ---------- 运行环境 ----------

    public string AppVersion { get; init; } = "0.1.0";

    public string OsDescription { get; init; } = string.Empty;

    public int OsBuild { get; init; }

    public string OsArchitecture { get; init; } = string.Empty;

    public string ProcessArchitecture { get; init; } = string.Empty;

    public string RuntimeVersion { get; init; } = string.Empty;

    public bool IsElevated { get; init; }

    /// <summary>Win10 1809(17763) 以下不满足 WGC/OCR 的最低要求。</summary>
    public bool IsOsSupported => OsBuild >= 17763;

    // ---------- 屏幕捕获 ----------

    public bool WgcSupported { get; init; }

    public string CaptureBackend { get; init; } = "GDI";

    public bool CaptureHardwareAccelerated { get; init; }

    public string? CaptureDegradeReason { get; init; }

    // ---------- 识别 ----------

    public bool UiaAvailable { get; init; }

    public string? UiaUnavailableReason { get; init; }

    public long UiaAbandonedCount { get; init; }

    public bool OcrAvailable { get; init; }

    public string? OcrLanguage { get; init; }

    public string? OcrUnavailableReason { get; init; }

    public IReadOnlyList<string> OcrLanguages { get; init; } = Array.Empty<string>();

    // ---------- 显示器 / DPI ----------

    public IReadOnlyList<MonitorReport> Monitors { get; init; } = Array.Empty<MonitorReport>();

    public RectI VirtualScreen { get; init; } = RectI.Empty;

    /// <summary>多屏且缩放不一致时为 true —— 跨屏拖动最容易出坐标问题的场景。</summary>
    public bool HasMixedDpi { get; init; }

    // ---------- 存储 ----------

    public string DataDirectory { get; init; } = string.Empty;

    public bool DataDirectoryWritable { get; init; }

    public long DiskFreeBytes { get; init; }

    public long DiskTotalBytes { get; init; }

    /// <summary>剩余空间不足 1 GB 时预警。</summary>
    public bool LowDiskSpace => DiskTotalBytes > 0 && DiskFreeBytes < 1L * 1024 * 1024 * 1024;

    public string DiskFreeText => FormatBytes(DiskFreeBytes);

    public string DiskTotalText => FormatBytes(DiskTotalBytes);

    // ---------- 钩子 ----------

    public bool HookRunning { get; init; }

    public bool HookAlive { get; init; }

    public DateTimeOffset? LastHookCallbackUtc { get; init; }

    public int HookHeartbeatOk { get; init; }

    public int HookHeartbeatFailed { get; init; }

    // ---------- ffmpeg ----------

    public bool FFmpegAvailable { get; init; }

    public string? FFmpegPath { get; init; }

    /// <summary>ffmpeg 缺失只影响 GIF / MP4，其它格式照常可用。</summary>
    public string FFmpegHint => FFmpegAvailable
        ? "已就绪，GIF / MP4 可用"
        : "未检测到 ffmpeg.exe。仅影响 GIF / MP4 导出，可在设置中手动指定路径。";

    // ---------- 埋点 ----------

    public DiagnosticsSnapshot Metrics { get; init; } = new();

    /// <summary>UI 需要显著展示的一句话承诺。</summary>
    public string PrivacyStatement =>
        "本软件无任何网络请求：截图、识别、渲染、导出全部在本机完成，日志只写本地文件。";

    /// <summary>需要用户注意的问题清单，空列表表示一切正常。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024d && unit < units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {units[unit]}");
    }

    /// <summary>诊断页「复制诊断信息」按钮的输出。纯文本，方便贴到问题反馈里。</summary>
    public string ToPlainText()
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("=== 点录 ClickDoc 环境自检 ===");
        sb.AppendLine(CultureInfo.InvariantCulture, $"生成时间: {GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"版本: {AppVersion}");
        sb.AppendLine();

        sb.AppendLine("[ 运行环境 ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"操作系统: {OsDescription} (Build {OsBuild})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"系统架构: {OsArchitecture} / 进程架构: {ProcessArchitecture}");
        sb.AppendLine(CultureInfo.InvariantCulture, $".NET 运行时: {RuntimeVersion}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"管理员权限: {(IsElevated ? "是" : "否")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"系统版本满足要求: {(IsOsSupported ? "是" : "否（需 Win10 1809 / Build 17763 及以上）")}");
        sb.AppendLine();

        sb.AppendLine("[ 屏幕捕获 ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"WGC 支持: {(WgcSupported ? "是" : "否")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"当前后端: {CaptureBackend}（硬件加速: {(CaptureHardwareAccelerated ? "是" : "否")}）");
        if (!string.IsNullOrEmpty(CaptureDegradeReason))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"降级原因: {CaptureDegradeReason}");
        }

        sb.AppendLine();

        sb.AppendLine("[ 识别能力 ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"UIA: {(UiaAvailable ? "可用" : "不可用 " + (UiaUnavailableReason ?? string.Empty))}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"UIA 放弃次数: {UiaAbandonedCount}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"OCR: {(OcrAvailable ? "可用，语言 " + (OcrLanguage ?? "-") : "不可用 " + (OcrUnavailableReason ?? string.Empty))}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"OCR 已安装语言: {(OcrLanguages.Count == 0 ? "无" : string.Join(", ", OcrLanguages))}");
        sb.AppendLine();

        sb.AppendLine("[ 显示器 ]");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"虚拟桌面: {VirtualScreen.Width}x{VirtualScreen.Height} 原点({VirtualScreen.X}, {VirtualScreen.Y})");
        foreach (MonitorReport m in Monitors)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  {m}");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"混合 DPI: {(HasMixedDpi ? "是（跨屏拖动需留意坐标）" : "否")}");
        sb.AppendLine();

        sb.AppendLine("[ 存储 ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"数据目录: {DataDirectory}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"可写: {(DataDirectoryWritable ? "是" : "否")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"剩余空间: {DiskFreeText} / {DiskTotalText}");
        sb.AppendLine();

        sb.AppendLine("[ 输入钩子 ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"运行中: {(HookRunning ? "是" : "否")}，句柄有效: {(HookAlive ? "是" : "否")}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"最近回调(UTC): {(LastHookCallbackUtc.HasValue ? LastHookCallbackUtc.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture) : "无")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"心跳成功/失败: {HookHeartbeatOk} / {HookHeartbeatFailed}");
        sb.AppendLine();

        sb.AppendLine("[ ffmpeg ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"路径: {FFmpegPath ?? "未找到"}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"状态: {FFmpegHint}");
        sb.AppendLine();

        sb.AppendLine("[ 本次会话埋点 ]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"识别总次数: {Metrics.TotalResolutions}");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"UIA 命中率: {Metrics.UiaHitRate:0.0}%  OCR 救回率: {Metrics.OcrRescueRate:0.0}%  兜底率: {Metrics.FallbackRate:0.0}%");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"识别耗时 平均/最大: {Metrics.AvgResolutionMs:0} ms / {Metrics.MaxResolutionMs} ms");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"导出成功/失败: {Metrics.ExportSuccess} / {Metrics.ExportFailed}");
        sb.AppendLine();

        if (Warnings.Count > 0)
        {
            sb.AppendLine("[ 需要注意 ]");
            foreach (string w in Warnings)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"  · {w}");
            }

            sb.AppendLine();
        }

        sb.AppendLine(PrivacyStatement);
        return sb.ToString();
    }
}

/// <summary>
/// 环境探测器。两个职责：
/// 1. <see cref="BuildGuideContext"/> —— 录制开始时给 guide.json 填 context（只读快照）；
/// 2. <see cref="Probe"/> —— 诊断页的完整自检报告。
///
/// 所有探测都是"尽力而为"：任何一项失败都只降级为一条 Warning，绝不抛异常打断录制。
/// </summary>
public sealed class EnvironmentProbe
{
    private const int MinSupportedBuild = 17763;

    private readonly LowLevelInputHook _hook;
    private readonly IScreenCapture _screen;
    private readonly OcrTextResolver _ocr;
    private readonly UiaElementResolver _uia;
    private readonly ElevationService _elevation;
    private readonly FileSystemGuideRepository _repository;
    private readonly ISessionMetrics _metrics;
    private readonly ILogger<EnvironmentProbe> _logger;

    private readonly Lazy<string> _appVersion;

    public EnvironmentProbe(
        LowLevelInputHook hook,
        IScreenCapture screen,
        OcrTextResolver ocr,
        UiaElementResolver uia,
        ElevationService elevation,
        FileSystemGuideRepository repository,
        ISessionMetrics metrics,
        ILogger<EnvironmentProbe> logger)
    {
        _hook = hook ?? throw new ArgumentNullException(nameof(hook));
        _screen = screen ?? throw new ArgumentNullException(nameof(screen));
        _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        _uia = uia ?? throw new ArgumentNullException(nameof(uia));
        _elevation = elevation ?? throw new ArgumentNullException(nameof(elevation));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _appVersion = new Lazy<string>(ReadAppVersion, LazyThreadSafetyMode.PublicationOnly);
    }

    /// <summary>
    /// ffmpeg 定位委托。ffmpeg 的探测实现位于 Export 层（FFmpegLocator），
    /// 而 Capture 不引用 Export，所以由 App 层在启动时注入。
    /// 未注入时退化为 PATH 扫描，保证诊断页在任何组合下都有值可显示。
    /// </summary>
    public Func<string?>? FFmpegPathResolver { get; set; }

    public string AppVersion => _appVersion.Value;

    /// <summary>
    /// 录制开始时调用，为 guide.json 的 context 字段生成只读快照。
    /// 注意：DpiScale 只作展示，不参与任何坐标换算（架构 §8）。
    /// </summary>
    public GuideContext BuildGuideContext()
    {
        var context = new GuideContext
        {
            AppVersion = AppVersion,
            Os = DescribeOs(),
        };

        try
        {
            IReadOnlyList<MonitorInfoEx> monitors = DpiHelper.EnumerateMonitors();
            MonitorInfoEx primary = FindPrimary(monitors);

            context.DpiScale = primary.DpiScale;
            context.ScreenResolution = monitors.Count > 1
                ? string.Create(CultureInfo.InvariantCulture,
                    $"{primary.Bounds.Width}x{primary.Bounds.Height}（共 {monitors.Count} 屏）")
                : string.Create(CultureInfo.InvariantCulture,
                    $"{primary.Bounds.Width}x{primary.Bounds.Height}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "枚举显示器失败，context 使用兜底值");
            context.ScreenResolution = "未知";
            context.DpiScale = 1.0d;
        }

        context.PrimaryApp = DetectForegroundApp();
        return context;
    }

    /// <summary>诊断页调用。执行完整自检，永不抛异常。</summary>
    public EnvironmentReport Probe()
    {
        var warnings = new List<string>(8);

        int build = ReadOsBuild();
        if (build < MinSupportedBuild)
        {
            warnings.Add($"系统版本过低（Build {build}），屏幕捕获与 OCR 可能不可用，建议升级到 Windows 10 1809 及以上。");
        }

        // ---------- 屏幕捕获 ----------
        bool wgcSupported = false;
        try
        {
            wgcSupported = WgcScreenCapture.IsSupportedOnThisMachine();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WGC 支持性检测失败");
        }

        bool backendIsWgc = _screen is WgcScreenCapture;
        bool hardwareAccelerated = false;
        try
        {
            hardwareAccelerated = _screen.IsHardwareAccelerated;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取捕获后端加速状态失败");
        }

        string? degradeReason = null;
        if (!backendIsWgc)
        {
            degradeReason = wgcSupported
                ? "WGC 可用但当前使用 GDI（可能被设置或初始化失败降级）。"
                : "本机不支持 Windows Graphics Capture，已使用 GDI 兜底。";
            warnings.Add("屏幕捕获运行在 GDI 兜底路径上：对硬件加速窗口（部分播放器 / 游戏 / 远程桌面）可能截出黑屏。");
        }
        else if (!hardwareAccelerated)
        {
            degradeReason = "WGC 会话曾失败并临时回落到 GDI。";
            warnings.Add("本次会话中 WGC 曾降级到 GDI，个别截图可能缺失内容。");
        }

        // ---------- 识别 ----------
        bool uiaAvailable = ProbeUia(out string? uiaReason);
        if (!uiaAvailable)
        {
            warnings.Add("UI Automation 不可用，元素名将全部依赖 OCR 或结构化兜底，识别准确率会明显下降。");
        }

        bool ocrAvailable = false;
        string? ocrLanguage = null;
        string? ocrReason = null;
        IReadOnlyList<string> ocrLanguages = Array.Empty<string>();
        try
        {
            ocrAvailable = _ocr.IsAvailable;
            ocrLanguage = _ocr.LanguageTag;
            ocrReason = _ocr.UnavailableReason;
            ocrLanguages = _ocr.AvailableLanguages();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OCR 能力探测失败");
            ocrReason = ex.Message;
        }

        if (!ocrAvailable)
        {
            warnings.Add("系统 OCR 语言包缺失，UIA 失败时无法用文字救回。可在「设置 → 时间和语言 → 语言」中添加中文/英文语言包。");
        }

        // ---------- 显示器 ----------
        var monitorReports = new List<MonitorReport>(4);
        RectI virtualScreen = RectI.Empty;
        bool mixedDpi = false;
        try
        {
            IReadOnlyList<MonitorInfoEx> monitors = DpiHelper.EnumerateMonitors();
            virtualScreen = DpiHelper.GetVirtualScreenBounds();

            for (int i = 0; i < monitors.Count; i++)
            {
                monitorReports.Add(new MonitorReport
                {
                    Index = i + 1,
                    IsPrimary = monitors[i].IsPrimary,
                    Bounds = monitors[i].Bounds,
                    DpiScale = monitors[i].DpiScale,
                });
            }

            if (monitors.Count > 1)
            {
                double first = monitors[0].DpiScale;
                for (int i = 1; i < monitors.Count; i++)
                {
                    if (Math.Abs(monitors[i].DpiScale - first) > 0.001d)
                    {
                        mixedDpi = true;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "枚举显示器失败");
            warnings.Add("显示器信息读取失败，多屏坐标可能不准。");
        }

        if (mixedDpi)
        {
            warnings.Add("检测到多屏使用了不同缩放比例。跨屏操作时请留意截图边界，必要时手动调整裁剪框。");
        }

        // ---------- 存储 ----------
        string dataDir = _repository.RootDirectory;
        bool writable = ProbeWritable(dataDir);
        if (!writable)
        {
            warnings.Add($"数据目录不可写：{dataDir}。请在设置中改到有写权限的位置。");
        }

        (long free, long total) = ProbeDisk(dataDir);
        if (total > 0 && free < 1L * 1024 * 1024 * 1024)
        {
            warnings.Add($"数据目录所在磁盘剩余空间不足 1 GB（当前 {EnvironmentReport.FormatBytes(free)}），截图可能写入失败。");
        }

        // ---------- 钩子 ----------
        bool hookRunning = false;
        bool hookAlive = false;
        DateTimeOffset? lastCallback = null;
        try
        {
            hookRunning = _hook.IsRunning;
            hookAlive = _hook.IsAlive();
            DateTimeOffset last = _hook.LastCallbackUtc;
            lastCallback = last == DateTimeOffset.MinValue ? null : last;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取钩子状态失败");
        }

        DiagnosticsSnapshot snapshot = _metrics.Snapshot();
        if (snapshot.HookHeartbeatFailed > 0)
        {
            warnings.Add($"输入钩子重注册失败 {snapshot.HookHeartbeatFailed} 次，可能被安全软件拦截。若录着录着不记录了，请以管理员身份重启本程序。");
        }

        // ---------- ffmpeg ----------
        string? ffmpeg = ResolveFFmpegPath();

        return new EnvironmentReport
        {
            AppVersion = AppVersion,
            OsDescription = DescribeOs(),
            OsBuild = build,
            OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
            ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
            RuntimeVersion = RuntimeInformation.FrameworkDescription,
            IsElevated = SafeIsElevated(),

            WgcSupported = wgcSupported,
            CaptureBackend = backendIsWgc ? "Windows Graphics Capture" : "GDI BitBlt",
            CaptureHardwareAccelerated = backendIsWgc && hardwareAccelerated,
            CaptureDegradeReason = degradeReason,

            UiaAvailable = uiaAvailable,
            UiaUnavailableReason = uiaReason,
            UiaAbandonedCount = SafeUiaAbandoned(),
            OcrAvailable = ocrAvailable,
            OcrLanguage = ocrLanguage,
            OcrUnavailableReason = ocrReason,
            OcrLanguages = ocrLanguages,

            Monitors = monitorReports,
            VirtualScreen = virtualScreen,
            HasMixedDpi = mixedDpi,

            DataDirectory = dataDir,
            DataDirectoryWritable = writable,
            DiskFreeBytes = free,
            DiskTotalBytes = total,

            HookRunning = hookRunning,
            HookAlive = hookAlive,
            LastHookCallbackUtc = lastCallback,
            HookHeartbeatOk = snapshot.HookHeartbeatOk,
            HookHeartbeatFailed = snapshot.HookHeartbeatFailed,

            FFmpegAvailable = !string.IsNullOrEmpty(ffmpeg),
            FFmpegPath = ffmpeg,

            Metrics = snapshot,
            Warnings = warnings,
        };
    }

    // ============================================================
    //  内部探测
    // ============================================================

    private static MonitorInfoEx FindPrimary(IReadOnlyList<MonitorInfoEx> monitors)
    {
        foreach (MonitorInfoEx m in monitors)
        {
            if (m.IsPrimary)
            {
                return m;
            }
        }

        return monitors.Count > 0 ? monitors[0] : DpiHelper.Describe(nint.Zero);
    }

    /// <summary>形如 "Windows 11 专业版 (10.0.22631)"。取不到友好名时退回 OSDescription。</summary>
    private static string DescribeOs()
    {
        Version v = Environment.OSVersion.Version;
        int build = v.Build;
        string family = build >= 22000 ? "Windows 11" : "Windows 10";
        if (v.Major < 10)
        {
            family = "Windows " + v.Major.ToString(CultureInfo.InvariantCulture);
        }

        return string.Create(CultureInfo.InvariantCulture, $"{family} (10.0.{build})");
    }

    private static int ReadOsBuild() => Environment.OSVersion.Version.Build;

    private string ReadAppVersion()
    {
        try
        {
            Assembly asm = typeof(EnvironmentProbe).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (info is not null && !string.IsNullOrWhiteSpace(info.InformationalVersion))
            {
                // "0.1.0+abcdef" → "0.1.0"
                string raw = info.InformationalVersion;
                int plus = raw.IndexOf('+', StringComparison.Ordinal);
                return plus > 0 ? raw[..plus] : raw;
            }

            Version? v = asm.GetName().Version;
            return v is null ? "0.1.0" : v.ToString(3);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取程序版本失败");
            return "0.1.0";
        }
    }

    /// <summary>前台窗口所属进程的友好名。取到自身窗口或失败时返回"未知应用"。</summary>
    private string DetectForegroundApp()
    {
        try
        {
            nint hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == nint.Zero)
            {
                return "未知应用";
            }

            uint pid = NativeMethods.GetProcessIdFromWindow(hwnd);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return "未知应用";
            }

            using System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById((int)pid);
            string name = p.ProcessName;
            return string.IsNullOrWhiteSpace(name) ? "未知应用" : name;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取前台进程名失败");
            return "未知应用";
        }
    }

    /// <summary>
    /// UIA 可用性：只验证 FlaUI 的 UIA3 COM 组件能否被创建，不做真实取点，
    /// 避免诊断页刷新时卡在无响应窗口上。
    /// </summary>
    private bool ProbeUia(out string? reason)
    {
        reason = null;
        try
        {
            // UIAutomationCore.dll 在所有受支持的 Windows 上都存在；
            // 真正会失败的是被安全软件禁用 COM 的情形。
            using var automation = new FlaUI.UIA3.UIA3Automation();
            return automation.GetDesktop() is not null;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            _logger.LogWarning(ex, "UIA 可用性探测失败");
            return false;
        }
    }

    private long SafeUiaAbandoned()
    {
        try
        {
            return _uia.AbandonedCount;
        }
        catch
        {
            return 0;
        }
    }

    private bool SafeIsElevated()
    {
        try
        {
            return _elevation.IsCurrentProcessElevated;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取提权状态失败");
            return false;
        }
    }

    private bool ProbeWritable(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".clickdoc-write-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "数据目录不可写: {Dir}", directory);
            return false;
        }
    }

    private (long Free, long Total) ProbeDisk(string directory)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root))
            {
                return (0, 0);
            }

            var drive = new DriveInfo(root);
            return drive.IsReady
                ? (drive.AvailableFreeSpace, drive.TotalSize)
                : (0, 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "读取磁盘剩余空间失败: {Dir}", directory);
            return (0, 0);
        }
    }

    /// <summary>
    /// ffmpeg 路径。优先使用 App 注入的 Export 层定位器；
    /// 未注入时做一次朴素 PATH 扫描，保证诊断页始终有结论。
    /// </summary>
    private string? ResolveFFmpegPath()
    {
        try
        {
            string? injected = FFmpegPathResolver?.Invoke();
            if (!string.IsNullOrWhiteSpace(injected) && File.Exists(injected))
            {
                return injected;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "注入的 ffmpeg 定位器执行失败");
        }

        try
        {
            string? pathVar = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathVar))
            {
                return null;
            }

            foreach (string dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                }
                catch (ArgumentException)
                {
                    // PATH 里有非法字符的条目，跳过
                    continue;
                }

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PATH 扫描 ffmpeg 失败");
        }

        return null;
    }
}
