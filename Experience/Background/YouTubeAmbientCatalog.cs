using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Experience;

internal sealed class YouTubeAmbientCatalog
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(7) };
    private readonly SemaphoreSlim _gate = new(1);
    private SpotifyLibraryRow[] _rows = [];
    private string? _playlist;
    private DateTimeOffset _expires;

    internal async Task<SpotifyLibraryPage> PageAsync(string playlist, int offset, CancellationToken token)
    {
        var videos = await ReadAsync(playlist, token, refresh: offset == 0);
        const int pageSize = 4;
        return new(videos.Skip(offset).Take(pageSize).ToArray(),
            offset + pageSize < videos.Length ? offset + pageSize : null);
    }

    internal async Task<bool> ContainsAsync(string playlist, string video, CancellationToken token)
        => (await ReadAsync(playlist, token)).Any(row => row.Id == video);

    private async Task<SpotifyLibraryRow[]> ReadAsync(string playlist, CancellationToken token, bool refresh = false)
    {
        if (playlist.Length == 0) throw new InvalidOperationException("Set the Ambient Videos playlist on Alpha first.");
        await _gate.WaitAsync(token);
        try
        {
            if (!refresh && _playlist == playlist && _expires > DateTimeOffset.UtcNow) return _rows;
            var key = YouTubeDataApiKey.Read();
            try
            {
                _rows = string.IsNullOrWhiteSpace(key)
                    ? await PublicFeedAsync(playlist, token)
                    : await DataApiAsync(playlist, key, token);
            }
            catch (HttpRequestException)
            {
                throw new InvalidOperationException("YouTube could not load the Ambient Videos playlist. Check its link, visibility, and connectivity.");
            }
            _playlist = playlist;
            _expires = DateTimeOffset.UtcNow.AddMinutes(3);
            return _rows;
        }
        finally { _gate.Release(); }
    }

    private static async Task<SpotifyLibraryRow[]> PublicFeedAsync(string playlist, CancellationToken token)
    {
        const string atom = "http://www.w3.org/2005/Atom";
        const string youtube = "http://www.youtube.com/xml/schemas/2015";
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/feeds/videos.xml?playlist_id=" + playlist);
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await Http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        var xml = XDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return xml.Descendants(XName.Get("entry", atom)).Select(entry => new SpotifyLibraryRow(
            (string?)entry.Element(XName.Get("videoId", youtube)) ?? "",
            (string?)entry.Element(XName.Get("title", atom)) ?? "YouTube video"))
            .Where(row => IsVideoId(row.Id)).DistinctBy(row => row.Id).ToArray();
    }

    private static async Task<SpotifyLibraryRow[]> DataApiAsync(string playlist, string key, CancellationToken token)
    {
        var rows = new List<SpotifyLibraryRow>();
        string? page = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        do
        {
            var url = "https://www.googleapis.com/youtube/v3/playlistItems?part=snippet&maxResults=50&playlistId=" + playlist +
                "&fields=nextPageToken,items(snippet(title,resourceId/videoId))";
            if (page is not null) url += "&pageToken=" + Uri.EscapeDataString(page);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Goog-Api-Key", key);
            using var response = await Http.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
            foreach (var item in json.RootElement.GetProperty("items").EnumerateArray())
            {
                var snippet = item.GetProperty("snippet");
                var id = snippet.GetProperty("resourceId").GetProperty("videoId").GetString();
                var title = snippet.GetProperty("title").GetString();
                if (id is not null && IsVideoId(id) && title is not (null or "Private video" or "Deleted video"))
                    rows.Add(new(id, title));
            }
            page = json.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        } while (page is not null && rows.Count < 1000);
        return rows.DistinctBy(row => row.Id).Take(1000).ToArray();
    }

    private static bool IsVideoId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{11}\z");
}
