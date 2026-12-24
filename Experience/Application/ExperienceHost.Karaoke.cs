using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PhotoBooth.Networking;

namespace Experience;

internal sealed partial class ExperienceHost
{
    private const string KaraokeSource = "live-karaoke";
    private KaraokePerformance? _karaoke;

    private sealed class KaraokePerformance(string id, MainWindow window)
    {
        public string Id { get; } = id;
        public MainWindow Window { get; } = window;
        public DateTimeOffset Opened { get; } = DateTimeOffset.UtcNow;
        public string? EndReason;
    }

    private sealed record KaraokeVideo(string Id, string Title, string Path);

    private IEnumerable<KaraokeVideo> KaraokeVideos()
    {
        var folder = Path.Combine(MediaPath.ResolveDirectory(_options.VideoDirectory), "Karaoke");
        if (!Directory.Exists(folder)) yield break;
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The Karaoke folder must be a local directory.");
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (!Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(path))))[..32].ToLowerInvariant();
            yield return new(id, Path.GetFileNameWithoutExtension(path), path);
        }
    }

    private async Task<object> HandleKaraokeAsync(string action, string value, int offset, CancellationToken token)
    {
        switch (action)
        {
            case "live_render_karaoke_search":
                if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || offset is < 0 or > 10000)
                    throw new ArgumentException("Enter a karaoke song or artist.");
                const int pageSize = 20;
                var words = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var matches = KaraokeVideos().Where(video => words.All(word => video.Title.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(video => video.Title, StringComparer.OrdinalIgnoreCase).Skip(offset).Take(pageSize + 1).ToArray();
                return new { tracks = matches.Take(pageSize).Select(video => new { video.Id, video.Title }),
                    next = matches.Length > pageSize ? (int?)(offset + pageSize) : null };
            case "live_render_karaoke_start":
                StartKaraoke(value);
                break;
            case "live_render_karaoke_stop":
                if (_karaoke is { } performance && performance.Id == value)
                {
                    performance.Window.StopVideoPlayback(KaraokeSource, performance.Id);
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
                    while (KaraokeScreen(performance) is not null && DateTimeOffset.UtcNow < deadline)
                        await Task.Delay(100, token);
                    if (KaraokeScreen(performance) is not null) throw new TimeoutException("Karaoke video is still stopping.");
                    _karaoke = null;
                }
                break;
            case "live_render_karaoke_status":
                break;
            default:
                throw new ArgumentException("Unknown karaoke operation.");
        }
        var current = _karaoke;
        return new { itemId = current?.Id, phase = KaraokePhase(current) };
    }

    private void StartKaraoke(string value)
    {
        var parts = value.Split(':', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _) ||
            !Regex.IsMatch(parts[1], @"\A[a-f0-9]{32}\z"))
            throw new ArgumentException("Invalid karaoke selection.");
        if (_karaoke?.Id == parts[0]) return;
        if (KaraokePhase(_karaoke) is "opening" or "playing")
            throw new InvalidOperationException("Another karaoke performance is already playing.");
        if (_standby) throw new InvalidOperationException("Beta Experience is in standby.");
        var video = KaraokeVideos().SingleOrDefault(video => video.Id == parts[1])
            ?? throw new FileNotFoundException("The karaoke video is no longer in the local library.");
        MediaPath.EnsureLocalPath(video.Path);
        var displays = System.Windows.Forms.Screen.AllScreens.Select(screen => screen.DeviceName).ToArray();
        var display = StreamingCatalog.Load().Display(_options, displays);
        var window = _displays.Select(display) ?? throw new InvalidOperationException("The karaoke display is unavailable.");
        var screen = _options.ScreensFor(display).FirstOrDefault(screen => screen.IsVideo && _screenMedia.Current.Match(screen) is null)
            ?? throw new InvalidOperationException("BETA has no available video screen for karaoke.");
        var performance = new KaraokePerformance(parts[0], window);
        var request = new ExperienceRequest {
            Experience = "video", Value = video.Title, Source = KaraokeSource, RequestId = performance.Id,
            DisplayName = display, ScreenId = screen.Id, Priority = CommandPriority.High,
            VideoCompleted = reason => Volatile.Write(ref performance.EndReason, reason)
        };
        var lease = _videoPriority.TryBegin(request.EffectivePriority, VideoPlaybackIdentity.For(video.Path, display, request))
            ?? throw new InvalidOperationException("The karaoke display is busy.");
        try
        {
            window.PlayVideo(video.Path, request with { VideoPriority = lease });
            _karaoke = performance;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static ScreenRenderHealth? KaraokeScreen(KaraokePerformance performance) =>
        performance.Window.RendererHealth?.Screens.FirstOrDefault(screen => screen.RequestId == performance.Id);

    private static string KaraokePhase(KaraokePerformance? performance)
    {
        if (performance is null) return "idle";
        var reason = Volatile.Read(ref performance.EndReason);
        if (reason is not null) return reason == "MediaEnded" ? "ended" : "failed";
        if (KaraokeScreen(performance) is { FramesTransferred: > 0, Stalled: false }) return "playing";
        return DateTimeOffset.UtcNow - performance.Opened < TimeSpan.FromSeconds(20) ? "opening" : "failed";
    }
}
