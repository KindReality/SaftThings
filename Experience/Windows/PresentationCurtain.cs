using System.Diagnostics;
using System.Drawing;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Experience;

// A separate window can cover both the GPU surface and an interactive browser.
internal sealed class PresentationCurtain : Forms.Form
{
    private static readonly List<PresentationCurtain> Active = [];
    private readonly TopmostGuard _guard;

    internal PresentationCurtain()
    {
        FormBorderStyle = Forms.FormBorderStyle.None;
        StartPosition = Forms.FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        Opacity = 0;
        _guard = new TopmostGuard(Handle, Dispatcher.CurrentDispatcher, () => Visible, () => null);
        Active.Add(this);
    }

    protected override bool ShowWithoutActivation => true;

    protected override Forms.CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x080000A0; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT
            return parameters;
        }
    }

    internal static nint Covering(nint window)
    {
        if (Active.Count == 0) return 0;
        var display = Forms.Screen.FromHandle(window).DeviceName;
        foreach (var curtain in Active)
            if (curtain.Visible && curtain.Handle != window &&
                Forms.Screen.FromHandle(curtain.Handle).DeviceName == display)
                return curtain.Handle;
        return 0;
    }

    internal void Update(Rectangle bounds, bool show)
    {
        if (IsDisposed) return;
        if (Bounds != bounds) Bounds = bounds;
        if (show && !Visible)
        {
            Show();
            _guard.EnsureTopmost("PresentationFade", force: true);
        }
        else if (!show && Visible) Hide();
    }

    internal async Task FadeAsync(bool fadeOut, double seconds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var from = Opacity;
        double to = fadeOut ? 1 : 0;
        if (from == to) return;
        var duration = TimeSpan.FromSeconds(seconds);
        var started = Stopwatch.GetTimestamp();
        while (!IsDisposed)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (!Visible || elapsed >= duration)
            {
                Opacity = to;
                return;
            }
            Opacity = from + (to - from) * (elapsed / duration);
            await Task.Delay(16, token);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Active.Remove(this);
            _guard?.Dispose();
        }
        base.Dispose(disposing);
    }
}
