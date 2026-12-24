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
    private string? _liveVideoAttempt, _liveVideoFailure;
    private string? _liveConfirmedTrackId, _liveQueuedForItemId, _liveQueuedTrackId;
    private bool _liveVideoVisible, _liveSpotifyWindowFallback, _liveVideoAudio;
    private bool _liveStartPossiblySubmitted;
    private LiveTrack? _liveTrack;
    private string _livePhase = "idle";
    private double? _livePosition;
    private double? _liveDuration;
    private DateTimeOffset? _liveExpectedEnd, _liveMissingSince;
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
                object result = new { };
                if (render)
                {
                    await _liveGate.WaitAsync(token);
                    try
                    {
                        if (message.IsExpired(DateTimeOffset.UtcNow)) throw new InvalidOperationException("Live media request expired.");
                        if (action is "live_render_video" or "live_render_song") await StartLiveVideoAsync(value, token, action == "live_render_song");
                        else if (action == "live_render_spotify") await PrepareLiveSpotifyAsync(value, token);
                        else if (action == "live_render_stop") await StopLivePresentationAsync(token);
                        else if (action is "live_render_pause" or "live_render_resume")
                            SetLiveVideoPaused(value, action == "live_render_pause");
                        else if (action != "live_render_status") throw new ArgumentException("Invalid Live presentation command.");
                        result = ReadLivePresentationState();
                    }
                    finally { _liveGate.Release(); }
                }
                else
                {
                    var spotify = LiveSpotify();
                    if (action == "live_search") result = await spotify.SearchLiveAsync(value, offset, token);
                    else if (action == "live_native_queue") result = await spotify.ReadLiveNativeQueueAsync(token);
                    else if (action == "live_fallback")
                        result = await spotify.RandomLiveTrackAsync(value, token, offset > 0 ? offset - 1 : null);
                    else if (action == "live_find_video")
                    {
                        var track = await spotify.LiveTrackAsync(value, token);
                        result = new { track, videoId = await _liveVideos.FindAsync(track, token) };
                    }
                    else if (action == "live_devices")
                    {
                        var controls = await spotify.ControlsAsync(null, token);
                        result = new { deviceName = controls.Playback.DeviceName, playing = controls.Playback.Playing,
                            trackId = SpotifyPlayback.TrackId(controls.Playback.ItemId), linkedFromId = controls.Playback.LinkedFromId,
                            isrc = controls.Playback.Isrc, positionSeconds = controls.Playback.PositionSeconds,
                            devices = controls.Destinations.Select(device => new { device.Name, device.Active, device.Restricted, device.Type, device.Volume }),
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
                            if (action == "live_queue_next")
                            {
                                var parts = value.Split(':', 2);
                                if (parts.Length != 2 || parts[0] != _liveItemId || _liveTrack is not { } current)
                                    throw new InvalidOperationException("The current Live song changed before commitment.");
                                if (_liveQueuedForItemId == parts[0])
                                {
                                    if (_liveQueuedTrackId != parts[1]) throw new InvalidOperationException("A next song is already committed.");
                                    result = await spotify.ReadLiveNativeQueueAsync(token);
                                }
                                else
                                {
                                    _liveQueuedForItemId = parts[0];
                                    _liveQueuedTrackId = parts[1];
                                    result = await spotify.CommitLiveNextAsync(current, _liveConfirmedTrackId, parts[1], LivePlaybackHost, token, _liveDeviceId);
                                }
                            }
                            else if (action == "live_adopt")
                            {
                                var parts = value.Split(':', 2);
                                if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _)) throw new ArgumentException("Invalid Live adoption.");
                                var next = await spotify.LiveTrackAsync(parts[1], token);
                                await RecoverLiveSpotifyAsync(parts[0], next, false, spotify, token);
                            }
                            else if (action == "live_advance_next")
                            {
                                var parts = value.Split(':', 2);
                                if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _)) throw new ArgumentException("Invalid Live advance.");
                                var next = await spotify.LiveTrackAsync(parts[1], token);
                                if (parts[0] == _liveItemId)
                                    await spotify.AdvanceLiveNextAsync(next, LivePlaybackHost, token, _liveTrack, _liveConfirmedTrackId);
                                else if (_liveItemId is null || _livePhase is "ended" or "abandoned")
                                    await spotify.AdvanceLiveNextAsync(next, LivePlaybackHost, token);
                                else throw new InvalidOperationException("The Live song changed before advance.");
                            }
                            else if (action == "live_start") await StartLiveSpotifyAsync(value, spotify, token);
                            else if (action == "live_recover") await RecoverLiveItemAsync(value, spotify, token);
                            else if (action == "live_reassert") await ReassertLiveSpotifyAsync(value, spotify, token);
                            else if (action == "live_stop") await StopLiveSpotifyAsync(spotify, token);
                            else if (action is "live_pause" or "live_resume")
                                await SetLiveSpotifyPausedAsync(value, action == "live_pause", spotify, token);
                            else if (action == "live_pause_beta") await spotify.PauseLiveLocalAsync(LivePlaybackHost, null, token);
                            else if (action != "live_status") throw new ArgumentException("Invalid Live playback command.");
                            if (action != "live_queue_next") result = await ReadLiveSpotifyStateAsync(spotify, token);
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
        if (_liveItemId == parts[0])
        {
            if (_livePhase != "waiting") return;
            await ReadLiveSpotifyStateAsync(spotify, token);
            if (_livePhase != "waiting") return;
        }
        if (_liveItemId != null && _liveItemId != parts[0] && _livePhase is not ("ended" or "abandoned"))
        {
            await ReadLiveSpotifyStateAsync(spotify, token);
            // A recovered single-track session may report a stopped recording
            // at position zero. A new queue item can proceed only after another
            // provider read confirms there is no actively playing song.
            if (_livePhase is not ("ended" or "abandoned") && !(_livePhase == "paused" && _livePosition is <= 1)) return;
        }
        var track = await spotify.LiveTrackAsync(parts[1], token);
        if (await RecoverLiveSpotifyAsync(parts[0], track, false, spotify, token)) return;
        var playback = await spotify.ReadAsync(token);
        if (playback is null) throw new InvalidOperationException("Spotify playback could not be verified.");
        // Never transfer or start playback over an existing song. A new request
        // may wait until the provider confirms the previous song has finished.
        _liveItemId = parts[0];
        _liveTrack = track;
        _liveProvider = "spotify";
        _liveDeviceId = _liveConfirmedTrackId = null;
        _livePosition = _liveDuration = null;
        _liveExpectedEnd = _liveMissingSince = null;
        _liveStartPossiblySubmitted = false;
        if (playback.Playing)
        {
            _livePhase = "unconfirmed";
            return;
        }
        _livePhase = "starting";
        await PlayOnBetaAsync(spotify, track, 0, token);
    }

    private async Task RecoverLiveItemAsync(string value, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _))
            throw new ArgumentException("Invalid Live recovery request.");
        if (_liveItemId == parts[0]) return;
        if (_liveItemId is not null && _livePhase is not ("ended" or "abandoned")) return;
        var track = await spotify.LiveTrackAsync(parts[1], token);
        if (await RecoverLiveSpotifyAsync(parts[0], track, true, spotify, token)) return;
        _liveItemId = parts[0];
        _liveTrack = track;
        _liveProvider = "spotify";
        _liveDeviceId = _liveConfirmedTrackId = null;
        _livePosition = _liveDuration = null;
        _liveExpectedEnd = _liveMissingSince = null;
        // A persisted Live item may already have reached Spotify before this
        // process restarted. Recover by observation only.
        _liveStartPossiblySubmitted = true;
        _livePhase = "unconfirmed";
    }

    private async Task<bool> RecoverLiveSpotifyAsync(string itemId, LiveTrack track, bool allowPaused,
        SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var controls = await spotify.ControlsAsync(null, token);
        var playback = controls.Playback;
        var destinations = controls.Destinations.Where(device => device.Id is not null && !device.Restricted &&
            string.Equals(device.Name, LivePlaybackHost, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(device.Type, "Computer", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (destinations.Length != 1 || (!playback.Playing && !allowPaused) || !playback.DeviceActive ||
            playback.DeviceRestricted || playback.DeviceId != destinations[0].Id ||
            !string.Equals(playback.DeviceName, LivePlaybackHost, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(playback.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            await spotify.VerifyLiveRecordingAsync(track, playback, token, acceptRemaster: true) is not { } confirmed)
            return false;
        if (_liveItemId != itemId)
        {
            _livePosition = _liveDuration = null;
            _liveExpectedEnd = _liveMissingSince = null;
        }
        _liveItemId = itemId; _liveTrack = track; _liveProvider = "spotify";
        ObserveLivePlayback(track, confirmed);
        return true;
    }

    private void ObserveLivePlayback(LiveTrack track, SpotifyPlayback playback)
    {
        _liveStartPossiblySubmitted = true;
        var completed = !playback.Playing && _liveExpectedEnd is { } end &&
            DateTimeOffset.UtcNow >= end && playback.PositionSeconds is <= 1;
        _liveDeviceId = playback.DeviceId;
        _liveConfirmedTrackId = SpotifyPlayback.TrackId(playback.ItemId);
        _livePosition = playback.PositionSeconds ?? _livePosition;
        _liveDuration = playback.DurationSeconds ?? track.DurationSeconds;
        _liveMissingSince = null;
        _liveExpectedEnd = playback.Playing && _livePosition is { } position && _liveDuration > 0
            ? DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, _liveDuration.Value - position)) : null;
        _livePhase = completed || !playback.Playing && _livePosition >= _liveDuration - 1 ? "ended" :
            playback.Playing ? "playing" : "paused";
    }

    private async Task SetLiveSpotifyPausedAsync(string value, bool paused, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _))
            throw new ArgumentException("Invalid Live transport request.");
        if (_liveItemId is null)
        {
            var recoveredTrack = await spotify.LiveTrackAsync(parts[1], token);
            await RecoverLiveSpotifyAsync(parts[0], recoveredTrack, true, spotify, token);
        }
        if (_liveItemId != parts[0] || _liveTrack is not { } track ||
            (track.Id != parts[1] && track.LinkedFromId != parts[1]) || _liveProvider != "spotify")
            throw new InvalidOperationException("The Live song changed.");
        await ReadLiveSpotifyStateAsync(spotify, token);
        var desired = paused ? "paused" : "playing";
        if (_livePhase == desired || _livePhase == "ended") return;
        if (_livePhase != (paused ? "playing" : "paused") || _liveDeviceId is not { } device)
            throw new InvalidOperationException("The Live song is no longer available on Beta.");
        if (paused) await spotify.PauseLiveLocalAsync(LivePlaybackHost, track, token, _liveConfirmedTrackId, device);
        else await spotify.ResumeLiveLocalAsync(LivePlaybackHost, track, token, _liveConfirmedTrackId, device);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (attempt > 0) await Task.Delay(400, token);
            await ReadLiveSpotifyStateAsync(spotify, token);
            if (_livePhase == desired || _livePhase == "ended") return;
            if (_livePhase is not ("playing" or "paused")) break;
        }
        throw new InvalidOperationException("Spotify did not confirm the Live transport command.");
    }

    private void SetLiveVideoPaused(string itemId, bool paused)
    {
        if (_liveItemId != itemId || _liveProvider != "youtube" ||
            _liveDisplay is not { } display || _liveVideoRequest is not { } request ||
            !_youtube.Owns(display, request) || _displays.Select(display) is not { } surface)
            return;
        _youtube.Handle(surface, new ExperienceRequest
        {
            Experience = "youtube", Command = paused ? "pause" : "resume", DisplayName = display,
            RequestId = Guid.NewGuid().ToString("N"), PlaybackRequestId = request,
            Source = _liveVideoAudio ? "NexusLiveAudio" : "NexusLive", Mute = !_liveVideoAudio,
        });
    }

    private async Task PlayOnBetaAsync(SpotifyPlaybackClient spotify, LiveTrack track, double position, CancellationToken token)
    {
        try
        {
            var confirmed = await spotify.PlayLiveTrackAsync(track, LivePlaybackHost, token, position,
                beforeSubmission: () =>
                {
                    _liveStartPossiblySubmitted = true;
                    PhotoBooth.Diagnostics.Telemetry.Info("LiveStartSubmitted", new { ItemId = _liveItemId, TrackId = track.Id, Host = LivePlaybackHost });
                });
            ObserveLivePlayback(track, confirmed);
        }
        catch
        {
            _livePhase = "unconfirmed";
            throw;
        }
    }

    private async Task ReassertLiveSpotifyAsync(string itemId, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        if (_liveItemId != itemId || _liveTrack is not { } track || _liveProvider != "spotify")
            throw new InvalidOperationException("Live request has changed.");
        await ReadLiveSpotifyStateAsync(spotify, token);
        // This legacy recovery entry point is observation-only. A transfer or
        // transient missing device cannot justify issuing another play command.
    }

    private async Task<object> ReadLiveSpotifyStateAsync(SpotifyPlaybackClient spotify, CancellationToken token)
    {
        string? actualDevice = null, actualTrackId = null, actualLinkedFromId = null, actualIsrc = null;
        if (_liveTrack is { } track && _livePhase is "playing" or "paused" or "moved" or "unconfirmed" or "waiting" or "starting")
        {
            var playback = await spotify.ReadAsync(token);
            actualDevice = playback?.DeviceName;
            actualTrackId = SpotifyPlayback.TrackId(playback?.ItemId);
            actualLinkedFromId = playback?.LinkedFromId;
            actualIsrc = playback?.Isrc;
            bool correctDevice = playback?.DeviceActive == true && !playback.DeviceRestricted && playback.DeviceId is not null &&
                string.Equals(playback.DeviceName, LivePlaybackHost, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(playback.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) &&
                (_liveDeviceId is null || playback.DeviceId == _liveDeviceId);
            bool correctTrack = track.Matches(playback, _liveConfirmedTrackId);
            if (correctDevice && !correctTrack &&
                await spotify.VerifyLiveRecordingAsync(track, playback!, token, acceptRemaster: true) is { } recovered)
            {
                playback = recovered;
                correctTrack = true;
                actualLinkedFromId = recovered.LinkedFromId;
                actualIsrc = recovered.Isrc;
            }
            if (correctDevice && correctTrack && (playback!.Playing || _liveConfirmedTrackId is not null || playback.PositionSeconds > 1))
            {
                ObserveLivePlayback(track, playback!);
            }
            else if (_liveConfirmedTrackId is null && _liveDeviceId is null)
            {
                // Require sustained, authoritative idle observations and exactly one available
                // Beta destination. A preflight failure is retryable. If playback may have
                // been submitted, abandon the uncertain item instead of playing it twice.
                _livePhase = "unconfirmed";
                if (playback is not null && !playback.Playing)
                {
                    var controls = await spotify.ControlsAsync(null, token);
                    var betaAvailable = controls.Destinations.Count(device => device.Id is not null && !device.Restricted &&
                        string.Equals(device.Name, LivePlaybackHost, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(device.Type, "Computer", StringComparison.OrdinalIgnoreCase)) == 1;
                    if (betaAvailable && !controls.Playback.Playing && controls.Playback.SameSelection(playback))
                    {
                        var now = DateTimeOffset.UtcNow;
                        _liveMissingSince ??= now;
                        if (now - _liveMissingSince >= TimeSpan.FromSeconds(_liveStartPossiblySubmitted ? 12 : 5))
                        {
                            _livePhase = _liveStartPossiblySubmitted ? "abandoned" : "waiting";
                            if (_livePhase == "abandoned")
                                PhotoBooth.Diagnostics.Telemetry.Warning("LiveStartAbandoned", new { ItemId = _liveItemId, TrackId = track.Id, Reason = "A prior start could not be confirmed and Beta is idle." });
                        }
                    }
                    else _liveMissingSince = null;
                }
                else _liveMissingSince = null;
            }
            else
            {
                var now = DateTimeOffset.UtcNow;
                // A missing/changed provider observation must never send another
                // play command. Only a verified end or a sustained empty player
                // after its last confirmed expected end permits advancement.
                if (_liveDeviceId is not null && _liveExpectedEnd is { } completedAt && now >= completedAt &&
                    correctDevice && actualTrackId is not null && !correctTrack)
                {
                    _livePhase = "ended";
                }
                else if (_liveDeviceId is not null && _liveExpectedEnd is { } end && now >= end.AddSeconds(2) &&
                    playback == SpotifyPlayback.Empty)
                {
                    _liveMissingSince ??= now;
                    _livePhase = now - _liveMissingSince >= TimeSpan.FromSeconds(3) ? "ended" : "unconfirmed";
                }
                else
                {
                    _liveMissingSince = null;
                    _livePhase = "unconfirmed";
                }
            }
        }
        return new { itemId = _liveItemId, track = _liveTrack, provider = _liveProvider, phase = _livePhase,
            positionSeconds = _livePosition, durationSeconds = _liveDuration, deviceName = actualDevice, expectedDevice = LivePlaybackHost,
            actualTrackId, actualLinkedFromId, actualIsrc, confirmedTrackId = _liveConfirmedTrackId,
            deviceVerified = (_livePhase is "playing" or "paused" && string.Equals(actualDevice, LivePlaybackHost, StringComparison.OrdinalIgnoreCase)) ||
                (_livePhase == "ended" && _liveDeviceId is not null),
            youtubeLookupConfigured = YouTubeDataApiKey.Read() is not null };
    }

    private async Task StopLiveSpotifyAsync(SpotifyPlaybackClient spotify, CancellationToken token)
    {
        if (_liveProvider == "spotify" && _liveTrack is { } track && _liveDeviceId is { } deviceId)
            await spotify.PauseLiveLocalAsync(LivePlaybackHost, track, token, _liveConfirmedTrackId, deviceId);
        _liveItemId = _liveProvider = _liveDeviceId = null;
        _liveConfirmedTrackId = null;
        _liveTrack = null;
        _liveStartPossiblySubmitted = false;
        _livePhase = "idle";
        _livePosition = null;
        _liveDuration = null;
        _liveExpectedEnd = _liveMissingSince = null;
    }

    private async Task StartLiveVideoAsync(string value, CancellationToken token, bool audio)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !Regex.IsMatch(parts[1], @"\A[A-Za-z0-9_-]{11}\z")) throw new ArgumentException("Invalid Live music video.");
        if (_liveItemId == parts[0] && _liveVideoAttempt == parts[1]) return;
        // Keep the visualization while the chosen video loads. Exclusive audio
        // is requested only after Nexus observes an idle Spotify player.
        await PrepareLiveSpotifyAsync(parts[0], token);
        var display = _liveDisplay ?? throw new InvalidOperationException("Beta display is unavailable.");
        var surface = _displays.Select(display) ?? throw new InvalidOperationException("Beta display is unavailable.");
        await _spotifyViewGate.WaitAsync(token);
        try
        {
            _liveVideoAttempt = parts[1];
            _liveVideoAudio = audio;
            _liveVideoFailure = null;
            _liveProvider = "youtube";
            _livePhase = "starting";
            var requestId = _liveVideoRequest = Guid.NewGuid().ToString("N");
            _liveVideoReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = new ExperienceRequest
            {
                Experience = "youtube", Command = "play", Value = parts[1], DisplayName = display,
                RequestId = requestId, Source = audio ? "NexusLiveAudio" : "NexusLive", Loop = false, Mute = !audio,
            };
            _youtube.Handle(surface, request);
            bool ready;
            try
            {
                ready = _youtube.Owns(display, requestId) && await _liveVideoReady.Task.WaitAsync(
                    TimeSpan.FromSeconds(Math.Min(45, _options.YouTube.ReadyTimeoutSeconds + 12)), token);
            }
            catch (TimeoutException) { ready = false; }
            if (!ready)
            {
                _liveVideoFailure ??= "YouTube watch playback was not confirmed.";
                // A timeout or a rejected slot also needs to recover the existing
                // visualization. Never release a newer request on this display.
                await SetLiveVideoVisibilityAsync(request, display, false, token);
                await _youtube.ReleaseAsync(display, token, requestId);
                if (!_youtube.Active(display)) await ClearLiveFadeAsync(surface, display, token);
                LiveSpotifyFallback();
            }
            else if (_liveVideoRequest == requestId) _livePhase = "playing";
        }
        finally { _liveVideoReady = null; _spotifyViewGate.Release(); }
    }

    private async Task PrepareLiveSpotifyAsync(string itemId, CancellationToken token)
    {
        if (!Guid.TryParseExact(itemId, "N", out _)) throw new ArgumentException("Invalid Live request.");
        if (_liveItemId == itemId && _liveProvider == "spotify" && _livePhase == "ready" &&
            _liveDisplay is { } current && LiveSpotifyViewReady(current) && _spotifyApplication.ProcessIds().Length > 0) return;
        // Keep the current Spotify presentation across songs. If the previous song
        // has a video, unpark its existing visualization before closing the browser.
        if (_liveDisplay is { } retained && _spotifySessionDisplay == retained &&
            _spotifyApplication.ProcessIds().Length > 0 && (_liveProvider == "spotify" && !_youtube.Active(retained) && LiveSpotifyViewReady(retained) ||
                _liveVideoRequest is { } owned && _youtube.Owns(retained, owned)))
        {
            await _spotifyViewGate.WaitAsync(token);
            try
            {
                var previous = _liveVideoRequest;
                _liveVideoRequest = null;
                if (_liveVideoVisible) await RestoreLiveSpotifyViewAsync(retained, token);
                if (previous is not null) await _youtube.ReleaseAsync(retained, token, previous);
                if (_displays.Select(retained) is { } window) await ClearLiveFadeAsync(window, retained, token);
                _liveItemId = itemId;
                _liveVideoAttempt = null;
                _liveVideoFailure = null;
                LiveSpotifyFallback();
                return;
            }
            finally { _spotifyViewGate.Release(); }
        }
        await PrepareLivePresentationAsync(itemId, "spotify", async (surface, display) =>
        {
            await _youtube.ReleaseAsync(display, token);
            await _displays.AllowConfiguredBackgroundAsync(display);
            await ClearLiveFadeAsync(surface, display, token);
            _spotifyVisual = "gforce";
            // Show Spotify's window while G-Force actually becomes ready. Missing,
            // failing, or slow visualization software must not produce a blank display.
            await PresentSpotifyAsync(surface, display, true, token);
            try
            {
                _ = VisualizationManager.Executable(_options.Visualization);
                _displays.ShowSpotifyVisualization(display, false);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!_displays.SpotifyVisualizationReady(display) && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(100, token);
                    _displays.Refresh();
                }
                if (_displays.SpotifyVisualizationReady(display))
                {
                    _spotifyInFront = false;
                    SpotifyApplication.MinimizeWindow(_selectedSpotifyWindow);
                    YieldSpotifyDisplay(null);
                }
                else _displays.ShowSpotifyVisualization(display, true);
            }
            catch (FileNotFoundException) { }
            _livePhase = "ready";
        }, token);
    }

    // Called by the display's serialized YouTube change, while the starting
    // Live command owns the Spotify view gate. Subsequent video completion owns
    // the same gate independently. Keep the existing G-Force process parked,
    // instead of stopping it and risking another black startup interval.
    private async Task SetLiveVideoVisibilityAsync(ExperienceRequest request, string display, bool visible, CancellationToken token)
    {
        if (_liveVideoRequest != request.RequestId || _liveDisplay != display) return;
        bool acquire = _liveVideoReady is null;
        if (acquire) await _spotifyViewGate.WaitAsync(token);
        try
        {
            if (_liveVideoRequest != request.RequestId || _liveDisplay != display) return;
            token.ThrowIfCancellationRequested();
            if (visible)
            {
                _liveSpotifyWindowFallback = _spotifyInFront;
                _liveVideoVisible = true;
                _displays.ShowSpotifyVisualization(display, true);
                SpotifyApplication.MinimizeWindow(_selectedSpotifyWindow);
                _spotifyInFront = false;
                YieldSpotifyDisplay(null);
            }
            else if (_liveVideoVisible)
                await RestoreLiveSpotifyViewAsync(display, token);
        }
        finally { if (acquire) _spotifyViewGate.Release(); }
    }

    private bool LiveSpotifyViewReady(string display) => _spotifyInFront
        ? SpotifyApplication.WindowReady(_selectedSpotifyWindow) : _displays.SpotifyVisualizationReady(display);

    private async Task RestoreLiveSpotifyViewAsync(string display, CancellationToken token)
    {
        _liveVideoVisible = false;
        if (!_liveSpotifyWindowFallback)
        {
            _displays.ShowSpotifyVisualization(display, false);
            if (_displays.SpotifyVisualizationReady(display)) return;
        }
        var surface = _displays.Select(display) ?? throw new InvalidOperationException("Beta display is unavailable.");
        await PresentSpotifyAsync(surface, display, true, token);
    }

    private async Task ClearLiveFadeAsync(MainWindow surface, string display, CancellationToken token)
    {
        using var reveal = CancellationTokenSource.CreateLinkedTokenSource(token);
        reveal.CancelAfter(TimeSpan.FromSeconds(3));
        try { await surface.FadeBackgroundAsync(false, 0, reveal.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (InvalidOperationException ex)
        {
            PhotoBooth.Diagnostics.Telemetry.Warning("LiveBackgroundRevealFailed", new { display, ex.Message });
        }
    }

    private void LiveSpotifyFallback()
    {
        _liveVideoRequest = null;
        _liveVideoVisible = false;
        _liveVideoAudio = false;
        _liveProvider = "spotify";
        _livePhase = "ready";
        _livePosition = _liveDuration = null;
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
            _liveVideoAttempt = null;
            _liveVideoFailure = null;
            _livePhase = "starting";
            _livePosition = 0;
            _liveDuration = null;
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
        if (_liveProvider == "youtube" && _livePhase is "playing" or "paused" or "unconfirmed" &&
            _liveDisplay is { } display && _liveVideoRequest is { } request)
        {
            var playback = _youtube.LivePlayback(display, request);
            if (playback is null) _livePhase = "interrupted";
            else
            {
                _livePosition = playback.Value.Position;
                _liveDuration = playback.Value.Duration;
                if (_liveVideoAudio)
                    _livePhase = playback.Value.Status switch
                    {
                        "Ended" => "ended", "Paused" => "paused", "Playing" => "playing", _ => "unconfirmed"
                    };
            }
        }
        var spotifyViewReady = _liveDisplay is { } activeDisplay && LiveSpotifyViewReady(activeDisplay);
        if (_liveProvider == "spotify" && _livePhase is "ready" or "recovering")
            _livePhase = !spotifyRunning ? "idle" : spotifyViewReady ? "ready" : "recovering";
        return new { itemId = _liveItemId, provider = _liveProvider, phase = _livePhase, positionSeconds = _livePosition, durationSeconds = _liveDuration,
            host = _options.EffectiveDeviceName, spotifyRunning, videoVisible = _liveVideoVisible,
            deviceVerified = _liveVideoAudio && _livePhase is "playing" or "paused" or "ended",
            spotifyViewReady, visualMode = _liveVideoVisible ? "youtube" : _spotifyInFront ? "spotify" : "gforce",
            videoAttempt = _liveVideoAttempt, videoFailure = _liveVideoFailure };
    }

    private async Task StopLivePresentationAsync(CancellationToken token)
    {
        var provider = _liveProvider;
        var display = _liveDisplay;
        var request = _liveVideoRequest;
        _liveVideoRequest = null;
        _liveVideoAttempt = null;
        _liveVideoFailure = null;
        _liveVideoVisible = false;
        _liveVideoAudio = false;
        _liveVideoReady?.TrySetResult(false);
        _liveItemId = _liveProvider = _liveDisplay = null;
        _livePhase = "idle";
        _livePosition = _liveDuration = null;
        if (provider == "youtube" && display is not null && request is not null && _youtube.Owns(display, request))
        {
            await _youtube.ReleaseAsync(display, token, request);
            if (!_youtube.Active(display))
            {
                await _displays.AllowConfiguredBackgroundAsync(display);
                if (_displays.Select(display) is { } surface) await ClearLiveFadeAsync(surface, display, token);
            }
        }
        if (display is not null && display == _spotifySessionDisplay)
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
        else if (name is "youtube.failed" or "youtube.stopped")
        {
            if (_liveVideoAudio && _livePhase != "starting")
            {
                _livePhase = name == "youtube.stopped" ? "ended" : "failed";
                _liveVideoRequest = null;
                _liveVideoVisible = false;
            }
            else LiveSpotifyFallback();
            _liveVideoReady?.TrySetResult(false);
        }
    }

    private void ReportLiveVideoFailure(ExperienceRequest request, Exception error)
    {
        if (_liveVideoRequest is null || request.RequestId != _liveVideoRequest) return;
        _liveVideoFailure = error switch
        {
            YouTubeWatchException watch => watch.Message,
            TimeoutException => "YouTube watch playback timed out.",
            _ => "The YouTube watch player failed."
        };
    }
}
