using System.IO;
using PhotoBooth.Windows;

internal static class CompanionProcessChecks
{
    internal static async Task Run()
    {
        foreach (var application in new[] { "Controller", "Experience" })
        {
            bool enabled = true, running = true, fail = false;
            var starts = 0;
            var events = new List<string>();
            await using var monitor = new CompanionProcessMonitor(application, () => enabled, () => running, token =>
            {
                token.ThrowIfCancellationRequested(); starts++;
                return fail ? Task.FromException(new IOException("fixture start failure")) : Task.CompletedTask;
            }, (name, _) => events.Add(name), (name, _) => events.Add(name), run: false);
            await monitor.CheckAsync(1000, default);
            Check(starts == 0, application + " supervision preserves a running companion");
            running = false;
            await monitor.CheckAsync(2000, default); await monitor.CheckAsync(3000, default);
            Check(starts == 1 && events.Contains(application + "ProcessMissing"), application + " starts when missing, with a bounded retry interval");
            running = true; await monitor.CheckAsync(4000, default);
            Check(events.Contains(application + "ProcessDetected"), application + " recovery is logged when the process reappears");
            running = false; fail = true; await monitor.CheckAsync(5000, default);
            Check(starts == 2 && events.Contains(application + "StartFailed"), application + " startup failures are reported");
            await monitor.CheckAsync(34000, default);
            Check(starts == 2, application + " startup failure does not create a one-second restart storm");
            fail = false; await monitor.CheckAsync(35000, default);
            Check(starts == 3, application + " retries after thirty seconds without a permanent attempt limit");
            enabled = false; await monitor.CheckAsync(70000, default);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); enabled = true;
            await monitor.CheckAsync(80000, cancelled.Token);
            Check(starts == 3, application + " disabled/cancelled supervision never starts another process");
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = false;
        var worker = new CompanionProcessMonitor("Controller", () => true, () => false, async token =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { stopped = true; }
        }, (_, _) => { }, (_, _) => { });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await worker.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Check(stopped, "Application shutdown cancels and drains in-flight companion startup before exiting");
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
}
