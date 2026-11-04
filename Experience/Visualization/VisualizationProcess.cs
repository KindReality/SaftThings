using System.Diagnostics;

namespace Experience;

// The job owns only this launched process and its descendants, never existing vendor processes.
// Closing Experience (including an unexpected exit) also closes its visualizers.
internal sealed class VisualizationProcess : IDisposable
{
    private readonly BackgroundProcessJob _job;
    internal Process Process
    {
        get;
    }
    private VisualizationProcess(BackgroundProcessJob job, Process process)
    {
        _job = job;
        Process = process;
    }

    internal static VisualizationProcess Start(string path)
    {
        var job = new BackgroundProcessJob();
        Process? process = null;
        try
        {
            process = Process.Start(new ProcessStartInfo(path)
            {
                WorkingDirectory = System.IO.Path.GetDirectoryName(path)!,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("G-Force did not start.");
            job.Assign(process);
            return new(job, process);
        }
        catch
        {
            if (process is not null)
            {
                try
                {
                    process.Kill(true);
                }
                catch (InvalidOperationException) { }
                process.Dispose();
            }
            job.Dispose();
            throw;
        }
    }
    internal async Task StopAsync()
    {
        try
        {
            if (!Process.HasExited)
            {
                GForceWindow.Close(Process.Id);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await Process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException) { }
            }
        }
        finally { Dispose(); }
    }
    public void Dispose()
    {
        _job.Dispose();
        Process.Dispose();
    }
}
