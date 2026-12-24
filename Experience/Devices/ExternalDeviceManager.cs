using System.Diagnostics;
using PhotoBooth.Diagnostics;
using PhotoBooth.Networking;

namespace Experience;

internal sealed record ExternalDeviceResult(BroadcastEnvelope Request, string Peripheral, string Command, string Outcome, ExternalDeviceState? State, string? Reason)
{
    internal string EventName => "device.command" + Outcome;
    internal object Details() => new
    {
        input = Peripheral, @event = EventName, peripheral = Peripheral, command = Command,
        commandRequestId = Request.RequestId,
        routes = (State as MatrixState)?.Routes.Select((input, i) => new { output = i + 1, input }).ToArray(),
        outputsEnabled = (State as MatrixState)?.OutputsEnabled,
        receiver = State is DenonState receiver ? new { power = receiver.Power, volumeDb = receiver.VolumeDb, muted = receiver.Muted, soundMode = receiver.SoundMode } : null,
        stateVerified = Outcome == "Completed", reason = Reason
    };
    internal byte[] CreateEvent(BroadcastOptions options) => BroadcastEnvelope.Create(options, "event", "*", Details(),
        chain: BroadcastChain.From(Request).Enter(options.EffectiveDeviceName + "/event:" + EventName), context: Request.Context);
}
internal sealed record ExternalDeviceHealth(string Name, string Port, bool Available, ExternalDeviceState? State, string? Failure, DateTimeOffset? ObservedUtc = null);

