using System.Diagnostics;
using Experience;

internal static class YouTubeControlHardwareChecks
{
    internal static Task Run() => BackgroundChecks.OnDispatcher(async () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "YouTubeControls-" + Guid.NewGuid().ToString("N"));
        await using var player = new YouTubePlayer(new() { Experience = "youtube", Value = "L3Dp4oGkn3k", Loop = true, Mute = false, Volume = 20 },
            new() { BrowserProfileDirectory = root }, "CONTROLS-TEST");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await player.WaitPlayingAsync(timeout.Token);
        await Until(() => player.PositionSeconds > 3);
        var process = player.ProcessId;
        player.SetPaused(true); await Until(() => player.Status == "Paused");
        await Task.Delay(600); var paused = player.PositionSeconds;
        await Task.Delay(1200);
        BackgroundChecks.Check(Math.Abs(player.PositionSeconds - paused) < .25, "Real YouTube pause holds playback position.");
        player.SetStandby(true); await Task.Delay(100); player.SetStandby(false); await Task.Delay(700);
        BackgroundChecks.Check(player.Status == "Paused", "Real standby restore retains an explicit playback pause.");
        player.SetPaused(false); await Until(() => player.Status == "Playing" && player.PositionSeconds > paused + 1);
        BackgroundChecks.Check(player.ProcessId == process, "Real YouTube resume advances from the paused position in the same browser.");
        player.SetPaused(true); await Until(() => player.Status == "Paused");
        player.Restart(); await Until(() => player.PositionSeconds < 2 && player.Status == "Playing");
        BackgroundChecks.Check(player.ProcessId == process, "Real YouTube restart resets position and resumes the same browser without relaunching it.");
        Console.WriteLine("YouTube control test profile: " + root);
    }, timeoutSeconds: 100);
    private static async Task Until(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready()) { if (clock.Elapsed.TotalSeconds > 8) throw new TimeoutException("YouTube did not reach the requested playback state."); await Task.Delay(50); }
    }
}
