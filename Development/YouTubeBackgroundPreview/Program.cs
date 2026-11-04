namespace SaftThings.Development;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--check", var report])
        {
            try
            {
                foreach (var input in new[] { "L3Dp4oGkn3k", "https://youtu.be/L3Dp4oGkn3k?feature=shared", "https://www.youtube.com/watch?v=L3Dp4oGkn3k&t=5614s", "https://youtube.com/embed/L3Dp4oGkn3k" })
                    if (YouTubeVideo.Parse(input).Id != "L3Dp4oGkn3k") throw new Exception("Video identity parsing failed.");
                foreach (var input in new[] { "https://youtube.com.evil.test/watch?v=L3Dp4oGkn3k", "javascript:alert(1)", "bad-id", "https://user@youtube.com/watch?v=L3Dp4oGkn3k" })
                {
                    try { YouTubeVideo.Parse(input); throw new Exception("Unsafe or invalid source accepted."); }
                    catch (ArgumentException) { }
                }
                var page = YouTubeVideo.Parse("L3Dp4oGkn3k").Page("http://127.0.0.1:12345", "/test/", true, true, 20);
                if (!page.Contains("youtube.com/iframe_api") || !page.Contains("e.target.mute()") || !page.Contains("loop:1") || !page.Contains("playlist:'L3Dp4oGkn3k'")) throw new Exception("Player options missing.");
                File.WriteAllText(report, "PASS video URL/ID parsing, invalid source rejection, official player configuration, mute and single-video looping.");
            }
            catch (Exception ex) { File.WriteAllText(report, ex.ToString()); Environment.ExitCode = 1; }
            return;
        }
        using var mutex = new Mutex(true, @"Local\SaftThings.YouTubeBackgroundPreview", out var created);
        if (!created) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new PreviewWindow(args.Contains("--play")));
    }
}

