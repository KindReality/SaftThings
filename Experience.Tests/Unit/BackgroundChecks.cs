using System.Drawing;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using Experience;
using PhotoBooth.Networking;

internal static class BackgroundChecks
{
    internal static async Task Run()
    {
        const string id = "L3Dp4oGkn3k";
        foreach (var input in new[] { id, "https://youtu.be/" + id, "https://www.youtube.com/watch?v=" + id + "&feature=shared", "https://youtube.com/embed/" + id })
            Check(YouTubeVideo.Parse(input).Id == id, "YouTube URL/ID resolves: " + input);
        foreach (var input in new[] { "http://youtube.com/watch?v=" + id, "https://youtube.com.evil.test/watch?v=" + id, "https://user@youtube.com/watch?v=" + id, "bad" })
            Reject(() => YouTubeVideo.Parse(input));
        ExperienceRequest Parse(object value) => ExperienceRequest.Parse(JsonSerializer.SerializeToUtf8Bytes(value));
        Check(Parse(new { experience = "youtube", value = id, displayName = "*", loop = true }).EffectivePriority == CommandPriority.Low, "Looping YouTube uses low priority.");
        Check(Parse(new { experience = "youtube", command = "stop" }).IsStop, "YouTube stop does not require a video ID.");
        foreach (var action in new[] { "pause", "resume", "restart" })
            Check(Parse(new { experience = "youtube", command = action }).Command == action, "YouTube " + action + " controls the current/last video without a URL.");
        Check(Parse(new { experience = "background", command = "fadeOut", durationSeconds = .25 }).IsFade, "Background fade accepts fractional seconds without a media file.");
        foreach (var body in new object[] { new { experience = "youtube", value = id, screen = "screen1" }, new { experience = "youtube", value = id, roles = "*" },
            new { experience = "youtube", value = id, volume = 101 }, new { experience = "background", command = "play" },
            new { experience = "background", command = "fadeIn", durationSeconds = -1 }, new { experience = "youtube", command = "pause", value = id },
            new { experience = "youtube", command = "resume", loop = true }, new { experience = "youtube", command = "restart", durationSeconds = 1 } }) Reject(() => Parse(body));
        await using (var server = new BackgroundPageServer(uri => uri.AbsolutePath == "/page" ? ("text/plain", new byte[] { 79, 75 }) : ("text/plain", Array.Empty<byte>())))
        {
            server.Start(); using var client = new HttpClient();
            Check(await client.GetStringAsync(server.Origin + "/page") == "OK", "Loopback browser page server serves complete HTTP responses.");
            Check((await client.GetAsync(server.Origin + "/missing")).StatusCode == System.Net.HttpStatusCode.NotFound, "Unknown browser page routes return 404.");
        }
        var root = Path.Combine(Path.GetTempPath(), "BackgroundChecks-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "settings.json");
            var options = new ExperienceOptions { ConfigurationMode = false, DisplayScreens = new() { ["DISPLAY"] = [] } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(options));
            var store = new PointConfigurationStore(path);
            var first = ExperienceOptions.Parse(await store.EnsureBackgroundMaskAsync("DISPLAY"));
            var next = ExperienceOptions.Parse(await store.EnsureBackgroundMaskAsync("DISPLAY"));
            Check(next.ScreensFor("DISPLAY").Single().IsBackgroundMask && !next.ScreensFor("DISPLAY").Single().IsVisualization && next.ScreensFor("DISPLAY").Single().Id == first.ScreensFor("DISPLAY").Single().Id,
                "YouTube creates one reusable global mask outside configuration mode, without launching G-Force.");
            Check(next.DisplayBackgrounds["DISPLAY"].IsTransparent, "A YouTube background makes its display transparent.");
            var original = next.ScreensFor("DISPLAY").Single() with { Type = "visualization", Points = new() { TopLeft = new(.2, .1) } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(next with { DisplayScreens = new() { ["DISPLAY"] = [original] } }));
            var reused = ExperienceOptions.Parse(await store.EnsureBackgroundMaskAsync("DISPLAY"));
            Check(reused.ScreensFor("DISPLAY").Single() == original, "Existing G-Force mask geometry and identity survive YouTube selection.");
        }
        finally { Directory.Delete(root, true); }
        YouTubeWatchChecks.Run();
        await OnDispatcher(ManagerChecks);
        await OnDispatcher(LiveManagerChecks);
    }
    private static async Task ManagerChecks()
    {
        var surface = new Surface(); var players = new List<Player>(); var reports = new List<string>(); var suppressions = new List<bool>(); int rejected = 0;
        var options = new ExperienceOptions { TransitionInSeconds = 0, TransitionOutSeconds = 0 };
        await using var manager = new YouTubeManager(() => options, (_, _) => Task.CompletedTask,
            (_, value, _) => { suppressions.Add(value); return Task.CompletedTask; }, (_, _, value) => reports.Add(value), (_, _, _, _) => rejected++,
            (request, _, _) => { var player = new Player { Value = request.Value }; players.Add(player); return player; });
        ExperienceRequest Request(string id, string request, bool loop = true, CommandPriority priority = CommandPriority.Medium) => new() { Experience = "youtube", Value = id, RequestId = request, Loop = loop, Mute = true, Priority = priority };
        var first = Request("L3Dp4oGkn3k", "first");
        manager.Handle(surface, first);
        await Task.Delay(20);
        Check(players.Count == 0, "Browser is not launched until black has been presented.");
        surface.Black.TrySetResult(); await Until(() => players.Count == 1);
        Check(!surface.Fades.Contains(false), "Background remains black until YouTube reports Playing.");
        manager.Handle(surface, first with { RequestId = "duplicate", Volume = 37 });
        Check(players.Count == 1 && players[0].Volume == 37, "Duplicate pending playback updates settings without restarting.");
        players[0].Playing.TrySetResult(); await Until(() => reports.Contains("youtube.playing"));
        manager.Handle(surface, first with { RequestId = "repeat" }); await Task.Delay(10);
        Check(players.Count == 1 && surface.Fades.Count == 2, "An already playing loop continues without another fade or browser launch.");
        ExperienceRequest Control(string action, CommandPriority priority = CommandPriority.Medium) => new() { Experience = "youtube", Command = action, Priority = priority };
        manager.Handle(surface, Control("pause"));
        manager.Handle(surface, first with { RequestId = "repeat-paused" });
        Check(players[0].Paused && players.Count == 1 && surface.Fades.Count == 2, "Pause retains the visible browser and survives repeated loop announcements.");
        manager.SetStandby(true); manager.Refresh();
        Check(players[0].Standby, "Standby keeps the owned browser paused and hidden during refresh.");
        manager.SetStandby(false); manager.Refresh();
        Check(!players[0].Standby && players[0].Paused, "Restoring standby preserves an explicit playback pause.");
        manager.Handle(surface, Control("resume"));
        Check(!players[0].Paused && players.Count == 1, "Resume continues the existing browser without a source replacement.");
        manager.Handle(surface, Control("pause")); manager.Handle(surface, Control("restart"));
        Check(!players[0].Paused && players[0].Restarts == 1 && players.Count == 1 && surface.Fades.Count == 2, "Restart seeks and resumes the same browser without another background fade.");
        manager.Handle(surface, Request("Ifp_9qTNskA", "second")); await Until(() => players.Count == 2);
        manager.Handle(surface, Request("qRh6PXbwsyg", "third", loop: false, priority: CommandPriority.High)); await Until(() => players.Count == 3);
        Check(players[0].Disposed && players[1].Disposed, "Source replacement disposes older browsers, including one still waiting for playback.");
        players[1].Playing.TrySetResult(); players[2].Playing.TrySetResult(); await Until(() => reports.Count(r => r == "youtube.playing") == 2);
        manager.Handle(surface, first);
        Check(rejected == 1 && players.Count == 3, "Lower priority cannot replace the current YouTube background.");
        manager.Handle(surface, Control("pause"));
        Check(rejected == 2 && !players[2].Paused, "Lower priority pause cannot interrupt higher priority YouTube playback.");
        manager.Handle(surface, new() { Experience = "youtube", Command = "stop", Priority = CommandPriority.High });
        await Until(() => reports.Contains("youtube.stopped"));
        Check(players[2].Disposed && suppressions.Last() == false, "Stop closes only the owned browser and restores the previous background source.");
        manager.Handle(surface, Control("resume"));
        Check(players.Count == 3, "Resume without active playback is a harmless no-op.");
        manager.Handle(surface, Control("restart", CommandPriority.High)); await Until(() => players.Count == 4);
        Check(players[3].Value == "qRh6PXbwsyg", "Restart after stop reopens the last selected video.");
        players[3].Playing.TrySetResult(); await Until(() => reports.Count(r => r == "youtube.playing") == 3);
        manager.Handle(surface, Control("stop", CommandPriority.High)); await Until(() => reports.Count(r => r == "youtube.stopped") == 2);
        manager.Handle(surface, first with { RequestId = "failure" }); await Until(() => players.Count == 5);
        var fades = surface.Fades.Count;
        players[4].Playing.TrySetException(new InvalidOperationException("YouTube error 150")); await Until(() => reports.Contains("youtube.failed"));
        Check(players[4].Disposed && surface.Fades.Count == fades + 1 && !surface.Fades.Last() && !suppressions.Last(),
            "A blocked YouTube video closes its player, restores the previous background, and clears black.");
        manager.Handle(surface, first with { RequestId = "configuration-source-change" }); await Until(() => players.Count == 6);
        await manager.ReleaseAsync(surface.DisplayName, CancellationToken.None);
        Check(players[5].Disposed && !manager.Active(surface.DisplayName), "Selecting a configured G-Force/capture background cancels a pending YouTube source and releases its owned browser.");
    }
    private static async Task LiveManagerChecks()
    {
        var surface = new Surface();
        var players = new List<Player>();
        var reports = new List<(string Id, string Event)>();
        var visibility = new List<(string Id, bool Visible)>();
        var suppressions = new List<bool>();
        TaskCompletionSource? maskGate = null, visibilityGate = null;
        int maskCalls = 0;
        var options = new ExperienceOptions { TransitionInSeconds = 0, TransitionOutSeconds = 0 };
        await using var manager = new YouTubeManager(() => options, (_, token) => { maskCalls++; return maskGate?.Task.WaitAsync(token) ?? Task.CompletedTask; },
            (_, value, _) => { suppressions.Add(value); return Task.CompletedTask; }, (request, _, value) => reports.Add((request.RequestId!, value)), (_, _, _, _) => { },
            (request, _, _) => { var player = new Player { Value = request.Value }; players.Add(player); return player; },
            liveVideoVisibility: (request, _, value, token) => { visibility.Add((request.RequestId!, value)); return value && visibilityGate is not null ? visibilityGate.Task.WaitAsync(token) : Task.CompletedTask; });
        ExperienceRequest Request(string id, string request) => new() { Experience = "youtube", Value = id, RequestId = request, Source = "NexusLive", Loop = false, Mute = false };
        manager.Handle(surface, Request("L3Dp4oGkn3k", "live1"));
        await Until(() => players.Count == 1);
        manager.Refresh();
        Check(players[0].Muted && players[0].Places == 0 && visibility.Count == 0 && suppressions.Count == 0 && surface.Fades.All(fade => !fade),
            "Live leaves the visualization visible and the muted watch page parked until confirmed playback.");
        players[0].Playing.TrySetResult(); await Until(() => reports.Contains(("live1", "youtube.playing")));
        Check(visibility.SequenceEqual(new[] { ("live1", true) }) && players[0].Places > 0, "Live reveals the watch page only after actual playback.");
        players[0].CurrentStatus = "Ended"; manager.Refresh();
        await Until(() => reports.Contains(("live1", "youtube.stopped")));
        Check(players[0].Disposed && visibility.Last() == ("live1", false) && !manager.Active(surface.DisplayName),
            "Natural video completion restores Spotify without retaining a browser or black fade.");

        manager.Handle(surface, Request("Ifp_9qTNskA", "live2")); await Until(() => players.Count == 2);
        players[1].Playing.TrySetException(new InvalidOperationException("YouTube error 150"));
        await Until(() => reports.Contains(("live2", "youtube.failed")));
        Check(players[1].Disposed && visibility.Last() == ("live2", false) && !visibility.Contains(("live2", true)),
            "Startup failure leaves the Spotify visualization in place.");

        manager.Handle(surface, Request("qRh6PXbwsyg", "live3")); await Until(() => players.Count == 3);
        players[2].Playing.TrySetResult(); await Until(() => reports.Contains(("live3", "youtube.playing")));
        players[2].CurrentStatus = "Failed: video unavailable"; manager.Refresh();
        await Until(() => reports.Contains(("live3", "youtube.failed")));
        Check(players[2].Disposed && visibility.Last() == ("live3", false), "An error after readiness restores Spotify automatically.");

        options = options with { YouTube = options.YouTube with { ReadyTimeoutSeconds = .05 } };
        manager.Handle(surface, Request("L3Dp4oGkn3k", "timeout")); await Until(() => reports.Contains(("timeout", "youtube.failed")));
        Check(players[3].Disposed && !visibility.Contains(("timeout", true)), "A playback timeout closes the hidden browser and restores the background.");

        options = options with { YouTube = options.YouTube with { ReadyTimeoutSeconds = 10 } };
        manager.Handle(surface, Request("Ifp_9qTNskA", "old")); await Until(() => players.Count == 5);
        manager.Handle(surface, Request("qRh6PXbwsyg", "new")); await Until(() => players.Count == 6);
        players[4].Playing.TrySetException(new InvalidOperationException("Stale error"));
        players[5].Playing.TrySetResult(); await Until(() => reports.Contains(("new", "youtube.playing")));
        Check(players[4].Disposed && !visibility.Any(v => v.Id == "old") && !reports.Any(r => r.Id == "old"),
            "Late failure on a superseded request cannot restore over a newer music video.");
        Check(surface.Fades.All(fade => !fade) && suppressions.Count == 0, "Live never fades to black or stops the parked visualization process.");
        var audio = Request("L3Dp4oGkn3k", "audio") with { Source = "NexusLiveAudio", Mute = false };
        maskGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        visibilityGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeAudio = players.Count;
        manager.Handle(surface, audio);
        await Until(() => players.Count == beforeAudio + 1);
        var audioPlayer = players.Last();
        Check(audioPlayer.Muted && !visibility.Contains(("audio", true)), "Exclusive Live audio starts muted until confirmation.");
        manager.Handle(surface, audio with { RequestId = "audio-duplicate", Volume = 20 });
        Check(audioPlayer.Muted && audioPlayer.Volume == 20 && players.Count == beforeAudio + 1,
            "A duplicate exclusive audio request updates volume while pending without unmuting or restarting playback.");
        var beforeMask = maskCalls;
        audioPlayer.Playing.TrySetResult();
        await Until(() => maskCalls > beforeMask);
        Check(audioPlayer.Muted && !reports.Contains(("audio", "youtube.playing")), "Exclusive audio remains muted while mask preparation is pending.");
        maskGate.TrySetResult();
        await Until(() => visibility.Contains(("audio", true)));
        manager.Handle(surface, audio with { RequestId = "audio-visibility-duplicate", Volume = 30 });
        Check(audioPlayer.Muted && audioPlayer.Volume == 30 && audioPlayer.Restarts == 0,
            "Exclusive audio remains muted throughout its visibility transition, even on a duplicate request.");
        visibilityGate.TrySetResult();
        await Until(() => reports.Contains(("audio", "youtube.playing")) && !audioPlayer.Muted);
        Check(audioPlayer.Volume == 30 && audioPlayer.Restarts == 0 && !audioPlayer.Disposed && players.Count == beforeAudio + 1,
            "Exclusive Live video unmutes only after confirmation and continues without seeking or restarting.");
        maskGate = visibilityGate = null;
        audioPlayer.CurrentStatus = "Ended"; manager.Refresh();
        await Until(() => reports.Contains(("audio", "youtube.stopped")));

        maskGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var beforeFailedMask = players.Count;
        manager.Handle(surface, audio with { RequestId = "audio-mask-failure", Value = "Ifp_9qTNskA" });
        await Until(() => players.Count == beforeFailedMask + 1);
        var failedMaskPlayer = players.Last();
        failedMaskPlayer.Playing.TrySetResult();
        maskGate.TrySetException(new InvalidOperationException("Mask not available"));
        await Until(() => reports.Contains(("audio-mask-failure", "youtube.failed")));
        Check(failedMaskPlayer.Muted && failedMaskPlayer.Restarts == 0 && failedMaskPlayer.Disposed &&
            !visibility.Contains(("audio-mask-failure", true)) && !reports.Contains(("audio-mask-failure", "youtube.playing")),
            "Mask failure disposes the still-muted exclusive player before fallback can begin.");
    }
    private sealed class Surface : IBackgroundSurface
    {
        public string DisplayName => "DISPLAY"; public Rectangle Bounds => new(0, 0, 1920, 1080); public nint Handle => 0; public bool Available => true;
        internal readonly TaskCompletionSource Black = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<bool> Fades = [];
        public Task FadeAsync(bool fadeOut, double seconds, CancellationToken token) { Fades.Add(fadeOut); return fadeOut ? Black.Task.WaitAsync(token) : Task.CompletedTask; }
    }
    private sealed class Player : IYouTubePlayer
    {
        internal readonly TaskCompletionSource Playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed, Standby, Paused, Muted; internal double Volume; internal int Restarts, Places; internal string Value = "", CurrentStatus = "Playing";
        public string Status => CurrentStatus; public bool HasExited => Disposed;
        public Task WaitPlayingAsync(CancellationToken token) => Playing.Task.WaitAsync(token);
        public void Place(Rectangle bounds, nint experience) { if (Playing.Task.IsCompletedSuccessfully) Places++; }
        public void Update(bool loop, bool mute, double volume) { Volume = volume; Muted = mute; }
        public void SetStandby(bool standby) => Standby = standby;
        public void SetPaused(bool paused) => Paused = paused;
        public void Restart() { Restarts++; Paused = false; }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    internal static async Task OnDispatcher(Func<Task> check, double timeoutSeconds = 60)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () => { try { await check(); done.TrySetResult(); } catch (Exception ex) { done.TrySetException(ex); } finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); await done.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
    }
    private static async Task Until(Func<bool> condition) { using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)); while (!condition()) await Task.Delay(10, timeout.Token); }
    private static void Reject(Action action) { try { action(); } catch (ArgumentException) { return; } throw new Exception("Invalid background command was accepted."); }
    internal static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
}
