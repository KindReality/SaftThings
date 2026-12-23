using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using PhotoBooth.Networking;

namespace Experience;

internal sealed partial class ExperienceHost
{
    // Alpha owns the existing Spotify authorization and YouTube discovery key.
    // Beta owns the actual media presentation and is the only Live Connect destination.
    private const string LivePlaybackHost = "BETA";
    private readonly SemaphoreSlim _liveGate = new(1);
    private readonly YouTubeMusicLookup _liveVideos = new();
    private string? _liveItemId, _liveDisplay, _liveVideoRequest, _liveProvider, _liveDeviceId;
    private LiveTrack? _liveTrack;
    private string _livePhase = "idle";
    private double? _livePosition;
    private TaskCompletionSource<bool>? _liveVideoReady;
    private static readonly JsonSerializerOptions LiveJson = new(JsonSerializerDefaults.Web);

    private SpotifyPlaybackClient LiveSpotify() => new(SpotifyControlsHttp, new(SpotifyAuthorizationStore.DefaultPath));
    private bool IsLivePresentationHost => string.Equals(_options.EffectiveDeviceName, LivePlaybackHost, StringComparison.OrdinalIgnoreCase);
    private bool IsLiveCatalogHost => string.Equals(_options.EffectiveDeviceName, "ALPHA", StringComparison.OrdinalIgnoreCase);

