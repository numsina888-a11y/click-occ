using ClickDoc.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace ClickDoc.Capture.Hooks;

/// <summary>
/// 钩子存活看门狗。
///
/// Windows 没有"查询某个低级钩子是否仍在链上"的 API：一旦回调超过
/// LowLevelHooksTimeout(默认 300ms)，系统会静默摘钩且不通知任何人。
/// 因此周期性**幂等重注册**是唯一可靠手段。
/// </summary>
public sealed class HookWatchdog : IDisposable
{
    /// <summary>重注册周期。60s 在"及时恢复"与"打扰系统"之间取平衡。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly LowLevelInputHook _hook;
    private readonly ISessionMetrics _metrics;
    private readonly ILogger<HookWatchdog> _logger;
    private Timer? _timer;
    private int _consecutiveFailures;

    public HookWatchdog(LowLevelInputHook hook, ISessionMetrics metrics, ILogger<HookWatchdog> logger)
    {
        _hook = hook ?? throw new ArgumentNullException(nameof(hook));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>连续重注册失败次数，诊断页展示。</summary>
    public int ConsecutiveFailures => _consecutiveFailures;

    public void Start()
    {
        _timer?.Dispose();
        _timer = new Timer(OnTick, null, Interval, Interval);
        _logger.LogInformation("钩子看门狗已启动，周期 {Seconds}s", Interval.TotalSeconds);
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        _consecutiveFailures = 0;
    }

    private void OnTick(object? state)
    {
        try
        {
            bool alive = _hook.IsAlive();
            _metrics.RecordHookHeartbeat(alive);
            _metrics.RecordHookCallback(_hook.LastCallbackUtc);

            if (!alive)
            {
                _consecutiveFailures++;
                _logger.LogWarning("检测到钩子句柄失效（连续 {N} 次），请求重注册", _consecutiveFailures);
            }
            else
            {
                _consecutiveFailures = 0;
            }

            // 幂等：无论是否失效都请求一次重注册（先摘后挂），覆盖"句柄有效但已被摘链"的情形
            _hook.RequestReattach();
        }
        catch (Exception ex)
        {
            _consecutiveFailures++;
            _logger.LogError(ex, "钩子看门狗执行异常");
        }
    }

    public void Dispose() => Stop();
}
