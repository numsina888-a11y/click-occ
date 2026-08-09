using ClickDoc.Core.Abstractions;
using ClickDoc.Core.Models;

namespace ClickDoc.Capture.Screen;

/// <summary>
/// 定长滚动帧缓存，用于"点击前帧"。
///
/// 场景：点下鼠标后菜单已经弹出/页面已经跳走，这时截的图不再是用户"点之前看到的样子"。
/// 于是后台以约 60ms 的节奏滚动缓存 5 帧（≈300ms），落步骤时按时间戳取最近的一帧作为 pre 图，
/// 编辑器里用户可以在 post / pre 之间一键切换（<see cref="ScreenshotRef.UseFrame"/>）。
/// </summary>
public sealed class FrameRingBuffer
{
    private readonly object _gate = new();
    private CapturedFrame?[] _slots;
    private int _next;
    private int _count;

    public FrameRingBuffer(int capacity = 5)
    {
        Capacity = Math.Clamp(capacity, 1, 60);
        _slots = new CapturedFrame?[Capacity];
    }

    public int Capacity { get; private set; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>调整容量（会清空已有缓存）。</summary>
    public void Resize(int capacity)
    {
        int normalized = Math.Clamp(capacity, 1, 60);
        lock (_gate)
        {
            if (normalized == Capacity)
            {
                return;
            }

            Capacity = normalized;
            _slots = new CapturedFrame?[Capacity];
            _next = 0;
            _count = 0;
        }
    }

    public void Add(CapturedFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_gate)
        {
            _slots[_next] = frame;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }
    }

    /// <summary>
    /// 取时间戳最接近 <paramref name="timestampMs"/> 且**不晚于**它的一帧。
    /// 全部帧都晚于该时刻时返回最早的一帧；缓存为空返回 null。
    /// </summary>
    public CapturedFrame? Nearest(long timestampMs)
    {
        lock (_gate)
        {
            CapturedFrame? best = null;
            long bestDelta = long.MaxValue;
            CapturedFrame? earliest = null;

            foreach (CapturedFrame? frame in _slots)
            {
                if (frame is null)
                {
                    continue;
                }

                if (earliest is null || frame.TimestampMs < earliest.TimestampMs)
                {
                    earliest = frame;
                }

                if (frame.TimestampMs > timestampMs)
                {
                    continue;
                }

                long delta = timestampMs - frame.TimestampMs;
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    best = frame;
                }
            }

            return best ?? earliest;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_slots, 0, _slots.Length);
            _next = 0;
            _count = 0;
        }
    }
}

/// <summary>
/// 前帧录制器：按固定节奏调用捕获委托，把结果塞进 <see cref="FrameRingBuffer"/>。
///
/// 两个截图实现（WGC / GDI）共用这套滚动逻辑，避免重复实现。
/// 采集是"尽力而为"的：单次失败只记为跳过，绝不抛出到调用方，
/// 因为前帧缓存失效最多是少一张 pre 图，不能影响主录制链路。
/// </summary>
public sealed class PreFrameRecorder : IDisposable
{
    private readonly FrameRingBuffer _buffer;
    private readonly Func<CancellationToken, Task<CapturedFrame?>> _captureAsync;
    private readonly int _intervalMs;

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _disposed;

    public PreFrameRecorder(
        FrameRingBuffer buffer,
        Func<CancellationToken, Task<CapturedFrame?>> captureAsync,
        int intervalMs = 60)
    {
        _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
        _captureAsync = captureAsync ?? throw new ArgumentNullException(nameof(captureAsync));
        _intervalMs = Math.Clamp(intervalMs, 20, 1000);
    }

    public bool IsRunning => _loop is { IsCompleted: false };

    public void Start(int bufferSize)
    {
        if (_disposed || IsRunning)
        {
            return;
        }

        _buffer.Resize(bufferSize);
        _buffer.Clear();
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Stop()
    {
        CancellationTokenSource? cts = _cts;
        _cts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // 取消导致的异常无需处理
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cts.Dispose();
            _loop = null;
            _buffer.Clear();
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_intervalMs));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    return;
                }

                CapturedFrame? frame = await _captureAsync(ct).ConfigureAwait(false);
                if (frame is { IsEmpty: false })
                {
                    _buffer.Add(frame);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception)
            {
                // 前帧采集永远不许影响主链路，失败即跳过本轮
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
        Stop();
    }
}
