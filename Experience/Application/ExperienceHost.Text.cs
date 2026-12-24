using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhotoBooth.Diagnostics;
using PhotoBooth.Networking;
using Forms = System.Windows.Forms;

namespace Experience;

internal sealed partial class ExperienceHost
{
    private void ReceiveEvent(BroadcastEnvelope message)
    {
        if (TextDisplayEvent.IsTextDisplay(message.Body))
            _tasks.Run(token => DisplayEventAsync(message, token), "Display text event");
        else ReceiveStreamingEvent(message);
    }

    private async Task DisplayEventAsync(BroadcastEnvelope message, CancellationToken token)
    {
        bool shown = false;
        string? reason = null;
        try
        {
            var text = TextDisplayEvent.Parse(message.Body);
            SynchronizeControllerStandby();
            Func<CancellationToken, Task<string?>>? currentTrack = null;
            if (text.TrackKey is { } expected && !_standby && !_disposed)
            {
                var display = SpotifyTextDisplay();
                if (display is null || text.DisplayName == "*" ||
                    (text.DisplayName is not null && !SameDisplay(ResolveTextDisplay(text.DisplayName), display)))
                    throw new InvalidOperationException("The Spotify display changed.");

                currentTrack = cancellation => ReadSpotifyTrackKeyAsync(display, cancellation);
                if (!string.Equals(await currentTrack(token), expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("The Spotify song changed.");
                text = text with { DisplayName = display };
            }
            token.ThrowIfCancellationRequested();
            if (_standby || _disposed || message.IsExpired(DateTimeOffset.UtcNow))
                reason = "Experience is unavailable or the text event expired.";
            else
            {
                shown = _displays.ShowText(text, message.Priority, currentTrack);
                if (!shown) reason = "No eligible display accepted the text.";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        { reason = ClipSpotifyLabel(ex.Message, 140); }

        if (shown) Telemetry.Info("TextDisplayShown", new { message.Source, message.Priority }, message.RequestId);
        else Telemetry.Info("TextDisplaySkipped", new { message.Source, Reason = reason }, message.RequestId);

        var reply = BroadcastEnvelope.Create(_options, "event", message.Source, new
        {
            input = "text", @event = "text.displayed", commandRequestId = message.RequestId, shown, reason
        });
        await UdpBroadcastSender.SendAsync(reply, _options, token);
    }

    private async Task SendSpotifyTriviaStatusAsync(BroadcastEnvelope message, CancellationToken token)
    {
        if (_disposed || message.Device == "*" || !Guid.TryParseExact(message.RequestId, "N", out _)) return;
        string? error = null;
        int? port = null;
        try
        {
            SynchronizeControllerStandby();
            var track = _standby ? null : await ReadSpotifyTriviaTrackAsync(token);
            token.ThrowIfCancellationRequested();
            var display = _standby || _disposed || track is null ? null : SpotifyTextDisplay();
            if (display is null) track = null;
            if (message.IsExpired(DateTimeOffset.UtcNow)) return;
            var status = new
            {
                trackKey = track is null ? null : SpotifyTrackKey(track),
                title = ClipSpotifyLabel(track?.Title, 160), artist = ClipSpotifyLabel(track?.Artist, 160), displayName = display
            };
            port = _announcements.PublishLiveResult(message.RequestId, JsonSerializer.SerializeToUtf8Bytes(status, LiveJson));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex)
        { error = ClipSpotifyLabel(ex.Message, 140); }

        var reply = BroadcastEnvelope.Create(_options, "event", "*", new
        {
            input = "streaming", @event = error is null ? "streaming.completed" : "streaming.failed",
            commandRequestId = message.RequestId, stateVerified = error is null, liveSnapshotPort = port, reason = error
        });
        await UdpBroadcastSender.SendAsync(reply, _options, token);
    }

    private static async Task<SpotifyLocalTrack?> ReadSpotifyTriviaTrackAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var track = await SpotifyApplication.ReadPlayingTrackAsync(deadline.Token);
        return track is { Artist.Length: > 0 } ? track : null;
    }

    private async Task<string?> ReadSpotifyTrackKeyAsync(string display, CancellationToken token)
    {
        if (_standby || _disposed || !SameDisplay(SpotifyTextDisplay(), display)) return null;
        var track = await ReadSpotifyTriviaTrackAsync(token);
        return track is not null && !_standby && !_disposed && SameDisplay(SpotifyTextDisplay(), display) ? SpotifyTrackKey(track) : null;
    }

    private static string SpotifyTrackKey(SpotifyLocalTrack track) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(track.Title + "\0" + track.Artist)).AsSpan(0, 16));

    private string? SpotifyTextDisplay() => ResolveTextDisplay(_spotifySessionDisplay ?? _spotifyApplication.VisibleDisplay());

    private string? ResolveTextDisplay(string? requested) => OutputSelection.Display(requested, _options.DefaultDisplayName,
        Forms.Screen.AllScreens.Select(screen => screen.DeviceName).ToArray(), Forms.Screen.PrimaryScreen?.DeviceName, _options.DisplayAliases);

    private static bool SameDisplay(string? first, string? second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}
