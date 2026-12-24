using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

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
    private const RegexOptions MetadataPattern = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string LeadVocal = @"(?:vocal\s+guide|(?:guide(?:\s+or\s+lead)?|lead(?:\s+or\s+guide)?)\s+vocals?)";
    internal sealed record KaraokeSearchVideo(string Id, string Title, string Channel, string ChannelId,
        int? DurationSeconds, long? ViewCount, long? LikeCount, bool HasKaraokeLyricsEvidence);
    internal sealed record LiveVideoDetails(string Id, string Title, string Artist, string? Artwork = null,
        int? DurationSeconds = null);
    private sealed record KaraokeCandidate(string Id, string Title, string Channel, string ChannelId, bool HasLyricsEvidence);
    private readonly record struct KaraokeDetails(int? DurationSeconds, long? ViewCount, long? LikeCount);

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
            var matches = await LookupKaraokeAsync(Http, key, query, token);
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

    internal static async Task<KaraokeSearchVideo[]> LookupKaraokeAsync(HttpClient client, string key, string query, CancellationToken token)
    {
        const string suffix = "karaoke with lyrics";
        var term = Uri.EscapeDataString(query.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? query : query + " " + suffix);
        using var request = new HttpRequestMessage(HttpMethod.Get,
            "https://www.googleapis.com/youtube/v3/search?part=snippet&type=video&maxResults=25" +
            "&fields=items(id/videoId,snippet(title,channelTitle,channelId,description))&q=" + term);
        request.Headers.Add("X-Goog-Api-Key", key);
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("YouTube karaoke search is temporarily unavailable.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        var candidates = KaraokeMatches(json.RootElement);
        if (candidates.Count == 0) return [];
        var details = await ReadKaraokeDetailsAsync(client, key, candidates, token);
        return candidates.Select(candidate =>
        {
            var detail = details.GetValueOrDefault(candidate.Id);
            return new KaraokeSearchVideo(candidate.Id, candidate.Title, candidate.Channel, candidate.ChannelId,
                detail.DurationSeconds, detail.ViewCount, detail.LikeCount,
                candidate.HasLyricsEvidence && detail.DurationSeconds is >= 60);
        }).ToArray();
    }

    private static List<KaraokeCandidate> KaraokeMatches(JsonElement results)
    {
        var videos = new List<KaraokeCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = Property(results, "items");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid YouTube karaoke result.");
        foreach (var item in items.EnumerateArray().Take(25))
        {
            var snippet = Property(item, "snippet");
            var owner = StringProperty(snippet, "channelId");
            var title = System.Net.WebUtility.HtmlDecode(StringProperty(snippet, "title") ?? "");
            if (owner is null || !KaraokeChannels.Contains(owner) ||
                !title.Contains("karaoke", StringComparison.OrdinalIgnoreCase)) continue;
            var description = System.Net.WebUtility.HtmlDecode(StringProperty(snippet, "description") ?? "");
            if (HasLeadVocalEvidence(title, description)) continue;
            var id = StringProperty(Property(item, "id"), "videoId");
            if (id is null || !YouTubeVideoId(id) || !seen.Add(id)) continue;
            var channel = System.Net.WebUtility.HtmlDecode(StringProperty(snippet, "channelTitle") ?? "");
            videos.Add(new(id, title, channel, owner, HasLyricsEvidence(title, description)));
            if (videos.Count == 10) break;
        }
        return videos;
    }

    private static bool HasLeadVocalEvidence(string title, string description)
    {
        const string absence = @"\b(?:no|without|(?:does|do|did)\s+not\s+(?:include|contain|have))\s+(?:the\s+)?" +
            LeadVocal + @"\b|\b" + LeadVocal + @"\s+(?:removed|excluded|off|disabled|not included)\b";
        if (Regex.IsMatch(Regex.Replace(title, absence, "", MetadataPattern), @"\b" + LeadVocal + @"\b", MetadataPattern))
            return true;
        var text = Regex.Replace(description, absence, "", MetadataPattern);
        return Regex.IsMatch(text, @"\b(?:contains?|includes?|with|featur(?:e[sd]?|ing))\b[^.!?\r\n]{0,55}\b" +
            LeadVocal + @"\b|\b" + LeadVocal + @"\s+(?:included|present|enabled|on)\b", MetadataPattern);
    }

    private static bool HasLyricsEvidence(string title, string description)
    {
        const string clip = @"(?:clips?|previews?|excerpts?|teasers?|samples?|trailers?|snippets?|shorts)";
        const string still = @"(?:static|still)\s+images?";
        const string audio = @"(?:audio[- ]only|official\s+audio)";
        if (Regex.IsMatch(title, @"(?:\bkaraoke\s+|[\(\[]\s*|#)" + clip + @"\b|\b" + clip + @"\s+(?:version|only)\b", MetadataPattern) ||
            Regex.IsMatch(description, @"\bthis\s+(?:video|track|upload)\s+is\s+(?:only\s+)?(?:an?\s+)?" + clip + @"\b", MetadataPattern))
            return false;
        if (Regex.IsMatch(title, @"\b" + audio + @"\b|[\(\[]\s*" + still + @"\b", MetadataPattern) ||
            Regex.IsMatch(description, @"\bthis\s+(?:video|track|upload)\s+(?:is|uses|shows|displays)\s+(?:(?:only|just)\s+)?(?:an?\s+)?(?:" +
                still + "|" + audio + @")\b", MetadataPattern))
            return false;
        var text = title + "\n" + description;
        return !Regex.IsMatch(text, @"\b(?:no|without)\s+lyrics\b|\blyrics\s+(?:not\s+included|unavailable)\b", MetadataPattern) &&
            Regex.IsMatch(text, @"\b(?:with\s+(?:on[- ]screen\s+)?lyrics|(?:on[- ]screen|synchronized|synchronised|timed|karaoke)\s+lyrics|lyrics\s+(?:are\s+)?(?:included|displayed|shown|on[- ]screen)|sing[- ]along\s+(?:video|version))\b", MetadataPattern);
    }

    private static async Task<Dictionary<string, KaraokeDetails>> ReadKaraokeDetailsAsync(HttpClient client, string key,
        List<KaraokeCandidate> candidates, CancellationToken token)
    {
        // Details enrich the metadata-only result. Discovery still returns links when details are unavailable.
        try
        {
            var ids = candidates.Select(candidate => candidate.Id).ToHashSet(StringComparer.Ordinal);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://www.googleapis.com/youtube/v3/videos?part=contentDetails,statistics" +
                "&fields=items(id,contentDetails/duration,statistics(viewCount,likeCount))&id=" + string.Join(',', ids));
            request.Headers.Add("X-Goog-Api-Key", key);
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return [];
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            var items = Property(json.RootElement, "items");
            if (items.ValueKind != JsonValueKind.Array) return [];
            var details = new Dictionary<string, KaraokeDetails>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray().Take(ids.Count))
            {
                var id = StringProperty(item, "id");
                if (id is null || !ids.Contains(id)) continue;
                var counts = Property(item, "statistics");
                details.TryAdd(id, new(ReadDuration(StringProperty(Property(item, "contentDetails"), "duration")),
                    ReadCount(counts, "viewCount"), ReadCount(counts, "likeCount")));
            }
            return details;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        {
            return [];
        }
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? StringProperty(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

    private static int? ReadDuration(string? value)
    {
        if (value is null) return null;
        try
        {
            var seconds = XmlConvert.ToTimeSpan(value).TotalSeconds;
            return seconds is >= 1 and <= int.MaxValue ? (int)seconds : null;
        }
        catch (Exception error) when (error is FormatException or OverflowException) { return null; }
    }

    private static long? ReadCount(JsonElement statistics, string name)
    {
        var value = Property(statistics, name);
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetInt64(out var number) && number >= 0 ? number : null;
        return value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
    }

    private static bool YouTubeVideoId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z");

    internal async Task<LiveVideoDetails> ReadVideoAsync(string id, CancellationToken token)
    {
        if (!YouTubeVideoId(id)) throw new ArgumentException("Invalid YouTube video ID.");
        var key = YouTubeDataApiKey.Read();
        if (key is not null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://www.googleapis.com/youtube/v3/videos?part=snippet,contentDetails&id=" + id +
                "&fields=items(snippet(title,channelTitle,thumbnails(default/url),liveBroadcastContent),contentDetails(duration))");
            request.Headers.Add("X-Goog-Api-Key", key);
            using var response = await Http.SendAsync(request, token);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
                var item = document.RootElement.GetProperty("items").EnumerateArray().FirstOrDefault();
                if (item.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("That YouTube video is unavailable.");
                var snippet = item.GetProperty("snippet");
                if (snippet.GetProperty("liveBroadcastContent").GetString() is "live" or "upcoming")
                    throw new InvalidOperationException("Choose a YouTube video with an end time.");
                var seconds = XmlConvert.ToTimeSpan(item.GetProperty("contentDetails").GetProperty("duration").GetString()!).TotalSeconds;
                var artwork = snippet.TryGetProperty("thumbnails", out var images) && images.TryGetProperty("default", out var image)
                    ? image.GetProperty("url").GetString() : null;
                return new(id, snippet.GetProperty("title").GetString() ?? "YouTube video",
                    snippet.GetProperty("channelTitle").GetString() ?? "YouTube", artwork, (int)Math.Min(int.MaxValue, seconds));
            }
        }
        // oEmbed returns public video metadata without loading any media.
        using var fallback = await Http.GetAsync("https://www.youtube.com/oembed?format=json&url=" +
            Uri.EscapeDataString("https://www.youtube.com/watch?v=" + id), token);
        if (!fallback.IsSuccessStatusCode) throw new InvalidOperationException("That YouTube video is unavailable.");
        using var metadata = JsonDocument.Parse(await fallback.Content.ReadAsStreamAsync(token));
        var root = metadata.RootElement;
        return new(id, root.GetProperty("title").GetString() ?? "YouTube video",
            root.GetProperty("author_name").GetString() ?? "YouTube",
            root.TryGetProperty("thumbnail_url", out var thumbnail) ? thumbnail.GetString() : null);
    }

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
