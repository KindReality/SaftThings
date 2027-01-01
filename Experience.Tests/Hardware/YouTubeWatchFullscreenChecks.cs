using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Experience;
using Forms = System.Windows.Forms;

internal static class YouTubeWatchFullscreenChecks
{
    private const string FirstVideo = "AAAAAAAAAAA";
    private const string SecondVideo = "BBBBBBBBBBB";
    private static readonly JsonSerializerOptions SampleJson = new(JsonSerializerDefaults.Web);
    private const string Fixture = """
        <!doctype html><meta charset="utf-8">
        <title>Saft Things fullscreen fixture</title>
        <style>
            body { margin: 0; background: #345; }
            video { width: 100%; height: 100%; }
            #movie_player { width: 360px; height: 220px; }
            ytd-watch-flexy { display: block; padding-top: 32px; }
            ytd-watch-flexy[theater] #movie_player { width: 92vw; height: 62vh; margin: auto; }
            html[data-force-fallback][data-saftthings-watch-window] #movie_player { width: 360px !important; }
            .ytp-size-button { position: absolute; top: 0; left: 0; z-index: 1; }
        </style>
        <ytd-watch-flexy><div id="movie_player">
            <video class="html5-main-video" controls muted playsinline></video>
            <button class="ytp-size-button" aria-label="Theater mode">Theater</button>
        </div></ytd-watch-flexy>
        <script>
        if (location.search.includes('forceFallback=1')) document.documentElement.setAttribute('data-force-fallback', '');
        document.querySelector('.ytp-size-button').onclick = () => document.querySelector('ytd-watch-flexy').toggleAttribute('theater');
        const canvas = document.createElement('canvas');
        canvas.width = 320; canvas.height = 180;
        const ctx = canvas.getContext('2d');
        const video = document.querySelector('video');
        video.srcObject = canvas.captureStream(24);
        setInterval(() => {
            ctx.fillStyle = '#274780'; ctx.fillRect(0, 0, 320, 180);
            ctx.fillStyle = '#cafdff'; ctx.fillRect((performance.now() / 10) % 300, 70, 20, 40);
        }, 42);
        video.play();
        </script>
        """;

    internal static Task Run() => BackgroundChecks.OnDispatcher(CheckAsync, timeoutSeconds: 45);