    private void ReceiveLiveEvent(BroadcastEnvelope message, string action)
    {
        _tasks.Run(async token =>
        {
            string? error = null;
            int? port = null;
            try
            {
                bool render = action.StartsWith("live_render_", StringComparison.Ordinal);
                if ((render ? !IsLivePresentationHost : !IsLiveCatalogHost) || message.Device == "*" ||
                    message.IsExpired(DateTimeOffset.UtcNow) || !Guid.TryParseExact(message.RequestId, "N", out _))
                    throw new InvalidOperationException("Live requires its named Alpha catalog or Beta presentation host.");
                var value = message.Body.TryGetProperty("value", out var argument) ? argument.GetString() ?? "" : "";
                var offset = message.Body.TryGetProperty("offset", out var page) && page.TryGetInt32(out var n) ? n : 0;
                object result;
                if (render)
                {
                    await _liveGate.WaitAsync(token);
                    try
                    {
                        if (message.IsExpired(DateTimeOffset.UtcNow)) throw new InvalidOperationException("Live media request expired.");
                        if (action == "live_render_video") await StartLiveVideoAsync(value, token);
                        else if (action == "live_render_spotify") await PrepareLiveSpotifyAsync(value, token);
                        else if (action == "live_render_stop") await StopLivePresentationAsync(token);
                        else if (action != "live_render_status") throw new ArgumentException("Invalid Live presentation command.");
                        result = ReadLivePresentationState();
                    }
                    finally { _liveGate.Release(); }
                }
                else
                {
                    var spotify = LiveSpotify();
                    if (action == "live_search") result = await spotify.SearchLiveAsync(value, offset, token);
                    else if (action == "live_fallback") result = await spotify.RandomLiveTrackAsync(value, token);
                    else if (action == "live_find_video")
                    {
                        var track = await spotify.LiveTrackAsync(value, token);
                        result = new { track, videoId = await _liveVideos.FindAsync(track, token) };
                    }
                    else if (action == "live_devices")
                    {
                        var controls = await spotify.ControlsAsync(null, token);
                        result = new { deviceName = controls.Playback.DeviceName, playing = controls.Playback.Playing,
                            devices = controls.Destinations.Select(device => new { device.Name, device.Active, device.Restricted, device.Type }),
                            betaAvailable = controls.Destinations.Count(device => device.Id is not null && !device.Restricted &&
                                string.Equals(device.Name, LivePlaybackHost, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(device.Type, "Computer", StringComparison.OrdinalIgnoreCase)) == 1 };
                    }
                    else
                    {
                        await _liveGate.WaitAsync(token);
                        try
                        {
                            if (message.IsExpired(DateTimeOffset.UtcNow)) throw new InvalidOperationException("Live media request expired.");
                            if (action == "live_start") await StartLiveSpotifyAsync(value, spotify, token);
                            else if (action == "live_reassert") await ReassertLiveSpotifyAsync(value, spotify, token);
                            else if (action == "live_stop") await StopLiveSpotifyAsync(spotify, token);
                            else if (action == "live_pause_beta") await spotify.PauseLiveLocalAsync(LivePlaybackHost, null, token);
                            else if (action != "live_status") throw new ArgumentException("Invalid Live playback command.");
                            result = await ReadLiveSpotifyStateAsync(spotify, token);
                        }
                        finally { _liveGate.Release(); }
                    }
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

    private async Task StartLiveSpotifyAsync(string value, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _)) throw new ArgumentException("Invalid Live request.");
        if (_liveItemId == parts[0] && _livePhase is "playing" or "paused" or "ended") return;
        if (_liveItemId == parts[0] && _livePhase == "moved")
        {
            await ReassertLiveSpotifyAsync(parts[0], spotify, token);
            return;
        }
        var track = await spotify.LiveTrackAsync(parts[1], token);
        await StopLiveSpotifyAsync(spotify, token);
        _liveItemId = parts[0];
        _liveTrack = track;
        _liveProvider = "spotify";
        _livePhase = "starting";
        _livePosition = 0;
        await PlayOnBetaAsync(spotify, track, 0, token);
    }

    private async Task PlayOnBetaAsync(SpotifyPlaybackClient spotify, LiveTrack track, double position, CancellationToken token)
    {
        try
        {
            var confirmed = await spotify.PlayLiveTrackAsync(track.Id, LivePlaybackHost, token, position);
            _liveDeviceId = confirmed.DeviceId;
            _livePosition = confirmed.PositionSeconds ?? position;
            _livePhase = "playing";
        }
        catch
        {
            _livePhase = "moved";
            throw;
        }
    }

    private async Task ReassertLiveSpotifyAsync(string itemId, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        if (_liveItemId != itemId || _liveTrack is not { } track || _liveProvider != "spotify")
            throw new InvalidOperationException("Live request has changed.");
        await ReadLiveSpotifyStateAsync(spotify, token);
        if (_livePhase != "moved") return;
        await PlayOnBetaAsync(spotify, track, Math.Clamp(_livePosition ?? 0, 0, Math.Max(0, track.DurationSeconds - 1)), token);
    }

    private async Task<object> ReadLiveSpotifyStateAsync(SpotifyPlaybackClient spotify, CancellationToken token)
    {
        string? actualDevice = null;
        if (_liveTrack is { } track && _livePhase is "playing" or "paused" or "moved")
        {
            var playback = await spotify.ReadAsync(token);
            actualDevice = playback?.DeviceName;
            bool correctDevice = playback?.DeviceActive == true && !playback.DeviceRestricted && playback.DeviceId is not null &&
                string.Equals(playback.DeviceName, LivePlaybackHost, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(playback.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) &&
                (_liveDeviceId is null || playback.DeviceId == _liveDeviceId);
            bool correctTrack = SpotifyTrackId(playback?.ItemId) == track.Id || playback?.ItemId == track.Id;
            if (correctDevice && correctTrack)
            {
                _liveDeviceId = playback!.DeviceId;
                var previous = _livePosition;
                _livePosition = playback.PositionSeconds;
                var wrapped = previous >= track.DurationSeconds - 12 && _livePosition < 3;
                _livePhase = wrapped ? "ended" : playback.Playing ? "playing" :
                    playback.PositionSeconds >= track.DurationSeconds - 1 ? "ended" : "paused";
            }
            else if (_liveDeviceId is not null && _livePosition >= track.DurationSeconds - 12 &&
                !correctTrack && (correctDevice || playback?.Playing != true)) _livePhase = "ended";
            else if (!correctDevice || _livePhase == "moved") _livePhase = "moved";
            else _livePhase = "interrupted";
        }
        return new { itemId = _liveItemId, track = _liveTrack, provider = _liveProvider, phase = _livePhase,
            positionSeconds = _livePosition, deviceName = actualDevice, expectedDevice = LivePlaybackHost,
            deviceVerified = (_livePhase is "playing" or "paused" && string.Equals(actualDevice, LivePlaybackHost, StringComparison.OrdinalIgnoreCase)) ||
                (_livePhase == "ended" && _liveDeviceId is not null),
            youtubeLookupConfigured = YouTubeDataApiKey.Read() is not null };
    }

    private async Task StopLiveSpotifyAsync(SpotifyPlaybackClient spotify, CancellationToken token)
    {
        if (_liveProvider == "spotify")
            await spotify.PauseLiveLocalAsync(LivePlaybackHost, _livePhase == "ended" ? null : _liveTrack?.Id, token);
        _liveItemId = _liveProvider = _liveDeviceId = null;
        _liveTrack = null;
        _livePhase = "idle";
        _livePosition = null;
    }

    private async Task StartLiveVideoAsync(string value, CancellationToken token)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !Regex.IsMatch(parts[1], @"\A[A-Za-z0-9_-]{11}\z")) throw new ArgumentException("Invalid Live music video.");
        if (_liveItemId == parts[0] && _liveProvider == "youtube" && _livePhase is "playing" or "ended") return;
        await PrepareLivePresentationAsync(parts[0], "youtube", async (surface, display) =>
        {
            ReleaseSpotifyPresentation();
            await _youtube.ReleaseAsync(display, token);
            _liveVideoRequest = Guid.NewGuid().ToString("N");
            _liveVideoReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _youtube.Handle(surface, new ExperienceRequest
            {
                Experience = "youtube", Command = "play", Value = parts[1], DisplayName = display,
                RequestId = _liveVideoRequest, Source = "NexusLive", Loop = false, Mute = false,
            });
            bool ready;
            try { ready = await _liveVideoReady.Task.WaitAsync(TimeSpan.FromSeconds(Math.Min(20, _options.YouTube.ReadyTimeoutSeconds + 3)), token); }
            catch (TimeoutException) { ready = false; }
            finally { _liveVideoReady = null; }
            if (!ready)
            {
                _liveVideoRequest = null;
                await _youtube.ReleaseAsync(display, token);
                await _displays.AllowConfiguredBackgroundAsync(display);
                throw new InvalidOperationException("Beta could not play the music video.");
            }
            _livePhase = "playing";
        }, token);
    }

    private async Task PrepareLiveSpotifyAsync(string itemId, CancellationToken token)
    {
        if (!Guid.TryParseExact(itemId, "N", out _)) throw new ArgumentException("Invalid Live request.");
        if (_liveItemId == itemId && _liveProvider == "spotify" && _livePhase == "ready" &&
            _spotifyApplication.ProcessIds().Length > 0) return;
        await PrepareLivePresentationAsync(itemId, "spotify", async (surface, display) =>
        {
            await _youtube.ReleaseAsync(display, token);
            await _displays.AllowConfiguredBackgroundAsync(display);
            _spotifyVisual = "gforce";
            // Preserve visualizations where installed. Otherwise show the actual
            // Beta Spotify player, instead of presenting an empty background.
            bool showSpotify = false;
            try { _ = VisualizationManager.Executable(_options.Visualization); }
            catch (FileNotFoundException) { showSpotify = true; }
            await PresentSpotifyAsync(surface, display, showSpotify, token);
            _livePhase = "ready";
        }, token);
    }

    private async Task PrepareLivePresentationAsync(string itemId, string provider,
        Func<MainWindow, string, Task> prepare, CancellationToken token)
    {
        if (_standby) throw new InvalidOperationException("Beta Experience is in standby.");
        var display = StreamingCatalog.Load().Display(_options, System.Windows.Forms.Screen.AllScreens.Select(screen => screen.DeviceName).ToArray());
        var surface = _displays.Select(display) ?? throw new InvalidOperationException("Beta display is unavailable.");
        await StopLivePresentationAsync(token);
        await _spotifyViewGate.WaitAsync(token);
        try
        {
            _liveItemId = itemId;
            _liveDisplay = display;
            _liveProvider = provider;
            _livePhase = "starting";
            _livePosition = 0;
            if (_spotifySessionDisplay is { } spotifyDisplay) await StopSpotifyAmbientAsync(spotifyDisplay, token);
            if (_streaming is not null) await _streaming.StopAsync(token);
            await prepare(surface, display);
        }
        catch
        {
            _livePhase = "interrupted";
            throw;
        }
        finally { _spotifyViewGate.Release(); }
    }

    private object ReadLivePresentationState()
    {
        var spotifyRunning = _spotifyApplication.ProcessIds().Length > 0;
        if (_liveProvider == "youtube" && _livePhase == "playing" && _liveDisplay is { } display && _liveVideoRequest is { } request)
        {
            var playback = _youtube.LivePlayback(display, request);
            if (playback is null) _livePhase = "interrupted";
            else
            {
                _livePosition = playback.Value.Position;
                if (playback.Value.Status == "Ended") _livePhase = "ended";
            }
        }
        if (_liveProvider == "spotify" && _livePhase == "ready" && !spotifyRunning) _livePhase = "idle";
        return new { itemId = _liveItemId, provider = _liveProvider, phase = _livePhase, positionSeconds = _livePosition,
            host = _options.EffectiveDeviceName, spotifyRunning };
    }

    private async Task StopLivePresentationAsync(CancellationToken token)
    {
        var provider = _liveProvider;
        var display = _liveDisplay;
        var request = _liveVideoRequest;
        _liveVideoRequest = null;
        _liveVideoReady?.TrySetResult(false);
        _liveItemId = _liveProvider = _liveDisplay = null;
        _livePhase = "idle";
        _livePosition = null;
        if (provider == "youtube" && display is not null && request is not null && _youtube.Owns(display, request))
        {
            await _youtube.ReleaseAsync(display, token);
            await _displays.AllowConfiguredBackgroundAsync(display);
        }
        if (provider == "spotify" && display == _spotifySessionDisplay)
            ReleaseSpotifyPresentation();
    }

    private async Task InterruptLiveAsync(CancellationToken token)
    {
        // A normal Alpha presentation is independent of Beta's Live presentation.
        if (!IsLivePresentationHost || _liveItemId is null) return;
        await _liveGate.WaitAsync(token);
        try
        {
            if (_liveItemId is { } interrupted)
            {
                await StopLivePresentationAsync(token);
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
