using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;
using PhotoBooth.Networking;

namespace Experience;

internal sealed record YouTubeWatchSample(bool Target, bool Video, bool Advertisement, bool Error, bool Fullscreen,
    bool Paused, bool Ended, bool MediaReady, double Position, bool Restarted);

// An HTML element existing on the watch page is insufficient: wait for the requested
// non-advertisement video to advance in fullscreen, and detect a later stall or stop.
internal sealed class YouTubeWatchPlayback
{
    private double? _previous;
    private TimeSpan _lastProgress;
    internal bool Ready { get; private set; }
    internal bool Ended { get; private set; }

    internal void Observe(YouTubeWatchSample sample, TimeSpan elapsed, bool paused, bool loop)
    {
        if (sample.Error) throw new InvalidOperationException("YouTube watch playback is unavailable.");
        if (Ready && (!sample.Target || sample.Advertisement || (!paused && !sample.Fullscreen)))
            throw new InvalidOperationException("YouTube left the requested fullscreen video.");
        if (sample.Target && sample.Video && !sample.Advertisement && sample.Ended && !loop)
        {
            if (!Ready) throw new InvalidOperationException("YouTube video ended before playback was confirmed.");
            Ended = true;
            return;
        }
        if (paused || sample.Restarted)
        {
            _previous = null;
            _lastProgress = elapsed;
            return;
        }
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
            throw new TimeoutException("YouTube watch playback stopped progressing.");
    }
}

// Native YouTube watch page for Live. Spotify owns the audio; this dedicated browser
// stays muted from process creation, and the window is parked until playback is ready.
internal sealed class YouTubeWatchPlayer : IYouTubePlayer
{
    private sealed record Settings(bool Loop, bool Paused, long Restart = 0);
    private sealed record Placement(Rectangle Bounds, nint Experience);
    private readonly BackgroundBrowser _browser;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _worker;
    private readonly object _visibility = new();
    private volatile Settings _settings;
    private volatile string _status = "Waiting for YouTube watch page";
    private volatile bool _ready, _failed, _standby, _disposed;
    private bool _revealed;
    private Placement? _placement;
    private double _position = double.NaN;
    private static readonly JsonSerializerOptions SampleJson = new(JsonSerializerDefaults.Web);

    public string Status => _status;
    public bool HasExited => _disposed || _failed || _browser.HasExited;
    public double? PositionSeconds
    {
        get { var position = Volatile.Read(ref _position); return double.IsFinite(position) ? position : null; }
    }

