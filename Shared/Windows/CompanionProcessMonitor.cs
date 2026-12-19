using System.Diagnostics;
using System.IO;
using PhotoBooth.Configuration;

namespace PhotoBooth.Windows;

// Both applications supervise their companion using the same local, verified
// restart path. Restart scripts serialize launches and recheck the process under
// their mutex, so simultaneous recovery/update requests cannot replace a new app.
internal sealed class CompanionProcessMonitor : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private readonly string _application;
    private readonly Func<bool> _enabled, _running;
    private readonly Func<CancellationToken, Task> _start;
    private readonly Action<string, string> _info;
    private readonly Action<string, Exception> _error;
    private long _retryAt;
    private bool _missing;

    internal CompanionProcessMonitor(string application, Func<bool> enabled, Action<string, string> info, Action<string, Exception> error)
        : this(application, enabled, () => IsRunning(application), token => StartAsync(application, token), info, error) { }

    internal CompanionProcessMonitor(string application, Func<bool> enabled, Func<bool> running, Func<CancellationToken, Task> start,
        Action<string, string> info, Action<string, Exception> error, bool run = true)
    {
        if (application is not ("Controller" or "Experience")) throw new ArgumentException("Unknown companion application.", nameof(application));
        _application = application; _enabled = enabled; _running = running; _start = start; _info = info; _error = error;
        _worker = run ? Task.Run(RunAsync) : Task.CompletedTask;
    }

    internal async Task CheckAsync(long now, CancellationToken token)
    {
        if (!_enabled() || token.IsCancellationRequested) return;
        if (_running())
        {
            if (_missing) _info(_application + "ProcessDetected", _application + " is running again");
            _missing = false; _retryAt = 0; return;
        }
        if (!_missing) { _missing = true; _info(_application + "ProcessMissing", _application + " is not running; starting its local copy"); }
        if (now < _retryAt) return;
        _retryAt = now + 30000;
        try
        {
            await _start(token).ConfigureAwait(false);
            _info(_application + "StartRequested", _application + " restart script completed");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _error(_application + "StartFailed", ex); }
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                try { await CheckAsync(Environment.TickCount64, _stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                { _error(_application + "ProcessCheckFailed", ex); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    internal static bool IsRunning(string application)
    {
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName(application))
            using (process)
            {
                try { if (process.SessionId == current.SessionId && !process.HasExited) return true; }
                catch (InvalidOperationException) { }
            }
        return false;
    }

    private static async Task StartAsync(string application, CancellationToken token)
    {
        var runtime = ApplicationPaths.Runtime(application);
        var script = Path.Combine(runtime, "Restart-" + application + ".ps1");
        if (!File.Exists(script))
        {
            runtime = ApplicationPaths.Packages(application);
            if (!File.Exists(Path.Combine(runtime, "build-manifest.sha256"))) runtime += ".previous";
            script = Path.Combine(runtime, "Restart-" + application + ".ps1");
        }
        if (!File.Exists(script)) throw new FileNotFoundException(application + " local restart script is missing. Run install.cmd to repair the installation.", script);
        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = runtime };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-UseCached", "-StartIfNotRunning" })
            start.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start " + application + "'s restart script.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().ConfigureAwait(false); }
            if (!token.IsCancellationRequested) throw new TimeoutException(application + " startup did not finish within 45 seconds.");
            throw;
        }
        if (process.ExitCode != 0) throw new IOException($"{application} restart script exited with code {process.ExitCode}. See its logs/UpdateRestart.log.");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _worker.ConfigureAwait(false);
        _stop.Dispose();
    }
}
