using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Experience;

internal sealed class SpotifyApiException(string message, HttpStatusCode status, TimeSpan? retryAfter = null,
    DateTimeOffset? retryAt = null, bool quotaExceeded = false) : Exception(message)
{
    internal HttpStatusCode Status { get; } = status;
    internal TimeSpan? RetryAfter { get; } = retryAfter;
    internal DateTimeOffset? RetryAt { get; } = retryAt;
    internal bool QuotaExceeded { get; } = quotaExceeded;
}

internal interface ISpotifyPlaybackClient
{
    Task<SpotifyPlayback?> ReadAsync(CancellationToken cancellation);
}

internal sealed record SpotifyDestination(string? Id, string Name, bool Active, bool Restricted, int? Volume = null, string? Type = null)
{
    internal string? Key => Id is null ? null : Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Id)))[..16];
}
internal sealed record SpotifyControlsState(SpotifyPlayback Playback, SpotifyDestination[] Destinations, bool CanTransfer)
{
    internal bool CanAdjustVolume => CanTransfer && Destinations.Any(device => device.Active && !device.Restricted && device.Id is not null && device.Volume.HasValue);
}

internal sealed partial class SpotifyPlaybackClient(HttpClient http, SpotifyAuthorizationStore store) : ISpotifyPlaybackClient
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> MutedVolumes = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RequestWindow> RequestWindows = new();

    private sealed class RequestWindow
    {
        internal readonly SemaphoreSlim Gate = new(1);
        internal DateTimeOffset RetryAt;
        internal bool QuotaExceeded;
        internal int ConsecutiveLimits;

        internal SpotifyApiException Limited(DateTimeOffset now) => new(
            QuotaExceeded ? "Spotify's API quota was reached." : "Spotify is temporarily limiting requests.",
            HttpStatusCode.TooManyRequests, RetryAt - now, RetryAt, QuotaExceeded);
    }

    private async Task<HttpResponseMessage> SendSpotifyRequestAsync(SpotifyAuthorization session,
        HttpRequestMessage request, CancellationToken token)
    {
        // Monitor, catalog, search and playback share the same gate even though
        // commands create separate client instances for the same application.
        var window = RequestWindows.GetOrAdd(session.ClientId, _ => new());
        await window.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (window.RetryAt > now) throw window.Limited(now);
            var response = await http.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                if (response.IsSuccessStatusCode) window.ConsecutiveLimits = 0;
                return response;
            }
            using (response)
            {
                now = DateTimeOffset.UtcNow;
                var retry = RetryDelay(response, now);
                window.ConsecutiveLimits = Math.Min(window.ConsecutiveLimits + 1, 6);
                var fallback = TimeSpan.FromSeconds(Math.Min(900, 30 * (1 << (window.ConsecutiveLimits - 1))));
                var wait = retry is { } delay && delay > TimeSpan.Zero ? delay : fallback;
                window.RetryAt = now + TimeSpan.FromTicks(Math.Min(wait.Ticks, (DateTimeOffset.MaxValue - now).Ticks));
                window.QuotaExceeded = false;
                try
                {
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
                    window.QuotaExceeded = body.RootElement.ValueKind == JsonValueKind.Object &&
                        body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                        error.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
                        reason.GetString() == "QUOTA_EXCEEDED";
                }
                catch (JsonException) { }
                throw window.Limited(now);
            }
        }
        finally { window.Gate.Release(); }
    }

    public async Task<SpotifyControlsState> ControlsAsync(string? destination, CancellationToken cancellation, string? volumeAction = null)
    {
        var session = await store.ReadAsync(cancellation).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Connect Spotify in Experience's Windows account on {Environment.MachineName} first.");
        if (session.ExpiresUtc <= DateTimeOffset.UtcNow.AddSeconds(30))
            session = await RefreshAsync(session, cancellation).ConfigureAwait(false);
        var canTransfer = (session.Scope ?? "").Split(' ').Contains("user-modify-playback-state");
        using var response = await GetAsync(session, cancellation, "/devices").ConfigureAwait(false);
        RequireSuccess(response);
        using var devices = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false), cancellationToken: cancellation).ConfigureAwait(false);
        var destinations = devices.RootElement.GetProperty("devices").EnumerateArray().Take(30).Select(device => new SpotifyDestination(
            device.GetProperty("id").GetString(), device.GetProperty("name").GetString() ?? "Spotify device",
            device.GetProperty("is_active").GetBoolean(), device.GetProperty("is_restricted").GetBoolean(),
            device.TryGetProperty("supports_volume", out var supported) && supported.ValueKind == JsonValueKind.True &&
            device.TryGetProperty("volume_percent", out var volume) && volume.ValueKind == JsonValueKind.Number && volume.TryGetInt32(out var percent) && percent is >= 0 and <= 100
                ? percent : null,
            device.TryGetProperty("type", out var type) ? type.GetString() : null)).ToArray();
        if (volumeAction is not null)
        {
            var active = destinations.FirstOrDefault(device => device.Active && !device.Restricted && device.Id is not null && device.Volume.HasValue);
            if (!canTransfer || active?.Id is not { } id || active.Volume is not { } current)
                throw new InvalidOperationException("The active Spotify destination does not support volume control.");
            var target = volumeAction switch
            {
                "spotify_volume_down" => Math.Max(0, current - 5),
                "spotify_volume_up" => Math.Min(100, current + 5),
                "spotify_mute" when current > 0 => 0,
                "spotify_mute" => MutedVolumes.GetValueOrDefault(id, 5),
                _ => throw new ArgumentException("Unknown Spotify volume command.")
            };
            using var request = new HttpRequestMessage(HttpMethod.Put,
                $"https://api.spotify.com/v1/me/player/volume?volume_percent={target}&device_id={Uri.EscapeDataString(id)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            using var changed = await SendSpotifyRequestAsync(session, request, cancellation).ConfigureAwait(false);
            RequireSuccess(changed);
            if (volumeAction == "spotify_mute" && current > 0) MutedVolumes[id] = current;
        }
        if (destination is not null)
        {
            if (!canTransfer) throw new InvalidOperationException("Reconnect Spotify with playback-control permission.");
            var matches = destinations.Where(device => device.Key == destination && !device.Restricted).ToArray();
            if (matches.Length != 1)
                throw new InvalidOperationException("This Spotify destination is no longer available.");
            using var request = new HttpRequestMessage(HttpMethod.Put, "https://api.spotify.com/v1/me/player");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
            request.Content = new StringContent(JsonSerializer.Serialize(new { device_ids = new[] { matches[0].Id } }), System.Text.Encoding.UTF8, "application/json");
            using var transfer = await SendSpotifyRequestAsync(session, request, cancellation).ConfigureAwait(false);
            RequireSuccess(transfer);
        }
        using var playback = await GetAsync(session, cancellation).ConfigureAwait(false);
        return new(await ParseAsync(playback, cancellation).ConfigureAwait(false), destinations, canTransfer);
    }

    internal async Task<SpotifyPlayback> ActivateLocalDeviceAsync(string host, CancellationToken cancellation,
        bool requireComputer = false, bool preservePlaying = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var transferRequested = false;
        bool IsLocalActive(SpotifyPlayback player) => player.DeviceActive && !player.DeviceRestricted && player.DeviceId is not null &&
            string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) &&
            (!requireComputer || string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase));
        try
        {
            while (true)
            {
                var controls = await ControlsAsync(null, token).ConfigureAwait(false);
                var player = controls.Playback;
                var local = controls.Destinations.Where(device => device.Id is not null && !device.Restricted &&
                    string.Equals(device.Name, host, StringComparison.OrdinalIgnoreCase) &&
                    (!requireComputer || string.Equals(device.Type, "Computer", StringComparison.OrdinalIgnoreCase))).ToArray();
                if (local.Length > 1) throw new InvalidOperationException($"Multiple Spotify destinations match {host}. Choose a destination.");
                if (IsLocalActive(player) && (!requireComputer || local.Length == 1 && local[0].Id == player.DeviceId)) return player;
                if (preservePlaying && player.Playing)
                    throw new InvalidOperationException("Spotify is already playing on another device.");
                if (!transferRequested && local.Length == 1)
                {
                    var transferred = await ControlsAsync(local[0].Key, token).ConfigureAwait(false);
                    transferRequested = true;
                    if (IsLocalActive(transferred.Playback) && (!requireComputer || transferred.Playback.DeviceId == local[0].Id)) return transferred.Playback;
                }
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Spotify did not activate {host}. Open Spotify on that computer and try again.");
        }
    }

    public async Task<SpotifyPlayback?> ReadAsync(CancellationToken cancellation)
    {
        var session = await store.ReadAsync(cancellation).ConfigureAwait(false);
        if (session is null) return null;
        if (session.ExpiresUtc <= DateTimeOffset.UtcNow.AddSeconds(30))
            session = await RefreshAsync(session, cancellation).ConfigureAwait(false);
        using var first = await GetAsync(session, cancellation).ConfigureAwait(false);
        if (first.StatusCode != HttpStatusCode.Unauthorized) return await ParseAsync(first, cancellation).ConfigureAwait(false);
        // An access token may be invalidated before its recorded expiration.
        // Refresh once, rather than creating an unbounded authorization loop.
        session = await RefreshAsync(session, cancellation).ConfigureAwait(false);
        using var retry = await GetAsync(session, cancellation).ConfigureAwait(false);
        return await ParseAsync(retry, cancellation).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> GetAsync(SpotifyAuthorization session, CancellationToken cancellation, string suffix = "")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.spotify.com/v1/me/player" + suffix);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return await SendSpotifyRequestAsync(session, request, cancellation).ConfigureAwait(false);
    }

    private async Task<SpotifyAuthorization> RefreshAsync(SpotifyAuthorization session, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(session.RefreshToken))
            throw new SpotifyApiException("Spotify authorization expired. Reconnect the account.", HttpStatusCode.Unauthorized);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = session.RefreshToken, ["client_id"] = session.ClientId
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token") { Content = body };
        using var response = await SendSpotifyRequestAsync(session, request, cancellation).ConfigureAwait(false);
        RequireSuccess(response);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false), cancellationToken: cancellation).ConfigureAwait(false);
        var root = json.RootElement;
        var access = root.GetProperty("access_token").GetString();
        if (string.IsNullOrWhiteSpace(access) || !root.TryGetProperty("expires_in", out var expiry) || !expiry.TryGetInt32(out var seconds) || seconds <= 0)
            throw new InvalidDataException("Spotify returned invalid authorization data.");
        var updated = session with
        {
            AccessToken = access,
            RefreshToken = root.TryGetProperty("refresh_token", out var refresh) && !string.IsNullOrWhiteSpace(refresh.GetString()) ? refresh.GetString() : session.RefreshToken,
            ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(seconds),
            Scope = root.TryGetProperty("scope", out var scope) ? scope.GetString() : session.Scope
        };
        await store.SaveAsync(updated, cancellation).ConfigureAwait(false);
        return updated;
    }

    private static async Task<SpotifyPlayback> ParseAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.StatusCode == HttpStatusCode.NoContent) return SpotifyPlayback.Empty;
        RequireSuccess(response);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false), cancellationToken: cancellation).ConfigureAwait(false);
        return SpotifyPlayback.Parse(json.RootElement);
    }

    private static void RequireSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        // Do not log response bodies, request headers, tokens or OAuth URLs.
        throw new SpotifyApiException($"Spotify API request failed (HTTP {(int)response.StatusCode}).", response.StatusCode,
            RetryDelay(response, DateTimeOffset.UtcNow));
    }

    private static TimeSpan? RetryDelay(HttpResponseMessage response, DateTimeOffset now) =>
        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date ? date - now : null);
}
