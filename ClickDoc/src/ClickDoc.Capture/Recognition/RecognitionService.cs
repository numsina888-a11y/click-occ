using System.Diagnostics;
using ClickDoc.Capture.Interop;
using ClickDoc.Capture.Screen;
using ClickDoc.Capture.Session;
using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;
using ClickDoc.Core.Text;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Recognition;

/// <summary>
/// 四级识别降级编排。
///
/// 一级 UIA：拿到 Name 就用，最准；
/// 二级 OCR：UIA 没给名字（自绘控件、Electron、Canvas 应用）时，认点击点周围 200×80 的文字；
/// 三级 结构化兜底：连字都认不出来，就用"在『窗口标题』中点击按钮（右上区域）"这类可用信息；
/// 四级 占位：什么都没有，落 [请填写]，导出前会被拦下来要求用户补全。
///
/// **每一步都必须落定 resolvedBy**，这是数据契约的硬要求：
/// 用户看到 ⚠ 图标就知道"这条是猜的，请核对"，而不是被一句看似确定的描述误导。
/// </summary>
public sealed class RecognitionService : IRecognitionService, IDisposable
{
    /// <summary>风险扫描区域的上限，避免对 4K 全屏做 OCR 拖慢录制。</summary>
    private const int RiskScanMaxWidth = 1400;
    private const int RiskScanMaxHeight = 900;

    private readonly UiaElementResolver _uia;
    private readonly OcrTextResolver _ocr;
    private readonly ElevationService _elevation;
    private readonly WindowGuard _windowGuard;
    private readonly ISessionMetrics _metrics;
    private readonly ILogger<RecognitionService> _logger;

    private bool _disposed;

