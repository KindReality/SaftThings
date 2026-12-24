using System.Drawing;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Experience;

internal sealed class TextDisplayWindow : Forms.Form
{
    private const int Transparent = 0x00000020, ToolWindow = 0x00000080, NoActivate = 0x08000000;
    private const Forms.TextFormatFlags LayoutFlags = Forms.TextFormatFlags.WordBreak |
        Forms.TextFormatFlags.TextBoxControl | Forms.TextFormatFlags.NoPrefix;
    private string _drawingText = "";
    private Font? _textFont;
    private int _horizontalPadding, _verticalPadding;
    internal string Message { get; private set; } = "";
    internal Rectangle DisplayBounds { get; private set; }

    internal TextDisplayWindow()
    {
        Text = "Experience text display";
        FormBorderStyle = Forms.FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = Forms.FormStartPosition.Manual;
        AutoScaleMode = Forms.AutoScaleMode.None;
        TopMost = true;
        BackColor = Color.FromArgb(12, 23, 38);
        ForeColor = Color.Azure;
        // WinForms adds WS_EX_LAYERED for fractional opacity. The layered window
        // and WS_EX_TRANSPARENT together pass clicks through to other processes.
        Opacity = 0.94;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;
    protected override Forms.CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= Transparent | ToolWindow | NoActivate;
            return parameters;
        }
    }

    internal void Display(string message, Rectangle display)
    {
        if (message != Message || display != DisplayBounds)
        {
            Message = message;
            _drawingText = message.Replace("\n", Environment.NewLine);
            LayoutCard(display);
            Invalidate();
        }
        if (!Visible) Show();
        Raise();
    }

    internal void Place(Rectangle display)
    {
        if (display != DisplayBounds) LayoutCard(display);
        Raise();
    }

    private void LayoutCard(Rectangle display)
    {
        DisplayBounds = display;
        var top = Math.Clamp(display.Height / 14, 0, 80);
        var maxWidth = Math.Max(1, display.Width * 3 / 4);
        var maxHeight = Math.Max(1, display.Height / 3 - top);
        _horizontalPadding = Math.Min(Math.Clamp(display.Width / 60, 12, 28), (maxWidth - 1) / 2);
        _verticalPadding = Math.Min(Math.Clamp(display.Height / 75, 8, 20), (maxHeight - 1) / 2);
        var maxText = new Size(maxWidth - 2 * _horizontalPadding, maxHeight - 2 * _verticalPadding);
        var size = Math.Clamp(display.Height / 32f, 16, 42);
        Size measured;
        Font? font = null;
        while (true)
        {
            font?.Dispose();
            font = new Font("Segoe UI", size, FontStyle.Regular, GraphicsUnit.Pixel);
            measured = Forms.TextRenderer.MeasureText(_drawingText, font, new Size(maxText.Width, int.MaxValue), LayoutFlags);
            if ((measured.Width <= maxText.Width && measured.Height <= maxText.Height) || size <= 14) break;
            size = Math.Max(14, size - 2);
        }
        _textFont?.Dispose();
        _textFont = font;
        var width = Math.Min(maxWidth, Math.Max(display.Width / 5, measured.Width + 2 * _horizontalPadding));
        var height = Math.Min(maxHeight, measured.Height + 2 * _verticalPadding);
        Bounds = new Rectangle(display.Left + (display.Width - width) / 2, display.Top + top, width, height);
    }

    protected override void OnPaint(Forms.PaintEventArgs args)
    {
        base.OnPaint(args);
        if (_textFont is null) return;
        var area = Rectangle.Inflate(ClientRectangle, -_horizontalPadding, -_verticalPadding);
        Forms.TextRenderer.DrawText(args.Graphics, _drawingText, _textFont, area, ForeColor, LayoutFlags |
            Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.VerticalCenter | Forms.TextFormatFlags.EndEllipsis);
    }

    protected override void WndProc(ref Forms.Message message)
    {
        if (message.Msg == 0x84) { message.Result = new nint(-1); return; } // WM_NCHITTEST / HTTRANSPARENT
        if (message.Msg == 0x21) { message.Result = new nint(3); return; } // WM_MOUSEACTIVATE / MA_NOACTIVATE
        base.WndProc(ref message);
    }

    private void Raise()
    {
        if (Visible) SetWindowPos(Handle, new nint(-1), 0, 0, 0, 0, 0x0013); // HWND_TOPMOST, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _textFont?.Dispose(); _textFont = null; }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
