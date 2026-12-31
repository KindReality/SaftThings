using System.Globalization;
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
    private bool _liveVideoVisible, _liveSpotifyWindowFallback;
    private bool _liveVideoStarted;
    private volatile bool _liveUpdateProtected;
    internal bool LiveUpdateProtected => _liveUpdateProtected;

    private void SetLiveUpdateProtection(bool active)
    {
        if (_liveUpdateProtected == active) return;
        _liveUpdateProtected = active;
        _configurationShortcut.SetLiveSessionActive(active);
    }

    private void RefreshLiveUpdateProtection()
    {
        if (_liveGate.CurrentCount == 0) return;
        SetLiveUpdateProtection(_liveItemId is not null || KaraokePhase(_karaoke) is "opening" or "playing");
    }
    private const string LiveSpotifyStillPlaying = "Spotify is still playing on BETA.";
    private string? _liveVisibleVideoRequest;
    private bool _liveStartPossiblySubmitted;
    private bool _liveStartRequiresSubmission;
    private LiveTrack? _liveTrack;
    private string _livePhase = "idle";
    private double? _livePosition;
    private double? _liveDuration;
    private DateTimeOffset? _liveExpectedEnd, _liveMissingSince;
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
            long? spotifyRetryAt = null;
            bool spotifyQuotaExceeded = false;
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
                        if (action is "live_render_spotify" or "live_render_video" or "live_render_song" or "live_render_karaoke_start")
                        {
                            SetLiveUpdateProtection(true);
                            _spotifyOutputRecovery.Stop();
                        }
                        if (action.StartsWith("live_render_karaoke_", StringComparison.Ordinal))
                        {
                            result = await HandleKaraokeAsync(action, value, offset, token);
                        }
                        else if (action is "live_render_video" or "live_render_song")
                            await StartLiveVideoAsync(value, message.RequestId, action == "live_render_song", token);
                        else if (action == "live_render_spotify") await PrepareLiveSpotifyAsync(value, token);
                        else if (action == "live_render_stop") await StopLivePresentationAsync(token);
                        else if (action is "live_render_pause" or "live_render_resume")
                            SetLiveVideoPaused(value, action == "live_render_pause");
                        else if (action != "live_render_status") throw new ArgumentException("Invalid Live presentation command.");
                        if (!action.StartsWith("live_render_karaoke_", StringComparison.Ordinal))
                            result = ReadLivePresentationState();
                    }
                    finally { _liveGate.Release(); }
                }
                else
                {
                    var spotify = LiveSpotify();
                    if (action == "live_search")
                    {
                        // The Live search bridge passes read-only catalog metadata through unchanged.
                        const string karaoke = "karaoke:";
                        result = value.StartsWith(karaoke, StringComparison.OrdinalIgnoreCase)
                            ? new { tracks = Array.Empty<object>(), videos = await _liveVideos.SearchKaraokeAsync(value[karaoke.Length..], token) }
                            : await spotify.SearchLiveAsync(value, offset, token);
                    }
                    else if (action == "live_playlists") result = await spotify.ReadLivePlaylistsAsync(offset, token);
                    else if (action == "live_playlist_items") result = await spotify.ReadLivePlaylistItemsAsync(value, offset, token);
                    else if (action == "live_native_queue") result = await spotify.ReadLiveNativeQueueAsync(token);
                    else if (action == "live_fallback")
                        result = await spotify.RandomLiveTrackAsync(value, token, offset > 0 ? offset - 1 : null);
                    else if (action == "live_find_video")
                    {
                        if (value.StartsWith('{'))
                        {
                            using var query = JsonDocument.Parse(value);
                            var title = query.RootElement.GetProperty("title").GetString() ?? "";
                            var artist = query.RootElement.GetProperty("artist").GetString() ?? "";
                            if (title.Length is < 1 or > 160 || artist.Length is < 1 or > 160)
                                throw new ArgumentException("Invalid Live music-video search.");
                            var track = new LiveTrack(title + "\n" + artist, title, artist, "", null, 0);
                            result = new { videoId = await _liveVideos.FindAsync(track, token) };
                        }
                        else
                        {
                            var track = await spotify.LiveTrackAsync(value, token);
                            result = new { track, videoId = await _liveVideos.FindAsync(track, token) };
                        }
                    }
                    else if (action == "live_youtube_details") result = await _liveVideos.ReadVideoAsync(value, token);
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
                            if (action is "live_adopt" or "live_start" or "live_recover") SetLiveUpdateProtection(true);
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
                            else if (action == "live_spotify_restart")
                            {
                                if (_liveItemId != value || _liveTrack is not { } track || _liveDeviceId is not { } device ||
                                    _liveProvider != "spotify")
                                    throw new InvalidOperationException("The Live song changed.");
                                await spotify.RewindLiveLocalAsync(LivePlaybackHost, track, _liveConfirmedTrackId, device, token);
                            }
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
                if (ex is SpotifyApiException spotify)
                {
                    spotifyRetryAt = spotify.RetryAt is { } deadline ? deadline.ToUnixTimeSeconds() + 1 : null;
                    spotifyQuotaExceeded = spotify.QuotaExceeded;
                }
                PhotoBooth.Diagnostics.Telemetry.Warning("LiveMediaCommandFailed", new { Action = action, Reason = error,
                    SpotifyRetryAt = spotifyRetryAt, SpotifyQuotaExceeded = spotifyQuotaExceeded }, message.RequestId);
            }
            finally { RefreshLiveUpdateProtection(); }
            var reply = BroadcastEnvelope.Create(_options, "event", "*", new
            {
                input = "streaming", @event = error is null ? "streaming.completed" : "streaming.failed",
                commandRequestId = message.RequestId, stateVerified = error is null, liveSnapshotPort = port, reason = error,
                spotifyRetryAt, spotifyQuotaExceeded,
            });
            await UdpBroadcastSender.SendAsync(reply, _options, token);
        }, "Live media command");
    }

    internal static (string ItemId, string MediaId, int? PositionMs) ParseLiveStart(string value, bool youtube = false,
        bool allowPosition = true)
    {
        const int maximumPositionMs = 86_400_000;
        var parts = value.Split(':', 4);
        var positionMs = 0;
        if (parts.Length is not (2 or 3) || !Guid.TryParseExact(parts[0], "N", out _) ||
            !Regex.IsMatch(parts[1], youtube ? @"\A[A-Za-z0-9_-]{11}\z" : @"\A[A-Za-z0-9]{22}\z") ||
            parts.Length == 3 && (!allowPosition || !Regex.IsMatch(parts[2], @"\A[0-9]{1,8}\z") ||
                !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out positionMs) ||
                positionMs > maximumPositionMs))
            throw new ArgumentException(youtube ? "Invalid Live music video." : "Invalid Live request.");
        return (parts[0], parts[1], parts.Length == 3 ? positionMs : null);
    }

    private async Task StartLiveSpotifyAsync(string value, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var (itemId, trackId, positionMs) = ParseLiveStart(value);
        if (_liveItemId == itemId)
        {
            if (_livePhase != "waiting") return;
            await ReadLiveSpotifyStateAsync(spotify, token);
            if (_livePhase != "waiting") return;
        }
        if (_liveItemId != null && _liveItemId != itemId && _livePhase is not ("ended" or "abandoned"))
        {
            await ReadLiveSpotifyStateAsync(spotify, token);
            // A recovered single-track session may report a stopped recording
            // at position zero. A new queue item can proceed only after another
            // provider read confirms there is no actively playing song.
            if (_livePhase is not ("ended" or "abandoned") && !(_livePhase == "paused" && _livePosition is <= 1)) return;
        }
        var track = await spotify.LiveTrackAsync(trackId, token);
        var position = positionMs / 1000d;
        if (position > 0 && track.DurationSeconds > 0 && position >= track.DurationSeconds)
            throw new ArgumentException("The Live playback position is beyond the recording.");
        if (position is null && await RecoverLiveSpotifyAsync(itemId, track, false, spotify, token)) return;
        var playback = await spotify.ReadAsync(token);
        if (playback is null) throw new InvalidOperationException("Spotify playback could not be verified.");
        // Never transfer or start playback over an existing song. A new request
        // may wait until the provider confirms the previous song has finished.
        _liveItemId = itemId;
        _liveTrack = track;
        _liveProvider = "spotify";
        _liveDeviceId = _liveConfirmedTrackId = null;
        _livePosition = _liveDuration = null;
        _liveExpectedEnd = _liveMissingSince = null;
        _liveStartPossiblySubmitted = false;
        _liveStartRequiresSubmission = position.HasValue;
        if (playback.Playing)
        {
            _livePhase = "unconfirmed";
            return;
        }
        _livePhase = "starting";
        await PlayOnBetaAsync(spotify, track, position, token);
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
        _liveStartRequiresSubmission = false;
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
        _liveStartRequiresSubmission = false;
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
        if (_liveItemId != itemId ||
            _liveDisplay is not { } display || _liveVideoRequest is not { } request ||
            !_youtube.Owns(display, request) || _displays.Select(display) is not { } surface)
            return;
        _youtube.Handle(surface, new ExperienceRequest
        {
            Experience = "youtube", Command = paused ? "pause" : "resume", DisplayName = display,
            RequestId = Guid.NewGuid().ToString("N"), PlaybackRequestId = request,
            Source = _liveProvider == "youtube" ? "NexusLiveAudio" : "NexusLive", Mute = _liveProvider != "youtube",
        });
    }

    private async Task PlayOnBetaAsync(SpotifyPlaybackClient spotify, LiveTrack track, double? position, CancellationToken token)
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

    private async Task ReassertLiveSpotifyAsync(string value, SpotifyPlaybackClient spotify, CancellationToken token)
    {
        var parts = value.Split(':', 3);
        if (parts.Length < 2 || !Regex.IsMatch(parts[1], @"\A[A-Za-z0-9]{22}\z") ||
            parts.Length == 3 && !Regex.IsMatch(parts[2], @"\A[A-Za-z0-9]{22}\z"))
            throw new ArgumentException("Invalid Live destination recovery request.");
        if (_liveItemId != parts[0] || _liveTrack is not { } track || _liveProvider != "spotify")
            throw new InvalidOperationException("Live request has changed.");
        if (_livePhase is not ("moved" or "unconfirmed")) return;
        var confirmedTrackId = _liveConfirmedTrackId ?? parts[1];
        var nextTrackId = parts.Length == 3 ? parts[2] : null;
        if (await spotify.RestoreLiveDestinationAsync(track, confirmedTrackId, nextTrackId, LivePlaybackHost, token) is { } destinationId)
        {
            _liveDeviceId = destinationId;
            _liveConfirmedTrackId = confirmedTrackId;
        }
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
            if (correctDevice && correctTrack && (!_liveStartRequiresSubmission || _liveStartPossiblySubmitted) &&
                (playback!.Playing || _liveConfirmedTrackId is not null || playback.PositionSeconds > 1))
            {
                ObserveLivePlayback(track, playback!);
            }
            else if (_liveConfirmedTrackId is not null && !correctDevice &&
                     playback?.DeviceActive == true && playback.DeviceId is not null)
            {
                _livePhase = "moved";
                _liveMissingSince = null;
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
        _liveStartRequiresSubmission = false;
        _livePhase = "idle";
        _livePosition = null;
        _liveDuration = null;
        _liveExpectedEnd = _liveMissingSince = null;
    }

    private async Task BeforeYouTubeRevealAsync(ExperienceRequest request, string display, bool interactive, CancellationToken token)
    {
        if (request.Source == "NexusLiveAudio")
        {
            var quiet = interactive ? await SpotifyApplication.FinishCurrentTrackAsync(token) :
                !await SpotifyApplication.IsPlayingAsync(token);
            if (!quiet)
                throw new InvalidOperationException(LiveSpotifyStillPlaying);
        }
        if (request.Source != "NexusLive" && request.RequestId != _spotifyAmbientRequestId && _streaming is not null)
            await _streaming.StopAsync(token, display);
    }

    private async Task StartLiveVideoAsync(string value, string requestId, bool audio, CancellationToken token)
    {
        var (itemId, videoId, positionMs) = ParseLiveStart(value, youtube: true, allowPosition: audio);
        if (_liveItemId == itemId && _liveVideoAttempt == videoId && (_liveProvider == "youtube") == audio) return;
        if (_standby) throw new InvalidOperationException("Beta Experience is in standby.");
        if (!audio && (_liveDisplay is null || _spotifySessionDisplay != _liveDisplay || _spotifyApplication.ProcessIds().Length == 0))
            await PrepareLiveSpotifyAsync(itemId, token);
        var display = _liveDisplay ?? StreamingCatalog.Load().Display(_options,
            System.Windows.Forms.Screen.AllScreens.Select(screen => screen.DeviceName).ToArray());
        var surface = _displays.Select(display) ?? throw new InvalidOperationException("Beta display is unavailable.");

        await _spotifyViewGate.WaitAsync(token);
        try
        {
            _liveItemId = itemId;
            _liveDisplay = display;
            _liveVideoAttempt = videoId;
            _liveVideoFailure = null;
            _liveVideoRequest = requestId;
            if (audio)
            {
                _liveProvider = "youtube";
                _livePhase = "starting";
                _liveVideoStarted = false;
                _livePosition = _liveDuration = null;
            }
            _youtube.Handle(surface, new ExperienceRequest
            {
                Experience = "youtube", Command = "play", Value = videoId, DisplayName = display,
                RequestId = requestId, Source = audio ? "NexusLiveAudio" : "NexusLive", Loop = false, Mute = !audio,
                StartPositionMs = positionMs,
            });
            if (!_youtube.Owns(display, requestId))
            {
                _liveVideoFailure = "Another presentation currently owns this display.";
                _liveVideoRequest = audio ? null : _liveVisibleVideoRequest;
                if (audio) _livePhase = "failed";
            }
            // Return immediately so status and stop can proceed during either
            // browser attempt. The player reports confirmation independently.
        }
        finally { _spotifyViewGate.Release(); }
    }

    private async Task PrepareLiveSpotifyAsync(string itemId, CancellationToken token)
    {
        if (!Guid.TryParseExact(itemId, "N", out _)) throw new ArgumentException("Invalid Live request.");
        if (_liveItemId == itemId && _liveProvider == "spotify" && _livePhase == "ready" &&
            _liveVideoRequest is null && _liveDisplay is { } current && LiveSpotifyViewReady(current) && _spotifyApplication.ProcessIds().Length > 0) return;
        // Keep the current Spotify presentation across songs. If the previous song
        // has a video, unpark its existing visualization before closing the browser.
        if (_liveDisplay is { } retained && _spotifySessionDisplay == retained &&
            _spotifyApplication.ProcessIds().Length > 0 && (!_youtube.Active(retained) && LiveSpotifyViewReady(retained) ||
                _liveVideoRequest is { } owned && _youtube.Owns(retained, owned)))
        {
            string? previous;
            await _spotifyViewGate.WaitAsync(token);
            try
            {
                previous = _liveVideoRequest;
                _liveVideoRequest = null;
                if (_liveVideoVisible) await RestoreLiveSpotifyViewAsync(retained, token);
                _liveVisibleVideoRequest = null;
            }
            finally { _spotifyViewGate.Release(); }
            // Browser shutdown can call back into visualization restoration.
            if (previous is not null) await _youtube.ReleaseAsync(retained, token, previous);
            if (_displays.Select(retained) is { } window) await ClearLiveFadeAsync(window, retained, token);
            _liveItemId = itemId;
            _liveVideoAttempt = null;
            _liveVideoFailure = null;
            LiveSpotifyFallback();
            return;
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

    // The previous Spotify/G-Force view stays present until the display's
    // serialized browser change has confirmed video playback.
    private async Task SetLiveVideoVisibilityAsync(ExperienceRequest request, string display, bool visible, bool interactive, CancellationToken token)
    {
        bool Matches() => _liveDisplay == display && request.RequestId is not null &&
            request.RequestId == (visible ? _liveVideoRequest : _liveVisibleVideoRequest);
        if (!Matches()) return;
        await _spotifyViewGate.WaitAsync(token);
        try
        {
            if (!Matches()) return;
            if (visible)
            {
                if (!_liveVideoVisible) _liveSpotifyWindowFallback = _spotifyInFront;
                _liveVideoVisible = true;
                _liveVisibleVideoRequest = request.RequestId;
                _displays.ShowSpotifyVisualization(display, true);
                SpotifyApplication.MinimizeWindow(_selectedSpotifyWindow);
                _spotifyInFront = false;
                YieldSpotifyDisplay(null);
                _displays.YieldToExternalPlayer(interactive ? display : null);
            }
            else
            {
                _displays.YieldToExternalPlayer(null);
                _liveVisibleVideoRequest = null;
                if (request.Source == "NexusLiveAudio" && _spotifySessionDisplay != display)
                {
                    _liveVideoVisible = false;
                    await _displays.AllowConfiguredBackgroundAsync(display);
                }
                else await RestoreLiveSpotifyViewAsync(display, token);
            }
        }
        finally { _spotifyViewGate.Release(); }
    }

    private async Task RestoreFailedLiveVideoViewAsync(ExperienceRequest request, string display, CancellationToken token)
    {
        await _spotifyViewGate.WaitAsync(token);
        try
        {
            if (_standby || request.RequestId != _liveVideoRequest || _liveDisplay != display ||
                _displays.Select(display) is not { } surface || LiveSpotifyViewReady(display)) return;

            // Prepare the visual fallback while Nexus retains ownership of the playback queue.
            await PresentSpotifyAsync(surface, display, false, token);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!_displays.SpotifyVisualizationReady(display) &&
                System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(100, token);
                _displays.Refresh();
            }
            if (!_displays.SpotifyVisualizationReady(display))
                await PresentSpotifyAsync(surface, display, true, token, activate: false);
        }
        finally { _spotifyViewGate.Release(); }
    }

    private bool LiveSpotifyViewReady(string display) => _spotifyInFront
        ? SpotifyApplication.WindowReady(_selectedSpotifyWindow) : _displays.SpotifyVisualizationReady(display);

    private async Task RestoreLiveSpotifyViewAsync(string display, CancellationToken token)
    {
        _liveVideoVisible = false;
        if (!_liveSpotifyWindowFallback)
        {
            _spotifyInFront = false;
            YieldSpotifyDisplay(null);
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
        _liveVisibleVideoRequest = null;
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
        var playback = _liveDisplay is { } display && _liveVideoRequest is { } request
            ? _youtube.LivePlayback(display, request) : null;
        if (_liveProvider == "youtube" && playback is { } sample)
        {
            _livePosition = sample.Position ?? _livePosition;
            _liveDuration = sample.Duration ?? _liveDuration;
            _livePhase = sample.Status switch
            {
                "Playing" when _liveVideoStarted => "playing",
                "Paused" when _liveVideoStarted => "paused",
                "Ended" when _liveVideoStarted => "ended",
                _ => _liveVideoStarted ? "unconfirmed" : "starting",
            };
        }
        var spotifyViewReady = _liveVideoVisible ||
            _liveDisplay is { } activeDisplay && LiveSpotifyViewReady(activeDisplay);
        if (_liveProvider == "spotify" && _livePhase is "ready" or "recovering")
            _livePhase = !spotifyRunning ? "idle" : spotifyViewReady ? "ready" : "recovering";
        return new { itemId = _liveItemId, provider = _liveProvider, phase = _livePhase,
            positionSeconds = _liveProvider == "youtube" ? _livePosition : playback?.Position,
            durationSeconds = _liveProvider == "youtube" ? _liveDuration : playback?.Duration,
            host = _options.EffectiveDeviceName, spotifyRunning, videoVisible = _liveVideoVisible && playback?.Visible == true,
            deviceVerified = _liveProvider == "youtube" && _liveVideoStarted && _livePhase is "playing" or "paused" or "ended",
            spotifyViewReady, visualMode = _liveVideoVisible ? "youtube" : _spotifyInFront ? "spotify" : "gforce",
            videoAttempt = _liveVideoAttempt, videoFailure = _liveVideoFailure, videoStatus = playback?.Status,
            displayFillVerified = playback?.DisplayFillVerified,
            displayRecovery = playback?.DisplayFillVerified == false ? "Choose Restore full screen on the YouTube page." : null,
            videoStarted = _liveProvider == "youtube" && _liveVideoStarted };
    }

    private async Task StopLivePresentationAsync(CancellationToken token)
    {
        var display = _liveDisplay;
        var request = _liveVideoRequest;
        var yieldedToPlayer = _liveVideoVisible;
        var releasedVideo = false;
        _liveVideoRequest = null;
        _liveVideoAttempt = null;
        _liveVideoFailure = null;
        _liveVideoVisible = false;
        _liveVideoStarted = false;
        _liveVisibleVideoRequest = null;
        _liveItemId = _liveProvider = _liveDisplay = null;
        _livePhase = "idle";
        _livePosition = _liveDuration = null;
        try
        {
            if (display is not null && request is not null && _youtube.Owns(display, request))
            {
                await _youtube.ReleaseAsync(display, token, request);
                releasedVideo = true;
            }
        }
        finally
        {
            if (yieldedToPlayer) _displays.YieldToExternalPlayer(null);
        }
        if (releasedVideo && display is not null && !_youtube.Active(display))
        {
            await _displays.AllowConfiguredBackgroundAsync(display);
            if (_displays.Select(display) is { } surface) await ClearLiveFadeAsync(surface, display, token);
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
        var playbackId = request.PlaybackRequestId ?? request.RequestId;
        if (_liveVideoRequest is null || playbackId != _liveVideoRequest) return;
        if (request.Source == "NexusLiveAudio")
        {
            if (name == "youtube.playing")
            {
                _liveVideoStarted = true;
                _livePhase = "playing";
            }
            else if (name is "youtube.stopped" or "youtube.failed")
            {
                _livePhase = name == "youtube.stopped" && _liveVideoStarted ? "ended" :
                    !_liveVideoStarted && _liveVideoFailure == LiveSpotifyStillPlaying ? "waiting" : "failed";
                if (_livePhase == "waiting") _liveVideoAttempt = null;
                _liveVideoRequest = null;
                _liveVideoVisible = false;
            }
            return;
        }
        if (name is "youtube.failed" or "youtube.stopped")
            _liveVideoRequest = _liveVisibleVideoRequest;
    }

    private void ReportLiveVideoFailure(ExperienceRequest request, Exception error)
    {
        if (_liveVideoRequest is null || (request.PlaybackRequestId ?? request.RequestId) != _liveVideoRequest) return;
        _liveVideoFailure = error switch
        {
            YouTubeWatchException watch => watch.Message,
            InvalidOperationException invalid when invalid.Message == LiveSpotifyStillPlaying => LiveSpotifyStillPlaying,
            TimeoutException => "YouTube playback timed out.",
            _ => "YouTube playback could not be confirmed."
        };
    }
}
