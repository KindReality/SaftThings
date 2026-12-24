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
    Action<ExperienceRequest, Exception>? playbackFailed = null,
    Func<ExperienceRequest, string, bool, CancellationToken, Task>? liveVideoVisibility = null) : IAsyncDisposable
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
    private static bool IsLive(ExperienceRequest request) => request.Source is "NexusLive" or "NexusLiveAudio";
    private static bool IsLiveAudio(ExperienceRequest request) => request.Source == "NexusLiveAudio";
    private static void ApplyPlayerSettings(Slot slot, ExperienceRequest request) =>
        slot.Player?.Update(request.Loop, request.Mute || IsLive(request) && !slot.Ready, request.VolumePercent);
    internal void Handle(IBackgroundSurface surface, ExperienceRequest request)
    {
        if (_stopping) return;
        if (request.Source == "NexusLive") request = request with { Mute = true };
        if (!_slots.TryGetValue(surface.DisplayName, out var slot)) _slots.Add(surface.DisplayName, slot = new(surface));
        if (slot.Request is not null && slot.Priority > request.EffectivePriority)
        {
            rejected(request, surface.DisplayName, "background", slot.Priority);
            Telemetry.Info("YouTubeCommandSkippedLowerPriority", new { surface.DisplayName, request.Value, Priority = request.EffectivePriority, ActivePriority = slot.Priority }, request.RequestId);
            return;
        }
        if (request.PlaybackRequestId is { } expected && slot.Request?.RequestId != expected) return;
        if (request.IsStop && slot.Request is { IsStop: false } liveRequest && IsLive(liveRequest))
        {
            BeginChange(slot, liveRequest with { Command = "stop", Loop = false, PlaybackRequestId = liveRequest.RequestId });
            return;
        }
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
        if (!request.IsStop && slot.Request is { IsStop: false } current && IsLive(current) == IsLive(request) &&
            IsLiveAudio(current) == IsLiveAudio(request) &&
            YouTubeVideo.Parse(current.Value).Id == YouTubeVideo.Parse(request.Value).Id)
        {
            var loop = current.Loop || request.Loop;
            slot.Request = current with { Loop = loop, Mute = request.Mute, Volume = request.Volume };
            slot.LastPlay = slot.Request;
            ApplyPlayerSettings(slot, slot.Request);
            if (request.EffectivePriority > slot.Priority) slot.Priority = request.EffectivePriority;
            Telemetry.Info("YouTubePlaybackAlreadyRequested", new { surface.DisplayName, request.Value, Loop = loop, PlaybackContinues = true }, request.RequestId);
            return;
        }
        BeginChange(slot, request);
    }
    private void BeginChange(Slot slot, ExperienceRequest request, Exception? playbackError = null)
    {
        slot.Change?.Cancel();
        slot.Change = CancellationTokenSource.CreateLinkedTokenSource(_tasks.Token);
        var change = slot.Change;
        slot.Request = request; slot.Priority = request.EffectivePriority;
        slot.Ready = false; slot.Paused = false;
        if (!request.IsStop) slot.LastPlay = request;
        _tasks.Run(_ => ChangeAsync(slot, request, change, playbackError), "Change YouTube background");
    }
    private async Task ChangeAsync(Slot slot, ExperienceRequest request, CancellationTokenSource change, Exception? playbackError)
    {
        var token = change.Token;
        var acquired = false;
        var live = IsLive(request);
        try
        {
            await slot.Gate.WaitAsync(token); acquired = true;
            var settings = options();
            Telemetry.SetRequestContext(request.RequestId, request.LogContext());
            // The Spotify visualization remains visible while a Live watch page loads.
            if (live) await slot.Surface.FadeAsync(false, 0, token);
            else
            {
                Telemetry.Info("BackgroundSourceFadeOut", new { slot.Surface.DisplayName, request.Value, Seconds = settings.TransitionOutSeconds }, request.RequestId);
                await slot.Surface.FadeAsync(true, settings.TransitionOutSeconds, token);
                Telemetry.Info("BackgroundSourceCovered", new { slot.Surface.DisplayName }, request.RequestId);
            }
            token.ThrowIfCancellationRequested();
            if (request.IsStop && live && liveVideoVisibility is not null)
                await liveVideoVisibility(request, slot.Surface.DisplayName, false, token);
            await DisposePlayerAsync(slot);
            slot.Ready = false;
            if (request.IsStop)
            {
                if (!live) await RestoreBackgroundAsync(slot, request, token, settings.TransitionInSeconds);
                token.ThrowIfCancellationRequested();
                if (ReferenceEquals(slot.Change, change)) slot.Request = null;
                if (playbackError is not null) ReportFailure(request, slot, playbackError);
                else report(request, slot.Surface.DisplayName, "youtube.stopped");
                return;
            }
            if (!live)
            {
                await prepareMask(slot.Surface.DisplayName, token);
                await suppressVisualization(slot.Surface.DisplayName, true, token);
            }
            token.ThrowIfCancellationRequested();
            Telemetry.Info("YouTubePlayerStarting", new { slot.Surface.DisplayName, request.Value }, request.RequestId);
            slot.Player = createPlayer is not null ? createPlayer(request, settings.YouTube, slot.Surface.DisplayName) :
                live ? new YouTubeWatchPlayer(request, settings.YouTube, slot.Surface.DisplayName) :
                new YouTubePlayer(request, settings.YouTube, slot.Surface.DisplayName);
            ApplyPlayerSettings(slot, slot.Request!);
            slot.Player.SetPaused(slot.Paused);
            slot.Player.SetStandby(_standby || !live && !slot.Surface.Available);
            // The watch player remembers the display bounds here but keeps its
            // own window parked until actual playback has been verified.
            slot.Player.Place(slot.Surface.Bounds, slot.Surface.Handle);
            var readySeconds = live ? Math.Min(request.Source == "NexusLiveAudio" ? 12 : 30, settings.YouTube.ReadyTimeoutSeconds) : settings.YouTube.ReadyTimeoutSeconds;
            await slot.Player.WaitPlayingAsync(token).WaitAsync(TimeSpan.FromSeconds(readySeconds), token);
            token.ThrowIfCancellationRequested();
            if (live)
            {
                await prepareMask(slot.Surface.DisplayName, token);
                slot.Player.Place(slot.Surface.Bounds, slot.Surface.Handle);
                if (liveVideoVisibility is not null) await liveVideoVisibility(request, slot.Surface.DisplayName, true, token);
                else await suppressVisualization(slot.Surface.DisplayName, true, token);
            }
            token.ThrowIfCancellationRequested();
            slot.Player.SetPaused(slot.Paused);
            slot.Player.Place(slot.Surface.Bounds, slot.Surface.Handle);
            if (!live) await slot.Surface.FadeAsync(false, settings.TransitionInSeconds, token);
            token.ThrowIfCancellationRequested();
            slot.Ready = true;
            report(request, slot.Surface.DisplayName, "youtube.playing");
            // Exclusive audio is permitted only after readiness and the visibility
            // transition have both succeeded. Updating mute never seeks or restarts.
            if (live) ApplyPlayerSettings(slot, slot.Request!);
            Telemetry.Info("YouTubePlaybackConfirmed", new { slot.Surface.DisplayName, request.Value, request.Loop, request.Mute, request.Volume, BrowserStatus = slot.Player.Status }, request.RequestId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Telemetry.Error("YouTubePlaybackFailed", ex, new { slot.Surface.DisplayName, request.Value }, request.RequestId);
            if (ReferenceEquals(slot.Change, change))
            {
                if (!live) await DisposePlayerAsync(slot);
                try
                {
                    await RestoreBackgroundAsync(slot, request, token, 0, bounded: true);
                }
                catch (Exception error) { Telemetry.Error("YouTubeBackgroundRecoveryFailed", error, new { slot.Surface.DisplayName }, request.RequestId); }
                await DisposePlayerAsync(slot);
                if (ReferenceEquals(slot.Change, change))
                {
                    slot.Ready = false;
                    slot.Request = null;
                    ReportFailure(request, slot, ex);
                }
            }
        }
        finally
        {
            if (acquired) slot.Gate.Release();
            if (ReferenceEquals(slot.Change, change)) slot.Change = null;
            change.Dispose();
        }
    }
    private async Task RestoreBackgroundAsync(Slot slot, ExperienceRequest request, CancellationToken token, double fadeSeconds, bool bounded = false)
    {
        using var restore = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (bounded) restore.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (IsLive(request) && liveVideoVisibility is not null)
                await liveVideoVisibility(request, slot.Surface.DisplayName, false, restore.Token);
            else await suppressVisualization(slot.Surface.DisplayName, false, restore.Token);
        }
        finally
        {
            // Clear the fade even if restoring a configured source fails.
            if (!token.IsCancellationRequested)
            {
                using var reveal = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (bounded) reveal.CancelAfter(TimeSpan.FromSeconds(3));
                await slot.Surface.FadeAsync(false, fadeSeconds, reveal.Token);
            }
        }
    }
    private static async Task DisposePlayerAsync(Slot slot)
    {
        if (slot.Player is not { } player) return;
        slot.Player = null;
        try { await player.DisposeAsync(); }
        catch (Exception ex) { Telemetry.Error("YouTubeBrowserCloseFailed", ex, new { slot.Surface.DisplayName }); }
    }
    private void ReportFailure(ExperienceRequest request, Slot slot, Exception error)
    {
        playbackFailed?.Invoke(request, error);
        report(request, slot.Surface.DisplayName, "youtube.failed");
    }
    internal bool Owns(string display, string requestId)
        => _slots.TryGetValue(display, out var slot) && slot.Request?.RequestId == requestId;
    internal (string Status, double? Position, double? Duration)? LivePlayback(string display, string requestId)
    {
        if (!_slots.TryGetValue(display, out var slot) || slot.Request?.RequestId != requestId) return null;
        if (slot.Request.IsStop) return ("Ended", slot.Player?.PositionSeconds, slot.Player?.DurationSeconds);
        return slot.Player is { } player ? (player.Status, player.PositionSeconds, player.DurationSeconds) : null;
    }
    internal bool Active(string display) => _slots.TryGetValue(display, out var slot) && slot.Request is not null;
    internal async Task ReleaseAsync(string display, CancellationToken cancellation, string? expectedRequest = null)
    {
        if (!_slots.TryGetValue(display, out var slot)) return;
        if (expectedRequest is not null && slot.Request?.RequestId != expectedRequest) return;
        slot.Change?.Cancel(); slot.Change = null; slot.Request = null; slot.Ready = false;
        await slot.Gate.WaitAsync(cancellation);
        try
        {
            // A newer command arriving during cleanup owns the next source change.
            if (slot.Change is not null || slot.Request is not null) return;
            await DisposePlayerAsync(slot);
        }
        finally { slot.Gate.Release(); }
    }
    internal void Refresh()
    {
        if (_stopping) return;
        foreach (var slot in _slots.Values.ToArray())
        {
            var pendingLive = slot.Request is { } active && IsLive(active) && !slot.Ready;
            slot.Player?.SetStandby(_standby || !pendingLive && !slot.Surface.Available);
            if (_standby || !slot.Surface.Available && !pendingLive) continue;
            if (!pendingLive) slot.Player?.Place(slot.Surface.Bounds, slot.Surface.Handle);
            if (slot.Change is null && slot.Ready && slot.Request is { } request && slot.Player is { } player &&
                (player.HasExited || player.Status.StartsWith("YouTube error", StringComparison.Ordinal) ||
                    player.Status.StartsWith("Failed", StringComparison.Ordinal) || player.Status == "Ended" && !request.Loop))
            {
                var error = player.Status == "Ended" ? null : player.Failure ?? new InvalidOperationException(player.Status);
                BeginChange(slot, request with { Command = "stop", Loop = false, PlaybackRequestId = request.RequestId }, error);
            }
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
