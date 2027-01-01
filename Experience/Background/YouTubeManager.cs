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
    bool Connected => Available;
    Task FadeAsync(bool fadeOut, double seconds, CancellationToken cancellation);
    Task FadePresentationAsync(bool fadeOut, double seconds, CancellationToken cancellation) => FadeAsync(fadeOut, seconds, cancellation);
    void ClearPresentationFade() { }
}

// Dispatcher-owned source changes. New requests cancel queued/ongoing changes;
// each display serializes its browser lifetime and never reveals an unready source.
internal sealed class YouTubeManager(
    Func<ExperienceOptions> options,
    Action<string, bool> setMask,
    Func<string, bool, CancellationToken, Task> suppressVisualization,
    Action<ExperienceRequest, string, string> report,
    Action<ExperienceRequest, string, string, CommandPriority> rejected,
    Func<ExperienceRequest, YouTubeOptions, string, bool, IYouTubePlayer>? createPlayer = null,
    Action<ExperienceRequest, Exception>? playbackFailed = null,
    Func<ExperienceRequest, string, bool, bool, CancellationToken, Task>? liveVideoVisibility = null,
    Func<ExperienceRequest, string, bool, CancellationToken, Task>? beforeReveal = null,
    Func<ExperienceRequest, string, CancellationToken, Task>? restorePlaybackView = null) : IAsyncDisposable
{
    private sealed class Slot(IBackgroundSurface surface)
    {
        internal readonly IBackgroundSurface Surface = surface;
        internal readonly SemaphoreSlim Gate = new(1);
        internal CancellationTokenSource? Change;
        internal ExperienceRequest? Request;
        internal ExperienceRequest? LastPlay;
        internal IYouTubePlayer? Player;
        internal IYouTubePlayer? Staged;
        internal ExperienceRequest? Presented;
        internal bool PresentedPaused;
        internal bool WatchPage;
        internal int BrowserBank;
        internal bool Covered;
        internal bool Mask;
        internal bool Suppressed;
        internal CommandPriority Priority;
        internal bool Ready;
        internal bool Paused;
    }
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _blockedLiveEmbeds = new(StringComparer.Ordinal);
    private readonly AsyncTaskScope _tasks = new("YouTube backgrounds");
    private bool _stopping, _standby;
    private static bool IsLive(ExperienceRequest request) => request.Source is "NexusLive" or "NexusLiveAudio";
    private static void ApplyPlayerSettings(Slot slot, ExperienceRequest request) =>
        slot.Player?.Update(request.Loop, request.Mute || request.Source == "NexusLive", request.VolumePercent);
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
        if (request.IsStop && slot.Request is { IsStop: false } playingRequest)
        {
            BeginChange(slot, request with { Value = playingRequest.Value, Source = playingRequest.Source, PlaybackRequestId = playingRequest.RequestId });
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
                        Context = request.Context, Chain = request.Chain, CorrelationId = request.CorrelationId, Priority = request.Priority,
                        StartPositionMs = null });
                    return;
                }
                Telemetry.Warning("YouTubeControlIgnored", new { surface.DisplayName, Command = action, Reason = "No active YouTube playback" }, request.RequestId);
                return;
            }
            slot.Paused = action == "pause";
            // A pending source starts at its requested position and picks up the desired pause state.
            // Never send these controls to an older browser still being faded out.
            if (slot.Change is null || slot.Ready)
            {
                slot.PresentedPaused = slot.Paused;
                if (action == "restart") slot.Player?.Restart();
                else slot.Player?.SetPaused(slot.Paused);
            }
            Telemetry.Info("YouTubePlaybackControlRequested", new { surface.DisplayName, Command = action, PlaybackRequestId = slot.Request.RequestId }, request.RequestId);
            report(request, surface.DisplayName, "youtube." + action + "Requested");
            return;
        }
        if (!request.IsStop && slot.Request is { IsStop: false } current && IsLive(current) == IsLive(request) &&
            (!IsLive(request) || current.RequestId == request.RequestId) &&
            YouTubeVideo.Parse(current.Value).Id == YouTubeVideo.Parse(request.Value).Id)
        {
            var loop = current.Loop || request.Loop;
            slot.Request = current with { Loop = loop, Mute = request.Mute, Volume = request.Volume };
            slot.LastPlay = slot.Request;
            if (slot.Ready)
            {
                slot.Presented = slot.Request;
                ApplyPlayerSettings(slot, slot.Request);
            }
            else slot.Staged?.Update(slot.Request.Loop, true, slot.Request.VolumePercent);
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
        IYouTubePlayer? candidate = null;
        var watchPage = false;
        var interactive = false;
        var live = IsLive(request);
        try
        {
            await slot.Gate.WaitAsync(token);
            acquired = true;
            var settings = options();
            Telemetry.SetRequestContext(request.RequestId, request.LogContext());

            if (request.IsStop)
            {
                var presented = slot.Presented;
                if (presented is not null)
                    await CoverAsync(slot, playbackError is null ? settings.TransitionOutSeconds : 0, token);
                await RestoreBackgroundAsync(slot, presented ?? request, token);
                await DisposeActiveAsync(slot);
                await RevealAsync(slot, settings, token);
                token.ThrowIfCancellationRequested();
                slot.Request = null;
                if (playbackError is not null) ReportFailure(request, slot, playbackError);
                else report(request, slot.Surface.DisplayName, "youtube.stopped");
                return;
            }

            var playerSettings = live || request.Source == "NexusHA" ? settings.YouTube with
                { ReadyTimeoutSeconds = Math.Min(20, settings.YouTube.ReadyTimeoutSeconds) } : settings.YouTube;
            await CoverAsync(slot, settings.TransitionOutSeconds, token);
            // Remember explicit embed refusals for this Experience session so
            // replaying the same Live video does not relaunch a doomed embed.
            var liveAudio = request.Source == "NexusLiveAudio";
            var videoId = YouTubeVideo.Parse(request.Value).Id;
            interactive = liveAudio && _blockedLiveEmbeds.Contains(videoId);
            watchPage = interactive || request.StartPositionMs.HasValue;
            var bank = StagingBank(slot, watchPage);
            candidate = CreateStagedPlayer(slot, request, playerSettings, watchPage, bank, interactive);
            try
            {
                await WaitForPlaybackAsync(candidate, playerSettings, token);
            }
            catch (YouTubeEmbedException error) when (!watchPage && error.EmbeddingDisabled && !token.IsCancellationRequested)
            {
                await DisposePlayerAsync(candidate, slot);
                candidate = null;
                token.ThrowIfCancellationRequested();
                Telemetry.Info("YouTubeWatchPageRetry", new { slot.Surface.DisplayName, error.Code }, request.RequestId);
                watchPage = true;
                interactive = liveAudio;
                if (interactive)
                {
                    if (_blockedLiveEmbeds.Count >= 256) _blockedLiveEmbeds.Clear();
                    _blockedLiveEmbeds.Add(videoId);
                }
                bank = StagingBank(slot, watchPage);
                candidate = CreateStagedPlayer(slot, slot.Request!, playerSettings, watchPage, bank, interactive);
                await WaitForPlaybackAsync(candidate, playerSettings, token);
            }
            token.ThrowIfCancellationRequested();
            Telemetry.Info("YouTubePlaybackConfirmed", new { slot.Surface.DisplayName, request.Value, BrowserStatus = candidate.Status }, request.RequestId);

            // The new browser stays silent and covered until this point. Keep the
            // previous source alive during both attempts so recovery is immediate.
            if (beforeReveal is not null) await beforeReveal(request, slot.Surface.DisplayName, interactive, token);
            token.ThrowIfCancellationRequested();
            candidate.SetStandby(_standby || !slot.Surface.Connected);
            candidate.SetPaused(slot.Paused);
            if (!_standby && slot.Surface.Connected)
            {
                var deadline = Environment.TickCount64 + 2000;
                while (!candidate.Place(slot.Surface.Bounds, slot.Surface.Handle) ||
                    !candidate.PresentationVisible(slot.Surface.Bounds))
                {
                    if (Environment.TickCount64 >= deadline)
                        throw new InvalidOperationException("The ready YouTube window did not become visible on the presentation display.");
                    await Task.Delay(50, token);
                    if (_standby || !slot.Surface.Connected) break;
                }
                if (!_standby && slot.Surface.Connected)
                {
                    await candidate.WaitForDisplayFillAsync(token);
                    if (candidate.Failure is { } failure) throw failure;
                }
            }
            var previous = slot.Player;
            var previousRequest = slot.Presented;
            if (previousRequest is not null && IsLive(previousRequest) && !live &&
                liveVideoVisibility is not null)
                await liveVideoVisibility(previousRequest, slot.Surface.DisplayName, false, false, token);
            if (live && liveVideoVisibility is not null)
                await liveVideoVisibility(request, slot.Surface.DisplayName, true, interactive, token);
            else if (!slot.Suppressed)
            {
                slot.Suppressed = true;
                await suppressVisualization(slot.Surface.DisplayName, true, token);
            }
            token.ThrowIfCancellationRequested();

            setMask(slot.Surface.DisplayName, true);
            slot.Mask = true;
            slot.Player = candidate;
            slot.WatchPage = watchPage;
            slot.BrowserBank = bank;
            candidate = null;
            slot.Staged = null;
            slot.Presented = slot.Request;
            slot.PresentedPaused = slot.Paused;
            slot.Ready = true;
            if (previous is not null)
            {
                previous.SetStandby(true);
                await DisposePlayerAsync(previous, slot);
            }
            token.ThrowIfCancellationRequested();
            ApplyPlayerSettings(slot, slot.Request!);
            await RevealAsync(slot, settings, token);
            token.ThrowIfCancellationRequested();
            report(request, slot.Surface.DisplayName, "youtube.playing");
            Telemetry.Info("YouTubePresentationShown", new { slot.Surface.DisplayName, request.Value,
                slot.Player.DisplayFillVerified, slot.Player.DisplayMode }, request.RequestId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (token.IsCancellationRequested || !ReferenceEquals(slot.Change, change)) return;
            Telemetry.Error("YouTubePlaybackFailed", error, new { slot.Surface.DisplayName, request.Value }, request.RequestId);
            if (candidate is not null)
            {
                await DisposePlayerAsync(candidate, slot);
                candidate = null;
            }
            if (slot.Presented is null)
            {
                await RestoreBackgroundAsync(slot, request, token);
                if (restorePlaybackView is not null && request.Source == "NexusLiveAudio")
                {
                    using var restore = CancellationTokenSource.CreateLinkedTokenSource(token);
                    restore.CancelAfter(TimeSpan.FromSeconds(5));
                    try { await restorePlaybackView(request, slot.Surface.DisplayName, restore.Token); }
                    catch (Exception recoveryError) when (!token.IsCancellationRequested)
                    { Telemetry.Error("YouTubePlaybackViewRecoveryFailed", recoveryError, new { slot.Surface.DisplayName }, request.RequestId); }
                }
            }
            await RevealAsync(slot, options(), token);
            if (token.IsCancellationRequested || !ReferenceEquals(slot.Change, change)) return;
            slot.Request = slot.Presented;
            slot.Ready = slot.Player is not null;
            slot.Paused = slot.PresentedPaused;
            slot.Priority = slot.Presented?.EffectivePriority ?? default;
            ReportFailure(request, slot, error);
        }
        finally
        {
            if (candidate is not null) await DisposePlayerAsync(candidate, slot);
            if (acquired)
            {
                slot.Staged = null;
                if (ReferenceEquals(slot.Change, change)) ClearCover(slot);
                slot.Gate.Release();
            }
            if (ReferenceEquals(slot.Change, change)) slot.Change = null;
            change.Dispose();
        }
    }

    private static async Task CoverAsync(Slot slot, double seconds, CancellationToken token)
    {
        slot.Covered = true;
        await slot.Surface.FadePresentationAsync(true, seconds, token);
    }

    private static async Task RevealAsync(Slot slot, ExperienceOptions settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!slot.Covered) return;
        await slot.Surface.FadePresentationAsync(false, settings.TransitionInSeconds, token);
        ClearCover(slot);
    }

    private static void ClearCover(Slot slot)
    {
        if (!slot.Covered) return;
        slot.Surface.ClearPresentationFade();
        slot.Covered = false;
    }

    private static int StagingBank(Slot slot, bool watchPage) =>
        slot.Player is not null && slot.WatchPage == watchPage ? 1 - slot.BrowserBank : 0;

    private IYouTubePlayer CreateStagedPlayer(Slot slot, ExperienceRequest request, YouTubeOptions settings, bool watchPage, int bank, bool interactive = false)
    {
        var muted = request with { Mute = true };
        var display = slot.Surface.DisplayName;
        var player = createPlayer is not null ? createPlayer(muted, settings, display, watchPage) :
            watchPage ? new YouTubeWatchPlayer(muted, settings, display, bank, interactive) : new YouTubePlayer(muted, settings, display, bank);
        slot.Staged = player;
        player.Stage(slot.Surface.Bounds);
        player.SetStandby(_standby || !slot.Surface.Connected);
        return player;
    }

    private static Task WaitForPlaybackAsync(IYouTubePlayer player, YouTubeOptions settings, CancellationToken token) =>
        player.WaitPlayingAsync(token).WaitAsync(TimeSpan.FromSeconds(settings.ReadyTimeoutSeconds), token);

    private async Task RestoreBackgroundAsync(Slot slot, ExperienceRequest request, CancellationToken token)
    {
        using var restore = CancellationTokenSource.CreateLinkedTokenSource(token);
        restore.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (IsLive(request) && liveVideoVisibility is not null)
                await liveVideoVisibility(request, slot.Surface.DisplayName, false, false, restore.Token);
            if (slot.Suppressed)
                await suppressVisualization(slot.Surface.DisplayName, false, restore.Token);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        { Telemetry.Error("YouTubeBackgroundRecoveryFailed", error, new { slot.Surface.DisplayName }, request.RequestId); }
        finally
        {
            slot.Suppressed = false;
            // Leave the surface transparent until the owned replacement has
            // had a chance to take the background position.
            if (slot.Mask)
            {
                setMask(slot.Surface.DisplayName, false);
                slot.Mask = false;
            }
        }
    }

    private static async Task DisposeActiveAsync(Slot slot)
    {
        if (slot.Player is not { } player) return;
        slot.Player = null;
        slot.Presented = null;
        await DisposePlayerAsync(player, slot);
    }

    private static async Task DisposePlayerAsync(IYouTubePlayer player, Slot slot)
    {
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
    internal (string Status, double? Position, double? Duration, bool Visible, bool? DisplayFillVerified, string? DisplayMode)? LivePlayback(string display, string requestId)
    {
        if (!_slots.TryGetValue(display, out var slot) || slot.Request?.RequestId != requestId) return null;
        if (!slot.Ready && !slot.Request.IsStop) return ("Starting", null, null, false, null, null);
        if (slot.Request.IsStop) return ("Ended", slot.Player?.PositionSeconds, slot.Player?.DurationSeconds, false, null, null);
        return slot.Player is { } player ? (player.Status, player.PositionSeconds, player.DurationSeconds,
            !_standby && !slot.Covered && slot.Surface.Connected && player.PresentationVisible(slot.Surface.Bounds),
            player.DisplayFillVerified, player.DisplayMode) : null;
    }
    internal void CancelPending(string display, string requestId)
    {
        if (!_slots.TryGetValue(display, out var slot) || slot.Request?.RequestId != requestId || slot.Ready) return;
        slot.Change?.Cancel();
        slot.Request = slot.Presented;
        slot.Ready = slot.Player is not null;
        slot.Paused = slot.PresentedPaused;
        slot.Priority = slot.Presented?.EffectivePriority ?? default;
    }

    internal bool FocusInteractive(string? display)
    {
        if (_stopping || _standby) return false;
        if (display is not null && _slots.TryGetValue(display, out var selected) &&
            selected.Surface.Connected && selected.Player?.FocusInteractive() == true) return true;
        return _slots.Values.Any(slot => slot.Surface.Connected && slot.Player?.FocusInteractive() == true);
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
            if (slot.Presented is { } request)
                await RestoreBackgroundAsync(slot, request, cancellation);
            await DisposeActiveAsync(slot);
            await RevealAsync(slot, options(), cancellation);
        }
        finally
        {
            if (slot.Change is null && slot.Request is null) ClearCover(slot);
            slot.Gate.Release();
        }
    }
    internal void Refresh()
    {
        if (_stopping) return;
        foreach (var slot in _slots.Values.ToArray())
        {
            slot.Staged?.Stage(slot.Surface.Bounds);
            slot.Staged?.SetStandby(_standby || !slot.Surface.Connected);
            slot.Player?.SetStandby(_standby || !slot.Surface.Connected);
            if (_standby || !slot.Surface.Connected) continue;
            slot.Player?.Place(slot.Surface.Bounds, slot.Surface.Handle);
            if (slot.Change is null && slot.Ready && slot.Request is { } request && slot.Player is { } player &&
                (player.HasExited || player.Failure is not null || player.Status.StartsWith("YouTube error", StringComparison.Ordinal) ||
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
        foreach (var slot in _slots.Values)
        {
            slot.Staged?.SetStandby(standby);
            slot.Player?.SetStandby(standby);
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (_stopping) return; _stopping = true; _tasks.Cancel();
        await _tasks.DisposeAsync();
        foreach (var slot in _slots.Values)
        {
            ClearCover(slot);
            if (slot.Player is not null) await slot.Player.DisposeAsync();
            slot.Gate.Dispose();
        }
        _slots.Clear();
    }
}
