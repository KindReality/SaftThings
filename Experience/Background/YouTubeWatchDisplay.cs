using System.Drawing;
using PhotoBooth.Diagnostics;

namespace Experience;

// Owned by the watch player's monitor. A new browser/profile verifies its own presentation.
internal sealed class YouTubeWatchDisplay(BackgroundBrowser browser, string display, string profile, string? requestId)
{
    private int? _windowId;
    private bool _started, _alignedFullscreen;
    private volatile bool _checkingTheater;
    private TimeSpan? _verifyUntil;
    private volatile string? _confirmedMode;

    internal string? ConfirmedMode => _confirmedMode;
    internal bool UsesTheater => _checkingTheater;

    internal async Task VerifyAsync(BackgroundBrowserControl control, YouTubeWatchSample sample, Rectangle bounds,
        TimeSpan elapsed, CancellationToken token)
    {
        if (sample.DisplayAction == "exit")
        {
            _verifyUntil = null;
            _checkingTheater = false;
            await SetStateAsync(control, "normal", token);
            if (ConfirmedMode is null)
                throw new YouTubeWatchException("Fullscreen was exited before the YouTube video could be presented.");
            Confirm("windowed");
            return;
        }
        if (!_started || sample.DisplayAction == "enter")
        {
            _started = true;
            _alignedFullscreen = false;
            _checkingTheater = false;
            try
            {
                if (ConfirmedMode is "theater" or "windowed") await SetStateAsync(control, "normal", token);
                browser.SetFrame(framed: false);
                await SetStateAsync(control, "fullscreen", token);
                _verifyUntil = elapsed.Add(TimeSpan.FromSeconds(2));
            }
            catch (InvalidOperationException)
            {
                Telemetry.Warning("YouTubeWatchFullscreenRequestRejected", new { Display = display, Profile = profile }, requestId);
                await BeginTheaterAsync(control, elapsed, token);
            }
            return; // The sample was taken before the window-mode command.
        }

        if (_verifyUntil is null)
        {
            // Honor a viewer's existing view after it is presented. The restore button
            // starts another bounded attempt when explicitly requested.
            if (ConfirmedMode == "fullscreen" && (!sample.FillsDisplay(bounds) || !browser.WindowFills(bounds)) ||
                ConfirmedMode == "theater" && (!sample.Theater || !browser.WindowOnDisplay(bounds)))
                Confirm("windowed");
            return;
        }

        string? browserState = null;
        try
        {
            _windowId ??= await control.GetOwnedWindowIdAsync(token);
            browserState = await control.GetOwnedWindowStateAsync(_windowId.Value, token);
        }
        catch (InvalidOperationException) { _windowId = null; }
        if (!_checkingTheater)
        {
            var browserFullscreen = browserState == "fullscreen";
            var windowFills = browser.WindowFills(bounds);
            var viewportFills = sample.ViewportFills(bounds);
            var playerFills = sample.PlayerFills(bounds);
            Telemetry.Info("YouTubeWatchFullscreenCheck", new { Display = display, Profile = profile,
                BrowserState = browserState, BrowserFullscreen = browserFullscreen, WindowFills = windowFills,
                ViewportFills = viewportFills, PlayerFills = playerFills, DisplayBounds = bounds,
                NativeWindowBounds = browser.NativeWindowBounds(),
                sample.ViewportWidth, sample.ViewportHeight, sample.PixelRatio, sample.PlayerBounds }, requestId);
            if (browserFullscreen && windowFills && viewportFills && playerFills)
                Confirm("fullscreen");
            else if (elapsed >= _verifyUntil)
                await BeginTheaterAsync(control, elapsed, token);
            else if (browserFullscreen && !windowFills && viewportFills && playerFills && !_alignedFullscreen)
            {
                _alignedFullscreen = true;
                Telemetry.Info("YouTubeWatchFullscreenWindowPlacement", new { Display = display, Profile = profile,
                    Requested = browser.AlignFullscreenWindow(bounds) }, requestId);
            }
            return;
        }

        var onDisplay = browser.WindowOnDisplay(bounds);
        Telemetry.Info("YouTubeWatchTheaterCheck", new { Display = display, Profile = profile,
            BrowserState = browserState, OnDisplay = onDisplay, sample.Theater, sample.VideoVisible,
            sample.TheaterVideoVisible, sample.ViewportWidth, sample.ViewportHeight, sample.PlayerBounds }, requestId);
        if (browserState == "maximized" && onDisplay && sample.TheaterVideoVisible)
            Confirm("theater");
        else if (elapsed >= _verifyUntil)
        {
            if (ConfirmedMode is null)
                throw new YouTubeWatchException("The YouTube video could not be verified in Theater mode on the selected display.");
            Confirm("windowed");
        }
    }

    private async Task BeginTheaterAsync(BackgroundBrowserControl control, TimeSpan elapsed, CancellationToken token)
    {
        _checkingTheater = true;
        Telemetry.Warning("YouTubeWatchDisplayFillUnavailable", new { Display = display, Profile = profile, Fallback = "theater" }, requestId);
        try
        {
            await SetStateAsync(control, "normal", token);
            browser.SetFrame(framed: true);
            await SetStateAsync(control, "maximized", token);
            _verifyUntil = elapsed.Add(TimeSpan.FromSeconds(3));
        }
        catch (InvalidOperationException)
        {
            if (ConfirmedMode is null)
                throw new YouTubeWatchException("The owned YouTube browser could not maximize for Theater mode.");
            Confirm("windowed");
        }
    }

    private async Task SetStateAsync(BackgroundBrowserControl control, string state, CancellationToken token)
    {
        _windowId ??= await control.GetOwnedWindowIdAsync(token);
        await control.SetOwnedWindowStateAsync(_windowId.Value, state, token);
    }

    private void Confirm(string mode)
    {
        if (ConfirmedMode != mode)
            Telemetry.Info(mode switch
            {
                "fullscreen" => "YouTubeWatchDisplayFillConfirmed",
                "theater" => "YouTubeWatchTheaterConfirmed",
                _ => "YouTubeWatchWindowed"
            }, new { Display = display, Profile = profile, Mode = mode }, requestId);
        _confirmedMode = mode;
        _verifyUntil = null;
    }
}
