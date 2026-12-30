using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using PhotoBooth.Configuration;
using PhotoBooth.Diagnostics;

namespace PhotoBooth.Updates;

// Network polling and local recovery have independent workers: an OS-blocked UNC
// read must not delay a renderer recovery or a user's restart request.
public sealed class BuildUpdateMonitor : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _manualSignal = new(0, 1), _restartGate = new(1, 1);
    private readonly Task _worker, _manualWorker;
    private readonly string _application, _source, _runtime, _running;
    private readonly string _manualMode = Path.Combine(ApplicationPaths.DataRoot(), "Updates", "manual-deployment");
    private readonly UpdateStability _stability = new(TimeSpan.FromSeconds(5));
    private string? _lastWarning;
    private readonly bool _watchBuild;
    private int _manualRestartRequested;
    private volatile bool _cancelPendingRestart;
    private readonly object _shutdownGate = new();
    private Task? _shutdownTask;
    public event Action<string>? ManualRestartFailed;
    public Func<bool> DeferAutomaticRestart { get; init; } = () => false;
    public void RequestRestart(bool restartExperience = false)
    {
        lock (_shutdownGate)
        {
            if (_shutdownTask is not null) return;
            Interlocked.Exchange(ref _manualRestartRequested, restartExperience ? 2 : 1);
            try { _manualSignal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    public BuildUpdateMonitor(string application, string sourceDirectory, string? runtimeDirectory = null)
    {
        _application = application;
        _source = Path.GetFullPath(sourceDirectory);
        _runtime = Path.GetFullPath(runtimeDirectory ?? AppContext.BaseDirectory);
        _running = BuildUpdatePackage.Hash(Path.Combine(_runtime, BuildUpdatePackage.ManifestName));
        _watchBuild = !Path.TrimEndingDirectorySeparator(_source).Equals(Path.TrimEndingDirectorySeparator(_runtime), StringComparison.OrdinalIgnoreCase);
        if (!_watchBuild)
            Telemetry.Warning("BuildUpdateMonitoringDisabled", new { Reason = "Run the restart CMD to use a local application copy.", Source = _source });
        else Telemetry.Info("BuildUpdateMonitoringStarted", new { Source = _source, PollSeconds = 1, SettleSeconds = 5 });
        if (File.Exists(_manualMode))
            Telemetry.Info("AutomaticBuildUpdatesPaused", new { Application = _application });
        _worker = Task.Run(RunAsync);
        _manualWorker = Task.Run(RunManualAsync);
    }

    private async Task RunAsync()
    {
        var clock = Stopwatch.StartNew();
        var retryAt = TimeSpan.Zero;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false);
                if (File.Exists(_manualMode)) { _stability.Reset(); continue; }
                if (DeferAutomaticRestart()) { _stability.Reset(); continue; }
                if (!_watchBuild || clock.Elapsed < retryAt) continue;
                // Script-only changes are updates too. The manifest is published last.
                var manifest = File.ReadAllText(Path.Combine(_source, BuildUpdatePackage.ManifestName));
                var candidate = BuildUpdatePackage.Hash(Path.Combine(_source, BuildUpdatePackage.ManifestName));
                if (candidate == _running) { _stability.Reset(); _lastWarning = null; continue; }
                if (!_stability.IsReady(candidate + manifest, clock.Elapsed)) continue;
                BuildUpdatePackage.Verify(_source, _application, manifest);
                if (await LaunchRestartAsync(manual: false, restartExperience: false, candidate).ConfigureAwait(false))
                    retryAt = clock.Elapsed + TimeSpan.FromSeconds(60);
                _stability.Reset();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                _stability.Reset();
                if (_lastWarning != ex.Message)
                {
                    _lastWarning = ex.Message;
                    Telemetry.Warning("BuildUpdateDeferred", new { Source = _source, Reason = ex.Message });
                }
            }
        }
    }

    private async Task RunManualAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _manualSignal.WaitAsync(_stop.Token).ConfigureAwait(false);
                var restart = Interlocked.Exchange(ref _manualRestartRequested, 0);
                if (restart == 0) continue;
                var manifest = File.ReadAllText(Path.Combine(_runtime, BuildUpdatePackage.ManifestName));
                BuildUpdatePackage.Verify(_runtime, _application, manifest);
                await LaunchRestartAsync(manual: true, restartExperience: restart == 2 && _application == "Controller", _running).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                Telemetry.Warning("ApplicationRestartDeferred", new { Reason = ex.Message, UsingLocalCache = true });
                ManualRestartFailed?.Invoke(ex.Message);
            }
        }
    }

    private async Task<bool> LaunchRestartAsync(bool manual, bool restartExperience, string candidate)
    {
        await _restartGate.WaitAsync(_stop.Token).ConfigureAwait(false);
        try
        {
            _stop.Token.ThrowIfCancellationRequested();
            // A Live session can start while the network package is being verified.
            if (!manual && (File.Exists(_manualMode) || DeferAutomaticRestart())) return false;
            var script = Path.Combine(_runtime, _application == "Controller" ? "Restart-Controller.ps1" : "Restart-Experience.ps1");
            if (!File.Exists(script)) throw new IOException("Local restart script is missing. Run install.cmd to repair it.");
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _runtime };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                "-SourceDirectory", _source, "-AutomaticUpdate" }) start.ArgumentList.Add(argument);
            if (restartExperience) start.ArgumentList.Add("-RestartExperience");
            if (manual) start.ArgumentList.Add("-UseCached");
            Telemetry.Info(manual ? "ApplicationRestartRequested" : "BuildUpdateRestartRequested",
                new { Source = _source, Application = _application, RestartExperience = restartExperience, UsingLocalCache = manual, PackageFingerprint = candidate });
            using var process = Process.Start(start) ?? throw new IOException("Could not start the restart script.");
            try { await process.WaitForExitAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                if (_cancelPendingRestart && !process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
                throw;
            }
            Telemetry.Warning(manual ? "ApplicationRestartFailed" : "BuildUpdateRestartFailed",
                new { process.ExitCode, Log = Path.Combine(_runtime, "logs", "UpdateRestart.log") });
            if (manual) ManualRestartFailed?.Invoke("The restart script exited before the application closed. Check UpdateRestart.log.");
            return true;
        }
        finally { _restartGate.Release(); }
    }

    public ValueTask DisposeAsync() => StopAsync(cancelPendingRestart: false);
    public ValueTask StopAsync(bool cancelPendingRestart)
    {
        lock (_shutdownGate)
        {
            if (cancelPendingRestart) _cancelPendingRestart = true;
            return new(_shutdownTask ??= StopCoreAsync());
        }
    }
    private async Task StopCoreAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        var workers = Task.WhenAll(_worker, _manualWorker);
        void ReleaseResources() { _stop.Dispose(); _manualSignal.Dispose(); _restartGate.Dispose(); }
        if (await Task.WhenAny(workers, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) == workers)
        { try { await workers.ConfigureAwait(false); } finally { ReleaseResources(); } }
        else _ = workers.ContinueWith(_ => ReleaseResources(), TaskScheduler.Default);
    }
}

