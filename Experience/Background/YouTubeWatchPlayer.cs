using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;
using PhotoBooth.Networking;

namespace Experience;

// Only fixed, locally classified messages are used for Live status. Never include
// arbitrary page URLs, titles, or text from the provider in these errors.
internal sealed class YouTubeWatchException(string message) : InvalidOperationException(message) { }

internal sealed record YouTubeWatchBounds(double Left, double Top, double Width, double Height);

internal sealed record YouTubeWatchSample(bool Target, bool Video, bool Advertisement, bool Error, bool Fullscreen,
    bool Paused, bool Ended, bool MediaReady, double Position, bool Restarted,
    string Page = "unknown", bool Player = false, double? Duration = null, bool NativeFullscreen = false,
    string? FullscreenRequest = null, bool CueReady = false, bool CueOutOfRange = false,
    double ViewportWidth = 0, double ViewportHeight = 0, double PixelRatio = 0,
    YouTubeWatchBounds? PlayerBounds = null, string? DisplayAction = null)
{
    internal bool FillsDisplay(Rectangle display) =>
        Target && Player && Video && !Error && display.Width > 0 && display.Height > 0 && PixelRatio > 0 &&
        Math.Abs(ViewportWidth * PixelRatio - display.Width) <= 3 &&
        Math.Abs(ViewportHeight * PixelRatio - display.Height) <= 3 &&
        PlayerBounds is { } bounds && Math.Abs(bounds.Left * PixelRatio) <= 3 && Math.Abs(bounds.Top * PixelRatio) <= 3 &&
        Math.Abs(bounds.Width * PixelRatio - display.Width) <= 3 &&
        Math.Abs(bounds.Height * PixelRatio - display.Height) <= 3;
}

