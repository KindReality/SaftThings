using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Experience;

internal sealed record LiveTrack(string Id, string Title, string Artist, string Album, string? Artwork, double DurationSeconds,
    string? LinkedFromId = null, string? Isrc = null, bool? Explicit = null)
{
    internal bool Matches(SpotifyPlayback? playback, string? confirmedTrackId = null)
    {
        if (playback is null || playback.Type is not (null or "track") || SpotifyPlayback.TrackId(playback.ItemId) is not { } actual)
            return false;
        bool Known(string id) => id == Id || id == LinkedFromId || id == confirmedTrackId;
        return Known(actual) || playback.LinkedFromId is { } linked && Known(linked) ||
            Isrc is not null && string.Equals(Isrc, playback.Isrc, StringComparison.OrdinalIgnoreCase);
    }

    // Spotify can substitute a remastered release for the requested recording.
    // Accept only the same song and artist at a closely matching duration.
    internal bool MatchesRemaster(SpotifyPlayback? playback)
    {
        if (playback is null || SpotifyPlayback.TrackId(playback.ItemId) is null ||
            playback.Type is not (null or "track") || playback.DurationSeconds is not { } duration ||
            DurationSeconds <= 0 || Math.Abs(duration - DurationSeconds) > 8 ||
            !string.Equals(Artist.Trim(), playback.Artist?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        static string SongTitle(string? title) => Regex.Replace(title?.Trim() ?? "",
            @"\s*(?:[-–]\s*|\(\s*)(?:\d{4}\s+)?remaster(?:ed)?(?:\s+\d{4})?\)?\s*$", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        return !string.Equals(Title, playback.Title, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(SongTitle(Title)) &&
            string.Equals(SongTitle(Title), SongTitle(playback.Title), StringComparison.OrdinalIgnoreCase);
    }
}
internal sealed record LiveSearchPage(LiveTrack[] Tracks, string[] Artists, string[] Albums, int? Next);
internal sealed record LivePlaylist(string Id, string Name);
internal sealed record LivePlaylistPage(LivePlaylist[] Playlists, int? Next);
internal sealed record LivePlaylistItems(LiveTrack[] Tracks, int? Next);
internal sealed record LiveNativeQueue(int Count, string? FirstTrackId, string? FirstLinkedFromId, string? FirstIsrc)
{
    internal bool ContainsOnly(LiveTrack track) => Count == 1 && track.Matches(new SpotifyPlayback
        { ItemId = FirstTrackId, LinkedFromId = FirstLinkedFromId, Isrc = FirstIsrc });
}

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

    internal async Task<int> LiveNativeQueueCountAsync(CancellationToken token)
    {
        return (await ReadLiveNativeQueueAsync(token)).Count;
    }

    internal async Task<LiveNativeQueue> ReadLiveNativeQueueAsync(CancellationToken token)
    {
        using var result = await ReadLiveDocumentAsync("/me/player/queue", token);
        if (!result.RootElement.TryGetProperty("queue", out var queue) || queue.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Spotify did not return its upcoming queue.");
        var count = queue.GetArrayLength();
        var first = count > 0 ? ParseLiveTrack(queue[0]) : null;
        return new(count, first?.Id, first?.LinkedFromId, first?.Isrc);
    }

    internal async Task<LiveNativeQueue> CommitLiveNextAsync(LiveTrack current, string? confirmedTrackId,
        string nextId, string host, CancellationToken token, string? confirmedDeviceId = null)
    {
        var next = await LiveTrackAsync(nextId, token);
        if (current.Matches(new SpotifyPlayback { ItemId = next.Id, LinkedFromId = next.LinkedFromId, Isrc = next.Isrc }, confirmedTrackId))
            throw new InvalidOperationException("The current recording is already playing.");
        var queue = await ReadLiveNativeQueueAsync(token);
        if (queue.ContainsOnly(next)) return queue;
        if (queue.Count != 0) throw new InvalidOperationException("Spotify already has upcoming tracks outside Live.");
        var player = await ReadAsync(token);
        if (player?.Playing != true || !player.DeviceActive || player.DeviceRestricted || player.DeviceId is null ||
            !string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            (confirmedDeviceId is not null && player.DeviceId != confirmedDeviceId) ||
            !current.Matches(player, confirmedTrackId) || player.PositionSeconds is not { } position ||
            player.DurationSeconds is not { } duration || duration - position < 5)
            throw new InvalidOperationException("The current Beta song or its remaining time could not be verified for queue commitment.");
        var session = await ConnectedAsync(token);
        // Submit one entry only. A lost response is resolved by observation; the caller persists its intent first.
        using var response = await SendSpotifyAsync(session, HttpMethod.Post,
            "/me/player/queue?uri=" + Uri.EscapeDataString("spotify:track:" + next.Id) +
            "&device_id=" + Uri.EscapeDataString(player.DeviceId), null, token);
        RequireSuccess(response);
        return await ReadLiveNativeQueueAsync(token);
    }

    internal async Task<string?> RestoreLiveDestinationAsync(LiveTrack current, string confirmedTrackId, string? nextTrackId,
        string host, CancellationToken token, bool requirePlayingOnNonComputer = false)
    {
        var controls = await ControlsAsync(null, token);
        var player = controls.Playback;
        var actualTrackId = SpotifyPlayback.TrackId(player.ItemId);
        var matchesNext = nextTrackId is not null && actualTrackId is not null && player.Type is null or "track" &&
            (actualTrackId == nextTrackId || player.LinkedFromId == nextTrackId);
        if (!player.DeviceActive || player.DeviceRestricted || player.DeviceId is null ||
            (!current.Matches(player, confirmedTrackId) && !matchesNext))
            return null;

        var targets = controls.Destinations.Where(device => device.Id is not null && !device.Restricted &&
            string.Equals(device.Name, host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(device.Type, "Computer", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (targets.Length != 1) return null;
        var targetId = targets[0].Id!;
        if (player.DeviceId == targetId) return targetId;
        if (requirePlayingOnNonComputer && (!player.Playing ||
            string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase))) return null;
        if (!controls.CanTransfer) return null;

        var session = await ConnectedAsync(token);
        // Spotify preserves the current recording, progress, and play/pause state when play is omitted.
        using var response = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player",
            JsonSerializer.Serialize(new { device_ids = new[] { targetId } }), token);
        RequireSuccess(response);
        return targetId;
    }

    internal async Task AdvanceLiveNextAsync(LiveTrack next, string host, CancellationToken token,
        LiveTrack? current = null, string? confirmedTrackId = null)
    {
        if (!(await ReadLiveNativeQueueAsync(token)).ContainsOnly(next))
            throw new InvalidOperationException("Spotify did not confirm the committed next track.");
        var player = await ReadAsync(token);
        if (player is null || !player.DeviceActive || player.DeviceRestricted || player.DeviceId is null ||
            !string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            (player.Playing && (current is null || !current.Matches(player, confirmedTrackId))))
            throw new InvalidOperationException("Beta is not ready to advance the committed track.");
        var session = await ConnectedAsync(token);
        using var response = await SendSpotifyAsync(session, HttpMethod.Post,
            "/me/player/next?device_id=" + Uri.EscapeDataString(player.DeviceId), null, token);
        RequireSuccess(response);
    }

    internal async Task<LivePlaylistPage> ReadLivePlaylistsAsync(int offset, CancellationToken token)
    {
        using var document = await ReadLiveDocumentAsync("/me/playlists?limit=50&offset=" + offset, token);
        var root = document.RootElement;
        var playlists = new List<LivePlaylist>();
        foreach (var item in root.GetProperty("items").EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) ||
                !IsSpotifyId(id.GetString()) || !item.TryGetProperty("name", out var name) ||
                string.IsNullOrWhiteSpace(name.GetString())) continue;
            playlists.Add(new(id.GetString()!, name.GetString()!));
        }
        return new(playlists.ToArray(), LivePlaylistNext(root, offset));
    }

    internal async Task<LivePlaylistItems> ReadLivePlaylistItemsAsync(string id, int offset, CancellationToken token)
    {
        if (!IsSpotifyId(id)) throw new ArgumentException("Invalid Spotify playlist ID.");
        using var document = await ReadLiveDocumentAsync($"/playlists/{id}/items?limit=50&offset={offset}", token);
        var root = document.RootElement;
        var tracks = new List<LiveTrack>();
        foreach (var entry in root.GetProperty("items").EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                (!entry.TryGetProperty("item", out var item) && !entry.TryGetProperty("track", out item))) continue;
            if (ParseLiveTrack(item) is { } track) tracks.Add(track);
        }
        return new(tracks.ToArray(), LivePlaylistNext(root, offset));
    }

    private static int? LivePlaylistNext(JsonElement page, int offset) =>
        page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? offset + 50 : null;

    internal async Task<LiveTrack> RandomLiveTrackAsync(string playlist, CancellationToken token, int? selectionIndex = null)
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
            var index = selectionIndex.HasValue ? (selectionIndex.Value + attempt) % total : Random.Shared.Next(total);
            using var result = await ReadLiveDocumentAsync(path + index, token);
            foreach (var entry in result.RootElement.GetProperty("items").EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (!entry.TryGetProperty("item", out var item) && !entry.TryGetProperty("track", out item)) continue;
                if (ParseLiveTrack(item) is { } track) return track;
            }
        }
        throw new InvalidOperationException("Could not find a playable song in the fallback playlist.");
    }

    internal async Task<SpotifyPlayback> PlayLiveTrackAsync(LiveTrack track, string host, CancellationToken token,
        double? positionSeconds = null, Action? beforeSubmission = null)
    {
        var id = track.Id;
        if (!IsSpotifyId(id)) throw new ArgumentException("Invalid Spotify track ID.");
        var player = await ActivateLocalDeviceAsync(host, token, requireComputer: true, preservePlaying: true);
        if (player.Playing)
        {
            if (!positionSeconds.HasValue && await VerifyLiveRecordingAsync(track, player, token, acceptRemaster: true) is { } alreadyPlaying)
                return alreadyPlaying;
            throw new InvalidOperationException("Spotify is already playing; waiting for it to finish.");
        }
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
        if (player.DeviceVolumePercent != 100)
            await SetVolumeAsync(session, player.DeviceId!, 100, token);

        // Recheck the same destination after preparing its player settings.
        // A natural transition during preflight must never be restarted.
        var latest = await ReadAsync(token);
        if (latest is null || latest.DeviceId != player.DeviceId || !latest.DeviceActive || latest.DeviceRestricted ||
            !string.Equals(latest.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(latest.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Spotify playback could not be verified immediately before starting.");
        if (latest.Playing)
        {
            if (!positionSeconds.HasValue && await VerifyLiveRecordingAsync(track, latest, token, acceptRemaster: true) is { } alreadyPlaying)
                return alreadyPlaying;
            throw new InvalidOperationException("Spotify began playing; waiting for it to finish.");
        }
        if (latest.DeviceVolumePercent is < 100)
            throw new InvalidOperationException($"Spotify did not confirm 100% playback volume on {host}.");
        token.ThrowIfCancellationRequested();
        // Mark the submission boundary before the only play request. A timeout
        // after this point is ambiguous and cannot authorize a second start.
        beforeSubmission?.Invoke();
        using (var response = await SendSpotifyAsync(session, HttpMethod.Put, "/me/player/play?device_id=" + device,
            JsonSerializer.Serialize(new { uris = new[] { "spotify:track:" + id }, position_ms = (int)Math.Round(Math.Clamp(positionSeconds ?? 0, 0, 86400) * 1000) }), token)) RequireSuccess(response);
        string? checkedTrack = null;
        for (var check = 0; check < 10; check++)
        {
            if (check > 0) await Task.Delay(500, token);
            var current = await ReadAsync(token);
            if (current?.Playing != true || current.DeviceId != player.DeviceId || !current.DeviceActive || current.DeviceRestricted ||
                !string.Equals(current.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(current.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase)) continue;
            if (track.Matches(current)) return current;
            var actualId = SpotifyPlayback.TrackId(current.ItemId);
            if (actualId is null || actualId == checkedTrack) continue;
            checkedTrack = actualId;
            if (await VerifyLiveRecordingAsync(track, current, token, acceptRemaster: true) is { } confirmed) return confirmed;
        }
        throw new InvalidOperationException("Spotify did not confirm the requested song.");
    }

    // Player state can omit the external recording identifier. Resolve the actual
    // catalog track once and verify the returned identity before trusting its ISRC.
    internal async Task<SpotifyPlayback?> VerifyLiveRecordingAsync(LiveTrack track, SpotifyPlayback playback, CancellationToken token,
        bool acceptRemaster = false)
    {
        if (track.Matches(playback) || acceptRemaster && track.MatchesRemaster(playback)) return playback;
        if (playback.Type is not (null or "track") || SpotifyPlayback.TrackId(playback.ItemId) is not { } actualId ||
            playback.Isrc is not null && track.Isrc is not null) return null;
        LiveTrack actual;
        try { actual = await LiveTrackAsync(actualId, token); }
        catch (InvalidOperationException) { return null; }
        catch (SpotifyApiException ex) when (ex.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.BadRequest) { return null; }
        if (actual.Id != actualId && actual.LinkedFromId != actualId) return null;
        var enriched = playback with { Isrc = playback.Isrc ?? actual.Isrc, LinkedFromId = playback.LinkedFromId ?? actual.LinkedFromId };
        return track.Matches(enriched) || track.Matches(enriched with { ItemId = actual.Id }) ? enriched : null;
    }

    internal async Task PauseLiveLocalAsync(string host, LiveTrack? onlyTrack, CancellationToken token,
        string? confirmedTrackId = null, string? confirmedDeviceId = null)
    {
        var player = await ReadAsync(token);
        if (player?.Playing != true || !player.DeviceActive || player.DeviceRestricted || player.DeviceId is null ||
            !string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            (confirmedDeviceId is not null && player.DeviceId != confirmedDeviceId) ||
            (onlyTrack is not null && !onlyTrack.Matches(player, confirmedTrackId))) return;
        var session = await ConnectedAsync(token);
        using var response = await SendSpotifyAsync(session, HttpMethod.Put,
            "/me/player/pause?device_id=" + Uri.EscapeDataString(player.DeviceId), null, token);
        RequireSuccess(response);
    }

    internal async Task ResumeLiveLocalAsync(string host, LiveTrack track, CancellationToken token,
        string? confirmedTrackId, string confirmedDeviceId)
    {
        var player = await ReadAsync(token);
        if (player is null || player.Playing || !player.DeviceActive || player.DeviceRestricted ||
            player.DeviceId != confirmedDeviceId || !string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            !track.Matches(player, confirmedTrackId)) return;
        var session = await ConnectedAsync(token);
        using var response = await SendSpotifyAsync(session, HttpMethod.Put,
            "/me/player/play?device_id=" + Uri.EscapeDataString(confirmedDeviceId), null, token);
        RequireSuccess(response);
    }

    internal async Task RewindLiveLocalAsync(string host, LiveTrack track, string? confirmedTrackId,
        string confirmedDeviceId, CancellationToken token)
    {
        var player = await ReadAsync(token);
        if (player?.Playing != true || !player.DeviceActive || player.DeviceRestricted ||
            player.DeviceId != confirmedDeviceId || !string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase) ||
            !track.Matches(player, confirmedTrackId))
            throw new InvalidOperationException("Spotify is no longer playing this Live song on the configured computer.");
        var session = await ConnectedAsync(token);
        using var response = await SendSpotifyAsync(session, HttpMethod.Put,
            "/me/player/seek?position_ms=0&device_id=" + Uri.EscapeDataString(confirmedDeviceId), null, token);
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
        var linked = Field(item, "linked_from");
        return new(id, title, artist, Text(album, "name"), art.Length > 0 ? art : null,
            duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() / 1000 : 0,
            SpotifyPlayback.TrackId(Text(linked, "id")) ?? SpotifyPlayback.TrackId(Text(linked, "uri")),
            SpotifyPlayback.RecordingCode(Text(Field(item, "external_ids"), "isrc")),
            Field(item, "explicit").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null });
    }
}