    public RecognitionService(
        UiaElementResolver uia,
        OcrTextResolver ocr,
        ElevationService elevation,
        WindowGuard windowGuard,
        ISessionMetrics metrics,
        ILogger<RecognitionService> logger)
    {
        _uia = uia ?? throw new ArgumentNullException(nameof(uia));
        _ocr = ocr ?? throw new ArgumentNullException(nameof(ocr));
        _elevation = elevation ?? throw new ArgumentNullException(nameof(elevation));
        _windowGuard = windowGuard ?? throw new ArgumentNullException(nameof(windowGuard));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<RecognitionResult> ResolveAsync(RecognitionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var sw = Stopwatch.StartNew();
        PointI monitorOrigin = request.Frame?.MonitorOrigin ?? PointI.Empty;
        PointI imagePoint = DpiHelper.ToImageSpace(request.ScreenPoint, monitorOrigin);

        var target = new StepTarget { ResolvedBy = ResolvedBy.Manual };
        var degradeReasons = new List<string>(2);
        string? ocrText = null;

        // 无论识别走到哪一级，窗口信息都能从 Win32 拿到，先填上作为兜底素材
        nint hwnd = ResolveWindowUnderPoint(request.ScreenPoint);
        FillWindowInfo(target, hwnd, monitorOrigin);
        target.IsElevated = !_elevation.IsCurrentProcessElevated && _elevation.IsWindowElevated(hwnd);

        // ---------- 一级：UIA ----------
        UiaHit? hit = null;
        if (request.Settings.EnableUia)
        {
            hit = await _uia.ResolveAsync(request.ScreenPoint, request.Settings.UiaTimeoutMs, ct)
                .ConfigureAwait(false);
            if (hit is null)
            {
                degradeReasons.Add(target.IsElevated
                    ? $"目标窗口以管理员身份运行，UIA 无法读取（{request.Settings.UiaTimeoutMs}ms）"
                    : $"UIA 未命中或超时（{request.Settings.UiaTimeoutMs}ms）");
            }
        }
        else
        {
            degradeReasons.Add("设置中已关闭 UIA 识别");
        }

        if (hit is not null)
        {
            ApplyUiaHit(target, hit, monitorOrigin);
        }

        if (hit is not null && !string.IsNullOrWhiteSpace(hit.Name))
        {
            target.ResolvedBy = ResolvedBy.Uia;
        }

        // ---------- 二级：OCR ----------
        // UIA 拿到"真名字"才认为足够：名字为空、等于窗口标题、或撞上进程名（多半点到了窗口而非按钮）
        // 都视为不够，需要再跑一次 OCR 去认按钮上的文字。
        bool nameLooksLikeWindow = !string.IsNullOrWhiteSpace(target.Name)
            && (string.Equals(target.Name, target.WindowTitle, StringComparison.OrdinalIgnoreCase)
                || string.Equals(target.Name, target.ProcessName, StringComparison.OrdinalIgnoreCase));

        bool uiaNameOk = target.ResolvedBy == ResolvedBy.Uia
            && target.HasName
            && !nameLooksLikeWindow;

        if (!uiaNameOk)
        {
            if (request.Settings.EnableOcr && request.Frame is { IsEmpty: false })
            {
                // 优先识别点击元素自身的包围盒（padded），命中按钮自身的标签；
                // 盒子缺失 / 过大（越过按钮爬到了窗口）时回退点击点小区域。
                OcrLineHit? line = await ResolveElementNameOcrAsync(request, target, imagePoint, ct)
                    .ConfigureAwait(false);

                if (line is not null && !string.IsNullOrWhiteSpace(line.Text))
                {
                    ocrText = line.Text;
                    target.Name = Shorten(line.Text);
                    target.ResolvedBy = ResolvedBy.Ocr;

                    // UIA 连矩形都没给时，用 OCR 行的矩形当元素框，裁剪才有依据
                    if (target.BoundingRect.IsEmpty && !line.Rect.IsEmpty)
                    {
                        target.BoundingRect = line.Rect;
                    }
                }
                else
                {
                    degradeReasons.Add(_ocr.IsAvailable ? "OCR 未识别出文字" : _ocr.UnavailableReason ?? "OCR 不可用");
                }
            }
            else if (!request.Settings.EnableOcr)
            {
                degradeReasons.Add("设置中已关闭 OCR 识别");
            }
            else
            {
                degradeReasons.Add("无可用截图，跳过 OCR");
            }
        }

        // ---------- 三级：结构化兜底 ----------
        if (target.ResolvedBy is not (ResolvedBy.Uia or ResolvedBy.Ocr))
        {
            bool hasStructure =
                !string.IsNullOrWhiteSpace(target.WindowTitle) ||
                !string.IsNullOrWhiteSpace(target.LocalizedControlType) ||
                !string.IsNullOrWhiteSpace(target.ControlType);

            // ---------- 四级：占位 ----------
            target.ResolvedBy = hasStructure ? ResolvedBy.Fallback : ResolvedBy.Manual;
        }

        // ---------- 风险扫描 ----------
        List<RiskHint> risks = await ScanRisksAsync(request, target, imagePoint, ocrText, ct).ConfigureAwait(false);

        sw.Stop();
        _metrics.RecordResolution(target.ResolvedBy, sw.ElapsedMilliseconds);

        return new RecognitionResult
        {
            Target = target,
            ResolvedBy = target.ResolvedBy,
            OcrText = ocrText,
            Risks = risks,
            ElapsedMs = sw.ElapsedMilliseconds,
            DegradeReason = degradeReasons.Count == 0 ? null : string.Join("；", degradeReasons),
        };
    }

    private nint ResolveWindowUnderPoint(PointI screenPoint)
    {
        var pt = new POINT { X = screenPoint.X, Y = screenPoint.Y };
        nint hwnd = NativeMethods.WindowFromPoint(pt);
        if (hwnd == nint.Zero)
        {
            return nint.Zero;
        }

        nint root = NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT);
        return root != nint.Zero ? root : hwnd;
    }