internal sealed class PreviewWindow : Form
{
    private readonly ComboBox _display = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
    private readonly TextBox _url = new() { Text = "https://www.youtube.com/watch?v=L3Dp4oGkn3k", Dock = DockStyle.Fill };
    private readonly CheckBox _mute = new() { Text = "Mute", Checked = true, AutoSize = true };
    private readonly CheckBox _loop = new() { Text = "Loop", Checked = true, AutoSize = true };
    private readonly NumericUpDown _volume = new() { Minimum = 0, Maximum = 100, Value = 20, Width = 55 };
    private readonly Label _status = new() { AutoSize = false, Dock = DockStyle.Fill, Text = "Sign in with Premium, then choose Play background.\nPremium recognition must be confirmed by you." };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly string _data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaftThings", "Preview", "YouTubeBackground");
    private BackgroundSession? _session;
    private Screen? _target;
    private nint _temporarilyMinimized;
    private bool _interacting, _interactionPlaced, _presenting, _busy, _closing;
    private readonly bool _autoplay;
    internal PreviewWindow(bool autoplay)
    {
        _autoplay = autoplay;
        Text = "Saft Things — YouTube background preview";
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(12, 24, 35); ForeColor = Color.FromArgb(150, 224, 245);
        ClientSize = new(690, 310); FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        var area = Screen.PrimaryScreen!.WorkingArea;
        Location = new(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
        TopMost = true;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(18), ColumnCount = 1, RowCount = 6 };
        layout.RowStyles.Add(new(SizeType.Absolute, 28)); layout.RowStyles.Add(new(SizeType.Absolute, 36));
        layout.RowStyles.Add(new(SizeType.Absolute, 37)); layout.RowStyles.Add(new(SizeType.Absolute, 35));
        layout.RowStyles.Add(new(SizeType.Absolute, 45)); layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.Controls.Add(new Label { Text = "YOUTUBE / BACKGROUND PREVIEW", AutoSize = true });
        var displays = new FlowLayoutPanel { Dock = DockStyle.Fill };
        displays.Controls.Add(new Label { Text = "Display", Width = 85, Padding = new(0, 4, 0, 0) }); displays.Controls.Add(_display);
        foreach (var screen in Screen.AllScreens) _display.Items.Add(screen.DeviceName + (screen.Primary ? " (primary)" : ""));
        _display.SelectedIndex = Array.FindIndex(Screen.AllScreens, s => s.Primary);
        layout.Controls.Add(displays); layout.Controls.Add(_url);
        var settings = new FlowLayoutPanel { Dock = DockStyle.Fill };
        settings.Controls.AddRange([_mute, _loop, new Label { Text = "Volume %", AutoSize = true, Padding = new(18, 3, 0, 0) }, _volume]); layout.Controls.Add(settings);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill };
        Button Add(string text, Func<Task> action)
        {
            var button = new Button { Text = text, AutoSize = true, Height = 33, BackColor = Color.FromArgb(28, 65, 85), ForeColor = ForeColor, FlatStyle = FlatStyle.Flat };
            button.Click += async (_, _) => { if (_busy) return; _busy = true; try { await action(); } catch (Exception ex) { _status.Text = ex.Message; } finally { _busy = false; } };
            actions.Controls.Add(button); return button;
        }
        Add("Sign in", () => StartAsync(true)); Add("Play background", () => StartAsync(false));
        Add("Interact", () => { Interact(); return Task.CompletedTask; }); Add("Stop", StopAsync);
        layout.Controls.Add(actions); layout.Controls.Add(_status); Controls.Add(layout);
        _timer.Tick += (_, _) => TickSession();
        Resize += (_, _) => { if (!_closing && _presenting && WindowState == FormWindowState.Normal) { _presenting = false; Interact(); } };
        Shown += async (_, _) => { _timer.Start(); if (_autoplay) { try { await StartAsync(false); } catch (Exception ex) { _status.Text = ex.Message; } } };
        FormClosing += async (_, e) =>
        {
            if (_closing) return; e.Cancel = true; _closing = true; _timer.Stop();
            try { await StopAsync(); } finally { _timer.Dispose(); Close(); }
        };
    }
    private async Task StartAsync(bool signIn)
    {
        var video = YouTubeVideo.Parse(_url.Text);
        await StopAsync();
        var name = _display.Text.Split(' ')[0];
        _target = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == name) ?? throw new InvalidOperationException("Selected display is unavailable.");
        _interacting = signIn;
        _interactionPlaced = false;
        _session = new(video, _mute.Checked, _loop.Checked, (int)_volume.Value, signIn, Path.Combine(_data, "BrowserProfile"));
        _status.Text = signIn ? "Complete sign-in in the dedicated Chrome window, then click Play background." : "Opening YouTube…";
        if (signIn) Interact();
        else { _presenting = true; WindowState = FormWindowState.Minimized; }
    }
    private void Interact()
    {
        if (_session is null || _target is null) return;
        _interacting = true;
        _interactionPlaced = false;
        var primary = Screen.PrimaryScreen!.WorkingArea;
        Location = new(primary.Left + 20, primary.Top + 20);
        _temporarilyMinimized = BackgroundSession.ExperienceWindow(_target.DeviceName);
        BackgroundSession.Minimize(_temporarilyMinimized);
        if (_session.Window != 0) { _session.Interact(_target.WorkingArea); _interactionPlaced = true; }
    }
    private void TickSession()
    {
        if (_session is null || _target is null || _busy) return;
        if (_interacting)
        {
            if (!_interactionPlaced && _session.Window != 0) { _session.Interact(_target.WorkingArea); _interactionPlaced = true; }
            BackgroundSession.ShowControls(Handle);
            return;
        }
        _session.Place(_target.Bounds, BackgroundSession.ExperienceWindow(_target.DeviceName));
        var age = DateTime.UtcNow - _session.LastReport;
        _status.Text = _session.Status + (_session.LastReport == default ? "" : $" · {_session.Position:0.0}s · report {age.TotalSeconds:0}s ago") + "\nUse Interact if YouTube needs a click. Premium status is not verified automatically.";
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "PlaybackStatus.txt"), $"{DateTime.UtcNow:o}\n{_target.DeviceName}\n{_status.Text}");
    }
    private async Task StopAsync()
    {
        var session = _session; _session = null;
        try { if (session is not null) await session.DisposeAsync(); }
        finally
        {
            BackgroundSession.Restore(_temporarilyMinimized); _temporarilyMinimized = 0;
            _interacting = false; _presenting = false; _status.Text = "Background stopped.";
        }
    }
}
