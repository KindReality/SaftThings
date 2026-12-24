using System.Runtime.InteropServices;
using System.Windows.Threading;
using Experience;
using PhotoBooth.Networking;
using Forms = System.Windows.Forms;

internal static class TextDisplayChecks
{
    internal static Task Run()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                try { await VerifyAsync(dispatcher); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(12));
    }

    private static async Task VerifyAsync(Dispatcher dispatcher)
    {
        var display = Forms.Screen.PrimaryScreen ?? throw new InvalidOperationException("A display is required.");
        using var manager = new TextDisplayManager(dispatcher);
        bool Show(TextDisplayEvent request, CommandPriority priority = CommandPriority.Medium,
            Func<CancellationToken, Task<string?>>? track = null) =>
            manager.Show(display.DeviceName, display.Bounds, request, priority, track);
        Check(Show(new("Earlier question", 0.2, null, new("Outdated answer", 1), null)), "Initial question is accepted.");
        var card = Forms.Application.OpenForms.OfType<TextDisplayWindow>().Single();
        Check(card.Visible && card.Message == "Earlier question", "Accepted text is shown synchronously.");
        var styles = GetWindowLongPtr(card.Handle, -20).ToInt64();
        const long expected = 0x080800A8; // NOACTIVATE | LAYERED | TOOLWINDOW | TRANSPARENT | TOPMOST
        Check((styles & expected) == expected && !card.ShowInTaskbar && SendMessage(card.Handle, 0x84, 0, 0) == -1,
            "Text uses a layered, click-through, nonactivating topmost tool window.");
        Check(!Show(new("Low priority", 1, null, null, null), CommandPriority.Low), "Lower priority cannot replace active text.");
        const string question = "Beyoncé & friends\nSecond line";
        Check(Show(new(question, 0.6, null, new("Replacement answer", 0.6), null)), "Equal priority replaces the whole active sequence.");
        Check(card.Message == question && card.Bounds.Bottom <= display.Bounds.Top + display.Bounds.Height / 3,
            "Literal multiline text stays in the display's upper third.");
        await UntilAsync(() => card.Visible && card.Message == "Replacement answer");
        Check(ReferenceEquals(card, Forms.Application.OpenForms.OfType<TextDisplayWindow>().Single()), "The follow-up reuses the question card.");
        await UntilAsync(() => !card.Visible);

        int lookups = 0;
        Check(Show(new("Guarded question", 0.15, null, new("Guarded answer", 1), "track"), track: _ =>
        {
            lookups++;
            return Task.FromResult<string?>(null);
        }), "A guarded question starts after its caller confirms the track.");
        await UntilAsync(() => !card.Visible && lookups == 1);
        Check(card.Message == "Guarded question", "Missing Spotify metadata suppresses the follow-up.");

        Check(Show(new("Closing question", 0.15, null, new("Late answer", 1), null)), "Another card can be shown after expiry.");
        manager.CancelAll();
        await Task.Delay(220);
        Check(!card.Visible && card.Message == "Closing question", "Standby cancellation prevents a pending follow-up.");
        manager.Refresh([]);
        Check(card.IsDisposed, "Removing a display disposes its card.");
        Console.WriteLine("PASS Text display layering, priority replacement, wrap, follow-up, expiry, track guard and standby cancellation");
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var until = Environment.TickCount64 + 3000;
        while (!condition() && Environment.TickCount64 < until) await Task.Delay(15);
        Check(condition(), "Expected text display state was not reached.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint window, uint message, nint wparam, nint lparam);
}
