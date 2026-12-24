using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Experience;

// Search for an official-style music video suitable for normal watch-page playback. The search quota is
// consumed at playback time (not on every search keystroke), with a short cache.
internal sealed class YouTubeMusicLookup
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(7) };
    private readonly Dictionary<string, (DateTimeOffset Expires, string? Video)> _cache = [];
    private readonly SemaphoreSlim _karaokeGate = new(1);
    private readonly Dictionary<string, (DateTimeOffset Expires, KaraokeSearchVideo[] Videos)> _karaokeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> KaraokeChannels =
        ["UCwTRjvjVge51X-ILJ4i22ew", "UCrk8mp-ugqtAbjif6JARjlw", "UCWLqO9ztz16a_Ko4YB9PnFQ"];
    internal sealed record KaraokeSearchVideo(string Id, string Title, string Channel);

    internal async Task<KaraokeSearchVideo[]> SearchKaraokeAsync(string query, CancellationToken token)
    {
        query = Regex.Replace(query.Trim(), @"\s+", " ");
        if (query.Length is < 1 or > 160) throw new ArgumentException("Enter a karaoke song or artist.");
        var key = YouTubeDataApiKey.Read() ?? throw new InvalidOperationException("YouTube karaoke search is unavailable.");
        await _karaokeGate.WaitAsync(token);
        try
        {
            if (_karaokeCache.TryGetValue(query, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
                return cached.Videos;
            var term = Uri.EscapeDataString(query + " karaoke");
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://www.googleapis.com/youtube/v3/search?part=snippet&type=video&maxResults=25" +
                "&fields=items(id/videoId,snippet(title,channelTitle,channelId,description))&q=" + term);
            request.Headers.Add("X-Goog-Api-Key", key);
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("YouTube karaoke search is temporarily unavailable.");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var matches = KaraokeMatches(json.RootElement);
            if (_karaokeCache.Count >= 150) _karaokeCache.Clear();
            _karaokeCache[query] = (DateTimeOffset.UtcNow.AddMinutes(30), matches);
            return matches;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or KeyNotFoundException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new InvalidOperationException("YouTube karaoke search is temporarily unavailable.");
        }
        finally { _karaokeGate.Release(); }
    }

    internal static KaraokeSearchVideo[] KaraokeMatches(JsonElement results)
    {
        var videos = new List<KaraokeSearchVideo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in results.GetProperty("items").EnumerateArray())
        {
            var snippet = item.GetProperty("snippet");
            var owner = snippet.GetProperty("channelId").GetString();
            var title = System.Net.WebUtility.HtmlDecode(snippet.GetProperty("title").GetString() ?? "");
            if (owner is null || !KaraokeChannels.Contains(owner) ||
                !title.Contains("karaoke", StringComparison.OrdinalIgnoreCase)) continue;
            var description = snippet.TryGetProperty("description", out var text) ? text.GetString() ?? "" : "";
            if (Regex.IsMatch(title + " " + description,
                @"\b(?:contains?|includes?|with)\b[^.!?]{0,55}\b(?:vocal guide|guide vocals?|lead vocals?)\b", RegexOptions.IgnoreCase)) continue;
            var id = item.GetProperty("id").GetProperty("videoId").GetString();
            if (id is null || !YouTubeVideoId(id) || !seen.Add(id)) continue;
            var channel = System.Net.WebUtility.HtmlDecode(snippet.GetProperty("channelTitle").GetString() ?? "");
            videos.Add(new(id, title, channel));
            if (videos.Count == 10) break;
        }
        return videos.ToArray();
    }

    private static bool YouTubeVideoId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z");

    internal async Task<string?> FindAsync(LiveTrack track, CancellationToken token)
    {
        var key = YouTubeDataApiKey.Read();
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (_cache.TryGetValue(track.Id, out var cached) && cached.Expires > DateTimeOffset.UtcNow) return cached.Video;
        var search = Uri.EscapeDataString(track.Title + " " + track.Artist + " official music video");
        var url = "https://www.googleapis.com/youtube/v3/search?part=snippet&type=video&videoCategoryId=10&maxResults=5&q=" + search;
        string? match = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Goog-Api-Key", key);
            using var response = await Http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            foreach (var result in json.RootElement.GetProperty("items").EnumerateArray())
            {
                var snippet = result.GetProperty("snippet");
                var title = System.Net.WebUtility.HtmlDecode(snippet.GetProperty("title").GetString() ?? "");
                var channel = snippet.GetProperty("channelTitle").GetString() ?? "";
                var id = result.GetProperty("id").GetProperty("videoId").GetString();
                if (id is not null && YouTubeVideoId(id) && Matches(track, title, channel))
                { match = id; break; }
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException || error is OperationCanceledException && !token.IsCancellationRequested) { return null; }
        if (_cache.Count >= 500) _cache.Clear();
        _cache[track.Id] = (DateTimeOffset.UtcNow.AddHours(12), match);
        return match;
    }

    internal static bool Matches(LiveTrack track, string title, string channel)
    {
        static string Normalize(string value) => Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
        var normalizedTitle = Normalize(title);
        var song = Normalize(track.Title);
        var artist = Normalize(track.Artist.Split(',')[0]);
        if (song.Length == 0 || artist.Length == 0 || !normalizedTitle.Contains(song)) return false;
        var owner = Normalize(channel);
        // A bare artist name or VEVO channel and an official video tag are
        // stronger signals than a cover, lyric video or fan upload.
        var official = new[] { "officialmusicvideo", "officialvideo", "officialhdvideo", "official4kvideo" }
            .Any(normalizedTitle.Contains);
        var artistChannel = owner == artist || owner == artist + "vevo" || owner == artist + "official" || owner == artist + "music";
        var unwanted = new[] { "lyricvideo", "karaoke", "coverversion", "liveperformance", "reactionvideo", "remix" };
        return official && artistChannel && !unwanted.Any(label => normalizedTitle.Contains(label) && !song.Contains(label));
    }
}