    private void FillWindowInfo(StepTarget target, nint hwnd, PointI monitorOrigin)
    {
        if (hwnd == nint.Zero)
        {
            return;
        }

        // 点到自己界面上的情况理论上已被降噪层过滤，这里再兜一层，避免窗口标题写成"点录"
        if (_windowGuard.IsSelfWindow(hwnd))
        {
            return;
        }

        string title = NativeMethods.GetWindowTitle(hwnd);
        if (!string.IsNullOrWhiteSpace(title))
        {
            target.WindowTitle = Shorten(title, 60);
        }

        string className = NativeMethods.GetWindowClassName(hwnd);
        if (!string.IsNullOrWhiteSpace(className))
        {
            target.ClassName ??= className;
        }

        if (NativeMethods.GetWindowRect(hwnd, out RECT wr))
        {
            var screenRect = new RectI(wr.Left, wr.Top, wr.Width, wr.Height);
            target.WindowRect = DpiHelper.ToImageSpace(screenRect, monitorOrigin);
        }

        uint pid = NativeMethods.GetProcessIdFromWindow(hwnd);
        if (pid != 0 && string.IsNullOrWhiteSpace(target.ProcessName))
        {
            try
            {
                using Process process = Process.GetProcessById((int)pid);
                target.ProcessName = process.ProcessName + ".exe";
            }
            catch (Exception)
            {
                // 进程可能已退出，忽略
            }
        }
    }

    private static void ApplyUiaHit(StepTarget target, UiaHit hit, PointI monitorOrigin)
    {
        target.Name = string.IsNullOrWhiteSpace(hit.Name) ? target.Name : Shorten(hit.Name!);
        target.ControlType = hit.ControlType ?? target.ControlType;
        target.LocalizedControlType = hit.LocalizedControlType ?? target.LocalizedControlType;
        target.AutomationId = hit.AutomationId ?? target.AutomationId;
        target.ClassName = hit.ClassName ?? target.ClassName;
        target.ProcessName = hit.ProcessName ?? target.ProcessName;
        target.WindowTitle = hit.WindowTitle ?? target.WindowTitle;
        target.IsPassword = target.IsPassword || hit.IsPassword;
        target.AncestorNames = hit.AncestorNames;

        if (!hit.BoundingRectScreen.IsEmpty)
        {
            target.BoundingRect = DpiHelper.ToImageSpace(hit.BoundingRectScreen, monitorOrigin);
        }

        if (!hit.WindowRectScreen.IsEmpty)
        {
            target.WindowRect = DpiHelper.ToImageSpace(hit.WindowRectScreen, monitorOrigin);
        }
    }

    /// <summary>
    /// 敏感信息扫描。
    /// 只扫"将来会被导出的那一小片区域"（点击点周围，且不超过 1400×900），
    /// 不做整屏 OCR——那要几百毫秒，会把录制节奏拖垮，且会读到用户根本不打算导出的内容。
    /// </summary>
    private async Task<List<RiskHint>> ScanRisksAsync(
        RecognitionRequest request,
        StepTarget target,
        PointI imagePoint,
        string? alreadyOcredText,
        CancellationToken ct)
    {
        var risks = new List<RiskHint>();
        if (!request.Privacy.EnableRegexRiskScan)
        {
            return risks;
        }

        // 先扫已有文本（元素名 / 已识别的 OCR 行），这部分零成本
        risks.AddRange(SensitivePatternScanner.Scan(target.Name, target.BoundingRect, request.Privacy));
        if (!string.IsNullOrWhiteSpace(alreadyOcredText))
        {
            risks.AddRange(SensitivePatternScanner.Scan(alreadyOcredText, target.BoundingRect, request.Privacy));
        }

        if (request.Frame is not { IsEmpty: false } || !request.Settings.EnableOcr || !_ocr.IsAvailable)
        {
            return Deduplicate(risks);
        }

        RectI scanRegion = BuildRiskScanRegion(target, imagePoint, request.Frame.Bounds);
        if (scanRegion.IsEmpty)
        {
            return Deduplicate(risks);
        }

        try
        {
            IReadOnlyList<OcrLineHit> lines = await _ocr
                .RecognizeRegionAsync(request.Frame, scanRegion, request.Settings.OcrLanguage, ct)
                .ConfigureAwait(false);

            foreach (OcrLineHit line in lines)
            {
                risks.AddRange(SensitivePatternScanner.Scan(line.Text, line.Rect, request.Privacy));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "风险扫描 OCR 失败，已跳过");
        }

        return Deduplicate(risks);
    }

