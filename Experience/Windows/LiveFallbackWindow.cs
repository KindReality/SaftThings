using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace Experience;

// A quiet backdrop in the same layer as G-Force. It opens without taking focus.
internal sealed class LiveFallbackWindow : Forms.Form
{
    internal LiveFallbackWindow()
    {
        FormBorderStyle = Forms.FormBorderStyle.None;
        StartPosition = Forms.FormStartPosition.Manual;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(7, 15, 26);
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

    internal void Present(Rectangle bounds, nint surface)
    {
        if (Bounds != bounds) Bounds = bounds;
        if (!Visible) Show();
        GForceWindow.Behind(Handle, surface);
    }

    protected override void OnPaintBackground(Forms.PaintEventArgs e)
    {
        var area = ClientRectangle;
        if (area.Width <= 0 || area.Height <= 0) return;
        using var gradient = new LinearGradientBrush(area, Color.FromArgb(23, 53, 80), BackColor, 54f);
        e.Graphics.FillRectangle(gradient, area);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var ring = new Pen(Color.FromArgb(42, 107, 159, 197), 1.5f);
        float size = Math.Min(area.Width, area.Height) * 0.72f;
        for (var i = 0; i < 4; i++, size *= 0.8f)
            e.Graphics.DrawEllipse(ring, (area.Width - size) / 2f, (area.Height - size) / 2f, size, size);
    }
}
