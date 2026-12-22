using System.Drawing;
using PhotoBooth.Diagnostics;
using PhotoBooth.Networking;

namespace Experience;

internal interface IBackgroundSurface
{
    string DisplayName { get; }
    Rectangle Bounds { get; }
    nint Handle { get; }
    bool Available { get; }
    Task FadeAsync(bool fadeOut, double seconds, CancellationToken cancellation);
}

// Dispatcher-owned source changes. New requests cancel queued/ongoing changes;
// each display serializes its browser lifetime and never reveals an unready source.
internal sealed class YouTubeManager(
    Func<ExperienceOptions> options,
    Func<string, CancellationToken, Task> prepareMask,
    Func<string, bool, CancellationToken, Task> suppressVisualization,
    Action<ExperienceRequest, string, string> report,
    Action<ExperienceRequest, string, string, CommandPriority> rejected,
    Func<ExperienceRequest, YouTubeOptions, string, IYouTubePlayer>? createPlayer = null,
    Action<ExperienceRequest, Exception>? playbackFailed = null) : IAsyncDisposable
{
    private sealed class Slot(IBackgroundSurface surface)
    {
        internal readonly IBackgroundSurface Surface = surface;
        internal readonly SemaphoreSlim Gate = new(1);
        internal CancellationTokenSource? Change;
        internal ExperienceRequest? Request;
        internal ExperienceRequest? LastPlay;
        internal IYouTubePlayer? Player;
        internal CommandPriority Priority;
        internal bool Ready;
        internal bool Paused;
    }
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncTaskScope _tasks = new("YouTube backgrounds");
    private bool _stopping, _standby;
    internal void Handle(IBackgroundSurface surface, ExperienceRequest request)
    {
        if (_stopping) return;
        if (!_slots.TryGetValue(surface.DisplayName, out var slot)) _slots.Add(surface.DisplayName, slot = new(surface));
        if (slot.Request is not null && slot.Priority > request.EffectivePriority)
        {
            rejected(request, surface.DisplayName, "background", slot.Priority);
            Telemetry.Info("YouTubeCommandSkippedLowerPriority", new { surface.DisplayName, request.Value, Priority = request.EffectivePriority, ActivePriority = slot.Priority }, request.RequestId);
            return;
        }
        if (request.PlaybackRequestId is { } expected && slot.Request?.RequestId != expected) return;
        var action = request.Command?.ToLowerInvariant() ?? "play";
        if (action is "pause" or "resume" or "restart")
        {
            if (slot.Request is null || slot.Request.IsStop)
            {
                if (action == "restart" && slot.LastPlay is { } last)
                {
                    BeginChange(slot, last with { Command = "play", Source = request.Source, RequestId = request.RequestId,
                        Context = request.Context, Chain = request.Chain, CorrelationId = request.CorrelationId, Priority = request.Priority });
                    return;
                }
                Telemetry.Warning("YouTubeControlIgnored", new { surface.DisplayName, Command = action, Reason = "No active YouTube playback" }, request.RequestId);
                return;
            }
            slot.Paused = action == "pause";
            // A pending source will start at zero and pick up the desired pause state.
            // Never send these controls to an older browser still being faded out.
            if (slot.Change is null || slot.Ready)
            {
                if (action == "restart") slot.Player?.Restart();
                else slot.Player?.SetPaused(slot.Paused);
            }
            Telemetry.Info("YouTubePlaybackControlRequested", new { surface.DisplayName, Command = action, PlaybackRequestId = slot.Request.RequestId }, request.RequestId);
            report(request, surface.DisplayName, "youtube." + action + "Requested");
            return;
        }
        if (!request.IsStop && slot.Request is { IsStop: false } current && YouTubeVideo.Parse(current.Value).Id == YouTubeVideo.Parse(request.Value).Id)
        {
            var loop = current.Loop || request.Loop;
            slot.Request = current with { Loop = loop, Mute = request.Mute, Volume = request.Volume };
            slot.LastPlay = slot.Request;
            slot.Player?.Update(loop, request.Mute, request.VolumePercent);
            if (request.EffectivePriority > slot.Priority) slot.Priority = request.EffectivePriority;
            Telemetry.Info("YouTubePlaybackAlreadyRequested", new { surface.DisplayName, request.Value, Loop = loop, PlaybackContinues = true }, request.RequestId);
            return;
        }
        BeginChange(slot, request);
    }
    private void BeginChange(Slot slot, ExperienceRequest request)
    {
        slot.Change?.Cancel();
        slot.Change = CancellationTokenSource.CreateLinkedTokenSource(_tasks.Token);
        var change = slot.Change;
        slot.Request = request; slot.Priority = request.EffectivePriority;
        slot.Ready = false; slot.Paused = false;
        if (!request.IsStop) slot.LastPlay = request;
        _tasks.Run(_ => ChangeAsync(slot, request, change), "Change YouTube background");
    }
    private async Task ChangeAsync(Slot slot, ExperienceRequest request, CancellationTokenSource change)
    {
        var token = change.Token;
        var acquired = false;
        try
        {
            await slot.Gate.WaitAsync(token); acquired = true;
            var settings = options();
            Telemetry.SetRequestContext(request.RequestId, request.LogContext());
            Telemetry.Info("BackgroundSourceFadeOut", new { slot.Surface.DisplayName, request.Value, Seconds = settings.TransitionOutSeconds }, request.RequestId);
            await slot.Surface.FadeAsync(true, settings.TransitionOutSeconds, token);
            token.ThrowIfCancellationRequested();
            Telemetry.Info("BackgroundSourceCovered", new { slot.Surface.DisplayName }, request.RequestId);
            if (slot.Player is not null) { await slot.Player.DisposeAsync(); slot.Player = null; }
            slot.Ready = false;
            if (request.IsStop)
            {
                await suppressVisualization(slot.Surface.DisplayName, false, token);
                await slot.Surface.FadeAsync(false, settings.TransitionInSeconds, token);
                token.ThrowIfCancellationRequested();
                if (ReferenceEquals(slot.Change, change)) slot.Request = null;
                report(request, slot.Surface.DisplayName, "youtube.stopped");
                return;
            }
            await prepareMask(slot.Surface.DisplayName, token);
            await suppressVisualization(slot.Surface.DisplayName, true, token);
            token.ThrowIfCancellationRequested();
            Telemetry.Info("YouTubePlayerStarting", new { slot.Surface.DisplayName, request.Value }, request.RequestId);
            slot.Player = (createPlayer ?? ((r, o, d) => new YouTubePlayer(r, o, d)))(request, settings.YouTube, slot.Surface.DisplayName);
            slot.Player.Update(slot.Request!.Loop, slot.Request.Mute, slot.Request.VolumePercent);
            slot.Player.SetPaused(slot.Paused);
            slot.Player.SetStandby(_standby || !slot.Surface.Available);
            slot.Player.Place(slot.Surface.Bounds, slot.Surface.Handle);
            await slot.Player.WaitPlayingAsync(token).WaitAsync(TimeSpan.FromSeconds(settings.YouTube.ReadyTimeoutSeconds), token);
            token.ThrowIfCancellationRequested();
            slot.Player.SetPaused(slot.Paused);
            slot.Player.Place(slot.Surface.Bounds, slot.Surface.Handle);
            await slot.Surface.FadeAsync(false, settings.TransitionInSeconds, token);
            token.ThrowIfCancellationRequested();
            slot.Ready = true;
            report(request, slot.Surface.DisplayName, "youtube.playing");
            Telemetry.Info("YouTubePlaybackConfirmed", new { slot.Surface.DisplayName, request.Value, request.Loop, request.Mute, request.Volume, BrowserStatus = slot.Player.Status }, request.RequestId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Telemetry.Error("YouTubePlaybackFailed", ex, new { slot.Surface.DisplayName, request.Value }, request.RequestId);
            playbackFailed?.Invoke(request, ex);
            report(request, slot.Surface.DisplayName, "youtube.failed");
            // Keep the background black after an error. A later play, stop or
            // explicit fade-in command can recover without flashing browser setup.
            if (slot.Player is not null) { await slot.Player.DisposeAsync(); slot.Player = null; }
            slot.Ready = false;
            if (ReferenceEquals(slot.Change, change)) slot.Request = null;
        }
        finally
        {
            if (acquired) slot.Gate.Release();
            if (ReferenceEquals(slot.Change, change)) slot.Change = null;
            change.Dispose();
        }
    }
    internal bool Owns(string display, string requestId)
        => _slots.TryGetValue(display, out var slot) && slot.Request?.RequestId == requestId;
    internal (string Status, double? Position)? LivePlayback(string display, string requestId)
    {
        if (!_slots.TryGetValue(display, out var slot) || slot.Request?.RequestId != requestId) return null;
        if (slot.Request.IsStop) return ("Ended", slot.Player is YouTubePlayer ending ? ending.PositionSeconds : null);
        return slot.Player is { } player ? (player.Status, player is YouTubePlayer actual ? actual.PositionSeconds : null) : null;
    }
    internal bool Active(string display) => _slots.TryGetValue(display, out var slot) && slot.Request is not null;
    internal async Task ReleaseAsync(string display, CancellationToken cancellation)
    {
        if (!_slots.TryGetValue(display, out var slot)) return;
        slot.Change?.Cancel(); slot.Change = null; slot.Request = null; slot.Ready = false;
        await slot.Gate.WaitAsync(cancellation);
        try
        {
            // A newer command arriving during cleanup owns the next source change.
            if (slot.Change is not null || slot.Request is not null) return;
            if (slot.Player is { } player) { slot.Player = null; await player.DisposeAsync(); }
        }
        finally { slot.Gate.Release(); }
    }
    internal void Refresh()
    {
        if (_stopping) return;
        foreach (var slot in _slots.Values.ToArray())
        {
            slot.Player?.SetStandby(_standby || !slot.Surface.Available);
            if (_standby || !slot.Surface.Available) continue;
            slot.Player?.Place(slot.Surface.Bounds, slot.Surface.Handle);
            if (slot.Change is null && slot.Ready && slot.Request is { } request && slot.Player is { } player &&
                (player.HasExited || player.Status == "Ended" && !request.Loop))
                Handle(slot.Surface, request with { Command = "stop", Loop = false, PlaybackRequestId = request.RequestId });
        }
    }
    internal void SetStandby(bool standby)
    {
        _standby = standby;
        foreach (var slot in _slots.Values) slot.Player?.SetStandby(standby);
    }
    public async ValueTask DisposeAsync()
    {
        if (_stopping) return; _stopping = true; _tasks.Cancel();
        await _tasks.DisposeAsync();
        foreach (var slot in _slots.Values)
        {
            if (slot.Player is not null) await slot.Player.DisposeAsync();
            slot.Gate.Dispose();
        }
        _slots.Clear();
    }
}
