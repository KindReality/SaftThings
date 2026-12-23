using Experience;

internal static class YouTubeWatchChecks
{
    private static readonly YouTubeWatchSample Playing = new(true, true, false, false, true, false, false, true, 1, false,
        Page: "watch", Player: true, FullscreenEnabled: true, Focused: true);

    internal static void Run()
    {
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
        var diagnostic = new YouTubeWatchPlayback();
        Check(diagnostic.NotReadyReason(Playing with { Target = false, Page = "consent" }).Contains("cookie consent"), "Consent is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Target = false, Page = "signin" }).Contains("sign-in"), "Sign-in is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Player = false }).Contains("initialize its player"), "Missing player is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Advertisement = true }).Contains("advertisement"), "Advertisement is actionable.");
        Check(diagnostic.NotReadyReason(Playing with { Fullscreen = false, FullscreenFailure = "NotAllowedError" }).Contains("authorization"),
            "Rejected fullscreen authorization is actionable.");
        Check(!diagnostic.NotReadyReason(Playing with { Fullscreen = false, FullscreenFailure = "unsafe arbitrary text" }).Contains("unsafe"),
            "Provider text is excluded from diagnostics.");
        diagnostic.Observe(Playing with { Fullscreen = false }, TimeSpan.Zero, false, false);
        diagnostic.Observe(Playing with { Fullscreen = false, Position = 2 }, TimeSpan.FromSeconds(1), false, false);
        Check(diagnostic.NotReadyReason(Playing with { Fullscreen = false }).Contains("advanced but fullscreen"), "Progress and fullscreen are distinguished.");
        Check(diagnostic.NotReadyReason(Playing with { Hidden = true }).Contains("hidden"), "Hidden staging is actionable.");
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
