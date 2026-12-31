using System.Drawing;
using Experience;

internal static class YouTubeWatchChecks
{
    private static readonly YouTubeWatchSample Playing = new(true, true, false, false, true, false, false, true, 1, false,
        Page: "watch", Player: true);

    internal static void Run()
    {
        var display = new Rectangle(-1280, 0, 1280, 720);
        var fill = Playing with { ViewportWidth = 1280, ViewportHeight = 720, PixelRatio = 1,
            PlayerBounds = new(0, 0, 1280, 720) };
        Check(fill.FillsDisplay(display), "Interactive fullscreen verifies the viewport and player against the selected display.");
        Check(!(fill with { ViewportWidth = 1267, ViewportHeight = 627, PlayerBounds = new(0, 0, 1267, 627) }).FillsDisplay(display),
            "A player filling a smaller browser viewport does not fill the display.");
        Check(!(fill with { PlayerBounds = new(0, 40, 1280, 680) }).FillsDisplay(display),
            "A fullscreen viewport with an inset player does not fill the display.");
        Check((fill with { ViewportWidth = 1024, ViewportHeight = 576, PlayerBounds = new(0, 0, 1024, 576), PixelRatio = 1.25 }).FillsDisplay(display),
            "CSS viewport and player dimensions are converted to physical pixels at the browser DPI.");

        var playback = new YouTubeWatchPlayback();
        playback.Observe(Playing with { Fullscreen = false }, TimeSpan.Zero, false, false);
        playback.Observe(Playing with { Fullscreen = false, Position = 2 }, TimeSpan.FromSeconds(1), false, false);
        Check(!playback.Ready, "Advancing media outside fullscreen is not ready.");
        playback.Observe(Playing with { Advertisement = true }, TimeSpan.FromSeconds(2), false, false);
        playback.Observe(Playing with { Advertisement = true, Position = 2 }, TimeSpan.FromSeconds(3), false, false);
        Check(!playback.Ready, "An advertisement is not the requested music video.");
        playback.Observe(Playing, TimeSpan.FromSeconds(4), false, false);
        playback.Observe(Playing, TimeSpan.FromSeconds(5), false, false);
        Check(!playback.Ready, "A static fullscreen element is not proof of playback.");
        playback.Observe(Playing with { Position = 2 }, TimeSpan.FromSeconds(6), false, false);
        Check(playback.Ready, "Advancing fullscreen music video is confirmed.");
        playback.Observe(Playing with { Position = 3, Paused = true, Fullscreen = false }, TimeSpan.FromSeconds(30), true, false);
        Check(playback.Ready, "Intentional pause is not reported as a playback stall.");
        playback.Observe(Playing with { Position = 3 }, TimeSpan.FromSeconds(31), false, false);
        playback.Observe(Playing with { Position = 4 }, TimeSpan.FromSeconds(32), false, false);
        playback.Observe(Playing with { Position = 4, Ended = true, Paused = true }, TimeSpan.FromSeconds(33), false, false);
        Check(playback.Ended, "Natural music video completion is reported.");
        Reject(() => ReadyPlayback().Observe(Playing with { Position = 2 }, TimeSpan.FromSeconds(10), false, false),
            "Post-start stalled video must fail.");
        Reject(() => ReadyPlayback().Observe(Playing with { Fullscreen = false }, TimeSpan.FromSeconds(2), false, false),
            "Loss of fullscreen must fail.");
        Reject(() => ReadyPlayback().Observe(Playing with { Target = false }, TimeSpan.FromSeconds(2), false, false),
            "Navigation away from the requested music video must fail.");
        Reject(() => ReadyPlayback().Observe(Playing with { Advertisement = true }, TimeSpan.FromSeconds(2), false, false),
            "An advertisement replacing the confirmed video must fail.");
        Reject(() => new YouTubeWatchPlayback().Observe(Playing with { Error = true }, TimeSpan.Zero, false, false),
            "Watch playback errors must fail before revealing the video.");
        Reject(() => new YouTubeWatchPlayback().Observe(Playing with { Ended = true }, TimeSpan.Zero, false, false),
            "A video ending before confirmation is a failed attempt.");
        var interactive = new YouTubeWatchPlayback(interactive: true);
        var watchPage = Playing with { Fullscreen = false };
        interactive.Observe(watchPage, TimeSpan.Zero, false, false);
        interactive.Observe(watchPage with { Position = 2 }, TimeSpan.FromSeconds(1), false, false);
        Check(interactive.Ready, "An interactive watch page can start in its ordinary layout.");
        interactive.Observe(watchPage with { Position = 2, Paused = true }, TimeSpan.FromSeconds(18), false, false);
        interactive.Observe(watchPage with { Advertisement = true }, TimeSpan.FromSeconds(36), false, false);
        Check(interactive.Ready && !interactive.Ended, "The interactive page keeps native pause and ad playback.");
        var diagnostic = new YouTubeWatchPlayback();
        Check(diagnostic.NotReadyReason(Playing with { Target = false, Page = "consent" }).Contains("cookie consent"), "Consent is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Target = false, Page = "signin" }).Contains("sign-in"), "Sign-in is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Player = false }).Contains("initialize its player"), "Missing player is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Advertisement = true }).Contains("advertisement"), "Advertisement is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Fullscreen = false }).Contains("owned display window"),
            "A player that does not fill the owned window is actionable.");
        var cue = new YouTubeWatchPlayback(17500);
        cue.Observe(Playing, TimeSpan.Zero, false, false);
        cue.Observe(Playing with { Position = 2 }, TimeSpan.FromSeconds(1), false, false);
        cue.Observe(Playing with { Advertisement = true, Position = 17.5, CueReady = true }, TimeSpan.FromSeconds(2), false, false);
        Check(!cue.Ready && cue.PendingStartPositionMs == 17500, "Pre-cue progress and ads never confirm timed playback.");
        cue.Observe(Playing with { Position = 5, CueReady = true }, TimeSpan.FromSeconds(3), false, false);
        Check(!cue.Ready && cue.PendingStartPositionMs == 17500, "A cue report must match the requested position.");
        cue.Observe(Playing with { Position = 17.5, CueReady = true }, TimeSpan.FromSeconds(4), false, false);
        Check(!cue.Ready && cue.PendingStartPositionMs is null, "A confirmed cue still requires playback to advance.");
        cue.Observe(Playing with { Position = 18 }, TimeSpan.FromSeconds(5), false, false);
        Check(cue.Ready, "The verified video advances from the requested cue before reveal.");
        var rewind = new YouTubeWatchPlayback(0);
        rewind.Observe(Playing with { Position = 0, CueReady = true }, TimeSpan.Zero, false, false);
        rewind.Observe(Playing with { Position = 0.25 }, TimeSpan.FromSeconds(1), false, false);
        Check(rewind.Ready, "An explicit zero is an observed cue, rather than an absent initial position.");
        Reject(() => new YouTubeWatchPlayback(17500).Observe(Playing with { CueOutOfRange = true }, TimeSpan.Zero, false, false),
            "A cue beyond the current video must fail before reveal.");
        Console.WriteLine("PASS: YouTube watch fullscreen readiness, actual progress, pause, completion and failure detection.");
    }

    private static YouTubeWatchPlayback ReadyPlayback()
    {
        var playback = new YouTubeWatchPlayback();
        playback.Observe(Playing, TimeSpan.Zero, false, false);
        playback.Observe(Playing with { Position = 2 }, TimeSpan.FromSeconds(1), false, false);
        return playback;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        catch (TimeoutException) { return; }
        throw new InvalidOperationException(message);
    }
}
