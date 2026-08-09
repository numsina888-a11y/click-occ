using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;

namespace ClickDoc.Core.Diagnostics;

/// <summary>
/// 本地埋点。所有数据只留在内存 + 本地日志，绝不上报 —— 本软件无任何网络请求。
/// 线程安全：录制管线与 UI 会并发访问。
/// </summary>
public sealed class SessionMetrics : ISessionMetrics
{
    private readonly object _gate = new();

    private int _total;
    private int _uia;
    private int _ocr;
    private int _fallback;
    private int _manual;
    private long _sumMs;
    private long _maxMs;
    private int _heartbeatOk;
    private int _heartbeatFailed;
    private DateTimeOffset? _lastCallbackUtc;
    private int _exportOk;
    private int _exportFailed;
    private readonly Dictionary<string, int> _exportByFormat = new(StringComparer.Ordinal);

    /// <summary>可选的日志回调（由 App 层接 Serilog），Core 本身不依赖任何日志库。</summary>
    public Action<string>? LogSink { get; set; }

    public void RecordResolution(ResolvedBy by, long elapsedMs)
    {
        lock (_gate)
        {
            _total++;
            _sumMs += elapsedMs;
            if (elapsedMs > _maxMs)
            {
                _maxMs = elapsedMs;
            }

            switch (by)
            {
                case ResolvedBy.Uia:
                    _uia++;
                    break;
                case ResolvedBy.Ocr:
                    _ocr++;
                    break;
                case ResolvedBy.Fallback:
                    _fallback++;
                    break;
                case ResolvedBy.Manual:
                default:
                    _manual++;
                    break;
            }
        }

        LogSink?.Invoke($"resolution by={by} elapsedMs={elapsedMs}");
    }

    public void RecordHookHeartbeat(bool alive)
    {
        lock (_gate)
        {
            if (alive)
            {
                _heartbeatOk++;
            }
            else
            {
                _heartbeatFailed++;
            }
        }

        if (!alive)
        {
            LogSink?.Invoke("hook heartbeat failed -> reattach");
        }
    }

    public void RecordHookCallback(DateTimeOffset utc)
    {
        lock (_gate)
        {
            _lastCallbackUtc = utc;
        }
    }

    public void RecordExport(ExportFormat format, bool ok, long elapsedMs)
    {
        lock (_gate)
        {
            if (ok)
            {
                _exportOk++;
            }
            else
            {
                _exportFailed++;
            }

            string key = format.ToString();
            _exportByFormat[key] = _exportByFormat.TryGetValue(key, out int n) ? n + 1 : 1;
        }

        LogSink?.Invoke($"export format={format} ok={ok} elapsedMs={elapsedMs}");
    }

    public DiagnosticsSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new DiagnosticsSnapshot
            {
                TotalResolutions = _total,
                UiaHits = _uia,
                OcrHits = _ocr,
                FallbackHits = _fallback,
                ManualHits = _manual,
                AvgResolutionMs = _total == 0 ? 0d : _sumMs / (double)_total,
                MaxResolutionMs = _maxMs,
                HookHeartbeatOk = _heartbeatOk,
                HookHeartbeatFailed = _heartbeatFailed,
                LastHookCallbackUtc = _lastCallbackUtc,
                ExportSuccess = _exportOk,
                ExportFailed = _exportFailed,
                ExportByFormat = new Dictionary<string, int>(_exportByFormat, StringComparer.Ordinal),
            };
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _total = 0;
            _uia = 0;
            _ocr = 0;
            _fallback = 0;
            _manual = 0;
            _sumMs = 0;
            _maxMs = 0;
            _heartbeatOk = 0;
            _heartbeatFailed = 0;
            _lastCallbackUtc = null;
            _exportOk = 0;
            _exportFailed = 0;
            _exportByFormat.Clear();
        }
    }
}
