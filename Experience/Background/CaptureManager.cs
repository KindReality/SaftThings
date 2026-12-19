using System.Drawing;
using PhotoBooth.Diagnostics;
using Forms = System.Windows.Forms;

namespace Experience;

internal sealed record CaptureHealth(string Display, string State, long Frames, DateTimeOffset? LastProgressUtc);
internal sealed class CaptureManager(Func<CaptureOptions, string, ICapturePlayer>? create = null) : IAsyncDisposable
{
    private sealed class Slot
    {
        internal ICapturePlayer? Player;
        internal CaptureOptions? Applied;
        internal DateTimeOffset Started, RetryAt;
        internal Task? Stopping;
        internal int Failures;
        internal bool Confirmed;
    }
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _suppressed = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncTaskScope _tasks = new("Capture backgrounds");
    private bool _standby, _disposed;
    private CaptureHealth[] _health = [];
    internal CaptureHealth[] Snapshot => Volatile.Read(ref _health);
    internal bool Ready(string display) => _slots.TryGetValue(display, out var slot) && slot.Player?.Frames > 0 && slot.Player.Status == "Playing";
    internal async Task SuppressAsync(string display, bool suppressed)
    {
        if (!suppressed) { _suppressed.Remove(display); return; }
        _suppressed.Add(display);
        if (_slots.TryGetValue(display, out var slot)) { Stop(slot); if (slot.Stopping is { } stopping) await stopping; }
    }
    internal void SetStandby(bool standby)
    {
        _standby = standby;
        if (standby) foreach (var slot in _slots.Values) Stop(slot);
    }
    internal void Refresh(ExperienceOptions options, IEnumerable<MainWindow> windows) => Refresh(options.Capture,
        windows.Where(w => w.Visible && w.State is not (RendererState.Failed or RendererState.Starting) && options.ScreensFor(w.DisplayName).Any(s => s.IsCapture))
            .Select(w => (w.DisplayName, ((IBackgroundSurface)w).Bounds, w.Handle)));
    internal void Refresh(CaptureOptions options, IEnumerable<(string Display, Rectangle Bounds, nint Handle)> outputs)
    {
        if (_disposed) return;
        var desired = _standby ? [] : outputs.Where(w => !_suppressed.Contains(w.Display)).ToArray();
        foreach (var pair in _slots)
            if (!desired.Any(w => w.Display.Equals(pair.Key, StringComparison.OrdinalIgnoreCase))) Stop(pair.Value);
        foreach (var output in desired)
        {
            if (!_slots.TryGetValue(output.Display, out var slot)) _slots.Add(output.Display, slot = new());
            if (slot.Stopping is { IsCompleted: false } || DateTimeOffset.UtcNow < slot.RetryAt) continue;
            slot.Stopping = null;
            try
            {
                if (slot.Player is not null && slot.Applied is { } applied &&
                    (applied.VideoDeviceName != options.VideoDeviceName || applied.AudioDeviceName != options.AudioDeviceName || applied.ExecutablePath != options.ExecutablePath))
                { Stop(slot); continue; }
                if (slot.Player is null)
                {
                    slot.Player = (create ?? ((o, d) => new CapturePlayer(o, d)))(options, output.Display);
                    slot.Applied = options; slot.Started = DateTimeOffset.UtcNow; slot.Confirmed = false;
                    Telemetry.Info("CaptureStarting", new { output.Display, options.VideoDeviceName, options.Mute, options.Volume });
                }
                slot.Player.Update(options); slot.Applied = options; slot.Player.Place(output.Bounds, output.Handle);
                if (slot.Player.HasExited) throw new InvalidOperationException("Capture browser exited.");
                if (slot.Player.Status.StartsWith("Capture error", StringComparison.Ordinal) || slot.Player.Status == "Capture disconnected") throw new InvalidOperationException(slot.Player.Status);
                if (slot.Player.Frames == 0 && DateTimeOffset.UtcNow - slot.Started > TimeSpan.FromSeconds(30)) throw new TimeoutException("Capture did not deliver a video frame within 30 seconds.");
                if (slot.Player.Frames > 0 && DateTimeOffset.UtcNow - slot.Player.LastProgressUtc > TimeSpan.FromSeconds(10)) throw new TimeoutException("Capture stopped delivering frames for ten seconds.");
                if (slot.Player.Frames > 0 && !slot.Confirmed)
                { slot.Confirmed = true; Telemetry.Info("CapturePlaybackConfirmed", new { output.Display, options.VideoDeviceName, options.Mute }); }
                if (slot.Confirmed && DateTimeOffset.UtcNow - slot.Started > TimeSpan.FromSeconds(30)) slot.Failures = 0;
            }
            catch (Exception ex)
            {
                slot.RetryAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(30, 5 * Math.Pow(2, Math.Min(slot.Failures++, 3))));
                Telemetry.Error("CapturePlaybackFailed", ex, new { output.Display, options.VideoDeviceName, slot.RetryAt }); Stop(slot);
            }
        }
        Volatile.Write(ref _health, _slots.Select(p => new CaptureHealth(p.Key,
            _standby ? "Standby" : _suppressed.Contains(p.Key) ? "Suppressed" : p.Value.Player?.Status ?? "Stopped",
            p.Value.Player?.Frames ?? 0, p.Value.Player?.Frames > 0 ? p.Value.Player.LastProgressUtc : null)).ToArray());
    }
    private void Stop(Slot slot)
    {
        if (slot.Player is not { } player) return;
        slot.Player = null; slot.Confirmed = false;
        var stopping = player.DisposeAsync().AsTask();
        slot.Stopping = stopping;
        _tasks.Run(_ => stopping, "Close capture browser");
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        foreach (var slot in _slots.Values) Stop(slot);
        await _tasks.DisposeAsync(); _slots.Clear(); Volatile.Write(ref _health, []);
    }
}
