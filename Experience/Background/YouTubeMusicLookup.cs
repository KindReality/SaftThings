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
                if (id is not null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z") && Matches(track, title, channel))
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