    private static RectI BuildRiskScanRegion(StepTarget target, PointI imagePoint, RectI imageBounds)
    {
        RectI region = target.WindowRect.IsEmpty
            ? RectI.FromCenter(imagePoint, RiskScanMaxWidth, RiskScanMaxHeight)
            : target.WindowRect;

        if (region.Width > RiskScanMaxWidth || region.Height > RiskScanMaxHeight)
        {
            PointI center = target.BoundingRect.IsEmpty ? imagePoint : target.BoundingRect.Center;
            region = RectI.FromCenter(
                center,
                Math.Min(region.Width, RiskScanMaxWidth),
                Math.Min(region.Height, RiskScanMaxHeight));
        }

        return region.ClampTo(imageBounds);
    }

    private static List<RiskHint> Deduplicate(List<RiskHint> risks)
    {
        if (risks.Count <= 1)
        {
            return risks;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<RiskHint>(risks.Count);
        foreach (RiskHint risk in risks)
        {
            string key = risk.Kind + "|" + risk.Sample;
            if (seen.Add(key))
            {
                result.Add(risk);
            }
        }

        return result;
    }

    /// <summary>
    /// 两级 OCR 取元素名：
    /// 1) 元素自身包围盒（padded 10%，封顶风险扫描上限）——直接命中按钮标签，避免读到标题栏等窗口文字；
    /// 2) 回退：点击点周围的小区域（原逻辑）。
    /// 两者都取离点击点最近的一行，把"我点选的那个文字"作为元素名；读到的若是窗口标题则丢弃，不污染结果。
    /// </summary>
    private async Task<OcrLineHit?> ResolveElementNameOcrAsync(
        RecognitionRequest request, StepTarget target, PointI imagePoint, CancellationToken ct)
    {
        CapturedFrame frame = request.Frame!;

        if (!target.BoundingRect.IsEmpty)
        {
            int inflate = Math.Max(10, (int)(target.BoundingRect.Width * 0.1));
            var box = new RectI(
                    target.BoundingRect.X - inflate,
                    target.BoundingRect.Y - inflate,
                    target.BoundingRect.Width + (inflate * 2),
                    target.BoundingRect.Height + (inflate * 2))
                .ClampTo(frame.Bounds);

            // 盒子过大（多半是越过按钮爬到了窗口）时不整窗 OCR，直接走点击点小区域
            if (box.Width <= RiskScanMaxWidth && box.Height <= RiskScanMaxHeight)
            {
                IReadOnlyList<OcrLineHit> lines = await _ocr
                    .RecognizeRegionAsync(frame, box, request.Settings.OcrLanguage, ct)
                    .ConfigureAwait(false);
                OcrLineHit? best = NearestLine(lines, imagePoint);
                if (best is not null && !string.Equals(best.Text, target.WindowTitle, StringComparison.OrdinalIgnoreCase))
                {
                    return best;
                }
            }
        }

        OcrLineHit? around = await _ocr.RecognizeAroundAsync(
                frame, imagePoint,
                request.Settings.OcrRegionWidth, request.Settings.OcrRegionHeight,
                request.Settings.OcrLanguage, ct)
            .ConfigureAwait(false);

        // 连回退区域都只读到窗口标题时，宁可放弃，走结构化兜底，也不要把程序名当按钮名
        if (around is not null && string.Equals(around.Text, target.WindowTitle, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return around;
    }

    private static OcrLineHit? NearestLine(IReadOnlyList<OcrLineHit> lines, PointI imagePoint)
    {
        OcrLineHit? best = null;
        double bestDistance = double.MaxValue;
        foreach (OcrLineHit line in lines)
        {
            PointI center = line.Rect.Center;
            double dx = center.X - imagePoint.X;
            double dy = center.Y - imagePoint.Y;
            double distance = (dx * dx) + (dy * dy);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = line;
            }
        }

        return best;
    }

    private static string Shorten(string value, int maxLength = 40)
    {
        string trimmed = value.Trim().ReplaceLineEndings(" ");
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        return string.Concat(trimmed.AsSpan(0, maxLength - 1), "…");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _uia.Dispose();
    }
}