    internal YouTubeWatchPlayer(ExperienceRequest request, YouTubeOptions options, string display)
    {
        var video = YouTubeVideo.Parse(request.Value);
        _settings = new(request.Loop, false);
        var root = string.IsNullOrWhiteSpace(options.BrowserProfileDirectory)
            ? Path.Combine(ApplicationPaths.DataRoot(), "YouTube", "BrowserProfiles")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.BrowserProfileDirectory));
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(display.ToUpperInvariant())))[..16];
        var profile = Path.Combine(root, name + "-watch");
        _browser = new(options.ExecutablePath, profile, "about:blank", BackgroundBrowserControl.RemoveStalePort,
            ["--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0", "--mute-audio",
             "--disable-renderer-backgrounding", "--disable-background-timer-throttling"], startParked: true);
        _worker = Task.Run(() => MonitorAsync(profile, video.Id, options.ReadyTimeoutSeconds, _stop.Token));
    }

    public Task WaitPlayingAsync(CancellationToken cancellation) => _playing.Task.WaitAsync(cancellation);

    public void Update(bool loop, bool mute, double volume) => _settings = _settings with { Loop = loop };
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

    private void ParkBeforeReveal(bool positionWindow = false)
    {
        lock (_visibility)
        {
            if (!_revealed && !_disposed && !_standby)
                _browser.Park(positionWindow ? _placement?.Bounds : null);
        }
    }

    private async Task MonitorAsync(string profile, string videoId, double readySeconds, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(readySeconds);
        var playback = new YouTubeWatchPlayback();
        try
        {
            while (!_browser.HasWindow)
            {
                token.ThrowIfCancellationRequested();
                if (HasExited || watch.Elapsed.TotalSeconds >= readySeconds)
                    throw new TimeoutException("The owned YouTube watch window did not appear.");
                await Task.Delay(75, token);
            }
            ParkBeforeReveal(positionWindow: true);
            using var control = await BackgroundBrowserControl.ConnectAsync(profile, _browser, deadline, token);
            using (var navigation = await control.CallAsync("Page.navigate",
                new { url = "https://www.youtube.com/watch?v=" + videoId + "&autoplay=1" }, token))
                if (navigation.RootElement.TryGetProperty("errorText", out _))
                    throw new InvalidOperationException("The YouTube watch page could not be opened.");
            long restart = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_browser.HasExited || _browser.IsHung) throw new IOException("The owned YouTube watch browser exited or stopped responding.");
                if (!playback.Ready && watch.Elapsed.TotalSeconds >= readySeconds)
                    throw new TimeoutException("YouTube watch playback did not become ready in fullscreen.");
                var settings = _settings;
                bool paused = settings.Paused || _standby;
                YouTubeWatchSample? sample;
                try
                {
                    using var result = await control.CallAsync("Runtime.evaluate", new
                    {
                        expression = WatchExpression(videoId, paused, settings.Loop, settings.Restart != restart),
                        returnByValue = true,
                        userGesture = true
                    }, token);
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
                    if (sample.Restarted) restart = settings.Restart;
                    if (sample.Target && sample.Video && !sample.Advertisement && double.IsFinite(sample.Position))
                        Interlocked.Exchange(ref _position, sample.Position);
                    playback.Observe(sample, watch.Elapsed, paused, settings.Loop);
                    if (playback.Ended) { _status = "Ended"; return; }
                    if (playback.Ready)
                    {
                        _status = paused ? "Paused" : "Playing";
                        _ready = true;
                        _playing.TrySetResult();
                    }
                }
                else if (playback.Ready) throw new InvalidOperationException("YouTube watch playback could no longer be verified.");
                await Task.Delay(250, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _playing.TrySetCanceled(token); }
        catch (Exception error)
        {
            _status = "Failed: " + error.Message[..Math.Min(error.Message.Length, 150)];
            _failed = true;
            _playing.TrySetException(error);
        }
    }

    private static string WatchExpression(string videoId, bool paused, bool loop, bool restart) => $$"""
        (()=>{
            const sample={target:false,video:false,advertisement:false,error:false,fullscreen:false,
                paused:true,ended:false,mediaReady:false,position:0,restarted:false};
            // Never control unrelated pages, including consent or sign-in pages.
            sample.target=location.origin==='https://www.youtube.com' && location.pathname==='/watch' &&
                new URLSearchParams(location.search).get('v')==={{JsonSerializer.Serialize(videoId)}};
            if(!sample.target)return sample;
            const player=document.getElementById('movie_player');
            const visible=e=>e&&e.getClientRects().length>0&&getComputedStyle(e).visibility!=='hidden';
            sample.error=!!(visible(player?.querySelector('.ytp-error')) ||
                visible(document.querySelector('ytd-playability-error-supported-renderers #reason')));
            if(!player||sample.error)return sample;
            const video=player.querySelector('video.html5-main-video')||player.querySelector('video');
            if(!video)return sample;
            sample.video=true;
            sample.advertisement=player.classList.contains('ad-showing')||player.classList.contains('ad-interrupting');
            video.muted=true;video.volume=0;video.loop={{(loop ? "true" : "false")}};
            if({{(restart ? "true" : "false")}}&&!sample.advertisement&&video.readyState>0){video.currentTime=0;sample.restarted=true;}
            if({{(paused ? "true" : "false")}}){if(!video.paused)video.pause();}
            else if(video.paused&&!video.ended){video.play().catch(()=>{});}
            sample.fullscreen=document.fullscreenElement===player||player.contains(document.fullscreenElement);
            sample.mediaReady=video.readyState>=2&&video.videoWidth>0&&video.videoHeight>0;
            if(!sample.fullscreen&&!sample.advertisement&&!video.paused&&sample.mediaReady&&player.requestFullscreen)
                player.requestFullscreen().catch(()=>{});
            sample.error=!!video.error;
            sample.paused=video.paused;sample.ended=video.ended;
            sample.position=Number.isFinite(video.currentTime)?video.currentTime:0;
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
            try { await _browser.DisposeAsync(); }
            finally { _stop.Dispose(); }
        }
    }
}