    private static async Task CheckAsync()
    {
        var display = Forms.Screen.PrimaryScreen ?? throw new InvalidOperationException("A display is required.");
        var directory = Directory.CreateTempSubdirectory("SaftWatchFullscreen-").FullName;
        PhotoBooth.Diagnostics.Telemetry.Start("YouTubeWatchFullscreenTest", Path.Combine(directory, "settings.json"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(38));
        var token = timeout.Token;
        try
        {
            await using var server = new BackgroundPageServer(uri => uri.AbsolutePath == "/watch"
                ? ("text/html", Encoding.UTF8.GetBytes(Fixture))
                : ("text/plain", Array.Empty<byte>()));
            server.Start();
            var profile = Path.Combine(directory, "fixture-watch");
            await using var browser = new BackgroundBrowser("", profile, server.Origin + "/watch?v=" + FirstVideo, BackgroundBrowserControl.RemoveStalePort,
                ["--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0", "--disable-renderer-backgrounding",
                    "--disable-background-timer-throttling", "--no-proxy-server"], startParked: true, browserWindow: true);
            await UntilAsync(() => Task.FromResult(browser.Park(display.Bounds)), token);
            BackgroundChecks.Check(browser.Place(display.Bounds, 0), "The owned fixture window opens on the selected display.");
            using var control = await BackgroundBrowserControl.ConnectAsync(profile, browser, DateTimeOffset.UtcNow.AddSeconds(8), token);
            var windowId = await control.GetOwnedWindowIdAsync(token);
            await UntilAsync(async () => (await ReadSampleAsync(control, server.Origin, FirstVideo, false, token))?.MediaReady == true, token);
            BackgroundChecks.Check(true, "The local silent player is ready.");
            var fullscreen = new YouTubeWatchDisplay(browser, display.DeviceName, "watch", "fixture-fullscreen");
            await VerifyAsync(fullscreen, control, server.Origin, FirstVideo, display.Bounds, token);
            BackgroundChecks.Check(fullscreen.ConfirmedMode == "fullscreen" && !fullscreen.UsesTheater,
                $"The primary profile confirms fullscreen without requesting Theater mode (observed {fullscreen.ConfirmedMode}).");
            BackgroundChecks.Check(true, $"Chromium viewport and silent test player fill {display.Bounds.Width}×{display.Bounds.Height}.");

            await control.ExecuteAsync("Runtime.evaluate", new
            {
                expression = "window.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape',cancelable:true}))"
            }, token);
            var exit = await ReadSampleAsync(control, server.Origin, FirstVideo, false, token);
            BackgroundChecks.Check(exit?.DisplayAction == "exit", "Escape in the owned page requests a windowed view.");
            await control.SetOwnedWindowFullscreenAsync(windowId, false, token);
            await UntilAsync(async () => !await control.IsOwnedWindowFullscreenAsync(windowId, token), token);
            await ReadSampleAsync(control, server.Origin, FirstVideo, true, token);
            await control.ExecuteAsync("Runtime.evaluate", new
            {
                expression = "document.querySelector('#saftthings-restore-fullscreen:not([hidden])').click()"
            }, token);
            var entry = await ReadSampleAsync(control, server.Origin, FirstVideo, true, token);
            BackgroundChecks.Check(entry?.DisplayAction == "enter", "The visible recovery button requests fullscreen again.");
            await control.SetOwnedWindowFullscreenAsync(windowId, true, token);
            await WaitForFillAsync(control, browser, windowId, server.Origin, FirstVideo, display.Bounds, token);
            await control.ExecuteAsync("Page.navigate", new {url = server.Origin + "/watch?v=" + SecondVideo}, token);
            await WaitForFillAsync(control, browser, windowId, server.Origin, SecondVideo, display.Bounds, token);
            BackgroundChecks.Check(true, "A second silent item keeps the fullscreen browser and a verified player layout.");
            await BackgroundBrowserControl.RequestCloseAsync(profile, token);
            await browser.WaitForExitAsync(token);
            BackgroundChecks.Check(browser.HasExited, "Stop closes only the dedicated test browser.");

            var stagingProfile = Path.Combine(directory, "fixture-watch-staging");
            await using var staging = new BackgroundBrowser("", stagingProfile,
                server.Origin + "/watch?v=" + SecondVideo + "&forceFallback=1", BackgroundBrowserControl.RemoveStalePort,
                ["--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0", "--disable-renderer-backgrounding",
                    "--disable-background-timer-throttling", "--no-proxy-server"], startParked: true, browserWindow: true);
            await UntilAsync(() => Task.FromResult(staging.Park(display.Bounds)), token);
            BackgroundChecks.Check(staging.Place(display.Bounds, 0), "The staging profile uses the same display.");
            using var stagingControl = await BackgroundBrowserControl.ConnectAsync(stagingProfile, staging, DateTimeOffset.UtcNow.AddSeconds(8), token);
            var theater = new YouTubeWatchDisplay(staging, display.DeviceName, "watch-staging", "fixture-theater");
            await VerifyAsync(theater, stagingControl, server.Origin, SecondVideo, display.Bounds, token);
            var theaterSample = await ReadSampleAsync(stagingControl, server.Origin, SecondVideo, true, token, theaterLayout: true);
            var stagingId = await stagingControl.GetOwnedWindowIdAsync(token);
            BackgroundChecks.Check(theater.ConfirmedMode == "theater" && theaterSample?.TheaterVideoVisible == true &&
                theaterSample.ViewportFills(display.Bounds) == false && staging.PresentationVisible(display.Bounds, requireFill: false) &&
                await stagingControl.GetOwnedWindowStateAsync(stagingId, token) == "maximized",
                "A bounded fullscreen miss restores the native Theater layout and verifies the silent video before presenting it.");
            await BackgroundBrowserControl.RequestCloseAsync(stagingProfile, token);
            await staging.WaitForExitAsync(token);
        }
        finally
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try { Directory.Delete(directory, recursive: true); break; }
                catch (IOException) when (attempt < 4) { await Task.Delay(250); }
                catch (IOException) { Console.WriteLine("The disposable browser profile still has an open file."); }
            }
        }
    }

    private static Task VerifyAsync(YouTubeWatchDisplay presentation, BackgroundBrowserControl control, string origin,
        string item, System.Drawing.Rectangle bounds, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        return UntilAsync(async () =>
        {
            var sample = await ReadSampleAsync(control, origin, item, false, token, presentation.UsesTheater);
            if (sample is { MediaReady: true })
                await presentation.VerifyAsync(control, sample, bounds, watch.Elapsed, token);
            return presentation.ConfirmedMode is not null;
        }, token);
    }

    private static async Task<YouTubeWatchSample?> ReadSampleAsync(BackgroundBrowserControl control, string origin,
        string item, bool recovery, CancellationToken token, bool theaterLayout = false)
    {
        var expression = YouTubeWatchPlayer.WatchExpression(item, paused: false, loop: false, restart: false, mute: true,
            volume: 0, startPositionMs: null, requestFullscreen: false, preferFullscreenButton: false,
            interactive: true, applyAudio: false, applyTransport: false, showRestoreFullscreen: recovery, theaterLayout: theaterLayout)
            .Replace("https://www.youtube.com", origin, StringComparison.Ordinal);
        using var result = await control.CallAsync("Runtime.evaluate", new { expression, returnByValue = true }, token);
        return result.RootElement.GetProperty("result").TryGetProperty("value", out var value)
            ? value.Deserialize<YouTubeWatchSample>(SampleJson) : null;
    }

    private static Task WaitForFillAsync(BackgroundBrowserControl control, BackgroundBrowser browser, int windowId,
        string origin, string item, System.Drawing.Rectangle bounds, CancellationToken token) =>
        UntilAsync(async () => (await ReadSampleAsync(control, origin, item, false, token)) is { MediaReady: true } sample &&
            sample.FillsDisplay(bounds) && browser.WindowFills(bounds) &&
            await control.IsOwnedWindowFullscreenAsync(windowId, token), token);

    private static async Task UntilAsync(Func<Task<bool>> predicate, CancellationToken token)
    {
        while (!await predicate()) await Task.Delay(100, token);
    }
}
