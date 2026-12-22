using System.Text.Json;
using PhotoBooth.Networking;

namespace Experience;

internal sealed partial class ExperienceHost
{
    private readonly SemaphoreSlim _liveGate = new(1);
    private readonly YouTubeMusicLookup _liveVideos = new();
    private string? _liveItemId, _liveDisplay, _liveVideoRequest, _liveProvider;
    private LiveTrack? _liveTrack;
    private string _livePhase = "idle";
    private double? _livePosition;
    private TaskCompletionSource<bool>? _liveVideoReady;
    private static readonly JsonSerializerOptions LiveJson = new(JsonSerializerDefaults.Web);

    private SpotifyPlaybackClient LiveSpotify() => new(SpotifyControlsHttp, new(SpotifyAuthorizationStore.DefaultPath));

    private void ReceiveLiveEvent(BroadcastEnvelope message, string action)
    {
        _tasks.Run(async token =>
        {
            string? error = null;
            int? port = null;
            try
            {
                if (!string.Equals(_options.EffectiveDeviceName, "ALPHA", StringComparison.OrdinalIgnoreCase) ||
                    message.Device == "*" || message.IsExpired(DateTimeOffset.UtcNow) || !Guid.TryParseExact(message.RequestId, "N", out _))
                    throw new InvalidOperationException("Live media requires the named Alpha experience.");
                var value = message.Body.TryGetProperty("value", out var argument) ? argument.GetString() ?? "" : "";
                var offset = message.Body.TryGetProperty("offset", out var page) && page.TryGetInt32(out var n) ? n : 0;
                object result;
                var spotify = LiveSpotify();
                if (action == "live_search") result = await spotify.SearchLiveAsync(value, offset, token);
                else if (action == "live_fallback") result = await spotify.RandomLiveTrackAsync(value, token);
                else
                {
                    await _liveGate.WaitAsync(token);
                    try
                    {
                        if (message.IsExpired(DateTimeOffset.UtcNow)) throw new InvalidOperationException("Live media request expired.");
                        if (action == "live_start") await StartLiveAsync(value, spotify, token);
                        else if (action == "live_stop") await StopLiveAsync(spotify, token);
                        else if (action != "live_status") throw new ArgumentException("Invalid Live media command.");
                        result = await ReadLiveStateAsync(spotify, token);
                    }
                    finally { _liveGate.Release(); }
                }
                port = _announcements.PublishLiveResult(message.RequestId, JsonSerializer.SerializeToUtf8Bytes(result, LiveJson));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                error = ClipSpotifyLabel(ex.Message, 150);
                PhotoBooth.Diagnostics.Telemetry.Warning("LiveMediaCommandFailed", new { Action = action, Reason = error }, message.RequestId);
            }
            var reply = BroadcastEnvelope.Create(_options, "event", "*", new
            {
                input = "streaming", @event = error is null ? "streaming.completed" : "streaming.failed",
                commandRequestId = message.RequestId, stateVerified = error is null, liveSnapshotPort = port, reason = error,
            });
            await UdpBroadcastSender.SendAsync(reply, _options, token);
        }, "Live media command");
    }

