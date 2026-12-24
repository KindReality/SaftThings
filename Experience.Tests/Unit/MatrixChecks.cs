using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Experience;
using PhotoBooth.Networking;

internal static class MatrixChecks
{
    internal static async Task Run()
    {
        var options = new ExternalDeviceOptions { Name = "matrix", Port = "COM20" };
        var settings = new ExperienceOptions { ExternalDevices = [options] };
        Check(ExperienceOptions.Parse(JsonSerializer.Serialize(settings)).ExternalDevices.Single() == options, "Matrix configuration round-trips without changing media/display configuration.");
        new ExperienceOptions().Validate();
        Reject(() => ExternalDeviceOptions.Validate([options, options with { Name = "other" }]));
        Reject(() => ExternalDeviceOptions.Validate([options with { Port = "COM0" }]));
        foreach (var body in new object[] {
            new { experience = "device", peripheral = "matrix", command = "route", routes = new[] { new { output = 0, input = 1 } } },
            new { experience = "device", peripheral = "matrix", command = "route", routes = new[] { new { output = 1, input = 5 } } },
            new { experience = "device", peripheral = "matrix", command = "route", routes = new[] { new { output = 1, input = 1 }, new { output = 1, input = 2 } } },
            new { experience = "device", peripheral = "matrix", command = "reset" },
            new { experience = "device", peripheral = "matrix", command = "status", loop = true } })
            Reject(() => ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(body)));
        Reject(() => ExternalDeviceCommand.Validate(JsonSerializer.SerializeToElement(new { experience = "device", peripheral = "matrix", command = "status" }), "*"));

