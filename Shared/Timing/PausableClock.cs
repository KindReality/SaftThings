using System.Diagnostics;

namespace PhotoBooth.Timing;

// Monotonic application time excludes standby. Wall-clock/network expiry stays independent.
internal sealed class PausableClock
{
    private readonly object _gate = new();
    private long _pausedAt, _excluded;
    private bool _paused;
    private TaskCompletionSource _changed = NewSignal();
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal event Action? Changed;
    internal bool IsPaused { get { lock (_gate) return _paused; } }
    internal long Timestamp { get { lock (_gate) return (_paused ? _pausedAt : Stopwatch.GetTimestamp()) - _excluded; } }
    internal double ElapsedMilliseconds(long since) => (Timestamp - since) * 1000d / Stopwatch.Frequency;
    internal void SetPaused(bool paused)
    {
        TaskCompletionSource signal;
        lock (_gate)
        {
            if (_paused == paused) return;
            var now = Stopwatch.GetTimestamp();
            if (paused) _pausedAt = now;
            else _excluded += now - _pausedAt;
            _paused = paused; signal = _changed; _changed = NewSignal();
        }
        signal.TrySetResult(); Changed?.Invoke();
    }
    internal Task WaitAsync(CancellationToken token) => UntilAsync(long.MinValue, token);
    internal Task DelayAsync(double milliseconds, CancellationToken token) => UntilAsync(Timestamp + (long)(milliseconds * Stopwatch.Frequency / 1000), token);
    internal async Task UntilAsync(long at, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task changed; bool paused; long now;
            lock (_gate) { changed = _changed.Task; paused = _paused; now = (_paused ? _pausedAt : Stopwatch.GetTimestamp()) - _excluded; }
            if (!paused && at <= now) return;
            if (paused) await changed.WaitAsync(token).ConfigureAwait(false);
            else
            {
                var delay = TimeSpan.FromSeconds(Math.Min(86400, (at - now) / (double)Stopwatch.Frequency));
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                var timer = Task.Delay(delay, wait.Token);
                await Task.WhenAny(changed, timer).WaitAsync(token).ConfigureAwait(false);
                wait.Cancel();
            }
        }
    }
}
