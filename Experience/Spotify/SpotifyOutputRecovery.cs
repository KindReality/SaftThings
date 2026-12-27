namespace Experience;

// Own only a Spotify presentation selected and confirmed on this computer.
// Live keeps its independent current-item and committed-next recovery.
internal sealed class SpotifyOutputRecovery(string host)
{
    private LiveTrack? _recording;
    private DateTimeOffset _observedAfter, _retryAfter;
    private volatile bool _active;
    internal bool Active => _active;

    internal void Start(SpotifyPlayback player, DateTimeOffset now)
    {
        Stop();
        if (!IsLocal(player)) return;
        _observedAfter = now;
        Remember(player);
        _active = true;
    }

    internal void Stop()
    {
        _active = false;
        _recording = null;
        _retryAfter = default;
    }

    internal bool Owns(LiveTrack track) => _active && ReferenceEquals(_recording, track);
    internal void BackOff(DateTimeOffset until) => _retryAfter = until;

    internal LiveTrack? Observe(SpotifyMonitorStatus status, DateTimeOffset now)
    {
        if (!_active || !status.ApplicationRunning || status.PlaybackStale || status.Connection != "Connected" ||
            status.LastSuccessUtc is not { } checkedAt || checkedAt <= _observedAfter) return null;
        _observedAfter = checkedAt;
        var player = status.Playback;
        if (IsLocal(player))
        {
            Remember(player);
            return null;
        }
        if (!player.DeviceActive || player.DeviceRestricted || player.DeviceId is null) return null;
        // A new recording or a deliberate transfer to another computer ends
        // ownership. Neither machine can keep pulling a shared account over.
        if (_recording?.Matches(player) != true ||
            string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase))
        {
            Stop();
            return null;
        }
        if (!player.Playing || now < _retryAfter) return null;
        _retryAfter = now.AddSeconds(12);
        return _recording;
    }

    private bool IsLocal(SpotifyPlayback player) => player.DeviceActive && !player.DeviceRestricted &&
        player.DeviceId is not null && string.Equals(player.DeviceName, host, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(player.DeviceType, "Computer", StringComparison.OrdinalIgnoreCase);

    private void Remember(SpotifyPlayback player)
    {
        _recording = player.Type is "track" && SpotifyPlayback.TrackId(player.ItemId) is { } id
            ? new(id, player.Title ?? "", player.Artist ?? "", player.Album ?? "", player.Artwork,
                player.DurationSeconds ?? 0, player.LinkedFromId, player.Isrc)
            : null;
    }
}
