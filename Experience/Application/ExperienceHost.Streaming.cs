using System.Text.Json;
using PhotoBooth.Networking;

namespace Experience;

internal sealed partial class ExperienceHost
{
    private StreamingManager? _streaming;
    private readonly SpotifyApplication _spotifyApplication = new();
    private readonly SpotifyOutputRecovery _spotifyOutputRecovery = new(LivePlaybackHost);
    private bool _checkingSpotifyOutput;
    private nint _selectedSpotifyWindow;
    private TopmostGuard? _spotifyWindowGuard;
    private string? _spotifyDisplay;
    private string? _spotifySessionDisplay;
    private bool _spotifyInFront;
    private string _spotifyVisual = "gforce";
    private string? _spotifyAmbientRequestId;
    private TaskCompletionSource<bool>? _spotifyAmbientReady;
    private readonly YouTubeAmbientCatalog _ambientCatalog = new();
    private readonly SemaphoreSlim _spotifyViewGate = new(1);
    private static readonly System.Net.Http.HttpClient SpotifyControlsHttp = new(new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(5) };
    private bool _streamingTickAttached;
    private void StreamingTick(object? sender, EventArgs args)
    {
        _streaming?.Refresh();
        if (_spotifyInFront && _selectedSpotifyWindow != 0)
            YieldSpotifyDisplay(SpotifyApplication.WindowReady(_selectedSpotifyWindow)
                ? System.Windows.Forms.Screen.FromHandle(_selectedSpotifyWindow).DeviceName
                : null);
        CheckSpotifyOutput();
    }

    private void CheckSpotifyOutput()
    {
        if (_checkingSpotifyOutput || !IsLivePresentationHost || _standby || _liveItemId is not null ||
            _spotifySessionDisplay is null ||
            _spotifyOutputRecovery.Observe(_spotify.Current, DateTimeOffset.UtcNow) is not { } track) return;
        _checkingSpotifyOutput = true;
        _tasks.Run(async token =>
        {
            try
            {
                await _spotifyViewGate.WaitAsync(token);
                try
                {
                    if (_standby || _liveItemId is not null || _spotifySessionDisplay is null ||
                        !_spotifyOutputRecovery.Owns(track)) return;
                    if (await LiveSpotify().RestoreLiveDestinationAsync(track, track.Id, null, LivePlaybackHost, token,
                        requirePlayingOnNonComputer: true) is not null)
                        PhotoBooth.Diagnostics.Telemetry.Info("SpotifyOutputRecoverySubmitted", new { Host = LivePlaybackHost });
                }
                finally { _spotifyViewGate.Release(); }
            }
            catch (SpotifyApiException ex) when (ex.RetryAfter is { } retry)
            {
                _spotifyOutputRecovery.BackOff(DateTimeOffset.UtcNow + retry);
            }
            finally { _checkingSpotifyOutput = false; }
        }, "Restore the selected Spotify output");
    }

    private async Task PresentSpotifyAsync(MainWindow surface, string display, bool showSpotify, CancellationToken token)
    {
        _spotifySessionDisplay = display;
        _spotifyInFront = showSpotify;
        _displays.ShowSpotifyVisualization(display, showSpotify);
        YieldSpotifyDisplay(showSpotify ? display : null);
        try
        {
            DisposeSpotifyWindowGuard();
            _selectedSpotifyWindow = await _spotifyApplication.OpenWindowAsync(_options.Spotify, surface.Bounds, token, showSpotify);
            if (showSpotify)
            {
                _spotifyWindowGuard = new TopmostGuard(_selectedSpotifyWindow, System.Windows.Threading.Dispatcher.CurrentDispatcher,
                    () => !_standby && _spotifyInFront && SpotifyApplication.WindowReady(_selectedSpotifyWindow), () => null);
                _spotifyWindowGuard.EnsureTopmost("SpotifyPresentation");
            }
            _hotkeys.RegisterSpotifyView(true);
        }
        catch
        {
            ReleaseSpotifyPresentation();
            throw;
        }
    }

    private void DisposeSpotifyWindowGuard()
    {
        if (_spotifyWindowGuard is not { } guard) return;
        guard.Dispose();
        _spotifyWindowGuard = null;
        if (SpotifyApplication.WindowReady(_selectedSpotifyWindow)) TopmostGuard.ReleaseTopmost(_selectedSpotifyWindow);
    }

