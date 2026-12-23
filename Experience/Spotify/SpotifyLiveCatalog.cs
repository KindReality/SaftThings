using System.Net.Http;
using System.Text.Json;

namespace Experience;

internal sealed record LiveTrack(string Id, string Title, string Artist, string Album, string? Artwork, double DurationSeconds);
internal sealed record LiveSearchPage(LiveTrack[] Tracks, string[] Artists, string[] Albums, int? Next);

internal sealed partial class SpotifyPlaybackClient
{
    internal async Task<LiveSearchPage> SearchLiveAsync(string query, int offset, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 160 || offset is < 0 or > 1000)
            throw new ArgumentException("Invalid music search.");
        using var result = await ReadLiveDocumentAsync("/search?type=track,artist,album&limit=10&offset=" + offset +
            "&q=" + Uri.EscapeDataString(query), token);
        var root = result.RootElement;
        var tracks = root.GetProperty("tracks");
        static string[] Names(JsonElement root, string name) => root.TryGetProperty(name, out var group) &&
            group.TryGetProperty("items", out var items) ? items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object)
                .Select(item => item.TryGetProperty("name", out var label) ? label.GetString() : null)
                .Where(label => !string.IsNullOrWhiteSpace(label)).Select(label => label!).Distinct().Take(5).ToArray() : [];
        return new(tracks.GetProperty("items").EnumerateArray().Select(ParseLiveTrack).OfType<LiveTrack>().ToArray(),
            Names(root, "artists"), Names(root, "albums"), tracks.TryGetProperty("next", out var next) &&
            next.ValueKind == JsonValueKind.String && offset + 10 <= 1000 ? offset + 10 : null);
    }

    internal async Task<LiveTrack> LiveTrackAsync(string id, CancellationToken token)
    {
        if (!IsSpotifyId(id)) throw new ArgumentException("Invalid Spotify track ID.");
        using var result = await ReadLiveDocumentAsync("/tracks/" + id, token);
        return ParseLiveTrack(result.RootElement) ?? throw new InvalidOperationException("Track is unavailable.");
    }

    internal async Task<LiveTrack> RandomLiveTrackAsync(string playlist, CancellationToken token)
    {
        var playlistId = playlist;
        if (!IsSpotifyId(playlistId))
        {
            playlistId = "";
            for (var offset = 0; offset <= 1000; offset += 50)
            {
                using var library = await ReadLiveDocumentAsync("/me/playlists?limit=50&offset=" + offset, token);
                var root = library.RootElement;
                foreach (var item in root.GetProperty("items").EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var name) &&
                        string.Equals(name.GetString(), playlist, StringComparison.OrdinalIgnoreCase) && item.TryGetProperty("id", out var id))
                    { playlistId = id.GetString() ?? ""; break; }
                if (IsSpotifyId(playlistId) || !root.TryGetProperty("next", out var next) || next.ValueKind != JsonValueKind.String) break;
            }
            if (!IsSpotifyId(playlistId)) throw new InvalidOperationException("Fallback playlist was not found.");
        }
        var path = "/playlists/" + playlistId + "/items?limit=1&offset=";
        using var first = await ReadLiveDocumentAsync(path + "0", token);
        var total = first.RootElement.TryGetProperty("total", out var count) ? count.GetInt32() : 0;
        if (total <= 0) throw new InvalidOperationException("Fallback playlist is empty.");
        for (var attempt = 0; attempt < 6; attempt++)
        {
            using var result = await ReadLiveDocumentAsync(path + Random.Shared.Next(total), token);
            foreach (var entry in result.RootElement.GetProperty("items").EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("item", out var item) && !entry.TryGetProperty("track", out item)) continue;
                if (ParseLiveTrack(item) is { } track) return track;
            }
        }
        throw new InvalidOperationException("Could not find a playable song in the fallback playlist.");
    }

    internal async Task<SpotifyPlayback> PlayLiveTrackAsync(string id, string host, CancellationToken token, double positionSeconds = 0)
    {
        if (!IsSpotifyId(id)) throw new ArgumentException("Invalid Spotify track ID.");
        var player = await ActivateLocalDeviceAsync(host, token, requireComputer: true);
        var session = await ConnectedAsync(token);
        var device = Uri.EscapeDataString(player.DeviceId!);
        if (player.Repeat is not "off")
        {
            using var repeat = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/repeat?state=off&device_id=" + device, null, token);
            RequireSuccess(repeat);
        }
        if (player.Shuffle == true && !player.ShuffleRestricted)
        {
            using var shuffle = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/shuffle?state=false&device_id=" + device, null, token);
            RequireSuccess(shuffle);
        }
        using (var response = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/play?device_id=" + device,
            JsonSerializer.Serialize(new { uris = new[] { "spotify:track:" + id }, position_ms = (int)Math.Round(Math.Clamp(positionSeconds, 0, 86400) * 1000) }), token)) RequireSuccess(response);
        for (var check = 0; check < 10; check++)
        {
            if (check > 0) await Task.Delay(500, token);
            var current = await ReadAsync(token);
            if (current?.Playing == true && current.DeviceId == player.DeviceId &&
                string.Equals(current.DeviceName, host, StringComparison.OrdinalIgnoreCase) &&
                (current.ItemId == "spotify:track:" + id || current.ItemId == id)) return current;
        }
        throw new InvalidOperationException("Spotify did not confirm the requested song.");
    }

    internal async Task PauseLiveLocalAsync(string host, string? onlyTrack, CancellationToken token)
    {
        var player = await ReadAsync(token);
        if (player?.Playing != true || !player.DeviceActive || player.DeviceRestricted || player.DeviceId is null ||
            !string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            (onlyTrack is not null && player.ItemId != onlyTrack && player.ItemId != "spotify:track:" + onlyTrack)) return;
        var session = await ConnectedAsync(token);
        using var response = await SendSpotifyAsync(session, HttpMethod.Put,
            "/me/player/pause?device_id=" + Uri.EscapeDataString(player.DeviceId), null, token);
        RequireSuccess(response);
    }

    private async Task<JsonDocument> ReadLiveDocumentAsync(string path, CancellationToken token)
    {
        var session = await ConnectedAsync(token);
        using var response = await SendSpotifyAsync(session, HttpMethod.Get, path, null, token);
        RequireSuccess(response);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
    }

    internal static LiveTrack? ParseLiveTrack(JsonElement item)
    {
        static JsonElement Field(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var property) ? property : default;
        static string Text(JsonElement value, string key) => Field(value, key).ValueKind == JsonValueKind.String ? Field(value, key).GetString() ?? "" : "";
        var id = Text(item, "id");
        var title = Text(item, "name");
        if (!IsSpotifyId(id) || string.IsNullOrWhiteSpace(title) || Text(item, "type") is not ("" or "track") ||
            Field(item, "is_playable").ValueKind == JsonValueKind.False || Field(item, "is_local").ValueKind == JsonValueKind.True) return null;
        var artists = Field(item, "artists");
        var artist = artists.ValueKind == JsonValueKind.Array ? string.Join(", ", artists.EnumerateArray().Select(a => Text(a, "name")).Where(n => n.Length > 0)) : "";
        var album = Field(item, "album");
        var images = Field(album, "images");
        var art = images.ValueKind == JsonValueKind.Array ? Text(images.EnumerateArray().FirstOrDefault(), "url") : "";
        var duration = Field(item, "duration_ms");
        return new(id, title, artist, Text(album, "name"), art.Length > 0 ? art : null,
            duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() / 1000 : 0);
    }
}
