using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;
using PhotoBooth.Networking;

namespace Experience;

// Only fixed, locally classified messages are used for Live status. Never include
// arbitrary page URLs, titles, or text from the provider in these errors.
internal sealed class YouTubeWatchException(string message) : InvalidOperationException(message) { }

internal sealed record YouTubeWatchSample(bool Target, bool Video, bool Advertisement, bool Error, bool Fullscreen,
    bool Paused, bool Ended, bool MediaReady, double Position, bool Restarted,
    string Page = "unknown", bool Player = false, bool Hidden = false, bool FullscreenEnabled = false,
    string FullscreenFailure = "none", bool Focused = false, bool FullscreenAttempted = false, double? Duration = null);

internal enum YouTubeFullscreenGesture { PlayerShortcut, FullscreenButton }

// An HTML element existing on the watch page is insufficient: wait for the requested
// non-advertisement video to advance in fullscreen, and detect a later stall or stop.
internal sealed class YouTubeWatchPlayback
{
    private double? _previous;
    private double? _lastVideoPosition;
    private TimeSpan _lastProgress;
    private bool _videoAdvanced, _videoAdvancing;
    private TimeSpan? _fullscreenWaitingSince;
    private TimeSpan _lastFullscreenGesture;
    private int _fullscreenGestures;
    internal bool Ready { get; private set; }
    internal bool Ended { get; private set; }

    internal string NotReadyReason(YouTubeWatchSample? sample)
    {
        if (sample is null) return "Watch page playback could not be inspected.";
        if (sample.Page == "consent") return "YouTube requires cookie consent in the dedicated watch profile.";
        if (sample.Page == "signin") return "YouTube requires sign-in in the dedicated watch profile.";
        if (!sample.Target) return sample.Page switch
        {
            "blank" => "The YouTube watch page did not finish navigating.",
            "watch" => "YouTube navigated away from the requested video.",
            _ => "The browser did not reach the requested YouTube watch page."
        };
        if (!sample.Player) return "YouTube watch page did not initialize its player.";
        if (sample.Advertisement) return "YouTube was still showing an advertisement.";
        if (!sample.Video || !sample.MediaReady) return "YouTube did not load a playable video stream.";
        if (sample.Paused) return "YouTube video remained paused.";
        if (!sample.Fullscreen && !sample.FullscreenEnabled) return "The watch page does not permit fullscreen playback.";
        if (!sample.Fullscreen && sample.FullscreenFailure != "none") return sample.FullscreenFailure switch
        {
            "NotAllowedError" or "SecurityError" => "YouTube fullscreen request was denied authorization.",
            "TypeError" or "AbortError" => "The browser rejected the YouTube fullscreen request.",
            _ => "YouTube fullscreen could not be established."
        };
        if (sample.Hidden) return "The staged watch page became hidden before playback confirmation.";
        if (!sample.Fullscreen && _videoAdvanced) return "YouTube video advanced but fullscreen was not confirmed.";
        if (!sample.Fullscreen && !sample.Focused) return "The watch page did not gain active focus for fullscreen.";
        if (!sample.Fullscreen) return "YouTube fullscreen and video progress were not confirmed.";
        return "YouTube fullscreen opened but video playback did not advance.";
    }

