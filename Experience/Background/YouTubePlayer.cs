using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;
using PhotoBooth.Networking;

namespace Experience;

internal interface IYouTubePlayer : IAsyncDisposable
{
    string Status { get; }
    bool HasExited { get; }
    Task WaitPlayingAsync(CancellationToken cancellation);
    void Place(Rectangle bounds, nint experience);
    void Update(bool loop, bool mute, double volume);
    void SetPaused(bool paused);
    void Restart();
    void SetStandby(bool standby);
}

// Owns only its dedicated browser/profile. The browser renders natively beneath
// Experience; there is no video extraction, desktop capture or embedded WebView.
internal sealed class YouTubePlayer : IYouTubePlayer
{
    private sealed record Settings(bool Loop, bool Mute, double Volume, bool Paused, long Restart = 0);
    private volatile Settings _settings;
    private volatile string _status = "Waiting for YouTube";
    private readonly TaskCompletionSource _playing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly BackgroundPageServer _server;
    private readonly string _route = "/" + Guid.NewGuid().ToString("N") + "/";
    private readonly string _page;
    private readonly Process _browser;
    private readonly BackgroundProcessJob _job;
    private readonly FileStream _profileLock;
    private bool _disposed;
    private bool _paused, _standby;
    private double _position;
    internal double PositionSeconds => Volatile.Read(ref _position);
    internal int ProcessId => _browser.Id;
    public string Status => _status;
    public bool HasExited => _disposed || _browser.HasExited;

    internal YouTubePlayer(ExperienceRequest request, YouTubeOptions options, string display)
    {
        var video = YouTubeVideo.Parse(request.Value);
        _settings = new(request.Loop, request.Mute, request.VolumePercent, false);
        _server = new(Respond); _server.Start();
        _page = video.Page(_server.Origin, _route, request.Mute, request.Loop, (int)request.VolumePercent);
        try
        {
            _job = new();
            var root = string.IsNullOrWhiteSpace(options.BrowserProfileDirectory) ? Path.Combine(ApplicationPaths.DataRoot(), "YouTube", "BrowserProfiles") : Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.BrowserProfileDirectory));
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(display.ToUpperInvariant())))[..16];
            var profile = Path.Combine(root, name); Directory.CreateDirectory(profile);
            _profileLock = new(Path.Combine(profile, ".saft-player.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var executable = Executable(options);
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            // Playback commands explicitly request unattended playback, including sound.
            // This applies only to our dedicated process/profile, never the user's browser.
            foreach (var argument in new[] { "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--autoplay-policy=no-user-gesture-required",
                "--disable-backgrounding-occluded-windows", "--disable-features=CalculateNativeWinOcclusion", "--start-fullscreen", "--app=" + _server.Origin + _route }) start.ArgumentList.Add(argument);
            _browser = Process.Start(start) ?? throw new InvalidOperationException("The YouTube browser did not start.");
            try { _job.Assign(_browser); }
            catch { try { _browser.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } _browser.Dispose(); throw; }
        }
        catch { _job?.Dispose(); _profileLock?.Dispose(); _ = _server.DisposeAsync(); throw; }
    }
    internal static string Executable(YouTubeOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.ExecutablePath));
            return File.Exists(path) ? path : throw new FileNotFoundException("Configured YouTube browser is unavailable.", path);
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            foreach (var relative in new[] { "Google/Chrome/Application/chrome.exe", "Microsoft/Edge/Application/msedge.exe" })
            {
                var path = Path.Combine(Environment.GetFolderPath(folder), relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) return path;
            }
        throw new FileNotFoundException("Install Google Chrome or Microsoft Edge, or configure YouTube.ExecutablePath.");
    }
    private (string, byte[]) Respond(Uri uri)
    {
        if (uri.AbsolutePath == _route) return ("text/html", Encoding.UTF8.GetBytes(_page));
        if (uri.AbsolutePath == _route + "settings") return ("application/json", JsonSerializer.SerializeToUtf8Bytes(_settings, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        if (uri.AbsolutePath == _route + "report")
        {
            var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            if (query.TryGetValue("state", out var state))
            {
                _status = state[..Math.Min(state.Length, 160)];
                if (state == "Playing") _playing.TrySetResult();
                if (state.StartsWith("YouTube error", StringComparison.Ordinal) || state.StartsWith("Autoplay blocked", StringComparison.Ordinal))
                    _playing.TrySetException(new InvalidOperationException(state));
            }
            if (query.TryGetValue("time", out var time) && double.TryParse(time, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var position) && double.IsFinite(position) && position >= 0)
                Interlocked.Exchange(ref _position, position);
            return ("text/plain", [79, 75]);
        }
        return ("text/plain", []);
    }
    public async Task WaitPlayingAsync(CancellationToken cancellation)
    {
        while (!_playing.Task.IsCompleted)
        {
            cancellation.ThrowIfCancellationRequested();
            if (HasExited) throw new InvalidOperationException("The owned YouTube browser exited before playback started. Close any other browser using its dedicated profile.");
            await Task.WhenAny(_playing.Task, Task.Delay(100, cancellation));
        }
        await _playing.Task.WaitAsync(cancellation);
    }
    public void Update(bool loop, bool mute, double volume) => _settings = _settings with { Loop = loop, Mute = mute, Volume = volume };
    public void SetPaused(bool paused)
    {
        _paused = paused; _settings = _settings with { Paused = _paused || _standby };
    }
    public void Restart()
    {
        _paused = false; _settings = _settings with { Restart = _settings.Restart + 1, Paused = _standby };
    }
    public void SetStandby(bool standby)
    {
        _standby = standby; _settings = _settings with { Paused = _paused || _standby };
        var window = Window(); if (window != 0 && standby) ShowWindowAsync(window, 6);
    }
    public void Place(Rectangle bounds, nint experience)
    {
        if (_standby) return;
        var window = Window(); if (window == 0) return;
        var style = GetWindowLongPtr(window, -16).ToInt64();
        SetWindowLongPtr(window, -16, (nint)(style & ~(0x00C00000L | 0x00040000L | 0x00800000L)));
        ShowWindowAsync(window, 4);
        SetWindowPos(window, experience, bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x4010);
    }
    private nint Window()
    {
        if (HasExited) return 0;
        nint result = 0;
        EnumWindows((window, _) => { GetWindowThreadProcessId(window, out var pid); if (pid == _browser.Id && IsWindowVisible(window)) { result = window; return false; } return true; }, 0);
        return result;
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        var window = Window(); if (window != 0) PostMessage(window, 0x10, 0, 0);
        try
        {
            if (!_browser.HasExited)
                try { await _browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { if (!_browser.HasExited) _browser.Kill(entireProcessTree: true); }
        }
        finally { _disposed = true; _job.Dispose(); _browser.Dispose(); await _server.DisposeAsync(); _profileLock.Dispose(); }
    }
    private delegate bool Callback(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint w, nint l);
}