internal sealed class ExternalDeviceManager(Action<ExternalDeviceResult> report,
    Func<ExternalDeviceOptions, IExternalDeviceDriver>? create = null) : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Worker> _workers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Worker> _retired = [];
    private bool _disposed;
    internal void Apply(ExternalDeviceOptions[] options)
    {
        lock (_gate)
        {
            if (_disposed) return;
            ExternalDeviceOptions.Validate(options);
            foreach (var pair in _workers.ToArray())
                if (!options.Any(o => o.Enabled && o == pair.Value.Options))
                { pair.Value.Stop(); _retired.Add(pair.Value); _workers.Remove(pair.Key); }
            // Wait for a retiring owner to close its port before opening its replacement.
            foreach (var option in options.Where(o => o.Enabled))
                if (!_workers.ContainsKey(option.Name))
                {
                    var previous = _retired.Where(w => w.Options.Port.Equals(option.Port, StringComparison.OrdinalIgnoreCase)).Select(w => w.Completion).ToArray();
                    _workers.Add(option.Name, new(option, create ?? (o => o.Type == ExternalDeviceOptions.Denon ? new DenonReceiver(o.Port) : new MtVikiMatrix(o.Port)), report, Task.WhenAll(previous)));
                }
            _retired.RemoveAll(w => w.Completion.IsCompleted);
        }
    }

    internal ExternalDeviceHealth[] Snapshot() { lock (_gate) return _workers.Values.Select(w => w.Health).ToArray(); }
    internal ExternalDeviceCapability[] Capabilities()
    {
        lock (_gate) return _workers.Values.Select(worker => new ExternalDeviceCapability {
            Name = worker.Options.Name, Type = worker.Options.Type, Available = worker.Health.Available,
            Inputs = worker.Options.Type == ExternalDeviceOptions.Matrix ? 4 : 0,
            Outputs = worker.Options.Type == ExternalDeviceOptions.Matrix ? 4 : 0,
            Commands = ExternalDeviceCapability.CommandsFor(worker.Options.Type)
        }).ToArray();
    }
    internal void Submit(BroadcastEnvelope request)
    {
        ExternalDeviceCommand command;
        try { command = ExternalDeviceCommand.Parse(request.Body); }
        catch (ArgumentException ex) { report(new(request, "device", "invalid", "Failed", null, ex.Message)); return; }
        if (request.IsExpired(DateTimeOffset.UtcNow))
        { report(new(request, command.Peripheral, command.Command, "Failed", null, "Command expired.")); return; }
        Worker? worker;
        lock (_gate) _workers.TryGetValue(command.Peripheral, out worker);
        if (worker is null)
        { report(new(request, command.Peripheral, command.Command, "Failed", null, "External device is not configured or is disabled.")); return; }
        if (!ExternalDeviceCapability.CommandsFor(worker.Options.Type).Contains(command.Command))
        { report(new(request, command.Peripheral, command.Command, "Failed", worker.Health.State, "Command is not supported by this external device.")); return; }
        worker.Submit(request, command);
    }

    public async ValueTask DisposeAsync()
    {
        Worker[] all;
        lock (_gate) { _disposed = true; all = _workers.Values.Concat(_retired).ToArray(); _workers.Clear(); _retired.Clear(); }
        foreach (var worker in all) worker.Stop();
        await Task.WhenAll(all.Select(w => w.Completion));
    }

    private sealed class Worker
    {
        internal ExternalDeviceOptions Options { get; }
        internal Task Completion { get; }
        private readonly Func<ExternalDeviceOptions, IExternalDeviceDriver> _create;
        private readonly Action<ExternalDeviceResult> _report;
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _signal = new(0, 1);
        private readonly object _gate = new();
        private readonly Queue<Job> _queue = new();
        private readonly long[] _latest = new long[4];
        private long _sequence;
        private long _latestVolumeAction;
        private bool _stopped;
        private ExternalDeviceHealth _health;
        internal ExternalDeviceHealth Health => Volatile.Read(ref _health);
        private sealed record Job(BroadcastEnvelope Request, ExternalDeviceCommand Command, long Sequence);

        internal Worker(ExternalDeviceOptions options, Func<ExternalDeviceOptions, IExternalDeviceDriver> create, Action<ExternalDeviceResult> report, Task previous)
        {
            Options = options; _create = create; _report = report;
            _health = new(options.Name, options.Port, false, null, "Connecting");
            Completion = Task.Run(async () => { await previous.ConfigureAwait(false); await RunAsync().ConfigureAwait(false); });
        }

        internal void Submit(BroadcastEnvelope request, ExternalDeviceCommand command)
        {
            string? failure = null;
            lock (_gate)
            {
                if (_stopped || !Health.Available) failure = "Device is unavailable; command was not retained for reconnect.";
                else if (_queue.Count >= 32) failure = "Device command queue is full.";
                else
                {
                    var sequence = ++_sequence;
                    foreach (var route in command.Routes) _latest[route.Output - 1] = sequence;
                    if (Options.Type == ExternalDeviceOptions.Denon && command.Command is
                        "volume_set" or "volume_up" or "volume_down" or "mute_on" or "mute_toggle" or "power_off")
                        _latestVolumeAction = sequence;
                    _queue.Enqueue(new(request, command, sequence));
                    if (_signal.CurrentCount == 0) _signal.Release();
                }
            }
            if (failure is not null) Report(new(request, command.Peripheral, command.Command, "Failed", Health.State, failure));
        }

        internal void Stop() { lock (_gate) { if (_stopped) return; _stopped = true; _stop.Cancel(); } }
        private bool Current(Job job, MatrixRoute route)
        {
            lock (_gate) return !_stopped && !job.Request.IsExpired(DateTimeOffset.UtcNow) && _latest[route.Output - 1] == job.Sequence;
        }
        private bool LatestVolumeTarget(Job job)
        {
            lock (_gate) return job.Sequence == _latestVolumeAction;
        }
        private void Report(ExternalDeviceResult result)
        {
            try { _report(result); }
            catch (Exception ex) { Telemetry.Error("ExternalDeviceEventFailed", ex); }
        }
        private void SetState(bool available, ExternalDeviceState? state, string? failure)
        {
            var previous = Health;
            Volatile.Write(ref _health, new(Options.Name, Options.Port, available, state, failure, available ? DateTimeOffset.UtcNow : previous.ObservedUtc));
            if (!available)
            {
                Job[] pending;
                lock (_gate) { pending = _queue.ToArray(); _queue.Clear(); }
                foreach (var job in pending) Report(new(job.Request, Options.Name, job.Command.Command, "Failed", state, failure ?? "Device disconnected."));
            }
            if (previous.Available != available || previous.Failure != failure)
                Telemetry.Info("ExternalDeviceConnectionChanged", new { Options.Name, Options.Port, Available = available, Failure = failure });
        }

        private async Task RunAsync()
        {
            IExternalDeviceDriver? driver = null;
            long retryAt = 0, pollAt = 0;
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    if (driver is null && Stopwatch.GetTimestamp() >= retryAt)
                    {
                        try
                        {
                            driver = _create(Options);
                            SetState(true, driver.Start(_stop.Token), null);
                            pollAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
                        }
                        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                        catch (Exception ex)
                        { driver?.Dispose(); driver = null; SetState(false, Health.State, ex.Message); retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5; }
                    }
                    Job? job;
                    lock (_gate) job = _queue.TryDequeue(out var next) ? next : null;
                    if (job is not null)
                    {
                        if (driver is null || job.Request.IsExpired(DateTimeOffset.UtcNow))
                        { Report(new(job.Request, Options.Name, job.Command.Command, "Failed", Health.State, "Device unavailable or command expired.")); continue; }
                        if (job.Command.Command == "route" && job.Command.Routes.All(r => !Current(job, r)))
                        { Report(new(job.Request, Options.Name, job.Command.Command, "Superseded", Health.State, "Newer routing command received.")); continue; }
                        var volumeTarget = job.Command.Command == "volume_set";
                        if (volumeTarget && !LatestVolumeTarget(job))
                        { Report(new(job.Request, Options.Name, job.Command.Command, "Superseded", Health.State, "Newer receiver command received.")); continue; }
                        try
                        {
                            var state = volumeTarget && driver is DenonReceiver receiver
                                ? receiver.Execute(job.Command, () => LatestVolumeTarget(job) && !job.Request.IsExpired(DateTimeOffset.UtcNow), _stop.Token)
                                : driver.Execute(job.Command, r => Current(job, r), _stop.Token);
                            SetState(true, state, null);
                            var expired = job.Request.IsExpired(DateTimeOffset.UtcNow);
                            var superseded = volumeTarget ? !LatestVolumeTarget(job) : job.Command.Routes.Any(r => !Current(job, r));
                            Report(new(job.Request, Options.Name, job.Command.Command, expired ? "Failed" : superseded ? "Superseded" : "Completed", state,
                                expired ? "Command expired during execution; read back the current device state." :
                                superseded ? (volumeTarget ? "Newer receiver command received." : "A newer route replaced one or more requested outputs.") : null));
                        }
                        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                        { Report(new(job.Request, Options.Name, job.Command.Command, "Failed", Health.State, "Device stopped during execution.")); break; }
                        catch (Exception ex)
                        {
                            driver.Dispose(); driver = null; SetState(false, Health.State, ex.Message);
                            retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
                            Report(new(job.Request, Options.Name, job.Command.Command, "Failed", Health.State, ex.Message));
                        }
                        continue;
                    }
                    if (driver is not null && Stopwatch.GetTimestamp() >= pollAt)
                    {
                        try { SetState(true, driver.Execute(new(Options.Name, "status", []), _ => true, _stop.Token), null); }
                        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                        catch (Exception ex)
                        { driver.Dispose(); driver = null; SetState(false, Health.State, ex.Message); retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5; }
                        pollAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 10;
                    }
                    await _signal.WaitAsync(TimeSpan.FromMilliseconds(250), _stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            finally
            {
                driver?.Dispose();
                SetState(false, Health.State, "Stopped");
                _signal.Dispose();
                lock (_gate) { _stopped = true; _stop.Dispose(); }
            }
        }
    }
}