    private async Task StartLiveAsync(string value, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _)) throw new ArgumentException("Invalid Live request.");
        if (_liveItemId == parts[0] && _livePhase is "playing" or "paused" or "ended") return;
        if (_standby) throw new InvalidOperationException("Experience is in standby.");
        var track = await spotify.LiveTrackAsync(parts[1], token);
        await StopLiveAsync(spotify, token);
        var video = await _liveVideos.FindAsync(track, token);
        var catalog = StreamingCatalog.Load();
        var display = catalog.Display(_options, System.Windows.Forms.Screen.AllScreens.Select(screen => screen.DeviceName).ToArray());
        var surface = _displays.Select(display) ?? throw new InvalidOperationException("Theater display is unavailable.");

        await _spotifyViewGate.WaitAsync(token);
        try
        {
            _liveItemId = parts[0];
            _liveTrack = track;
            _liveDisplay = display;
            _livePhase = "starting";
            _livePosition = 0;
            if (_spotifySessionDisplay is { } spotifyDisplay) await StopSpotifyAmbientAsync(spotifyDisplay, token);
            if (_streaming is not null) await _streaming.StopAsync(token);
            if (video is not null)
            {
                await spotify.PauseLiveLocalAsync(Environment.MachineName, null, token);
                ReleaseSpotifyPresentation();
                await _youtube.ReleaseAsync(display, token);
                _liveVideoRequest = Guid.NewGuid().ToString("N");
                _liveVideoReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _liveProvider = "youtube";
                _youtube.Handle(surface, new ExperienceRequest
                {
                    Experience = "youtube", Command = "play", Value = video, DisplayName = display,
                    RequestId = _liveVideoRequest, Source = "NexusLive", Loop = false, Mute = false,
                });
                bool ready;
                try { ready = await _liveVideoReady.Task.WaitAsync(TimeSpan.FromSeconds(Math.Min(20, _options.YouTube.ReadyTimeoutSeconds + 3)), token); }
                catch (TimeoutException) { ready = false; }
                finally { _liveVideoReady = null; }
                if (ready) { _livePhase = "playing"; return; }
                _liveVideoRequest = null;
                await _youtube.ReleaseAsync(display, token);
                await _displays.AllowConfiguredBackgroundAsync(display);
            }
            _liveProvider = "spotify";
            await _youtube.ReleaseAsync(display, token);
            await _displays.AllowConfiguredBackgroundAsync(display);
            _spotifyVisual = "gforce";
            await PresentSpotifyAsync(surface, display, false, token);
            await spotify.PlayLiveTrackAsync(track.Id, Environment.MachineName, token);
            _livePhase = "playing";
        }
        catch
        {
            _livePhase = "interrupted";
            throw;
        }
        finally { _spotifyViewGate.Release(); }
    }

    private async Task<object> ReadLiveStateAsync(SpotifyPlaybackClient spotify, CancellationToken token)
    {
        if (_liveTrack is { } track && _livePhase is "playing" or "paused")
        {
            if (_liveProvider == "spotify")
            {
                var playback = await spotify.ReadAsync(token);
                if (playback?.DeviceActive == true && string.Equals(playback.DeviceName, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                {
                    if (SpotifyTrackId(playback.ItemId) == track.Id || playback.ItemId == track.Id)
                    {
                        var previousPosition = _livePosition;
                        _livePosition = playback.PositionSeconds;
                        var wrapped = previousPosition >= track.DurationSeconds - 12 && _livePosition < 3;
                        _livePhase = wrapped ? "ended" : playback.Playing ? "playing" :
                            playback.PositionSeconds >= track.DurationSeconds - 12 ? "ended" : "paused";
                    }
                    else _livePhase = _livePosition >= track.DurationSeconds - 12 ? "ended" : "interrupted";
                }
                else _livePhase = _livePosition >= track.DurationSeconds - 12 ? "ended" : "interrupted";
            }
            else if (_liveProvider == "youtube" && _liveDisplay is { } display && _liveVideoRequest is { } request)
            {
                var playback = _youtube.LivePlayback(display, request);
                if (playback is null) _livePhase = "interrupted";
                else { _livePosition = playback.Value.Position; if (playback.Value.Status == "Ended") _livePhase = "ended"; }
            }
        }
        return new { itemId = _liveItemId, track = _liveTrack, provider = _liveProvider, phase = _livePhase,
            positionSeconds = _livePosition, youtubeLookupConfigured = YouTubeDataApiKey.Read() is not null };
    }

    private async Task StopLiveAsync(SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var provider = _liveProvider;
        var display = _liveDisplay;
        var previous = _liveTrack;
        var phase = _livePhase;
        _liveVideoRequest = null;
        _liveVideoReady?.TrySetResult(false);
        if (provider == "spotify")
            await spotify.PauseLiveLocalAsync(Environment.MachineName, phase == "ended" ? null : previous?.Id, token);
        _liveItemId = null;
        _liveTrack = null;
        _liveProvider = _liveDisplay = null;
        _livePhase = "idle";
        _livePosition = null;
        if (provider == "youtube" && display is not null)
        {
            await _youtube.ReleaseAsync(display, token);
            await _displays.AllowConfiguredBackgroundAsync(display);
        }
        if (provider == "spotify")
        {
            ReleaseSpotifyPresentation();
        }
    }

    private async Task InterruptLiveAsync(CancellationToken token)
    {
        if (_liveTrack is null) return;
        await _liveGate.WaitAsync(token);
        try
        {
            if (_liveTrack is not null)
            {
                var interrupted = _liveItemId;
                await StopLiveAsync(LiveSpotify(), token);
                _liveItemId = interrupted;
                _livePhase = "interrupted";
            }
        }
        finally { _liveGate.Release(); }
    }

    private void ReportLiveVideo(ExperienceRequest request, string name)
    {
        if (_liveVideoRequest is null || request.RequestId != _liveVideoRequest) return;
        if (name == "youtube.playing") _liveVideoReady?.TrySetResult(true);
        else if (name == "youtube.failed") { _liveVideoReady?.TrySetResult(false); _livePhase = "interrupted"; }
        else if (name == "youtube.stopped") _livePhase = "ended";
    }
}