    private void ReleaseSpotifyPresentation()
    {
        DisposeSpotifyWindowGuard();
        _spotifyOutputRecovery.Stop();
        if (_spotifySessionDisplay is null) return;
        SpotifyApplication.MinimizeWindow(_selectedSpotifyWindow);
        _selectedSpotifyWindow = 0;
        _spotifySessionDisplay = null;
        _spotifyInFront = false;
        _hotkeys.RegisterSpotifyView(false);
        YieldSpotifyDisplay(null);
        _displays.ShowSpotifyVisualization(null, false);
    }

    private void ReportSpotifyAmbientFailure(ExperienceRequest request, Exception error)
    {
        ReportLiveVideoFailure(request, error);
        if (request.RequestId != _spotifyAmbientRequestId) return;
        var message = error is YouTubeWatchException ? error.Message : "YouTube could not start the ambient video.";
        _spotifyAmbientReady?.TrySetException(new InvalidOperationException(message, error));
    }

    private async Task StopSpotifyAmbientAsync(string display, CancellationToken token)
    {
        if (_spotifyAmbientRequestId is not { } requestId) return;
        _spotifyAmbientRequestId = null;
        if (!_youtube.Owns(display, requestId)) return;
        await _youtube.ReleaseAsync(display, token);
        await _displays.AllowConfiguredBackgroundAsync(display);
    }