    internal void Observe(YouTubeWatchSample sample, TimeSpan elapsed, bool paused, bool loop)
    {
        _videoAdvancing = false;
        if (sample.Page is "consent" or "signin") throw new YouTubeWatchException(NotReadyReason(sample));
        if (sample.Error) throw new YouTubeWatchException("YouTube watch playback is unavailable.");
        if (Ready && (!sample.Target || sample.Advertisement || (!paused && !sample.Fullscreen)))
            throw new YouTubeWatchException("YouTube left the requested fullscreen video.");
        if (sample.Target && sample.Video && !sample.Advertisement && sample.Ended && !loop)
        {
            if (!Ready) throw new YouTubeWatchException("YouTube video ended before playback was confirmed.");
            Ended = true;
            return;
        }
        if (paused || sample.Restarted)
        {
            _previous = null;
            _lastVideoPosition = null;
            _lastProgress = elapsed;
            return;
        }
        if (sample.Target && sample.Video && sample.MediaReady && !sample.Advertisement && !sample.Paused && double.IsFinite(sample.Position))
        {
            if (_lastVideoPosition is { } videoPosition && sample.Position > videoPosition + 0.02)
                _videoAdvanced = _videoAdvancing = true;
            _lastVideoPosition = sample.Position;
        }
        else _lastVideoPosition = null;
        if (sample.Target && sample.Video && sample.MediaReady && !sample.Advertisement && sample.Fullscreen && !sample.Paused &&
            double.IsFinite(sample.Position) && sample.Position >= 0)
        {
            if (_previous is { } previous && (sample.Position > previous + 0.02 || loop && sample.Position < previous - 0.2))
            {
                Ready = true;
                _lastProgress = elapsed;
            }
            _previous = sample.Position;
        }
        else _previous = null;
        if (Ready && elapsed - _lastProgress >= TimeSpan.FromSeconds(8))
            throw new YouTubeWatchException("YouTube watch playback stopped progressing.");
    }

    // The normal DOM fullscreen request may be denied by the browser's activation
    // policy. Try the official player's controls using trusted local CDP key events.
    // Never send a toggle after confirmation or while unrelated media is displayed.
    internal YouTubeFullscreenGesture? NextFullscreenGesture(YouTubeWatchSample sample, TimeSpan elapsed, bool paused)
    {
        if (Ready || paused || !sample.Target || sample.Page != "watch" || sample.Error || sample.Advertisement ||
            !sample.Video || !sample.MediaReady || sample.Paused || sample.Ended || sample.Fullscreen || !sample.FullscreenAttempted)
            return null;
        _fullscreenWaitingSince ??= elapsed;
        if (!_videoAdvancing || _fullscreenGestures >= 2) return null;
        if (_fullscreenGestures == 0 && sample.FullscreenFailure == "none" && elapsed - _fullscreenWaitingSince.Value < TimeSpan.FromSeconds(1)) return null;
        if (_fullscreenGestures > 0 && elapsed - _lastFullscreenGesture < TimeSpan.FromSeconds(2)) return null;
        _lastFullscreenGesture = elapsed;
        return _fullscreenGestures++ == 0 ? YouTubeFullscreenGesture.PlayerShortcut : YouTubeFullscreenGesture.FullscreenButton;
    }
}

// Native YouTube watch page for Live. Exclusive audio and legacy muted visuals
// use the same owned browser and confirmed playback lifecycle.
internal sealed class YouTubeWatchPlayer : IYouTubePlayer
{
    private sealed record Settings(bool Loop, bool Paused, bool Mute, double Volume, long Restart = 0);
    private sealed record Placement(Rectangle Bounds, nint Experience);
    private readonly BackgroundBrowser _browser;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private readonly object _visibility = new();
    private volatile Settings _settings;
    private volatile string _status = "Waiting for YouTube watch page";
    private volatile bool _ready, _failed, _standby, _disposed;
    private volatile YouTubeWatchException? _failure;
    private bool _revealed;
    private Placement? _placement;
    private double _position = double.NaN, _duration = double.NaN;
    private static readonly JsonSerializerOptions SampleJson = new(JsonSerializerDefaults.Web);

    public string Status => _status;
    public bool HasExited => _disposed || _failed || _browser.HasExited;
    public Exception? Failure => _failure;
    public double? PositionSeconds
    {
        get { var position = Volatile.Read(ref _position); return double.IsFinite(position) ? position : null; }
    }

    public double? DurationSeconds
    {
        get { var duration = Volatile.Read(ref _duration); return double.IsFinite(duration) ? duration : null; }
    }

