using System.Text.RegularExpressions;
using LibVLCSharp.Shared;
using Forms = System.Windows.Forms;

namespace Experience;

// A network tuner plays on the same owned background layer as the other providers.
internal sealed class BroadcastTvPlayer : IStreamingBrowser
{
    internal const string ProviderId = "broadcast_tv";
    private readonly LibVLC _engine = new("--no-video-title-show", "--network-caching=650");
    private MediaPlayer? _player;
    private TvWindow? _window;
    private string? _channel;
    private int _volume = 100;
    private bool _muted, _disposed;
    public bool HasExited => _disposed || _window?.IsDisposed == true ||
        _player?.State is VLCState.Error or VLCState.Ended or VLCState.Stopped;
    internal BroadcastTvControls? Controls => _player is { IsPlaying: true } && _channel is { } channel
        ? new(channel, _volume, _muted) : null;

    internal static Uri ChannelUri(string channel)
    {
        if (!Regex.IsMatch(channel, @"\A[0-9]{1,3}\.[0-9]{1,3}\z"))
            throw new ArgumentException("Choose a valid broadcast channel.");
        return new Uri("http://hdhomerun.local:5004/auto/v" + channel);
    }

    public Task OpenAsync(StreamingProvider provider, IBackgroundSurface surface, CancellationToken token)
    {
        _channel = provider.Url;
        return Task.CompletedTask;
    }

    public Task ActivateAsync(IBackgroundSurface surface, CancellationToken token) =>
        TuneAsync(_channel ?? throw new InvalidOperationException("No TV channel selected."), surface, token);

    internal async Task TuneAsync(string channel, IBackgroundSurface surface, CancellationToken token)
    {
        if (_player is { IsPlaying: true } && _channel == channel) { Place(surface); return; }
        var url = ChannelUri(channel);
        var previous = _player is { IsPlaying: true } ? _channel : null;
        try { await StartAsync(channel, url, surface, token); }
        catch when (previous is not null && !token.IsCancellationRequested)
        {
            // A tune uses the current tuner's slot. Free it before retuning,
            // and restore the previous station if the requested one fails.
            try { await StartAsync(previous, ChannelUri(previous), surface, token); }
            catch { await ParkAsync(CancellationToken.None); }
            throw;
        }
    }

    private async Task StartAsync(string channel, Uri url, IBackgroundSurface surface, CancellationToken token)
    {
        await ParkAsync(token);
        token.ThrowIfCancellationRequested();
        _window = new TvWindow { Bounds = surface.Bounds };
        _window.Show();
        var player = new MediaPlayer(_engine) { Hwnd = _window.Handle, Mute = true };
        _player = player;
        Place(surface);
        try
        {
            using var media = new Media(_engine, url);
            player.Volume = 0;
            if (!player.Play(media)) throw new InvalidOperationException("Could not open the HDHomeRun stream.");
            var until = DateTimeOffset.UtcNow.AddSeconds(9);
            while (!player.IsPlaying || player.VoutCount == 0)
            {
                if (HasExited) throw new InvalidOperationException("No TV picture. Check reception and available tuners.");
                if (DateTimeOffset.UtcNow >= until) throw new TimeoutException("HDHomeRun did not deliver a TV picture.");
                await Task.Delay(75, token);
            }
            _channel = channel;
            ApplyVolume();
        }
        catch
        {
            await ParkAsync(CancellationToken.None);
            throw;
        }
    }

    internal void AdjustVolume(string action)
    {
        if (Controls is null) throw new InvalidOperationException("Select a TV channel first.");
        switch (action)
        {
            case "broadcast_tv_volume_down": _volume = Math.Max(0, _volume - 5); _muted = false; break;
            case "broadcast_tv_volume_up": _volume = Math.Min(100, _volume + 5); _muted = false; break;
            case "broadcast_tv_mute": _muted = !_muted; break;
            default: throw new ArgumentException("Unknown TV volume command.");
        }
        ApplyVolume();
    }

    private void ApplyVolume()
    {
        if (_player is not { } player) return;
        player.Volume = _volume;
        player.Mute = _muted;
    }

    public void Place(IBackgroundSurface surface)
    {
        if (surface.Connected) _window?.Place(surface.Bounds, surface.Handle);
    }

    public async Task ParkAsync(CancellationToken token)
    {
        var player = _player;
        var window = _window;
        _player = null;
        _window = null;
        try
        {
            if (player is not null)
            {
                player.Mute = true;
                await Task.Run(() => { using (player) player.Stop(); });
            }
        }
        finally { window?.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await ParkAsync(CancellationToken.None);
        _engine.Dispose();
    }

    internal sealed class TvWindow : Forms.Form
    {
        public TvWindow()
        {
            FormBorderStyle = Forms.FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = Forms.FormStartPosition.Manual;
            BackColor = System.Drawing.Color.Black;
        }
        internal void Place(System.Drawing.Rectangle bounds, nint surface)
        {
            // The dispatcher may refresh after Windows has closed the TV window.
            if (IsDisposed || Disposing || !IsHandleCreated) return;
            if (Bounds != bounds) Bounds = bounds;
            GForceWindow.Behind(Handle, surface);
        }
        protected override bool ShowWithoutActivation => true;
    }
}

internal sealed record BroadcastTvControls(string Channel, int Volume, bool Muted);
