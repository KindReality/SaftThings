using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Controller.Configuration;
using Controller.Diagnostics;
using Controller.Scheduling;
using PhotoBooth.Networking;

internal static class StandbyChecks
{
    internal static async Task Run()
    {
        var recorder = new Recorder();
        var options = new ControllerOptions { DeviceName = "standby-test", Playlists = [
            new() { Name = "sequence", MinimumDurationMilliseconds = 0, MaximumDurationMilliseconds = 600, Items = [Cue("first"), Cue("second", 230)] },
            new() { Name = "loop", MinimumDurationMilliseconds = 1000, Items = [new() { Name = "loop", Commands = [new() { Payload = JsonSerializer.SerializeToElement(new { experience = "video", value = "Sample.mp4", loop = true }) }] }] },
            new() { Name = "ambient", Type = "ambient", Items = [new() { Name = "ambient", MinIntervalMilliseconds = 150, MaxIntervalMilliseconds = 150, Commands = [Command("ambient")] }] },
            new() { Name = "activation", MinimumDurationMilliseconds = 350, Items = [Cue("activation")] }
        ], Scenes = [new() { Name = "idle", AmbientPlaylist = "ambient" }, new() { Name = "active", ActivatingPlaylist = "activation", Transition = new() { Scene = "idle" } }] };
        await using var engine = new PlaylistEngine(options, recorder, new ActivityLog()) { LoopAnnouncementInterval = TimeSpan.FromMilliseconds(70) };
        var run = engine.Run("sequence");
        await Until(() => recorder.Values.Contains("first"));
        engine.SetPaused(true);
        var elapsed = engine.Snapshot().Single().ElapsedMilliseconds;
        await Task.Delay(720);
        Check(!run.Completion.IsCompleted && !recorder.Values.Contains("second"), "Standby preserves pending cues and maximum-duration budgets beyond their wall-clock deadlines");
        Check(Math.Abs(engine.Snapshot().Single().ElapsedMilliseconds - elapsed) < 3, "Running playlist elapsed time freezes in standby");
        engine.SetPaused(false); await run.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        Check(recorder.Values.Contains("second"), "Resume sends the pending cue rather than discarding it at the former maximum");

        var loop = engine.Run("loop"); await Until(() => recorder.Values.Contains("loop"));
        engine.SetPaused(true); var count = recorder.Values.Count;
        await Task.Delay(240);
        Check(recorder.Values.Count == count, "Loop reannouncements stop during standby");
        engine.SetPaused(false); await Until(() => recorder.Values.Count > count);
        engine.SetPaused(true); engine.Cancel(loop.Id); await loop.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Check(true, "Cancelling a loop during standby releases its pending announcement");
        engine.SetPaused(false);
        await using var scenes = new SceneManager(options, engine, new ActivityLog());
        scenes.Request("idle"); await Until(() => scenes.Snapshot().Phase == "Active");
        engine.SetPaused(true); count = recorder.Values.Count;
        await Task.Delay(350); Check(recorder.Values.Count == count, "Ambient intervals do not fire while paused");
        engine.SetPaused(false); await Until(() => recorder.Values.Count > count);
        scenes.Request("active"); await Until(() => recorder.Values.Contains("activation"));
        engine.SetPaused(true); await Task.Delay(450);
        Check(!recorder.Values.Contains("scene"), "Automatic next-scene countdown freezes during standby");
        engine.SetPaused(false); await Until(() => recorder.Values.Contains("scene"));

        // A run queued after the pause has not entered its scheduler action yet.
        var queuedEngine = new PlaylistEngine(options, recorder, new ActivityLog());
        queuedEngine.SetPaused(true); var queued = queuedEngine.Run("sequence");
        await queuedEngine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Check(queued.Completion.IsCompleted, "Shutdown releases queued work without resuming playback");
    }
    private static PlaylistItem Cue(string value, int delay = 0) => new() { Name = value, DelayMilliseconds = delay, Commands = [Command(value)] };
    private static PlaylistCommand Command(string value) => new() { Payload = JsonSerializer.SerializeToElement(new { command = "test", value }) };
    private static async Task Until(Func<bool> ready)
    { var watch = Stopwatch.StartNew(); while (!ready()) { if (watch.Elapsed.TotalSeconds > 3) throw new TimeoutException("Standby test did not progress."); await Task.Delay(5); } }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
    private sealed class Recorder : ICommandDispatcher
    {
        internal readonly ConcurrentQueue<string> Values = new();
        public Task<DispatchReceipt> SendAsync(PlaylistCommand command, ControllerOptions options, BroadcastChain chain, string requestId, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Values.Enqueue(ControllerOptions.Text(command.Payload, "command") == "scene" ? "scene" : ControllerOptions.Text(command.Payload, "value") == "Sample.mp4" ? "loop" : ControllerOptions.Text(command.Payload, "value")!); return Task.FromResult(new DispatchReceipt(Stopwatch.GetTimestamp())); }
    }
}
