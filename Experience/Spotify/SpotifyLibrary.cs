using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Experience;

internal sealed record SpotifyLibraryRow(string Id, string Label);
internal sealed record SpotifyLibraryPage(SpotifyLibraryRow[] Rows, int? Next);

internal sealed partial class SpotifyPlaybackClient
{
    private const int PageSize = 4; // Keep the projected page within the shared UDP envelope.

    private async Task<SpotifyAuthorization> ConnectedAsync(CancellationToken token)
    {
        var session = await store.ReadAsync(token).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Connect Spotify in Experience's Windows account on {Environment.MachineName} first.");
        return session.ExpiresUtc <= DateTimeOffset.UtcNow.AddSeconds(30)
            ? await RefreshAsync(session, token).ConfigureAwait(false)
            : session;
    }

    internal async Task<SpotifyLibraryPage> LibraryAsync(string action, string value, int offset, CancellationToken token)
    {
        var session = await ConnectedAsync(token).ConfigureAwait(false);
        var page = $"limit={PageSize}&offset={offset}";
        var path = action switch
        {
            "spotify_library" => "/me/playlists?" + page,
            "spotify_search" when value.Length is > 0 and <= 80 => "/search?type=track&" + page + "&q=" + Uri.EscapeDataString(value),
            "spotify_tracks" when IsSpotifyId(value) => $"/playlists/{value}/items?" + page,
            "spotify_recent" when offset == 0 => $"/me/player/recently-played?limit={PageSize}",
            _ => throw new ArgumentException("Invalid Spotify library request.")
        };
        if (action == "spotify_recent" && !(session.Scope ?? "").Split(' ').Contains("user-read-recently-played"))
            throw new InvalidOperationException("Reconnect Spotify on Alpha to authorize listening history.");
        using var response = await SendSpotifyAsync(session, HttpMethod.Get, path, null, token).ConfigureAwait(false);
        if (action == "spotify_tracks" && response.StatusCode == HttpStatusCode.Forbidden)
            throw new InvalidOperationException("Spotify only shares track lists for playlists you own or collaborate on.");
        RequireSuccess(response);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false), cancellationToken: token).ConfigureAwait(false);
        var root = action == "spotify_search" ? json.RootElement.GetProperty("tracks") : json.RootElement;
        var rows = new List<SpotifyLibraryRow>();
        foreach (var entry in root.GetProperty("items").EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var item = entry;
            if (action is "spotify_tracks" or "spotify_recent")
            {
                if (!entry.TryGetProperty("item", out item) && !entry.TryGetProperty("track", out item)) continue;
            }
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && IsSpotifyId(id.GetString()) &&
                item.TryGetProperty("name", out var name) && name.GetString() is { } label)
                rows.Add(new(id.GetString()!, label));
        }
        var next = action != "spotify_recent" && root.TryGetProperty("next", out var continuation) &&
            continuation.ValueKind == JsonValueKind.String && offset + PageSize <= 1000 ? offset + PageSize : (int?)null;
        return new(rows.ToArray(), next);
    }

    internal async Task ChangePlaybackAsync(string action, string value, CancellationToken token)
    {
        var session = await ConnectedAsync(token).ConfigureAwait(false);
        if (!(session.Scope ?? "").Split(' ').Contains("user-modify-playback-state"))
            throw new InvalidOperationException("Reconnect Spotify with playback-control permission.");
        if (action == "playlist" && IsSpotifyId(value))
        {
            await StartShuffledPlaylistAsync(session, value, token).ConfigureAwait(false);
            return;
        }
        if (action == "spotify_queue" && IsSpotifyId(value))
        {
            var uri = Uri.EscapeDataString("spotify:track:" + value);
            using var queued = await SendSpotifyAsync(session, HttpMethod.Post, "/me/player/queue?uri=" + uri, null, token).ConfigureAwait(false);
            RequireSuccess(queued);
            return;
        }
        var path = action switch
        {
            "spotify_seek" when int.TryParse(value, out var position) && position is >= 0 and <= 86400000 => $"/seek?position_ms={position}",
            "spotify_shuffle" when value is "true" or "false" => "/shuffle?state=" + value,
            "spotify_repeat" when value is "off" or "track" or "context" => "/repeat?state=" + value,
            _ => throw new ArgumentException("Invalid Spotify playback command.")
        };
        using var response = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player" + path, null, token).ConfigureAwait(false);
        RequireSuccess(response);
    }

    private async Task StartShuffledPlaylistAsync(SpotifyAuthorization session, string playlistId, CancellationToken token)
    {
        async Task<SpotifyPlayback> ReadPlayerAsync()
        {
            using var response = await GetAsync(session, token).ConfigureAwait(false);
            return await ParseAsync(response, token).ConfigureAwait(false);
        }

        var player = await ReadPlayerAsync().ConfigureAwait(false);
        if (!player.DeviceActive)
            player = await ActivateLocalDeviceAsync(Environment.MachineName, token).ConfigureAwait(false);
        if (!player.DeviceActive || player.DeviceRestricted || player.DeviceId is not { Length: > 0 } deviceId)
            throw new InvalidOperationException("Choose an active Spotify playback device before starting a shuffled playlist.");

        var device = "device_id=" + Uri.EscapeDataString(deviceId);
        // A paused Connect player may disallow shuffle until it starts a playlist.
        var deferShuffle = player.Shuffle != true && player.ShuffleRestricted;
        if (player.Shuffle != true && !deferShuffle)
        {
            using var shuffle = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/shuffle?state=true&" + device, null, token).ConfigureAwait(false);
            RequireSuccess(shuffle);
            // Spotify accepts Player API commands asynchronously. Wait for the device to confirm shuffle.
            for (var check = 0; check < 3; check++)
            {
                if (check > 0) await Task.Delay(TimeSpan.FromMilliseconds(200 * check), token).ConfigureAwait(false);
                player = await ReadPlayerAsync().ConfigureAwait(false);
                if (!player.DeviceActive || player.DeviceId != deviceId)
                    throw new InvalidOperationException("The active Spotify device changed before the playlist could start.");
                if (player.Shuffle == true) break;
            }
            if (player.Shuffle != true)
                throw new InvalidOperationException("Spotify did not confirm shuffle, so the playlist was not started.");
        }

        var context = "spotify:playlist:" + playlistId;
        var body = JsonSerializer.Serialize(new { context_uri = context });
        using var started = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/play?" + device, body, token).ConfigureAwait(false);
        RequireSuccess(started);
        if (!deferShuffle) return;

        // The playlist has already started. Enable shuffle as soon as Spotify allows it;
        // an unavailable optional shuffle command must not undo successful playback.
        for (var check = 0; check < 8; check++)
        {
            if (check > 0) await Task.Delay(350, token).ConfigureAwait(false);
            player = await ReadPlayerAsync().ConfigureAwait(false);
            if (player.DeviceActive && player.DeviceId != deviceId) return;
            if (!player.DeviceActive || !player.Playing || player.ContextUri != context) continue;
            if (player.Shuffle == true) return;
            if (player.ShuffleRestricted) continue;
            using var shuffle = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/shuffle?state=true&" + device, null, token).ConfigureAwait(false);
            if (shuffle.StatusCode != HttpStatusCode.Forbidden) RequireSuccess(shuffle);
            return;
        }
    }

    private async Task<HttpResponseMessage> SendSpotifyAsync(SpotifyAuthorization session, HttpMethod method, string path,
        string? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, "https://api.spotify.com/v1" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await SendSpotifyRequestAsync(session, request, token).ConfigureAwait(false);
    }

    private static bool IsSpotifyId(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9]{22}\z");
}
