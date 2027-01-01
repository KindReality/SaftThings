using System.Drawing;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;
using PhotoBooth.Networking;

namespace Experience;

internal sealed class YouTubeEmbedException(int code) : InvalidOperationException("YouTube error " + code)
{
    internal int Code => code;
    internal bool EmbeddingDisabled => Code is 101 or 150;
}

internal interface IYouTubePlayer : IAsyncDisposable
{
    string Status { get; }
    bool HasExited { get; }
    double? PositionSeconds => null;
    double? DurationSeconds => null;
    Exception? Failure => null;
    bool? DisplayFillVerified => null;
    string? DisplayMode => null;
    Task WaitPlayingAsync(CancellationToken cancellation);
    Task WaitForDisplayFillAsync(CancellationToken cancellation) => Task.CompletedTask;
    void Stage(Rectangle bounds);
    bool Place(Rectangle bounds, nint experience);
    bool PresentationVisible(Rectangle bounds) => true;
    void Update(bool loop, bool mute, double volume);
    void SetPaused(bool paused);
    void Restart();
    void SetStandby(bool standby);
    bool FocusInteractive() => false;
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
    private readonly BackgroundBrowser _browser;
    private bool _disposed;
    private bool _paused, _standby;
    private Rectangle? _stageBounds;
    private volatile Exception? _failure;
    private double _position, _duration;
    internal double PositionSeconds => Volatile.Read(ref _position);
    double? IYouTubePlayer.PositionSeconds => PositionSeconds;
    internal int ProcessId => _browser.ProcessId;
    public string Status => _status;
    public bool HasExited => _disposed || _browser.HasExited;
    public Exception? Failure => _failure;
    public double? DurationSeconds
    {
        get { var duration = Volatile.Read(ref _duration); return duration > 0 ? duration : null; }
    }

    internal YouTubePlayer(ExperienceRequest request, YouTubeOptions options, string display, int bank = 0)
    {
        var video = YouTubeVideo.Parse(request.Value);
        _settings = new(request.Loop, request.Mute, request.VolumePercent, false);
        _server = new(Respond); _server.Start();
        _page = video.Page(_server.Origin, _route, request.Mute, request.Loop, (int)request.VolumePercent);
        try
        {
            var root = string.IsNullOrWhiteSpace(options.BrowserProfileDirectory) ? Path.Combine(ApplicationPaths.DataRoot(), "YouTube", "BrowserProfiles") : Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.BrowserProfileDirectory));
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(display.ToUpperInvariant())))[..16];
            _browser = new(options.ExecutablePath, Path.Combine(root, bank == 0 ? name : name + "-staging"), _server.Origin + _route, null, [], startParked: true);
        }
        catch { _ = _server.DisposeAsync(); throw; }
    }
    internal static string Executable(YouTubeOptions options) => BackgroundBrowser.Executable(options.ExecutablePath);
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
                if (state.StartsWith("YouTube error ", StringComparison.Ordinal) && int.TryParse(state.AsSpan(14), out var code))
                    _playing.TrySetException(_failure = new YouTubeEmbedException(code));
                else if (state.StartsWith("Autoplay blocked", StringComparison.Ordinal))
                    _playing.TrySetException(_failure = new InvalidOperationException(state));
            }
            if (query.TryGetValue("time", out var time) && double.TryParse(time, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var position) && double.IsFinite(position) && position >= 0)
                Interlocked.Exchange(ref _position, position);
            if (query.TryGetValue("duration", out var rawDuration) && double.TryParse(rawDuration, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var duration) && double.IsFinite(duration) && duration > 0)
                Interlocked.Exchange(ref _duration, duration);
            return ("text/plain", [79, 75]);
        }
        return ("text/plain", []);
    }
    public async Task WaitPlayingAsync(CancellationToken cancellation)
    {
        while (!_playing.Task.IsCompleted || !_browser.HasWindow && !_playing.Task.IsFaulted)
        {
            cancellation.ThrowIfCancellationRequested();
            if (HasExited) throw new InvalidOperationException("The owned YouTube browser exited before playback started. Close any other browser using its dedicated profile.");
            if (_playing.Task.IsCompleted) await Task.Delay(75, cancellation);
            else await Task.WhenAny(_playing.Task, Task.Delay(75, cancellation));
            if (!_standby) _browser.Park(_stageBounds);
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
        _browser.SetStandby(standby);
    }
    public void Stage(Rectangle bounds) => _stageBounds = bounds;
    public bool Place(Rectangle bounds, nint experience) => _browser.Place(bounds, experience);
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _browser.DisposeAsync(); }
        finally { await _server.DisposeAsync(); }
    }
}
