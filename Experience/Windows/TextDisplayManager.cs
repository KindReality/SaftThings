using System.Diagnostics;
using System.Drawing;
using System.Windows.Threading;
using PhotoBooth.Diagnostics;
using PhotoBooth.Networking;
using Forms = System.Windows.Forms;

namespace Experience;

// Owned by DisplayManager's dispatcher. A text sequence owns only its display's card.
internal sealed class TextDisplayManager(Dispatcher dispatcher) : IDisposable
{
    private sealed class Slot(TextDisplayWindow window)
    {
        public TextDisplayWindow Window { get; } = window;
        public Run? Active;
    }

    private sealed class Run(TextDisplayEvent request, CommandPriority priority,
        Func<CancellationToken, Task<string?>>? currentSpotifyTrack)
    {
        public TextDisplayEvent Request { get; } = request;
        public CommandPriority Priority { get; } = priority;
        public Func<CancellationToken, Task<string?>>? CurrentSpotifyTrack { get; } = currentSpotifyTrack;
        public CancellationTokenSource Cancellation { get; } = new();
    }

    private static readonly TimeSpan TrackPollInterval = TimeSpan.FromSeconds(1);
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal bool Show(string display, Rectangle bounds, TextDisplayEvent request, CommandPriority priority,
        Func<CancellationToken, Task<string?>>? currentSpotifyTrack = null)
    {
        dispatcher.VerifyAccess();
        if (_disposed || bounds.IsEmpty || (request.TrackKey is not null && currentSpotifyTrack is null)) return false;
        if (!_slots.TryGetValue(display, out var slot)) _slots[display] = slot = new(new TextDisplayWindow());
        if (slot.Active is { } previous && previous.Priority > priority) return false;

        var old = slot.Active;
        var run = new Run(request, priority, currentSpotifyTrack);
        slot.Active = run;
        old?.Cancellation.Cancel();
        try
        {
            slot.Window.Display(request.Value, bounds);
            var started = Stopwatch.GetTimestamp();
            // Schedule on the dispatcher so every continuation that touches the card
            // has its synchronization context, even when Show was called by a WinForms event.
            _ = dispatcher.InvokeAsync(() => PresentAsync(display, slot, run, started));
            return true;
        }
        catch (Exception ex)
        {
            slot.Active = null;
            slot.Window.Hide();
            run.Cancellation.Dispose();
            Telemetry.Warning("TextDisplayFailed", new { DisplayName = display, Reason = ex.Message });
            return false;
        }
    }

    internal void Refresh(IReadOnlyList<Forms.Screen> screens)
    {
        foreach (var (display, slot) in _slots.ToArray())
        {
            var screen = screens.FirstOrDefault(item => item.DeviceName.Equals(display, StringComparison.OrdinalIgnoreCase));
            if (screen is null)
            {
                Cancel(slot);
                slot.Window.Dispose();
                _slots.Remove(display);
            }
            else if (slot.Active is not null)
            {
                try { slot.Window.Place(screen.Bounds); }
                catch (Exception ex)
                {
                    Cancel(slot);
                    Telemetry.Warning("TextDisplayFailed", new { DisplayName = display, Reason = ex.Message });
                }
            }
        }
    }

    internal void CancelAll()
    {
        foreach (var slot in _slots.Values) Cancel(slot);
    }

    private static void Cancel(Slot slot)
    {
        var run = slot.Active;
        slot.Active = null;
        run?.Cancellation.Cancel();
        slot.Window.Hide();
    }

    private static async Task PresentAsync(string display, Slot slot, Run run, long started)
    {
        var token = run.Cancellation.Token;
        try
        {
            if (!await WaitPhaseAsync(run, started, run.Request.DurationSeconds, token) || run.Request.FollowUp is not { } followUp)
                return;
            token.ThrowIfCancellationRequested();
            if (run.Request.TrackKey is not null)
            {
                slot.Window.Hide();
                if (!await TrackMatchesAsync(run, TrackPollInterval, token)) return;
            }
            token.ThrowIfCancellationRequested();
            slot.Window.Display(followUp.Value, slot.Window.DisplayBounds);
            await WaitPhaseAsync(run, Stopwatch.GetTimestamp(), followUp.DurationSeconds, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Telemetry.Warning("TextDisplayFailed", new { DisplayName = display, Reason = ex.Message });
        }
        finally
        {
            if (ReferenceEquals(slot.Active, run))
            {
                slot.Active = null;
                slot.Window.Hide();
            }
            run.Cancellation.Dispose();
        }
    }

    private static async Task<bool> WaitPhaseAsync(Run run, long started, double seconds, CancellationToken token)
    {
        var duration = TimeSpan.FromSeconds(seconds);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = duration - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return true;
            if (run.Request.TrackKey is null || remaining <= TrackPollInterval)
            {
                await Task.Delay(remaining, token);
                return true;
            }
            await Task.Delay(TrackPollInterval, token);
            remaining = duration - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return true;
            if (!await TrackMatchesAsync(run, remaining < TrackPollInterval ? remaining : TrackPollInterval, token)) return false;
        }
    }

    private static async Task<bool> TrackMatchesAsync(Run run, TimeSpan timeout, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            var current = await run.CurrentSpotifyTrack!(deadline.Token).WaitAsync(deadline.Token);
            return string.Equals(current, run.Request.TrackKey, StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAll();
        foreach (var slot in _slots.Values) slot.Window.Dispose();
        _slots.Clear();
    }
}