        var routing = new[] { 1, 3, 3, 3 };
        var writes = new List<string>();
        string Exchange(string command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); writes.Add(command);
            if (command == "PING") return "FHDM44MSAG";
            if (command == "GetOutput") return "OutPutST 1 1 0 1";
            if (command.StartsWith("SW ")) { var parts = command.Split(' '); routing[int.Parse(parts[2]) - 1] = int.Parse(parts[1]); }
            return "SWS " + string.Join(" ", routing);
        }
        using (var driver = new MtVikiMatrix("COM20", Exchange))
        {
            var initial = driver.Start(CancellationToken.None);
            Check(writes.SequenceEqual(["PING", "GetSW", "GetOutput"]) && initial.Routes.SequenceEqual(routing), "Startup only identifies and reads the matrix; no routing writes.");
            writes.Clear();
            var state = driver.Execute(new("matrix", "route", [new(1, 4), new(2, 3)]), _ => true, CancellationToken.None);
            Check(writes.Where(s => s.StartsWith("SW ")).SequenceEqual(["SW 4 1"]) && state.Routes.SequenceEqual([4, 3, 3, 3]) && !state.OutputsEnabled[2],
                "Verified SW input/output order, unchanged outputs, no-op routes, and output-enable status.");
            writes.Clear(); driver.Execute(new("matrix", "route", [new(1, 2)]), _ => false, CancellationToken.None);
            Check(writes.All(s => !s.StartsWith("SW ")), "A superseded output is never written.");
            writes.Clear(); driver.Execute(new("matrix", "status", []), _ => true, CancellationToken.None);
            Check(writes.SequenceEqual(["GetSW", "GetOutput"]), "Status is read-only.");
        }
        using (var mismatch = new MtVikiMatrix("COM20", (command, _) => command switch { "PING" => "FHDM44MSAG", "GetOutput" => "OutPutST 1 1 1 1", _ => "SWS 1 1 1 1" }))
        {
            mismatch.Start(CancellationToken.None);
            try { mismatch.Execute(new("matrix", "route", [new(1, 4)]), _ => true, CancellationToken.None); throw new Exception("Mismatched readback was accepted."); }
            catch (IOException) { Check(true, "A routing mismatch fails instead of reporting success."); }
        }
        DenonChecks();
        await DenonRampWorkerChecks();
        await WorkerChecks(options);
        await NetworkChecks(options);
    }

    private static void DenonChecks()
    {
        var writes = new List<string>();
        var power = true;
        var muted = false;
        var volume = "MV795";
        var mode = "MS5CH/7CH STEREO";
        var acceptVolume = true;
        var acceptMode = true;
        string Exchange(string command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            writes.Add(command);
            if (command is "PWON" or "PWSTANDBY") power = command == "PWON";
            else if (command is "MUON" or "MUOFF") muted = command == "MUON";
            else if (acceptVolume && command.StartsWith("MV") && command != "MV?") volume = command;
            else if (acceptMode && (command is "MSSTEREO" or "MS5CH STEREO"))
                mode = command == "MS5CH STEREO" ? "MS5CH/7CH STEREO" : command;
            return command switch
            {
                "PW?" => power ? "PWON" : "PWSTANDBY",
                "MV?" => volume,
                "MU?" => muted ? "MUON" : "MUOFF",
                "MS?" => mode,
                _ => command
            };
        }
        using var denon = new DenonReceiver("COM5", Exchange);
        var initial = (DenonState)denon.Start(CancellationToken.None);
        Check(initial == new DenonState(true, -.5m, false) && writes.SequenceEqual(["PW?", "MV?", "MU?"]), "AVR-3805 starts with read-only queries and parses the confirmed half-dB volume.");
        DenonState Execute(string action, decimal? db = null, decimal? threshold = null, decimal? returnThreshold = null) =>
            (DenonState)denon.Execute(new("denon", action, [], db, threshold, returnThreshold), _ => true, CancellationToken.None);
        Check(Execute("volume_down").VolumeDb == -1 && volume == "MV79" && Execute("volume_up").VolumeDb == -.5m, "Receiver volume steps use verified half-dB readback.");
        writes.Clear();
        Check(Execute("volume_set", -20.5m).VolumeDb == -20.5m && volume == "MV595" &&
            writes.Where(command => command.StartsWith("MV") && command != "MV?").SequenceEqual(
                Enumerable.Range(1, 40).Select(step => DenonReceiver.VolumeCommand(-.5m - step * .5m))),
            "An absolute volume reduction ramps in confirmed half-dB steps to the exact setting.");
        Check(Execute("mute_toggle").Muted == true && Execute("mute_off").Muted == false, "Receiver mute responds to state-based commands.");
        Check(!Execute("power_off").Power && Execute("power_on").Power, "Receiver standby and power on use explicit commands with readback.");
        Check(writes.All(command => !command.StartsWith("MS")), "Legacy volume, mute, and power never write or query listening mode.");
        writes.Clear();
        Check(Execute("status").SoundMode is null && writes.SequenceEqual(["PW?", "MV?", "MU?"]), "Explicit receiver status remains read-only with its legacy queries.");
        Check(DenonReceiver.TryParseVolume("MV99", out var minimum) && minimum is null && DenonReceiver.VolumeCommand(null) == "MV99", "Receiver minimum volume is distinct from +19 dB.");
        Reject(() => ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(new { experience = "device", peripheral = "denon", command = "volume_set", volumeDb = 30 })));

        var scoped = ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(new
            { experience = "device", peripheral = "denon", command = "volume_set", volumeDb = -9.5m, stereoThresholdDb = -10m }));
        var legacy = ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(new
            { experience = "device", peripheral = "denon", command = "volume_set", volumeDb = -9.5m }));
        Check(scoped.VolumeDb == -9.5m && scoped.StereoThresholdDb == -10m && legacy.StereoThresholdDb is null,
            "The volume command carries a stereo threshold only when explicitly supplied.");
        foreach (var invalid in new object[] { -80.5m, 18.5m, -10.25m, "-10", true })
            Reject(() => ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(new
                { experience = "device", peripheral = "denon", command = "volume_set", volumeDb = -10m, stereoThresholdDb = invalid })));
        Reject(() => ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(new
            { experience = "device", peripheral = "denon", command = "mute_toggle", stereoThresholdDb = -10m })));

        writes.Clear();
        var atThreshold = Execute("volume_set", -10m, -10m);
        Check(atThreshold.VolumeDb == -10m && atThreshold.SoundMode == "STEREO" &&
            writes.TakeLast(7).SequenceEqual(["MV70", "PW?", "MV?", "MU?", "MS?", "MSSTEREO", "MS?"]),
            "Exactly −10 dB uses stereo, with verified volume before the mode write and verified mode after it.");
        writes.Clear();
        var aboveThreshold = Execute("volume_set", -9.5m, -10m);
        Check(aboveThreshold.VolumeDb == -9.5m && aboveThreshold.SoundMode == "5CH/7CH STEREO" &&
            writes.SequenceEqual(["PW?", "MV?", "MU?", "MV705", "PW?", "MV?", "MU?", "MS?", "MS5CH STEREO", "MS?"]),
            "The first half-dB above −10 uses five-channel stereo and accepts the AVR-3805 mode alias.");
        writes.Clear();
        Check(Execute("volume_set", -9.5m, -10m) == aboveThreshold && writes.SequenceEqual(["PW?", "MV?", "MU?", "MS?"]),
            "Repeating an already verified volume and mode does not write either one again.");
        writes.Clear();
        var belowThreshold = Execute("volume_set", -10.5m, -10m);
        Check(belowThreshold.VolumeDb == -10.5m && belowThreshold.SoundMode == "STEREO" &&
            writes.SequenceEqual(["PW?", "MV?", "MU?", "MV70", "MV?", "MV695", "PW?", "MV?", "MU?", "MS?", "MSSTEREO", "MS?"]),
            "Lowering the verified volume across the threshold returns to stereo.");

        writes.Clear();
        acceptVolume = false;
        try { Execute("volume_set", -9.5m, -10m); throw new Exception("An unconfirmed volume was accepted."); }
        catch (IOException)
        { Check(writes.Contains("MV70") && !writes.Contains("MV705") && writes.All(command => !command.StartsWith("MS")), "An unconfirmed step stops the ramp before another volume or listening-mode write."); }
        acceptVolume = true;
        acceptMode = false;
        writes.Clear();
        try { Execute("volume_set", -9.5m, -10m); throw new Exception("An unconfirmed listening mode was accepted."); }
        catch (IOException)
        {
            Check(volume == "MV705" && mode == "MSSTEREO" && writes.TakeLast(3).SequenceEqual(["MS?", "MS5CH STEREO", "MS?"]),
                "A mode write rejected by the receiver is detected on readback and cannot report success.");
        }

        volume = "MV99";
        writes.Clear();
        Check(Execute("volume_set", 18m).VolumeDb == 18m &&
            writes.Count(command => command.StartsWith("MV") && command != "MV?") is > 1 and <= 40,
            "A full-range ramp leaves minimum progressively and bounds the total number of serial writes.");

        acceptMode = true;
        volume = "MV60";
        mode = "MSSTEREO";
        Check(Execute("volume_set", -10m, -10m, -20m).SoundMode == "STEREO" &&
            Execute("volume_set", -9.5m, -10m, -20m).SoundMode == "5CH/7CH STEREO" &&
            Execute("volume_set", -10m, -10m, -20m).SoundMode == "5CH/7CH STEREO" &&
            Execute("volume_set", -19.5m, -10m, -20m).SoundMode == "5CH/7CH STEREO" &&
            Execute("volume_set", -20m, -10m, -20m).SoundMode == "STEREO",
            "Five-channel stereo engages above High and remains selected until the volume reaches Medium.");

        foreach (var invalid in new object[] { -9.5m, -20.25m, "-20" })
            Reject(() => ExternalDeviceCommand.Parse(JsonSerializer.SerializeToElement(new
                { experience = "device", peripheral = "denon", command = "volume_set", volumeDb = -10m,
                  stereoThresholdDb = -10m, stereoReturnThresholdDb = invalid })));
    }

    private static async Task DenonRampWorkerChecks()
    {
        var results = new ConcurrentQueue<ExternalDeviceResult>();
        var writes = new ConcurrentQueue<decimal>();
        var volume = "MV50";
        using var releaseFirstStep = new ManualResetEventSlim();
        var receiver = new DenonReceiver("COM5", (command, token) =>
        {
            if (command == "PW?") return "PWON";
            if (command == "MV?") return volume;
            if (command == "MU?") return "MUOFF";
            if (DenonReceiver.TryParseVolume(command, out var db) && db is decimal level)
            {
                volume = command;
                writes.Enqueue(level);
                if (writes.Count == 1) releaseFirstStep.Wait(token);
            }
            return command;
        });
        await using var manager = new ExternalDeviceManager(results.Enqueue, _ => receiver);
        manager.Apply([new() { Name = "denon", Port = "COM5", Type = ExternalDeviceOptions.Denon }]);
        await Until(() => manager.Snapshot().Single().Available);
        BroadcastEnvelope Target(string id, decimal db) => Request("status", id) with
        {
            Body = JsonSerializer.SerializeToElement(new { experience = "device", peripheral = "denon", command = "volume_set", volumeDb = db })
        };
        manager.Submit(Target("first", -20m));
        try
        {
            await Until(() => !writes.IsEmpty);
            manager.Submit(Target("second", -35m));
        }
        finally { releaseFirstStep.Set(); }
        await Until(() => results.Count == 2);
        Check(writes.Take(2).SequenceEqual([-29.5m, -30m]) && writes.Last() == -35m &&
            results.Single(r => r.Request.RequestId == "first").Outcome == "Superseded" &&
            results.Single(r => r.Request.RequestId == "second").Outcome == "Completed",
            "A new receiver target reverses the ramp from the last verified step instead of finishing the superseded target.");
    }

    private static async Task NetworkChecks(ExternalDeviceOptions options)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    var results = new ConcurrentQueue<ExternalDeviceResult>();
                    var fake = new BlockingDriver { BlockOnce = false };
                    await using var manager = new ExternalDeviceManager(results.Enqueue, _ => fake);
                    manager.Apply([options]); await Until(() => manager.Snapshot().Single().Available);
                    var settings = new ExperienceOptions { DeviceName = "ALPHA" };
                    await using var listener = new UdpExperienceListener(dispatcher, () => settings,
                        _ => throw new Exception("Device command entered media playback parsing."), deviceReceived: manager.Submit);
                    listener.Bind(0);
                    using var socket = new System.Net.Sockets.UdpClient(System.Net.Sockets.AddressFamily.InterNetwork);
                    var destination = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, listener.Port);
                    byte[] Message(string device, string id, int input = 4) => BroadcastEnvelope.Create(new() { DeviceName = "controller" }, "command", device,
                        new { experience = "device", peripheral = "matrix", command = "route", routes = new[] { new { output = 1, input } } }, id);
                    var bytes = Message("ALPHA", "network-route");
                    await socket.SendAsync(bytes, destination); await socket.SendAsync(bytes, destination);
                    await Until(() => results.Count == 1);
                    await socket.SendAsync(Message("OTHER", "wrong-host"), destination);
                    await socket.SendAsync(Message("*", "broadcast"), destination);
                    await socket.SendAsync(Message("ALPHA", "invalid", 8), destination);
                    await Until(() => results.Count == 2);
                    Check(fake.Writes.SequenceEqual([new MatrixRoute(1, 4)]) && results.Single(r => r.Request.RequestId == "network-route").Outcome == "Completed" &&
                        results.Single(r => r.Request.RequestId == "invalid").Outcome == "Failed", "Real UDP dispatch executes once, suppresses retries/wrong hosts/broadcasts, and reports invalid device commands without entering media playback.");
                    completed.TrySetResult();
                }
                catch (Exception ex) { completed.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
            }));
            System.Windows.Threading.Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WorkerChecks(ExternalDeviceOptions options)
    {
        var results = new ConcurrentQueue<ExternalDeviceResult>();
        var fake = new BlockingDriver();
        await using var manager = new ExternalDeviceManager(results.Enqueue, _ => fake);
        manager.Apply([options]); await Until(() => manager.Snapshot().Single().Available);
        manager.Submit(Request("status", "hold")); await Until(() => fake.Blocked);
        manager.Submit(Request("route", "old", [new(1, 4), new(2, 3)]));
        manager.Submit(Request("route", "new", [new(1, 2)]));
        fake.Release.Set(); await Until(() => results.Count == 3);
        Check(fake.Writes.SequenceEqual([new MatrixRoute(2, 3), new MatrixRoute(1, 2)]) && ((MatrixState)manager.Snapshot().Single().State!).Routes.SequenceEqual([2, 3, 1, 1]),
            "Latest routing wins per output while nonconflicting outputs are preserved.");
        Check(results.Single(r => r.Request.RequestId == "old").Outcome == "Superseded" && results.Single(r => r.Request.RequestId == "new").Outcome == "Completed",
            "Superseded and completed commands emit distinct correlated results.");
        var completed = results.Single(r => r.Request.RequestId == "new");
        var envelope = BroadcastEnvelope.Parse(completed.CreateEvent(new() { DeviceName = "ALPHA" }));
        Check(envelope.Event == "device.commandCompleted" && envelope.Body.GetProperty("commandRequestId").GetString() == "new" &&
            envelope.Context?.Scene == "active" && BroadcastChain.From(envelope).CorrelationId == "matrix-correlation", "Result events retain command request ID, scene and correlation.");
        manager.Submit(Request("route", "expired", [new(3, 4)]) with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) });
        manager.Submit(Request("status", "missing") with { Body = JsonSerializer.SerializeToElement(new { experience = "device", peripheral = "unknown", command = "status" }) });
        Check(results.Count == 5 && fake.Writes.Count == 2, "Expired commands and unavailable names fail without writes.");
        fake.BlockOnce = true; fake.Release.Reset(); fake.FailAfterBlock = true;
        manager.Submit(Request("status", "disconnecting")); await Until(() => fake.Blocked);
        manager.Submit(Request("route", "pending-at-disconnect", [new(4, 4)]));
        fake.Release.Set(); await Until(() => results.Count == 7);
        Check(results.Single(r => r.Request.RequestId == "pending-at-disconnect").Outcome == "Failed" && fake.Writes.Count == 2,
            "A disconnect fails pending commands immediately instead of retaining routes for reconnect.");
        manager.Apply([]); await Until(() => fake.Disposed);
        Check(manager.Snapshot().Length == 0, "Removing configuration closes the device worker and releases the port.");

        var starts = 0; var recovery = new BlockingDriver { BlockOnce = false };
        await using var offline = new ExternalDeviceManager(results.Enqueue, _ => ++starts == 1 ? new FailingDriver() : recovery);
        offline.Apply([options]); await Until(() => offline.Snapshot().Single().Failure == "Disconnected");
        offline.Submit(Request("route", "offline", [new(1, 4)]));
        Check(results.Single(r => r.Request.RequestId == "offline").Outcome == "Failed", "Offline routing is rejected immediately.");
        await Until(() => offline.Snapshot().Single().Available, 6500);
        Check(recovery.Writes.IsEmpty && recovery.State.Routes.SequenceEqual([1, 1, 1, 1]), "Reconnect reads current state and does not replay offline commands.");
        recovery.BlockOnce = true; offline.Submit(Request("status", "shutdown")); await Until(() => recovery.Blocked);
        await offline.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Check(recovery.Disposed, "Shutdown cancels an in-flight operation and releases the port promptly.");
        offline.Apply([options]);
        Check(offline.Snapshot().Length == 0, "Late configuration callbacks cannot reopen a disposed device manager.");
    }

    internal static void Live()
    {
        using var driver = new MtVikiMatrix("COM20");
        var before = driver.Start(CancellationToken.None);
        var command = new ExternalDeviceCommand("matrix", "route", [new(1, before.Routes[0])]);
        var after = driver.Execute(command, _ => true, CancellationToken.None);
        Check(before.Routes.SequenceEqual(after.Routes) && before.OutputsEnabled.SequenceEqual(after.OutputsEnabled), "COM20 identification, routing/status readback and no-op command succeeded; routing and output states preserved.");
        Console.WriteLine(JsonSerializer.Serialize(after));
    }

    internal static void DenonLive()
    {
        using var receiver = new DenonReceiver("COM5");
        var state = (DenonState)receiver.Start(CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(state));
        Check(true, "COM5 AVR-3805 verified using read-only power, volume and mute queries.");
    }

    private static BroadcastEnvelope Request(string command, string id, MatrixRoute[]? routes = null)
    {
        object body = command == "status" ? new { experience = "device", peripheral = "matrix", command } :
            new { experience = "device", peripheral = "matrix", command, routes };
        return BroadcastEnvelope.Parse(BroadcastEnvelope.Create(new() { DeviceName = "controller" }, "command", "ALPHA", body, id,
            chain: new("matrix-correlation", "controller", "", [], 0), context: new() { Scene = "active", Playlist = "matrix-test" }));
    }
    private sealed class BlockingDriver : IExternalDeviceDriver
    {
        internal MatrixState State = new([1, 1, 1, 1], [true, true, true, true]);
        internal readonly ConcurrentQueue<MatrixRoute> Writes = new();
        internal readonly ManualResetEventSlim Release = new();
        internal volatile bool Blocked, Disposed;
        internal volatile bool FailAfterBlock;
        internal bool BlockOnce = true;
        public ExternalDeviceState Start(CancellationToken token) => State;
        public ExternalDeviceState Execute(ExternalDeviceCommand command, Func<MatrixRoute, bool> isCurrent, CancellationToken token)
        {
            if (BlockOnce && command.Command == "status")
            { BlockOnce = false; Blocked = true; Release.Wait(token); Blocked = false; if (FailAfterBlock) throw new IOException("Disconnected"); }
            foreach (var route in command.Routes.Where(isCurrent)) { State.Routes[route.Output - 1] = route.Input; Writes.Enqueue(route); }
            return State;
        }
        public void Dispose() { Disposed = true; }
    }
    private sealed class FailingDriver : IExternalDeviceDriver
    {
        public ExternalDeviceState Start(CancellationToken token) => throw new IOException("Disconnected");
        public ExternalDeviceState Execute(ExternalDeviceCommand command, Func<MatrixRoute, bool> isCurrent, CancellationToken token) => throw new IOException("Disconnected");
        public void Dispose() { }
    }
    private static async Task Until(Func<bool> test, int timeout = 3000)
    { var watch = Stopwatch.StartNew(); while (!test()) { if (watch.ElapsedMilliseconds > timeout) throw new TimeoutException("Matrix condition not reached."); await Task.Delay(10); } }
    private static void Reject(Action action)
    { try { action(); } catch (ArgumentException) { return; } throw new Exception("Invalid matrix configuration/command was accepted."); }
    private static void Check(bool value, string text) { if (!value) throw new Exception(text); Console.WriteLine("PASS " + text); }
}