public sealed class UpdateStability(TimeSpan settle)
{
    private string? _candidate;
    private TimeSpan _since;
    public bool IsReady(string candidate, TimeSpan now)
    {
        if (_candidate != candidate) { _candidate = candidate; _since = now; return false; }
        return now - _since >= settle;
    }
    public void Reset() => _candidate = null;
}

public static class BuildUpdatePackage
{
    public const string ManifestName = "build-manifest.sha256";
    public static string BinaryFingerprint(string directory, string application) =>
        Hash(Path.Combine(directory, application + ".exe")) + Hash(Path.Combine(directory, application + ".dll"));

    public static string Hash(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    public static void Verify(string directory, string application, string manifest)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = line.TrimEnd('\r').Split('|');
            if (entry.Length != 2 || entry[0].Length != 64 || entry[0].Any(c => !Uri.IsHexDigit(c)) ||
                string.IsNullOrWhiteSpace(entry[1]) || Path.IsPathRooted(entry[1]) || entry[1].Contains(':'))
                throw new IOException("Build manifest is incomplete or invalid.");
            var path = Path.GetFullPath(Path.Combine(root, entry[1]));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !names.Add(entry[1]))
                throw new IOException("Invalid or duplicate build manifest path.");
            if (!Hash(path).Equals(entry[0], StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Waiting for build file to sync: {entry[1]}");
        }
        var script = application == "Controller" ? "Restart-Controller.ps1" : "Restart-Experience.ps1";
        foreach (var required in new[] { application + ".exe", application + ".dll", application + ".deps.json",
            application + ".runtimeconfig.json", "appsettings.defaults.json", script, "Stage-ApplicationUpdate.ps1", "DeploymentDirectory.ps1" })
            if (!names.Contains(required)) throw new IOException($"Build manifest is missing {required}.");
        if (application == "Controller" && !names.Contains("appsettings.environment.json"))
            throw new IOException("Build manifest is missing the Controller environment.");
        if (File.ReadAllText(Path.Combine(root, ManifestName)) != manifest)
            throw new IOException("Build changed during verification; waiting for sync.");
    }
}
