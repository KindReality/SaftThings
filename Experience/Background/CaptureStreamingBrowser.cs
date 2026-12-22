namespace Experience;

// Full-display antenna playback uses the same local device and browser as capture backgrounds.
internal sealed class CaptureStreamingBrowser(CaptureOptions options,
    Func<CaptureOptions, string, ICapturePlayer>? create = null) : IStreamingBrowser
{
    internal const string ProviderId = "antenna";
    private CaptureOptions _options = options with { Mute = false };
    private ICapturePlayer? _player;
    internal AntennaControls Controls => new(_options.Volume, _options.Mute);
    public bool HasExited => _player is { } player &&
        (player.HasExited || player.Status.StartsWith("Capture error", StringComparison.Ordinal) ||
         player.Status == "Capture disconnected" ||
         (player.Frames > 0 && DateTimeOffset.UtcNow - player.LastProgressUtc > TimeSpan.FromSeconds(10)));

    public Task OpenAsync(StreamingProvider provider, IBackgroundSurface surface, CancellationToken token) =>
        ActivateAsync(surface, token);

    public async Task ActivateAsync(IBackgroundSurface surface, CancellationToken token)
    {
        _player ??= (create ?? ((settings, display) => new CapturePlayer(settings, display)))(_options, surface.DisplayName);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (_player.Frames == 0 || _player.Status != "Playing")
        {
            token.ThrowIfCancellationRequested();
            Place(surface);
            if (HasExited) throw new InvalidOperationException(_player.Status);
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("Antenna did not deliver a video frame.");
            await Task.Delay(100, token);
        }
        Place(surface);
    }

    internal void AdjustVolume(string action)
    {
        if (_player is null || HasExited) throw new InvalidOperationException("Antenna capture is unavailable.");
        _options = action switch
        {
            "antenna_volume_down" => _options with { Volume = Math.Max(0, _options.Volume - 5), Mute = false },
            "antenna_volume_up" => _options with { Volume = Math.Min(100, _options.Volume + 5), Mute = false },
            "antenna_mute" => _options with { Mute = !_options.Mute },
            _ => throw new ArgumentException("Unknown antenna volume action."),
        };
        _player.Update(_options);
    }

    public void Place(IBackgroundSurface surface) => _player?.Place(surface.Bounds, surface.Handle);
    public Task ParkAsync(CancellationToken token) => DisposeAsync().AsTask();
    public async ValueTask DisposeAsync()
    {
        if (_player is not { } player) return;
        _player = null;
        await player.DisposeAsync();
    }
}

internal sealed record AntennaControls(double Volume, bool Muted);