// An HTML element existing on the watch page is insufficient: wait for the requested
// non-advertisement video to advance in fullscreen, and detect a later stall or stop.
internal sealed class YouTubeWatchPlayback(int? startPositionMs = null, bool interactive = false)
{
    private double? _previous;
    private TimeSpan _lastProgress;
    internal bool Ready { get; private set; }
    internal bool Ended { get; private set; }
    internal int? PendingStartPositionMs { get; private set; } = startPositionMs;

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
        if (PendingStartPositionMs.HasValue) return "YouTube did not confirm the requested start position.";
        if (!sample.Video || !sample.MediaReady) return "YouTube did not load a playable video stream.";
        if (sample.Paused) return "YouTube video remained paused.";
        if (!interactive && !sample.Fullscreen) return "The YouTube player did not fill the owned display window.";
        return "The YouTube video did not advance in the owned display window.";
    }

    internal void Observe(YouTubeWatchSample sample, TimeSpan elapsed, bool paused, bool loop)
    {
        if (sample.Page is "consent" or "signin") throw new YouTubeWatchException(NotReadyReason(sample));
        if (sample.Error) throw new YouTubeWatchException("YouTube watch playback is unavailable.");
        if (Ready && (!sample.Target || (!interactive && (sample.Advertisement || (!paused && !sample.Fullscreen)))))
            throw new YouTubeWatchException("YouTube left the requested video presentation.");
        if (PendingStartPositionMs is { } positionMs)
        {
            if (!sample.Target || !sample.Video || sample.Advertisement) return;
            if (sample.CueOutOfRange) throw new YouTubeWatchException("The Live playback position is beyond the video.");
            if (!sample.CueReady || !double.IsFinite(sample.Position) || Math.Abs(sample.Position - positionMs / 1000d) > 0.5)
                return;
            PendingStartPositionMs = null;
        }
        if (sample.Target && sample.Video && !sample.Advertisement && sample.Ended && !loop)
        {
            if (!Ready) throw new YouTubeWatchException("YouTube video ended before playback was confirmed.");
            Ended = true;
            return;
        }
        if (paused || sample.Restarted || interactive && Ready && (sample.Paused || sample.Advertisement))
        {
            _previous = null;
            _lastProgress = elapsed;
            return;
        }
        if (sample.Target && sample.Video && sample.MediaReady && !sample.Advertisement && (interactive || sample.Fullscreen) && !sample.Paused &&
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

}

// Stage the watch page in an owned browser. Interactive playback uses browser
// fullscreen so the watch page keeps its player controls and Escape handling.
internal sealed class YouTubeWatchPlayer : IYouTubePlayer
{
    private enum DisplayFill { Checking, Verified, Windowed }
    private sealed record Settings(bool Loop, bool Paused, bool Mute, double Volume, long Restart = 0);
    private readonly BackgroundBrowser _browser;
    private readonly bool _interactive;
    private readonly string _profile;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _displayChecked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private readonly object _visibility = new();
    private volatile Settings _settings;
    private volatile string _status = "Waiting for YouTube watch page";
    private volatile bool _ready, _failed, _standby, _disposed, _revealed, _nativeFullscreen;
    private volatile YouTubeWatchException? _failure;
    private volatile DisplayFill _displayFill;
    private int? _browserWindowId;
    private bool _requestedBrowserFullscreen;
    private TimeSpan? _verifyFullscreenUntil;
    private Rectangle? _stageBounds;
    private (Rectangle Bounds, nint Owner)? _placement;
    private double _position = double.NaN, _duration = double.NaN;
    private static readonly JsonSerializerOptions SampleJson = new(JsonSerializerDefaults.Web);

    public string Status => _status;
    public bool HasExited => _disposed || _failed || _browser.HasExited;
    public Exception? Failure => _failure;
    public bool? DisplayFillVerified => _interactive && _displayFill != DisplayFill.Checking
        ? _displayFill == DisplayFill.Verified
        : null;
    public double? PositionSeconds
    {
        get { var position = Volatile.Read(ref _position); return double.IsFinite(position) ? position : null; }
    }

    public double? DurationSeconds
    {
        get { var duration = Volatile.Read(ref _duration); return double.IsFinite(duration) ? duration : null; }
    }

    internal YouTubeWatchPlayer(ExperienceRequest request, YouTubeOptions options, string display, int bank = 0, bool interactive = false)
    {
        _interactive = interactive;
        var video = YouTubeVideo.Parse(request.Value);
        _settings = new(request.Loop, false, true, request.VolumePercent);
        var root = string.IsNullOrWhiteSpace(options.BrowserProfileDirectory)
            ? Path.Combine(ApplicationPaths.DataRoot(), "YouTube", "BrowserProfiles")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.BrowserProfileDirectory));
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(display.ToUpperInvariant())))[..16];
        _profile = Path.Combine(root, name + (bank == 0 ? "-watch" : "-watch-staging"));
        string[] arguments = ["--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
            "--disable-renderer-backgrounding", "--disable-background-timer-throttling"];
        _browser = new(options.ExecutablePath, _profile, "about:blank", BackgroundBrowserControl.RemoveStalePort,
            arguments, startParked: true, browserWindow: interactive);
        // The manager also has its own readiness timeout. Complete our diagnostic
        // first, leaving time for the manager to report the classified failure.
        var readySeconds = Math.Max(0.25, options.ReadyTimeoutSeconds - 0.25);
        _worker = Task.Run(() => MonitorAsync(_profile, video.Id, request.RequestId, readySeconds, request.StartPositionMs, _stop.Token));
    }

    public Task WaitPlayingAsync(CancellationToken cancellation) => _playing.Task.WaitAsync(cancellation);
    public async Task WaitForDisplayFillAsync(CancellationToken cancellation)
    {
        if (!_interactive) return;
        try { await _displayChecked.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellation); }
        catch (TimeoutException) { /* An unverified but playable watch page can still be shown. */ }
    }

    public void Update(bool loop, bool mute, double volume) => _settings = _settings with { Loop = loop, Mute = mute, Volume = volume };
    public void SetPaused(bool paused) => _settings = _settings with { Paused = paused };
    public void Restart() => _settings = _settings with { Restart = _settings.Restart + 1, Paused = false };

    public void SetStandby(bool standby)
    {
        lock (_visibility)
        {
            if (_disposed || _standby == standby) return;
            _standby = standby;
            _placement = null;
            _browser.SetStandby(standby);
        }
    }

    public void Stage(Rectangle bounds)
    {
        lock (_visibility) _stageBounds = bounds;
    }

    public bool Place(Rectangle bounds, nint experience)
    {
        lock (_visibility)
        {
            if (!_ready || _disposed || _standby || _failed) return false;
            if ((_interactive || _nativeFullscreen) && _placement == (bounds, experience)) return true;
            if (!_browser.Place(bounds, _interactive ? 0 : experience)) return false;
            _placement = (bounds, experience);
            _revealed = true;
            return true;
        }
    }

    public bool PresentationVisible(Rectangle bounds) => !_interactive || _browser.PresentationVisible(bounds);

    public bool FocusInteractive()
    {
        lock (_visibility)
            return _interactive && _revealed && !_disposed && !_failed && _browser.Focus();
    }

    private bool ParkBeforeReveal(bool positionWindow = false)
    {
        lock (_visibility)
        {
            return _revealed || !_disposed && !_standby && _browser.Park(positionWindow ? _stageBounds : null);
        }
    }

    private Rectangle? PresentationBounds()
    {
        lock (_visibility)
            return _revealed && !_standby && !_disposed ? _placement?.Bounds : null;
    }

    private async Task VerifyInteractiveDisplayAsync(BackgroundBrowserControl control, YouTubeWatchSample sample,
        Rectangle bounds, TimeSpan elapsed, string? requestId, CancellationToken token)
    {
        if (!_requestedBrowserFullscreen || sample.DisplayAction is "enter" or "exit")
        {
            _requestedBrowserFullscreen = true;
            var fullscreen = sample.DisplayAction != "exit";
            try
            {
                _browserWindowId ??= await control.GetOwnedWindowIdAsync(token);
                await control.SetOwnedWindowFullscreenAsync(_browserWindowId.Value, fullscreen, token);
                _verifyFullscreenUntil = fullscreen ? elapsed.Add(TimeSpan.FromSeconds(2)) : null;
                if (!fullscreen) ReportDisplayFill(false, bounds, sample, requestId, userExited: true);
            }
            catch (InvalidOperationException)
            {
                _verifyFullscreenUntil = null;
                ReportDisplayFill(false, bounds, sample, requestId);
            }
            return; // The sample predates the window-mode command.
        }

        var filled = false;
        if (_browserWindowId is { } windowId && sample.FillsDisplay(bounds) && _browser.WindowFills(bounds))
        {
            try { filled = await control.IsOwnedWindowFullscreenAsync(windowId, token); }
            catch (InvalidOperationException) { _browserWindowId = null; }
        }
        if (filled || _verifyFullscreenUntil is null || elapsed >= _verifyFullscreenUntil)
        {
            _verifyFullscreenUntil = null;
            ReportDisplayFill(filled, bounds, sample, requestId);
        }
    }

    private void ReportDisplayFill(bool filled, Rectangle bounds, YouTubeWatchSample sample, string? requestId, bool userExited = false)
    {
        var next = filled ? DisplayFill.Verified : DisplayFill.Windowed;
        if (_displayFill != next)
        {
            var details = new { DisplayWidth = bounds.Width, DisplayHeight = bounds.Height, sample.ViewportWidth,
                sample.ViewportHeight, sample.PixelRatio, sample.PlayerBounds, UserExited = userExited };
            if (filled) PhotoBooth.Diagnostics.Telemetry.Info("YouTubeWatchDisplayFillConfirmed", details, requestId);
            else if (userExited) PhotoBooth.Diagnostics.Telemetry.Info("YouTubeWatchFullscreenExited", details, requestId);
            else PhotoBooth.Diagnostics.Telemetry.Warning("YouTubeWatchDisplayFillUnavailable", details, requestId);
            _displayFill = next;
        }
        _displayChecked.TrySetResult();
    }

    private async Task MonitorAsync(string profile, string videoId, string? requestId, double readySeconds, int? startPositionMs,
        CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(readySeconds);
        var playback = new YouTubeWatchPlayback(startPositionMs, _interactive);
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
            await control.ExecuteAsync("Page.addScriptToEvaluateOnNewDocument", new { source = StartupMuteScript(videoId) }, startupToken);
            phase = "navigation";
            using (var navigation = await control.CallAsync("Page.navigate",
                new { url = "https://www.youtube.com/watch?v=" + videoId + "&autoplay=0" }, startupToken))
                if (navigation.RootElement.TryGetProperty("errorText", out _))
                    throw new YouTubeWatchException("The YouTube watch page could not be opened.");
            phase = "playback";
            long restart = 0;
            Settings? applied = null;
            bool? appliedPause = null;
            TimeSpan? missingSampleSince = null;
            TimeSpan? fullscreenButtonPressed = null;
            bool fullscreenFocusRequested = false, playerFullscreenRequested = false, nativeFullscreenConfirmed = false;
            while (true)
            {
                var phaseToken = playback.Ready ? token : startupToken;
                phaseToken.ThrowIfCancellationRequested();
                if (_browser.HasExited || _browser.IsHung) throw new YouTubeWatchException("The owned YouTube watch browser exited or stopped responding.");
                if (!playback.Ready && watch.Elapsed.TotalSeconds >= readySeconds)
                    throw new YouTubeWatchException(playback.NotReadyReason(lastSample));
                var settings = _settings;
                bool paused = settings.Paused || _standby;
                var interactiveVisible = _interactive && _revealed;
                var fullscreen = !_interactive && playback.Ready && _revealed && !paused && !nativeFullscreenConfirmed &&
                    !playerFullscreenRequested && !_disposed &&
                    (fullscreenButtonPressed is null || watch.Elapsed - fullscreenButtonPressed >= TimeSpan.FromSeconds(1));
                YouTubeWatchSample? sample;
                try
                {
                    if (fullscreen && !fullscreenFocusRequested)
                    {
                        fullscreenFocusRequested = true;
                        // Chromium requires the owned page to be active for native fullscreen.
                        try { await control.ExecuteAsync("Page.bringToFront", new { }, phaseToken); }
                        catch (InvalidOperationException) { /* The borderless presentation is already visible. */ }
                    }
                    using var result = await control.CallAsync("Runtime.evaluate", new
                    {
                        expression = WatchExpression(videoId, paused, settings.Loop, settings.Restart != restart, settings.Mute,
                            settings.Volume, playback.PendingStartPositionMs, fullscreen && !_standby && !_disposed,
                            preferFullscreenButton: fullscreenButtonPressed is null, interactive: _interactive,
                            applyAudio: !interactiveVisible || applied is null || applied.Mute != settings.Mute || applied.Volume != settings.Volume,
                            applyTransport: !interactiveVisible || appliedPause != paused || settings.Restart != restart,
                            showRestoreFullscreen: _displayFill == DisplayFill.Windowed),
                        returnByValue = true,
                        userGesture = true
                    }, phaseToken);
                    sample = result.RootElement.TryGetProperty("exceptionDetails", out _) ||
                        !result.RootElement.GetProperty("result").TryGetProperty("value", out var value)
                        ? null : value.Deserialize<YouTubeWatchSample>(SampleJson);
                }
                catch (InvalidOperationException)
                {
                    sample = null; // The page's JavaScript context may be changing during navigation.
                }
                ParkBeforeReveal();
                if (sample is not null)
                {
                    missingSampleSince = null;
                    lastSample = sample;
                    if (sample.FullscreenRequest == "button") fullscreenButtonPressed = watch.Elapsed;
                    if (sample.FullscreenRequest == "player") playerFullscreenRequested = true;
                    _nativeFullscreen = sample.NativeFullscreen;
                    if (_nativeFullscreen && !nativeFullscreenConfirmed)
                    {
                        nativeFullscreenConfirmed = true;
                        PhotoBooth.Diagnostics.Telemetry.Info("YouTubeWatchNativeFullscreenConfirmed", new { VideoId = videoId }, requestId);
                    }
                    if (sample.Restarted) restart = settings.Restart;
                    if (interactiveVisible && sample.Video && sample.Target && !sample.Error)
                    {
                        applied = settings;
                        appliedPause = paused;
                    }
                    if (sample.Target && sample.Video && !sample.Advertisement && double.IsFinite(sample.Position))
                        Interlocked.Exchange(ref _position, sample.Position);
                    if (sample.Target && !sample.Advertisement && sample.Duration is { } duration && double.IsFinite(duration) && duration > 0)
                        Interlocked.Exchange(ref _duration, duration);
                    playback.Observe(sample, watch.Elapsed, paused, settings.Loop);
                    if (playback.Ended) { _status = "Ended"; return; }
                    if (playback.Ready)
                    {
                        if (_interactive && sample.Target && sample.Player && PresentationBounds() is { } presentation)
                            await VerifyInteractiveDisplayAsync(control, sample, presentation, watch.Elapsed, requestId, token);
                        _status = paused || interactiveVisible && sample.Paused && !sample.Advertisement ? "Paused" : "Playing";
                        _ready = true;
                        _playing.TrySetResult();
                    }
                }
                else if (playback.Ready)
                {
                    missingSampleSince ??= watch.Elapsed;
                    if (watch.Elapsed - missingSampleSince >= TimeSpan.FromSeconds(3))
                        throw new YouTubeWatchException("YouTube watch playback could no longer be verified.");
                }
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
        finally { _displayChecked.TrySetResult(); }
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

    // Use the watch page's actual player, including its normal controls and ads.
    // A stylesheet lets Escape restore YouTube's original layout in one step.
    private const string FullWindowLayout = """
        const layoutId='saftthings-watch-window';
        const layoutAttribute='data-saftthings-watch-window';
        if(!document.getElementById(layoutId)){
            const layout=document.createElement('style');
            layout.id=layoutId;
            layout.textContent=`
                html[data-saftthings-watch-window],
                html[data-saftthings-watch-window] body {
                    overflow: hidden !important;
                    background: #000 !important;
                }
                html[data-saftthings-watch-window] #movie_player {
                    position: fixed !important;
                    inset: 0 !important;
                    width: 100vw !important;
                    height: 100vh !important;
                    max-width: none !important;
                    max-height: none !important;
                    margin: 0 !important;
                    z-index: 2147483646 !important;
                    background: #000 !important;
                }
                html[data-saftthings-watch-window] #movie_player .html5-video-container,
                html[data-saftthings-watch-window] #movie_player video.html5-main-video {
                    position: absolute !important;
                    inset: 0 !important;
                    width: 100% !important;
                    height: 100% !important;
                }
                html[data-saftthings-watch-window] #movie_player video.html5-main-video {
                    object-fit: contain !important;
                }`;
            const root=document.documentElement;
            (document.head || root).append(layout);
            root.setAttribute(layoutAttribute,'');
            if(interactive){
                const actionAttribute='data-saftthings-fullscreen-action';
                const restore=document.createElement('button');
                restore.id='saftthings-restore-fullscreen';
                restore.type='button';
                restore.textContent='Restore full screen';
                restore.style.cssText='position:fixed;top:12px;right:12px;z-index:2147483647;padding:10px 14px;'+
                    'background:#111;color:#fff;border:1px solid #888;border-radius:6px;font:menu;cursor:pointer';
                restore.hidden=true;
                restore.addEventListener('click',()=>{
                    root.setAttribute(layoutAttribute,'');
                    root.setAttribute(actionAttribute,'enter');
                });
                (document.body || root).append(restore);
                window.addEventListener('keydown',event=>{
                    if(event.key==='Escape'&&!event.repeat&&!document.fullscreenElement&&root.hasAttribute(layoutAttribute)){
                        event.preventDefault();
                        event.stopImmediatePropagation();
                        root.removeAttribute(layoutAttribute);
                        root.setAttribute(actionAttribute,'exit');
                    }
                },true);
            }
        }
        """;

    internal static string WatchExpression(string videoId, bool paused, bool loop, bool restart, bool mute, double volume,
        int? startPositionMs, bool requestFullscreen, bool preferFullscreenButton, bool interactive, bool applyAudio,
        bool applyTransport, bool showRestoreFullscreen = false) => $$"""
        (()=>{
            const sample={target:false,player:false,video:false,advertisement:false,error:false,fullscreen:false,
                paused:true,ended:false,mediaReady:false,position:0,restarted:false,page:'other'};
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
            const interactive={{(interactive ? "true" : "false")}};
            {{FullWindowLayout}}
            const fullscreenElement=document.fullscreenElement;
            sample.nativeFullscreen=!!fullscreenElement&&(fullscreenElement===player||fullscreenElement===video||
                fullscreenElement.contains(player));
            const bounds=player.getBoundingClientRect();
            sample.fullscreen=sample.nativeFullscreen||(innerWidth>0&&innerHeight>0&&Math.abs(bounds.left)<=2&&
                Math.abs(bounds.top)<=2&&Math.abs(bounds.width-innerWidth)<=2&&Math.abs(bounds.height-innerHeight)<=2);
            if(interactive){
                const root=document.documentElement;
                const actionAttribute='data-saftthings-fullscreen-action';
                sample.viewportWidth=innerWidth;
                sample.viewportHeight=innerHeight;
                sample.pixelRatio=devicePixelRatio;
                sample.playerBounds={left:bounds.left,top:bounds.top,width:bounds.width,height:bounds.height};
                sample.displayAction=root.getAttribute(actionAttribute);
                root.removeAttribute(actionAttribute);
                const restore=document.getElementById('saftthings-restore-fullscreen');
                if(restore)restore.hidden=!{{(showRestoreFullscreen ? "true" : "false")}}||!!fullscreenElement;
            }
            if({{(applyAudio ? "true" : "false")}}){
                const silence={{(mute ? "true" : "false")}}||(!interactive&&(sample.advertisement||!sample.fullscreen));
                globalThis.__saftWatchMutePending=silence;
                video.muted=silence;
                video.volume=silence?0:{{JsonSerializer.Serialize(Math.Clamp(volume / 100, 0, 1))}};
            }
            video.loop={{(loop ? "true" : "false")}};
            const cueMs={{JsonSerializer.Serialize(startPositionMs)}};
            let waitForCue=false;
            if(cueMs!==null&&!sample.advertisement&&video.readyState>0&&Number.isFinite(video.duration)&&video.duration>0){
                const cue=cueMs/1000;
                sample.cueOutOfRange=cue>=video.duration;
                const inRange=Array.from({length:video.seekable.length},(_,i)=>i)
                    .some(i=>cue>=video.seekable.start(i)&&cue<=video.seekable.end(i));
                if(!sample.cueOutOfRange&&!video.seeking&&Math.abs(video.currentTime-cue)>0.15&&inRange)
                    video.currentTime=cue;
                sample.cueReady=!sample.cueOutOfRange&&!video.seeking&&Math.abs(video.currentTime-cue)<=0.15;
                waitForCue=!sample.cueReady&&(sample.cueOutOfRange||video.seeking||inRange);
            }
            if(cueMs===null&&{{(restart ? "true" : "false")}}&&!sample.advertisement&&video.readyState>0){video.currentTime=0;sample.restarted=true;}
            if({{(applyTransport ? "true" : "false")}}){
                if({{(paused ? "true" : "false")}}||waitForCue){if(!video.paused)video.pause();}
                else if(video.paused&&!video.ended){video.play().catch(()=>{});}
            }
            sample.mediaReady=video.readyState>=2&&video.videoWidth>0&&video.videoHeight>0;
            sample.error=!!video.error;
            sample.paused=video.paused;sample.ended=video.ended;
            sample.position=Number.isFinite(video.currentTime)?video.currentTime:0;
            sample.duration=Number.isFinite(video.duration)?video.duration:null;
            if({{(requestFullscreen ? "true" : "false")}}&&!fullscreenElement&&document.fullscreenEnabled&&
                !sample.advertisement&&!sample.error&&sample.mediaReady&&!sample.paused&&!sample.ended){
                const button=player.querySelector('button.ytp-fullscreen-button');
                if({{(preferFullscreenButton ? "true" : "false")}}&&button&&!button.disabled&&button.getAttribute('aria-disabled')!=='true'){
                    sample.fullscreenRequest='button';
                    button.click();
                }else{
                    sample.fullscreenRequest='player';
                    player.requestFullscreen({navigationUI:'hide'}).catch(()=>{});
                }
            }
            return sample;
        })()
        """;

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
            try
            {
                if (!_browser.HasExited)
                {
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try
                    {
                        await BackgroundBrowserControl.RequestCloseAsync(_profile, close.Token);
                        await _browser.WaitForExitAsync(close.Token);
                    }
                    catch (Exception error) when (error is IOException or WebSocketException or OperationCanceledException)
                    {
                        // Native window close remains available if Chromium lost its control channel.
                    }
                }
            }
            finally
            {
                try { await _browser.DisposeAsync(); }
                finally { _stop.Dispose(); }
            }
        }
    }
}