    internal YouTubeWatchPlayer(ExperienceRequest request, YouTubeOptions options, string display)
    {
        var video = YouTubeVideo.Parse(request.Value);
        var exclusiveAudio = request.Source == "NexusLiveAudio";
        _settings = new(request.Loop, false, request.Mute || exclusiveAudio, request.VolumePercent);
        var root = string.IsNullOrWhiteSpace(options.BrowserProfileDirectory)
            ? Path.Combine(ApplicationPaths.DataRoot(), "YouTube", "BrowserProfiles")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.BrowserProfileDirectory));
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(display.ToUpperInvariant())))[..16];
        var profile = Path.Combine(root, name + "-watch");
        string[] arguments = ["--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
            "--disable-renderer-backgrounding", "--disable-background-timer-throttling"];
        // Exclusive audio is muted during startup in the owned page. The
        // permanent browser switch is suitable only for legacy muted visuals.
        if (!exclusiveAudio && request.Mute) arguments = [.. arguments, "--mute-audio"];
        _browser = new(options.ExecutablePath, profile, "about:blank", BackgroundBrowserControl.RemoveStalePort,
            arguments, startParked: true);
        // The manager also has its own readiness timeout. Complete our diagnostic
        // first, leaving time for the manager to report the classified failure.
        var readySeconds = Math.Max(0.25, Math.Min(30, options.ReadyTimeoutSeconds) - 1);
        _worker = Task.Run(() => MonitorAsync(profile, video.Id, exclusiveAudio, readySeconds, _stop.Token));
    }

    public Task WaitPlayingAsync(CancellationToken cancellation) => _playing.Task.WaitAsync(cancellation);

    public void Update(bool loop, bool mute, double volume) => _settings = _settings with { Loop = loop, Mute = mute, Volume = volume };
    public void SetPaused(bool paused) => _settings = _settings with { Paused = paused };
    public void Restart() => _settings = _settings with { Restart = _settings.Restart + 1, Paused = false };

    public void SetStandby(bool standby)
    {
        lock (_visibility)
        {
            if (_disposed || _standby == standby) return;
            _standby = standby;
            _browser.SetStandby(standby);
        }
    }

    public void Place(Rectangle bounds, nint experience)
    {
        lock (_visibility)
        {
            _placement = new(bounds, experience);
            if (!_ready || _disposed || _standby || _failed) return;
            _revealed = true;
            _browser.Place(bounds, experience);
        }
    }

    private bool ParkBeforeReveal(bool positionWindow = false)
    {
        lock (_visibility)
        {
            return _revealed || !_disposed && !_standby && _browser.Park(positionWindow ? _placement?.Bounds : null);
        }
    }

    private async Task MonitorAsync(string profile, string videoId, bool exclusiveAudio, double readySeconds, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(readySeconds);
        var playback = new YouTubeWatchPlayback();
        using var readiness = CancellationTokenSource.CreateLinkedTokenSource(token);
        readiness.CancelAfter(TimeSpan.FromSeconds(readySeconds));
        var startupToken = readiness.Token;
        YouTubeWatchSample? lastSample = null;
        var phase = "window";
        try
        {
            while (!_browser.HasWindow || !ParkBeforeReveal(positionWindow: true))
            {
                startupToken.ThrowIfCancellationRequested();
                if (HasExited || watch.Elapsed.TotalSeconds >= readySeconds)
                    throw new YouTubeWatchException("The owned YouTube watch window did not restore.");
                await Task.Delay(75, startupToken);
            }
            phase = "control";
            using var control = await BackgroundBrowserControl.ConnectAsync(profile, _browser, deadline, startupToken);
            try { await control.ExecuteAsync("Emulation.setFocusEmulationEnabled", new { enabled = true }, startupToken); }
            catch (InvalidOperationException) { } // Some browser versions do not implement focus emulation.
            // Install the mute guard before navigation, including media created
            // by the page before our first playback poll. Controlled play below
            // starts the exclusive video only after its muted state is applied.
            if (exclusiveAudio)
                await control.ExecuteAsync("Page.addScriptToEvaluateOnNewDocument", new { source = StartupMuteScript(videoId) }, startupToken);
            phase = "navigation";
            using (var navigation = await control.CallAsync("Page.navigate",
                new { url = "https://www.youtube.com/watch?v=" + videoId + (exclusiveAudio ? "&autoplay=0" : "&autoplay=1") }, startupToken))
                if (navigation.RootElement.TryGetProperty("errorText", out _))
                    throw new YouTubeWatchException("The YouTube watch page could not be opened.");
            phase = "playback";
            long restart = 0;
            while (true)
            {
                var phaseToken = playback.Ready ? token : startupToken;
                phaseToken.ThrowIfCancellationRequested();
                if (_browser.HasExited || _browser.IsHung) throw new YouTubeWatchException("The owned YouTube watch browser exited or stopped responding.");
                if (!playback.Ready && watch.Elapsed.TotalSeconds >= readySeconds)
                    throw new YouTubeWatchException(playback.NotReadyReason(lastSample));
                var settings = _settings;
                bool paused = settings.Paused || _standby;
                YouTubeWatchSample? sample;
                try
                {
                    using var result = await control.CallAsync("Runtime.evaluate", new
                    {
                        expression = WatchExpression(videoId, paused, settings.Loop, settings.Restart != restart, settings.Mute, settings.Volume),
                        returnByValue = true,
                        userGesture = true
                    }, phaseToken);
                    sample = result.RootElement.TryGetProperty("exceptionDetails", out _) ||
                        !result.RootElement.GetProperty("result").TryGetProperty("value", out var value)
                        ? null : value.Deserialize<YouTubeWatchSample>(SampleJson);
                }
                catch (InvalidOperationException) when (!playback.Ready && watch.Elapsed.TotalSeconds < readySeconds)
                {
                    sample = null; // The page's JavaScript context may be changing during navigation.
                }
                ParkBeforeReveal();
                if (sample is not null)
                {
                    lastSample = sample;
                    if (sample.Restarted) restart = settings.Restart;
                    if (sample.Target && sample.Video && !sample.Advertisement && double.IsFinite(sample.Position))
                        Interlocked.Exchange(ref _position, sample.Position);
                    if (sample.Target && !sample.Advertisement && sample.Duration is { } duration && double.IsFinite(duration) && duration > 0)
                        Interlocked.Exchange(ref _duration, duration);
                    playback.Observe(sample, watch.Elapsed, paused, settings.Loop);
                    if (playback.NextFullscreenGesture(sample, watch.Elapsed, paused) is { } gesture)
                        await SendFullscreenGestureAsync(control, videoId, gesture, phaseToken);
                    if (playback.Ended) { _status = "Ended"; return; }
                    if (playback.Ready)
                    {
                        _status = paused ? "Paused" : "Playing";
                        _ready = true;
                        _playing.TrySetResult();
                    }
                }
                else if (playback.Ready) throw new YouTubeWatchException("YouTube watch playback could no longer be verified.");
                await Task.Delay(250, playback.Ready ? token : startupToken);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _playing.TrySetCanceled(token); }
        catch (Exception error)
        {
            _failure = error as YouTubeWatchException ?? new YouTubeWatchException(phase switch
            {
                "window" => "The owned YouTube watch window did not restore.",
                "control" => "The private YouTube browser control channel did not become ready.",
                "navigation" => "The YouTube watch page could not be opened.",
                _ => playback.Ready ? "YouTube watch playback could no longer be verified." : playback.NotReadyReason(lastSample)
            });
            _status = "Failed: " + _failure.Message;
            _failed = true;
            _playing.TrySetException(_failure);
        }
    }

    private static string StartupMuteScript(string videoId) => $$"""
        (()=>{
            if(location.origin!=='https://www.youtube.com'||location.pathname!=='/watch'||
                new URLSearchParams(location.search).get('v')!=={{JsonSerializer.Serialize(videoId)}})return;
            globalThis.__saftWatchMutePending=true;
            const silence=media=>{
                if(!globalThis.__saftWatchMutePending||!(media instanceof HTMLMediaElement))return;
                if(!media.muted)media.muted=true;
                if(media.volume!==0)media.volume=0;
            };
            for(const event of ['loadstart','loadedmetadata','play','playing','volumechange'])
                document.addEventListener(event,e=>silence(e.target),true);
            const observer=new MutationObserver(records=>{
                if(!globalThis.__saftWatchMutePending){observer.disconnect();return;}
                for(const record of records)for(const node of record.addedNodes){
                    silence(node);
                    if(node instanceof Element)node.querySelectorAll('audio,video').forEach(silence);
                }
            });
            observer.observe(document,{childList:true,subtree:true});
        })()
        """;

    private static string WatchExpression(string videoId, bool paused, bool loop, bool restart, bool mute, double volume) => $$"""
        (()=>{
            const sample={target:false,player:false,video:false,advertisement:false,error:false,fullscreen:false,
                paused:true,ended:false,mediaReady:false,position:0,restarted:false,page:'other',hidden:document.hidden,
                fullscreenEnabled:document.fullscreenEnabled,fullscreenFailure:'none',focused:document.hasFocus(),fullscreenAttempted:false};
            if(location.href==='about:blank')sample.page='blank';
            else if(location.hostname==='consent.youtube.com'||location.hostname==='consent.google.com')sample.page='consent';
            else if(location.hostname==='accounts.google.com')sample.page='signin';
            else if(location.origin==='https://www.youtube.com'&&location.pathname==='/watch')sample.page='watch';
            // Never control unrelated pages, including consent or sign-in pages.
            sample.target=location.origin==='https://www.youtube.com' && location.pathname==='/watch' &&
                new URLSearchParams(location.search).get('v')==={{JsonSerializer.Serialize(videoId)}};
            if(!sample.target)return sample;
            const player=document.getElementById('movie_player');
            const visible=e=>e&&e.getClientRects().length>0&&getComputedStyle(e).visibility!=='hidden'&&getComputedStyle(e).opacity!=='0';
            if(visible(document.querySelector('ytd-consent-bump-v2-lightbox')))sample.page='consent';
            sample.player=!!player;
            sample.error=!!(visible(player?.querySelector('.ytp-error')) ||
                visible(document.querySelector('ytd-playability-error-supported-renderers #reason')));
            if(sample.error&&(/sign\s*in|sign-in/i.test(player?.querySelector('.ytp-error')?.textContent||'')||
                /sign\s*in|sign-in/i.test(document.querySelector('ytd-playability-error-supported-renderers #reason')?.textContent||'')))
                sample.page='signin';
            if(!player||sample.error||sample.page==='consent')return sample;
            const video=player.querySelector('video.html5-main-video')||player.querySelector('video');
            if(!video)return sample;
            sample.video=true;
            sample.advertisement=player.classList.contains('ad-showing')||player.classList.contains('ad-interrupting');
            sample.fullscreen=document.fullscreenElement===player||player.contains(document.fullscreenElement);
            const silence={{(mute ? "true" : "false")}}||sample.advertisement||!sample.fullscreen;
            globalThis.__saftWatchMutePending=silence;
            video.muted=silence;video.volume=silence?0:{{JsonSerializer.Serialize(Math.Clamp(volume / 100, 0, 1))}};video.loop={{(loop ? "true" : "false")}};
            if({{(restart ? "true" : "false")}}&&!sample.advertisement&&video.readyState>0){video.currentTime=0;sample.restarted=true;}
            if({{(paused ? "true" : "false")}}){if(!video.paused)video.pause();}
            else if(video.paused&&!video.ended){video.play().catch(()=>{});}
            sample.mediaReady=video.readyState>=2&&video.videoWidth>0&&video.videoHeight>0;
            const failure=globalThis.__saftWatchFullscreenFailure;
            if(['NotAllowedError','TypeError','SecurityError','AbortError','other'].includes(failure))sample.fullscreenFailure=failure;
            sample.fullscreenAttempted=!!globalThis.__saftWatchFullscreenAttempted;
            if(!sample.fullscreenAttempted&&!sample.fullscreen&&!sample.advertisement&&!video.paused&&sample.mediaReady&&sample.page==='watch'){
                sample.fullscreenAttempted=globalThis.__saftWatchFullscreenAttempted=true;
                if(player.requestFullscreen)player.requestFullscreen().then(()=>{globalThis.__saftWatchFullscreenFailure='none';},error=>{
                    globalThis.__saftWatchFullscreenFailure=['NotAllowedError','TypeError','SecurityError','AbortError'].includes(error?.name)?error.name:'other';
                });
            }
            sample.error=!!video.error;
            sample.paused=video.paused;sample.ended=video.ended;
            sample.position=Number.isFinite(video.currentTime)?video.currentTime:0;
            sample.duration=Number.isFinite(video.duration)?video.duration:null;
            return sample;
        })()
        """;

    private static async Task SendFullscreenGestureAsync(BackgroundBrowserControl control, string videoId,
        YouTubeFullscreenGesture gesture, CancellationToken token)
    {
        // Focus only a DOM element in the owned page. Never focus the physical desktop
        // window, use global input, or act on sign-in/consent or other video pages.
        var expression = $$"""
            (()=>{
                if(location.origin!=='https://www.youtube.com'||location.pathname!=='/watch'||
                    new URLSearchParams(location.search).get('v')!=={{JsonSerializer.Serialize(videoId)}}||document.fullscreenElement)return false;
                const player=document.getElementById('movie_player');
                const video=player?.querySelector('video.html5-main-video')||player?.querySelector('video');
                const visible=e=>e&&e.getClientRects().length>0&&getComputedStyle(e).visibility!=='hidden'&&getComputedStyle(e).opacity!=='0';
                if(!video||video.paused||video.ended||video.error||video.readyState<2||
                    player.classList.contains('ad-showing')||player.classList.contains('ad-interrupting')||
                    visible(player.querySelector('.ytp-error'))||visible(document.querySelector('ytd-consent-bump-v2-lightbox'))||
                    visible(document.querySelector('ytd-playability-error-supported-renderers #reason')))return false;
                const target={{(gesture == YouTubeFullscreenGesture.PlayerShortcut ? "player" : "player.querySelector('button.ytp-fullscreen-button')")}};
                if(!target)return false;
                target.focus({preventScroll:true});return document.activeElement===target;
            })()
            """;
        try
        {
            using var result = await control.CallAsync("Runtime.evaluate", new { expression, returnByValue = true }, token);
            if (!result.RootElement.GetProperty("result").TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.True) return;
            var shortcut = gesture == YouTubeFullscreenGesture.PlayerShortcut;
            var key = shortcut ? "f" : "Enter";
            var code = shortcut ? "KeyF" : "Enter";
            var virtualKey = shortcut ? 70 : 13;
            await control.ExecuteAsync("Input.dispatchKeyEvent", new { type = "keyDown", key, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey }, token);
            await control.ExecuteAsync("Input.dispatchKeyEvent", new { type = "keyUp", key, code, windowsVirtualKeyCode = virtualKey, nativeVirtualKeyCode = virtualKey }, token);
        }
        catch (InvalidOperationException) { } // Continue polling; the other bounded attempt or final diagnostic can recover.
    }

    public async ValueTask DisposeAsync()
    {
        lock (_visibility)
        {
            if (_disposed) return;
            _disposed = true;
            _browser.SetStandby(true);
        }
        await _stop.CancelAsync();
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { } // Browser ownership will close its control channel below.
        finally
        {
            try { await _browser.DisposeAsync(); }
            finally { _stop.Dispose(); }
        }
    }
}