    private async Task ShowSpotifyBackgroundAsync(MainWindow surface, string display, CancellationToken token, string? selection = null)
    {
        var visual = selection ?? _spotifyVisual;
        if (visual == "gforce")
        {
            await PresentSpotifyAsync(surface, display, false, token);
            _spotifyVisual = visual;
            return;
        }
        var previous = _spotifyAmbientRequestId;
        var requestId = Guid.NewGuid().ToString("N");
        _spotifyAmbientRequestId = requestId;
        _spotifyAmbientReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _youtube.Handle(surface, new ExperienceRequest
            {
                Experience = "youtube", Command = "play", Value = visual,
                RequestId = requestId, Source = "NexusHA", Loop = true, Mute = true,
            });
            if (!_youtube.Owns(display, requestId))
                throw new InvalidOperationException("Another presentation currently owns this display.");
            var readySeconds = 2 * Math.Min(20, _options.YouTube.ReadyTimeoutSeconds) + 8;
            if (!await _spotifyAmbientReady.Task.WaitAsync(TimeSpan.FromSeconds(readySeconds), token))
                throw new InvalidOperationException("YouTube could not play this ambient video.");
            _spotifyInFront = false;
            SpotifyApplication.MinimizeWindow(_selectedSpotifyWindow);
            YieldSpotifyDisplay(null);
            _displays.ShowSpotifyVisualization(null, false);
            _spotifyVisual = visual;
        }
        catch
        {
            _youtube.CancelPending(display, requestId);
            _spotifyAmbientRequestId = previous;
            throw;
        }
        finally { _spotifyAmbientReady = null; }
    }

    private async Task SelectSpotifyVisualAsync(string value, CancellationToken token)
    {
        await _spotifyViewGate.WaitAsync(token);
        try
        {
            if (_liveDisplay is not null) throw new InvalidOperationException("Live controls the presentation on this computer.");
            if (_standby) throw new InvalidOperationException("Experience is in standby.");
            var display = _spotifySessionDisplay ?? throw new InvalidOperationException("Select Spotify first.");
            var surface = _displays.Select(display) ?? throw new InvalidOperationException("Streaming display window is unavailable.");
            if (value != "gforce" && !await _ambientCatalog.ContainsAsync(_options.YouTube.AmbientPlaylistId, value, token))
                throw new InvalidOperationException("Choose a video from the Ambient Videos playlist.");
            if (value == "gforce") await StopSpotifyAmbientAsync(display, token);
            else if (value == _spotifyVisual && _spotifyAmbientRequestId is { } active && _youtube.Owns(display, active)) return;
            await ShowSpotifyBackgroundAsync(surface, display, token, value);
        }
        finally { _spotifyViewGate.Release(); }
    }

    private async Task ToggleSpotifyViewAsync(bool reload, CancellationToken token)
    {
        await _spotifyViewGate.WaitAsync(token);
        try
        {
            if (_liveDisplay is not null) throw new InvalidOperationException("Live controls the presentation on this computer.");
            if (_standby) throw new InvalidOperationException("Experience is in standby.");
            var display = _spotifySessionDisplay ?? throw new InvalidOperationException("Select Spotify before changing its view.");
            var surface = _displays.Select(display) ?? throw new InvalidOperationException("Streaming display window is unavailable.");
            var showSpotify = reload || !_spotifyInFront;
            await StopSpotifyAmbientAsync(display, token);
            if (showSpotify) await PresentSpotifyAsync(surface, display, true, token);
            else await ShowSpotifyBackgroundAsync(surface, display, token);
            if (reload) SpotifyApplication.ReloadWindow(_selectedSpotifyWindow);
        }
        finally { _spotifyViewGate.Release(); }
    }

    private void YieldSpotifyDisplay(string? display)
    {
        if (string.Equals(_spotifyDisplay, display, StringComparison.OrdinalIgnoreCase)) return;
        _spotifyDisplay = display;
        _displays.YieldToExternalPlayer(display);
    }

    private void ReceiveStreamingEvent(BroadcastEnvelope message)
    {
        if(message.Event!="streaming.requested")return;
        if (message.Body.TryGetProperty("action", out var actionField) && actionField.ValueKind == JsonValueKind.String &&
            actionField.GetString() is { } routedAction)
        {
            if (routedAction.StartsWith("live_", StringComparison.Ordinal)) { ReceiveLiveEvent(message, routedAction); return; }
            if (routedAction == "spotify_trivia_status")
            {
                _tasks.Run(token => SendSpotifyTriviaStatusAsync(message, token), "Read local Spotify song for trivia");
                return;
            }
        }
        _tasks.Run(async token=>{
            SpotifyControlsState? spotifyControls = null;
            SpotifyLibraryPage? spotifyLibrary = null;
            StreamingState? state=null;string? reason=null;string? display=null;
            var holdsViewGate = false;
            try{
                if(message.Device=="*"||message.IsExpired(DateTimeOffset.UtcNow))throw new ArgumentException("Streaming requires one named, live target.");
                var action = message.Body.TryGetProperty("action", out var command) ? command.GetString() ?? "" : "";
                var spotifyVolume = action is "spotify_volume_down" or "spotify_mute" or "spotify_volume_up";
                var antennaCommand = action is "antenna_stop" or "antenna_volume_down" or "antenna_mute" or "antenna_volume_up";
                var tvCommand = action is "broadcast_tv_stop" or "broadcast_tv_volume_down" or "broadcast_tv_mute" or "broadcast_tv_volume_up";
                var providerId = message.Body.TryGetProperty("providerId", out var requestedProvider) ? requestedProvider.GetString() : null;
                var broadcastTv = providerId == BroadcastTvPlayer.ProviderId;
                if (tvCommand && !broadcastTv) throw new ArgumentException("This command requires broadcast TV.");
                if (broadcastTv && action != "status" && IsLivePresentationHost && _liveItemId is not null)
                    throw new InvalidOperationException("Computer Beta is being used by Live.");
                if ((antennaCommand || providerId == CaptureStreamingBrowser.ProviderId) &&
                    !string.Equals(_options.EffectiveDeviceName, "BETA", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Antenna capture is configured on Beta only.");
                if (antennaCommand && providerId != CaptureStreamingBrowser.ProviderId)
                    throw new ArgumentException("This command requires Antenna.");
                var library = action is "spotify_library" or "spotify_search" or "spotify_tracks" or "spotify_recent";
                var changePlayback = action is "spotify_seek" or "spotify_shuffle" or "spotify_repeat" or "spotify_queue" or "playlist";
                if(!antennaCommand && !tvCommand && !spotifyVolume && !library && !changePlayback && action is not ("spotify_ambient" or "spotify_visual" or "select" or "stop" or "status" or "play" or "pause" or "next" or "previous" or "spotify_status" or "spotify_transfer" or "spotify_reload" or "spotify_toggle_view"))throw new ArgumentException("Unknown streaming action.");
                if (action is "select" or "stop") await InterruptLiveAsync(token);
                if (antennaCommand || tvCommand || action is "select" or "stop" or "spotify_transfer")
                {
                    await _spotifyViewGate.WaitAsync(token);
                    holdsViewGate = true;
                    if (message.IsExpired(DateTimeOffset.UtcNow)) throw new InvalidOperationException("Streaming request expired.");
                }
                var catalog=StreamingCatalog.Load();
                try
                {
                    display = catalog.Display(_options, System.Windows.Forms.Screen.AllScreens.Select(s => s.DeviceName).ToArray());
                }
                catch (InvalidOperationException) when ((providerId == CaptureStreamingBrowser.ProviderId || broadcastTv) &&
                    action is "status" or "antenna_stop" or "broadcast_tv_stop")
                {
                    // Readback and release remain useful when the configured monitor is disconnected.
                }
                _streaming ??= new(provider => provider.Id switch
                {
                    CaptureStreamingBrowser.ProviderId => new CaptureStreamingBrowser(_options.Capture),
                    BroadcastTvPlayer.ProviderId => new BroadcastTvPlayer(),
                    _ => new StreamingBrowser()
                });
                if(!_streamingTickAttached){_audioPoll.Tick+=StreamingTick;_streamingTickAttached=true;}
                if (action is "select" or "stop" && _spotifySessionDisplay is { } spotifyDisplay)
                {
                    await StopSpotifyAmbientAsync(spotifyDisplay, token);
                    _spotifyVisual = "gforce";
                }
                if(action=="select"){
                    _spotifyOutputRecovery.Stop();
                    if (display is null) throw new InvalidOperationException("Streaming display is unavailable.");
                    if(_standby)throw new InvalidOperationException("Experience is in standby.");
                    var selected = providerId switch
                    {
                        CaptureStreamingBrowser.ProviderId => new StreamingProvider(CaptureStreamingBrowser.ProviderId, "Antenna", ""),
                        BroadcastTvPlayer.ProviderId => new StreamingProvider(BroadcastTvPlayer.ProviderId, "TV",
                            message.Body.TryGetProperty("value", out var channel) ? channel.GetString() ?? "" : ""),
                        _ => catalog.Provider(providerId ?? "")
                    };
                    if (broadcastTv) _ = BroadcastTvPlayer.ChannelUri(selected.Url);
                    var surface=_displays.Select(display)??throw new InvalidOperationException("Streaming display window is unavailable.");
                    if (selected.Id == "spotify")
                    {
                        var replacingBrowser = _streaming.State.ActiveProviderId is not null;
                        await _streaming.StopAsync(token);
                        await _youtube.ReleaseAsync(display, token);
                        if (replacingBrowser) await _displays.AllowConfiguredBackgroundAsync(display);
                        await PresentSpotifyAsync(surface, display, _options.Spotify.ShowWindowFirst, token);
                        state = StreamingSelection();
                        var spotify = new SpotifyPlaybackClient(SpotifyControlsHttp, new(SpotifyAuthorizationStore.DefaultPath));
                        var player = await spotify.ActivateLocalDeviceAsync(Environment.MachineName, token,
                            requireComputer: IsLivePresentationHost);
                        if (IsLivePresentationHost) _spotifyOutputRecovery.Start(player, DateTimeOffset.UtcNow);
                    }
                    else
                    {
                        ReleaseSpotifyPresentation();
                        await _youtube.ReleaseAsync(display,token);
                        await _configuration.Store.EnsureBackgroundMaskAsync(display,token);
                        await _configuration.ReloadAsync();
                        await _displays.SuppressBackgroundSourceAsync(display,true,token);
                        state=await _streaming.SelectAsync(selected,surface,()=>message.IsExpired(DateTimeOffset.UtcNow),token);
                    }
                }else if(action=="stop"){
                    var wasActive=_streaming.State.ActiveProviderId is not null;
                    ReleaseSpotifyPresentation();
                    await _streaming.StopAsync(token);
                    if(wasActive && display is not null)await _displays.SuppressBackgroundSourceAsync(display,false,token);
                    state=_streaming.State;
                }
                else if (antennaCommand)
                {
                    var wasAntenna = _streaming.State.ActiveProviderId == CaptureStreamingBrowser.ProviderId;
                    if (action != "antenna_stop" && _standby) throw new InvalidOperationException("Experience is in standby.");
                    await _streaming.AntennaCommandAsync(action, token);
                    if (action == "antenna_stop" && wasAntenna && display is not null)
                        await _displays.SuppressBackgroundSourceAsync(display, false, token);
                    state = StreamingSelection();
                }
                else if (tvCommand)
                {
                    var wasTv = _streaming.State.ActiveProviderId == BroadcastTvPlayer.ProviderId;
                    if (action != "broadcast_tv_stop" && _standby) throw new InvalidOperationException("Experience is in standby.");
                    await _streaming.BroadcastTvCommandAsync(action, token);
                    if (action == "broadcast_tv_stop" && wasTv && display is not null)
                        await _displays.SuppressBackgroundSourceAsync(display, false, token);
                    state = StreamingSelection();
                }
                else if (action == "status") state = StreamingSelection();
                else if (action is "spotify_reload" or "spotify_toggle_view")
                {
                    if (_standby) throw new InvalidOperationException("Experience is in standby.");
                    if (_spotifySessionDisplay is null) throw new InvalidOperationException("Select Spotify before changing its view.");
                    display = _spotifySessionDisplay;
                    await ToggleSpotifyViewAsync(action == "spotify_reload", token);
                    state = StreamingSelection();
                }
                else if (action is "spotify_ambient" or "spotify_visual")
                {
                    if (!message.Body.TryGetProperty("providerId", out var provider) || provider.GetString() != "spotify")
                        throw new ArgumentException("This command requires Spotify.");
                    if (action == "spotify_ambient")
                    {
                        var offset = message.Body.TryGetProperty("offset", out var page) && page.TryGetInt32(out var position) ? position : 0;
                        if (offset is < 0 or > 1000) throw new ArgumentException("Invalid ambient video page.");
                        spotifyLibrary = await _ambientCatalog.PageAsync(_options.YouTube.AmbientPlaylistId, offset, token);
                    }
                    else
                    {
                        var value = message.Body.TryGetProperty("value", out var argument) ? argument.GetString() : null;
                        await SelectSpotifyVisualAsync(value ?? "", token);
                    }
                    state = StreamingSelection();
                }
                else if (library || changePlayback)
                {
                    if (!message.Body.TryGetProperty("providerId", out var provider) || provider.GetString() != "spotify")
                        throw new ArgumentException("This command requires Spotify.");
                    var valueName = action == "playlist" ? "playlistId" : "value";
                    var value = message.Body.TryGetProperty(valueName, out var argument) && argument.ValueKind == JsonValueKind.String
                        ? argument.GetString() ?? "" : "";
                    var offset = message.Body.TryGetProperty("offset", out var page) && page.ValueKind == JsonValueKind.Number &&
                        page.TryGetInt32(out int position) ? position : 0;
                    if (offset is < 0 or > 1000) throw new ArgumentException("Invalid Spotify page.");
                    var spotify = new SpotifyPlaybackClient(SpotifyControlsHttp, new(SpotifyAuthorizationStore.DefaultPath));
                    if (library) spotifyLibrary = await spotify.LibraryAsync(action, value, offset, token);
                    else await spotify.ChangePlaybackAsync(action, value, token);
                    state = StreamingSelection();
                }
                else if (spotifyVolume || action is "spotify_status" or "spotify_transfer")
                {
                    var destination = action == "spotify_transfer" && message.Body.TryGetProperty("destinationId", out var id) ? id.GetString() : null;
                    if (action == "spotify_transfer" && string.IsNullOrWhiteSpace(destination))
                        throw new ArgumentException("Select a Spotify destination.");
                    var spotify = new SpotifyPlaybackClient(SpotifyControlsHttp, new(SpotifyAuthorizationStore.DefaultPath));
                    if (destination is not null) _spotifyOutputRecovery.Stop();
                    spotifyControls = await spotify.ControlsAsync(destination, token, spotifyVolume ? action : null);
                    if (destination is not null && IsLivePresentationHost && _spotifySessionDisplay is not null &&
                        _liveItemId is null)
                        _spotifyOutputRecovery.Start(spotifyControls.Playback, DateTimeOffset.UtcNow);
                    state = StreamingSelection();
                }
                else
                {
                    if (_standby) throw new InvalidOperationException("Experience is in standby.");
                    if (!message.Body.TryGetProperty("providerId", out var provider) || provider.GetString() != "spotify")
                        throw new ArgumentException("Playback controls require Spotify.");
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(4));
                        try { await SpotifyApplication.SendTransportAsync(action, deadline.Token); }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        { throw new InvalidOperationException("Spotify's playback session did not respond."); }
                    }
                    state = StreamingSelection();
                }
            }catch(OperationCanceledException)when(token.IsCancellationRequested){return;}
            catch(Exception ex){
                reason=ex.Message;
                if (_spotifyDisplay is not null && !SpotifyApplication.WindowReady(_selectedSpotifyWindow)) YieldSpotifyDisplay(null);
                PhotoBooth.Diagnostics.Telemetry.Warning("StreamingRequestFailed",new{Reason=reason,Display=display},message.RequestId);
                if(display is not null&&_streaming?.State.ActiveProviderId is null)
                    try{await _displays.SuppressBackgroundSourceAsync(display,false,token);}catch(Exception){ }
            }
            finally { if (holdsViewGate) _spotifyViewGate.Release(); }
            var reply=BroadcastEnvelope.Create(_options,"event","*",new{
                input="streaming",@event=reason is null?"streaming.completed":"streaming.failed",
                commandRequestId=message.RequestId,stateVerified=reason is null,
                activeProviderId=state?.ActiveProviderId,retainedProviderIds=state?.RetainedProviderIds??[],
                windowReady=state?.WindowReady??false,displayName=display,reason,
                antennaControls = state?.Antenna is { } antenna ? new { volume = antenna.Volume, muted = antenna.Muted } : null,
                broadcastTv = state?.BroadcastTv is { } tv ? new { channel = tv.Channel, volume = tv.Volume, muted = tv.Muted } : null,
                spotifyVisual = _spotifyVisual,
                spotifyInFront = _spotifySessionDisplay is not null && _spotifyInFront,
                spotifyLibrary = spotifyLibrary is null ? null : new
                {
                    rows = spotifyLibrary.Rows.Select(row => new[] { row.Id, ClipSpotifyLabel(row.Label, 28) }),
                    next = spotifyLibrary.Next
                },
                spotifyControls = spotifyControls is null ? null : new {
                    c = spotifyControls.CanTransfer,
                    v = spotifyControls.CanAdjustVolume,
                    d = spotifyControls.Destinations.OrderByDescending(d => d.Active || IsSpotifyShortcut(d.Name)).Take(8)
                        .Select(d => new object?[] {d.Key, ClipSpotifyLabel(d.Name, 26), d.Active, d.Restricted}),
                    p = new {t = ClipSpotifyLabel(spotifyControls.Playback.Title, 40),
                        a = ClipSpotifyLabel(spotifyControls.Playback.Artist, 32),
                        i = SpotifyTrackId(spotifyControls.Playback.ItemId),
                        g = SpotifyArtworkId(spotifyControls.Playback.Artwork),
                        h = spotifyControls.Playback.Shuffle, r = spotifyControls.Playback.Repeat,
                        s = spotifyControls.Playback.Playing, e = spotifyControls.Playback.PositionSeconds,
                        l = spotifyControls.Playback.DurationSeconds,
                        n = ClipSpotifyLabel(spotifyControls.Playback.DeviceName, 32)}
                },
            },chain:spotifyControls is null && spotifyLibrary is null ? BroadcastChain.From(message) : null,
                context:spotifyControls is null && spotifyLibrary is null ? message.Context : null);
            await UdpBroadcastSender.SendAsync(reply,_options,token);
        },"Handle streaming provider event");
    }

    private static string? ClipSpotifyLabel(string? label, int limit) => label?.Length > limit ? label[..limit] : label;
    private static bool IsSpotifyShortcut(string device) =>
        new[] { "Alpha", "Common Areas", "Everywhere" }.Contains(device, StringComparer.OrdinalIgnoreCase);
    private static string? SpotifyTrackId(string? uri) =>
        uri is { Length: 36 } && uri.StartsWith("spotify:track:", StringComparison.Ordinal) ? uri[14..] : null;
    private static string? SpotifyArtworkId(string? url)
    {
        const string prefix = "https://i.scdn.co/image/";
        return url?.StartsWith(prefix, StringComparison.Ordinal) == true && url.Length <= prefix.Length + 64 ? url[prefix.Length..] : null;
    }

    private StreamingState StreamingSelection()
    {
        var state = _streaming!.State;
        return _selectedSpotifyWindow != 0 && _spotifyApplication.ProcessIds().Length != 0
            ? state with { ActiveProviderId = "spotify", WindowReady = !_standby && (!_spotifyInFront || SpotifyApplication.WindowReady(_selectedSpotifyWindow)) }
            : state;
    }
}
