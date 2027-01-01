using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows.Threading;
using LogViewer.Core.Tailing;

namespace LogViewer.App.Services;

/// <summary>
/// Bridges a background-thread <see cref="ITailSource"/> to the UI thread: queues incoming line
/// batches and reset notifications, then drains them on a single throttled dispatcher tick instead
/// of reacting to every event individually. This is what keeps the UI thread responsive at &gt;100
/// lines/sec — at most one consolidated update per tick, in arrival order.
/// <para><typeparamref name="TLine"/> is whatever the producer attaches per line — e.g. a document pairs each
/// <see cref="TailLine"/> with work it already did on the reader thread (see <see cref="UiDispatcherLineSink"/>
/// for the plain variant).</para>
/// </summary>
public class UiDispatcherLineSink<TLine> : IDisposable
{
    private readonly record struct QueueItem(IReadOnlyList<TLine>? Lines, TailResetReason? Reset, string? SwitchedFilePath);

    private readonly ConcurrentQueue<QueueItem> _queue = new();
    private readonly DispatcherTimer _timer;

    public event Action<IReadOnlyList<TLine>>? LinesFlushed;
    public event Action<TailResetReason, string?>? ResetFlushed;

    /// <summary>Wall-clock time the most recent non-empty <see cref="Flush"/> held the UI thread, in ms.</summary>
    public double LastFlushMilliseconds { get; private set; }

    /// <summary>Exponential moving average of <see cref="LastFlushMilliseconds"/> (α = 0.3) — the number
    /// shown in the performance status bar, steadier than the raw per-tick value.</summary>
    public double AverageFlushMilliseconds { get; private set; }

    public UiDispatcherLineSink(TimeSpan interval)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
        _timer.Tick += (_, _) => Flush();
        _timer.Start();
    }

    /// <summary>Whether everything enqueued has been delivered.</summary>
    public bool IsEmpty => _queue.IsEmpty;

    public void EnqueueLines(IReadOnlyList<TLine> lines) => _queue.Enqueue(new QueueItem(lines, null, null));

    public void EnqueueReset(TailResetReason reason, string? switchedFilePath) => _queue.Enqueue(new QueueItem(null, reason, switchedFilePath));

    private void Flush()
    {
        if (_queue.IsEmpty)
        {
            return;
        }

        var startedAt = Stopwatch.GetTimestamp();
        List<TLine>? pendingLines = null;
        while (_queue.TryDequeue(out var item))
        {
            if (item.Reset is { } reason)
            {
                FlushPendingLines(ref pendingLines);
                ResetFlushed?.Invoke(reason, item.SwitchedFilePath);
            }
            else if (item.Lines is not null)
            {
                (pendingLines ??= new List<TLine>()).AddRange(item.Lines);
            }
        }

        FlushPendingLines(ref pendingLines);

        LastFlushMilliseconds = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        AverageFlushMilliseconds = AverageFlushMilliseconds == 0
            ? LastFlushMilliseconds
            : (0.3 * LastFlushMilliseconds) + (0.7 * AverageFlushMilliseconds);
    }

    private void FlushPendingLines(ref List<TLine>? pendingLines)
    {
        if (pendingLines is { Count: > 0 })
        {
            LinesFlushed?.Invoke(pendingLines);
        }

        pendingLines = null;
    }

    public void Dispose() => _timer.Stop();
}

/// <summary><see cref="UiDispatcherLineSink{TLine}"/> for plain <see cref="TailLine"/>s.</summary>
public sealed class UiDispatcherLineSink(TimeSpan interval) : UiDispatcherLineSink<TailLine>(interval);
