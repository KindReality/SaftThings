using System.Drawing;
using System.IO;
using PhotoBooth.Diagnostics;

namespace Experience;

internal interface IHomeAssistantWindow : IAsyncDisposable
{
    bool HasExited { get; }
    bool HasWindow { get; }
    bool IsHung { get; }
    void Place(Rectangle bounds, nint experience);
    void SetStandby(bool standby);
}

internal sealed class HomeAssistantWindow : IHomeAssistantWindow
{
    private readonly BackgroundBrowser _browser;
    internal HomeAssistantWindow(HomeAssistantOptions options)
    {
        options.Validate();
        if (options.DashboardUrl.Length == 0) throw new ArgumentException("Set HomeAssistant.DashboardUrl before opening its background.");
        // A single local profile retains authentication when moving this source to another display.
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaftThings", "HomeAssistant", "BrowserProfile");
        _browser = new(options.ExecutablePath, profile, options.DashboardUrl);
    }
    public bool HasExited => _browser.HasExited;
    public bool HasWindow => _browser.HasWindow;
    public bool IsHung => _browser.IsHung;
    public void Place(Rectangle bounds, nint experience) => _browser.Place(bounds, experience);
    public void SetStandby(bool standby) => _browser.SetStandby(standby);
    public ValueTask DisposeAsync() => _browser.DisposeAsync();
}

internal sealed record HomeAssistantHealth(string? Display, string State, DateTimeOffset? StartedUtc);

// One configured source, one owned browser. No HA API calls, token extraction or server edits.
internal sealed class HomeAssistantManager(Func<HomeAssistantOptions, IHomeAssistantWindow>? create = null) : IAsyncDisposable
{
    private readonly AsyncTaskScope _tasks = new("Home Assistant background");
    private readonly HashSet<string> _suppressed = new(StringComparer.OrdinalIgnoreCase);
    private IHomeAssistantWindow? _window;
    private HomeAssistantOptions? _applied;
    private string? _display;
    private Task? _stopping;
    private DateTimeOffset _started, _retryAt;
    private int _failures;
    private bool _standby, _disposed, _confirmed;
    private HomeAssistantHealth _health = new(null, "Stopped", null);
    internal HomeAssistantHealth Health => Volatile.Read(ref _health);
    internal bool Ready(string display) => !_standby && string.Equals(_display, display, StringComparison.OrdinalIgnoreCase) && _window is { HasExited: false, HasWindow: true, IsHung: false };

    internal void SetStandby(bool standby)
    {
        _standby = standby; _window?.SetStandby(standby);
        if (standby) Volatile.Write(ref _health, new(_display, "Standby", _window is null ? null : _started));
    }
    internal async Task SuppressAsync(string display, bool suppressed)
    {
        if (!suppressed) { _suppressed.Remove(display); return; }
        _suppressed.Add(display);
        if (!string.Equals(display, _display, StringComparison.OrdinalIgnoreCase)) return;
        Stop(); if (_stopping is { } stopping) await stopping;
    }
    internal void Refresh(ExperienceOptions options, IEnumerable<MainWindow> windows) => Refresh(options.HomeAssistant,
        windows.Where(w => w.Visible && w.State is not (RendererState.Failed or RendererState.Starting) && options.ScreensFor(w.DisplayName).Any(s => s.IsHomeAssistant))
            .Select(w => (w.DisplayName, ((IBackgroundSurface)w).Bounds, w.Handle)));
    internal void Refresh(HomeAssistantOptions options, IEnumerable<(string Display, Rectangle Bounds, nint Handle)> outputs)
    {
        if (_disposed || _standby) return;
        var desired = outputs.Where(w => !_suppressed.Contains(w.Display)).ToArray();
        if (desired.Length == 0) { Stop(); Volatile.Write(ref _health, new(_display, "Stopped", null)); return; }
        if (desired.Length > 1) throw new ArgumentException("Only one Home Assistant background is supported.");
        var output = desired[0];
        if (_window is not null && (_applied != options || !string.Equals(_display, output.Display, StringComparison.OrdinalIgnoreCase))) { Stop(); return; }
        if (_stopping is { IsCompleted: false } || DateTimeOffset.UtcNow < _retryAt) return;
        _stopping = null;
        try
        {
            if (_window is null)
            {
                _window = (create ?? (o => new HomeAssistantWindow(o)))(options);
                _applied = options; _display = output.Display; _started = DateTimeOffset.UtcNow; _confirmed = false;
                Volatile.Write(ref _health, new(_display, "Starting", _started));
                Telemetry.Info("HomeAssistantStarting", new { output.Display });
            }
            _window.SetStandby(false); _window.Place(output.Bounds, output.Handle);
            if (_window.HasExited) throw new InvalidOperationException("Home Assistant browser exited.");
            if (_window.IsHung) throw new InvalidOperationException("Home Assistant browser window is not responding.");
            if (!_window.HasWindow && DateTimeOffset.UtcNow - _started > TimeSpan.FromSeconds(30)) throw new TimeoutException("Home Assistant browser window did not appear within 30 seconds.");
            if (_window.HasWindow)
            {
                if (!_confirmed) { _confirmed = true; Telemetry.Info("HomeAssistantWindowReady", new { output.Display, SignInMayBeRequired = true }); }
                Volatile.Write(ref _health, new(_display, "WindowReady", _started));
                if (DateTimeOffset.UtcNow - _started > TimeSpan.FromSeconds(30)) _failures = 0;
            }
        }
        catch (Exception ex)
        {
            _retryAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(30, 5 * Math.Pow(2, Math.Min(_failures++, 3))));
            Telemetry.Error("HomeAssistantBackgroundFailed", ex, new { output.Display, _retryAt });
            Stop(); Volatile.Write(ref _health, new(output.Display, "Unavailable", null));
        }
    }
    private void Stop()
    {
        if (_window is not { } window) return;
        _window = null; _confirmed = false;
        var stopping = window.DisposeAsync().AsTask(); _stopping = stopping;
        _tasks.Run(_ => stopping, "Close Home Assistant browser");
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        Stop(); await _tasks.DisposeAsync(); Volatile.Write(ref _health, new(null, "Stopped", null));
    }
}
