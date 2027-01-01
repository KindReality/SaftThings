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
        Check(DisplayManager.UsesLiveFallback(true, false, false), "Live startup or G-Force loss shows the Experience fallback.");
        Check(!DisplayManager.UsesLiveFallback(true, false, true), "A visible G-Force window replaces the fallback.");
        Check(!DisplayManager.UsesLiveFallback(true, true, false), "The fallback stays behind a confirmed YouTube presentation.");
        Check(!DisplayManager.UsesLiveFallback(false, false, false), "Stop, standby, or a disconnected display hides the fallback.");
        await OnDispatcher(ManagerChecks);
    }
    private static async Task ManagerChecks()
    {
        var surface = new Surface();
        var players = new List<Player>();
        var reports = new List<(string? Id, string Name)>();
        var masks = new List<bool>();
        var suppressions = new List<bool>();
        var visibility = new List<bool>();
        var handoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactiveHandoffs = 0;
        var options = new ExperienceOptions();
        var fallbackViews = 0;
        await using var manager = new YouTubeManager(() => options, (_, visible) => masks.Add(visible),
            (_, suppressed, _) => { suppressions.Add(suppressed); return Task.CompletedTask; },
            (request, _, value) => reports.Add((request.PlaybackRequestId ?? request.RequestId, value)),
            (_, _, _, _) => { },
            (request, _, display, watch) =>
            {
                Check(display == surface.DisplayName && surface.Covered, "Playback starts on the requested display after it has faded to black.");
                var player = new Player { Request = request, Watch = watch };
                players.Add(player);
                return player;
            }, liveVideoVisibility: (_, _, visible, _, _) => { visibility.Add(visible); return Task.CompletedTask; },
            beforeReveal: async (_, _, interactive, token) =>
            {
                if (!interactive) return;
                interactiveHandoffs++;
                await handoff.Task.WaitAsync(token);
            }, restorePlaybackView: (_, _, _) =>
            {
                Check(surface.Covered, "The Experience visual is restored before the curtain lifts.");
                fallbackViews++;
                return Task.CompletedTask;
            });

        ExperienceRequest Play(string video, string id, string source = "direct") =>
            new() { Experience = "youtube", Value = video, RequestId = id, Source = source, Volume = 5, Loop = true };
        ExperienceRequest Control(string action, string id) =>
            new() { Experience = "youtube", Command = action, RequestId = id, PlaybackRequestId = id };

        var direct = Play("AAAAAAAAAAA", "direct");
        var fadeOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        surface.FinishFadeOut = fadeOut.Task;
        manager.Handle(surface, direct);
        Check(players.Count == 0, "No browser is started during fade-out.");
        fadeOut.SetResult();
        await Until(() => players.Count == 1);
        var embed = players[0];
        Check(!embed.Watch && embed.Request.Mute && embed.Staged == surface.Bounds && embed.Places == 0 && masks.Count == 0,
            "Direct requests start with a hidden, silent embed.");
        embed.Playing.TrySetResult();
        await Until(() => reports.Contains(("direct", "youtube.playing")));
        Check(!surface.Covered && !embed.Muted && embed.Volume == 5 && embed.Places == 1 && masks.Last(),
            "The confirmed embed presents at the requested volume.");
        manager.Handle(surface, Control("pause", "direct"));
        Check(embed.Paused, "Pause operates on the visible player.");
        manager.Handle(surface, Control("resume", "direct"));
        manager.Handle(surface, Control("restart", "direct"));
        Check(!embed.Paused && embed.Restarts == 1, "Resume and restart operate on the same player.");

        var ambient = Play("BBBBBBBBBBB", "ambient", "NexusHA") with { Mute = true };
        manager.Handle(surface, ambient);
        await Until(() => players.Count == 2);
        players[1].Playing.TrySetException(new YouTubeEmbedException(101));
        await Until(() => players.Count == 3);
        var watch = players[2];
        Check(players[1].Disposed && watch.Watch && watch.Request.RequestId == "ambient" &&
            watch.Request.Value == ambient.Value && !embed.Disposed && masks.Count == 1,
            "Embedding rejection retries the same request on the watch page while the previous visual remains.");
        watch.Playing.TrySetException(new YouTubeWatchException("Unavailable"));
        await Until(() => reports.Contains(("ambient", "youtube.failed")));
        Check(!surface.Covered && watch.Disposed && !embed.Disposed && manager.Owns(surface.DisplayName, "direct") && masks.Last(),
            "Both attempts failing restores the previous request and visual.");

        var live = Play("CCCCCCCCCCC", "live", "NexusLive") with { Loop = false };
        manager.Handle(surface, live);
        await Until(() => players.Count == 4);
        players[3].Playing.TrySetException(new YouTubeEmbedException(150));
        await Until(() => players.Count == 5);
        Check(visibility.Count == 0 && players[4].Places == 0, "Live keeps its old visual during retry.");
        players[4].Playing.TrySetResult();
        await Until(() => reports.Contains(("live", "youtube.playing")));
        Check(players[4].Muted && players[4].Places == 1 && visibility.SequenceEqual(new[] { true }) && embed.Disposed,
            "The confirmed Live watch page shows video and stays muted for Spotify.");
        manager.Handle(surface, Control("pause", "live"));
        manager.Handle(surface, Control("resume", "live"));
        Check(!players[4].Paused && players[4].Muted, "Live transport leaves watch-page audio muted.");

        var newer = Play("DDDDDDDDDDD", "retry", "NexusLive") with { Loop = false };
        manager.Handle(surface, newer);
        await Until(() => players.Count == 6);
        players[5].Playing.TrySetException(new YouTubeEmbedException(150));
        await Until(() => players.Count == 7);
        manager.Handle(surface, Control("stop", "retry"));
        await Until(() => reports.Contains(("retry", "youtube.stopped")));
        players[6].Playing.TrySetResult();
        Check(!surface.Covered && players[6].Disposed && players[4].Disposed && !manager.Active(surface.DisplayName) &&
            !reports.Contains(("retry", "youtube.playing")) && !masks.Last() && !visibility.Last(),
            "Stop cancels the pending watch retry and restores the underlying presentation.");

        manager.Handle(surface, Play("EEEEEEEEEEE", "missing"));
        await Until(() => players.Count == 8);
        players[7].Playing.TrySetException(new YouTubeEmbedException(100));
        await Until(() => reports.Contains(("missing", "youtube.failed")));
        Check(players.Count == 8 && players[7].Disposed, "Other YouTube errors do not retry on a watch page.");

        var audio = Play("FFFFFFFFFFF", "audio", "NexusLiveAudio") with { Loop = false, Mute = false, Volume = 5 };
        manager.Handle(surface, audio);
        await Until(() => players.Count == 9);
        Check(players[8].Request.Mute && players[8].Places == 0, "Live YouTube audio stays muted during staging.");
        players[8].Playing.TrySetResult();
        await Until(() => reports.Contains(("audio", "youtube.playing")));
        Check(!players[8].Muted && players[8].Volume == 5, "A confirmed Live YouTube song uses its own audio.");
        manager.Handle(surface, Control("pause", "audio"));
        manager.Handle(surface, Control("resume", "audio"));
        Check(!players[8].Paused && !players[8].Muted, "Pause and resume preserve the YouTube audio setting.");
        var rewind = audio with { RequestId = "audio-rewind", StartPositionMs = 0 };
        manager.Handle(surface, rewind);
        await Until(() => players.Count == 10);
        Check(players[9].Watch && players[9].Request.StartPositionMs == 0 && players[9].Request.Mute &&
              players[9].Places == 0 && !players[8].Disposed,
            "An explicit YouTube cue stages a new muted watch player, even for the same recording.");
        players[9].Playing.TrySetResult();
        await Until(() => reports.Contains(("audio-rewind", "youtube.playing")));
        Check(!players[9].Muted && players[9].Places == 1 && players[8].Disposed,
            "Only confirmed cued playback replaces the earlier player and restores its requested audio.");

        var fallback = audio with { RequestId = "interactive-fallback" };
        manager.Handle(surface, fallback);
        await Until(() => players.Count == 11);
        players[10].Playing.TrySetException(new YouTubeEmbedException(150));
        await Until(() => players.Count == 12);
        Check(players[11].Watch && players[11].Request.Mute && !players[9].Disposed && interactiveHandoffs == 0,
            "An error 150 opens the watch page silently and keeps the previous source until ready.");
        players[11].Playing.TrySetResult();
        await Until(() => interactiveHandoffs == 1);
        Check(players[11].Places == 0 && !reports.Contains(("interactive-fallback", "youtube.playing")),
            "The watch page stays staged while the Spotify handoff is being verified.");
        players[11].WindowVisible = false;
        players[11].DisplayCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        handoff.TrySetResult();
        await Until(() => players[11].Places > 0);
        Check(surface.Covered && !reports.Contains(("interactive-fallback", "youtube.playing")),
            "A playing watch page stays covered until its native window can be seen.");
        players[11].WindowVisible = true;
        await Until(() => players[11].WaitingForDisplayCheck);
        Check(!reports.Contains(("interactive-fallback", "youtube.playing")),
            "A correctly placed watch window still waits for the viewport verification.");
        players[11].DisplayFillVerified = true;
        players[11].DisplayCheck!.SetResult();
        await Until(() => reports.Contains(("interactive-fallback", "youtube.playing")));
        Check(players[11].Places >= 1 && !players[11].Muted && players[9].Disposed,
            "After Spotify releases audio, the interactive watch page owns the video and audio.");
        players[11].Interactive = true;
        Check(manager.FocusInteractive(surface.DisplayName) && players[11].Focuses == 1,
            "Switching to Experience focuses its interactive player.");
        manager.SetStandby(true);
        Check(!manager.FocusInteractive(surface.DisplayName) && players[11].Focuses == 1,
            "A switch request does not raise a browser during standby.");
        manager.SetStandby(false);
        Check(manager.FocusInteractive(surface.DisplayName) && players[11].Focuses == 2,
            "Switching after standby returns to the existing player.");

        var repeat = fallback with { RequestId = "interactive-repeat" };
        manager.Handle(surface, repeat);
        await Until(() => players.Count == 13);
        Check(players[12].Watch && players[12].Request.Mute,
            "A previously refused Live embed starts directly on the normal watch page.");
        players[12].Playing.TrySetResult();
        players[12].DisplayFillVerified = false;
        players[12].DisplayMode = "theater";
        await Until(() => reports.Contains(("interactive-repeat", "youtube.playing")));
        var theater = manager.LivePlayback(surface.DisplayName, "interactive-repeat");
        Check(!surface.Covered && theater is { DisplayFillVerified: false, DisplayMode: "theater" },
            "Live reports a visible Theater presentation without calling it fullscreen.");
        await manager.ReleaseAsync(surface.DisplayName, CancellationToken.None);

        var failedAudio = audio with { Value = "GGGGGGGGGGG", RequestId = "audio-missing" };
        manager.Handle(surface, failedAudio);
        await Until(() => players.Count == 14);
        players[13].Playing.TrySetException(new YouTubeEmbedException(150));
        await Until(() => players.Count == 15);
        Check(players[14].Watch && fallbackViews == 0, "Live waits for the watch-page retry before restoring the fallback.");
        players[14].Playing.TrySetException(new YouTubeWatchException("Unavailable"));
        await Until(() => reports.Contains(("audio-missing", "youtube.failed")));
        Check(fallbackViews == 1 && !surface.Covered && !manager.Active(surface.DisplayName),
            "Both Live video attempts failing restore the Experience visual and clear the curtain.");

        var cancelledAudio = audio with { RequestId = "audio-cancelled" };
        manager.Handle(surface, cancelledAudio);
        await Until(() => players.Count == 16);
        manager.CancelPending(surface.DisplayName, cancelledAudio.RequestId!);
        await Until(() => players[15].Disposed && !surface.Covered);
        Check(!reports.Any(report => report.Id == cancelledAudio.RequestId),
            "Cancelling a startup removes the blackout and leaves the existing source alone.");
    }
    private sealed class Surface : IBackgroundSurface
    {
        public string DisplayName => "DISPLAY"; public Rectangle Bounds => new(0, 0, 1920, 1080); public nint Handle => 0; public bool Available => true;
        internal bool Covered { get; private set; }
        internal Task? FinishFadeOut { get; set; }
        public async Task FadeAsync(bool fadeOut, double seconds, CancellationToken token)
        {
            if (fadeOut && FinishFadeOut is { } barrier) await barrier.WaitAsync(token);
            Covered = fadeOut;
        }
        public void ClearPresentationFade() => Covered = false;
    }
    private sealed class Player : IYouTubePlayer
    {
        internal readonly TaskCompletionSource Playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed, Standby, Paused, Muted; internal double Volume; internal int Restarts, Places; internal string CurrentStatus = "Playing";
        internal required ExperienceRequest Request; internal bool Watch, Interactive; internal Rectangle Staged;
        internal int Focuses;
        internal bool WindowVisible = true;
        internal TaskCompletionSource? DisplayCheck;
        internal bool WaitingForDisplayCheck;
        public bool PresentationVisible(Rectangle bounds) => WindowVisible;
        public string Status => CurrentStatus; public bool HasExited => Disposed;
        public bool? DisplayFillVerified { get; set; }
        public string? DisplayMode { get; set; }
        public Task WaitPlayingAsync(CancellationToken token) => Playing.Task.WaitAsync(token);
        public Task WaitForDisplayFillAsync(CancellationToken token)
        {
            WaitingForDisplayCheck = true;
            return DisplayCheck?.Task.WaitAsync(token) ?? Task.CompletedTask;
        }
        public void Stage(Rectangle bounds) => Staged = bounds;
        public bool Place(Rectangle bounds, nint experience)
        {
            if (!Playing.Task.IsCompletedSuccessfully) return false;
            Places++;
            return true;
        }
        public void Update(bool loop, bool mute, double volume) { Volume = volume; Muted = mute; }
        public void SetStandby(bool standby) => Standby = standby;
        public bool FocusInteractive()
        {
            if (!Interactive || Standby || Disposed) return false;
            Focuses++;
            return true;
        }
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
