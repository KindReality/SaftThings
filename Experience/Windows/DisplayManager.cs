using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32;
using PhotoBooth.Diagnostics;
using PhotoBooth.Networking;
using Forms = System.Windows.Forms;

namespace Experience;

internal sealed class DisplayManager(Dispatcher _dispatcher, PointCalibration _calibration) : IAsyncDisposable
{
    private readonly Dictionary<string, MainWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _youtubeMasks = new(StringComparer.OrdinalIgnoreCase);
    private string? _liveVisualizationDisplay;
    private readonly HashSet<string> _spotifyVisualizationMasks = new(StringComparer.OrdinalIgnoreCase);

    internal void SetYouTubeMask(string display, bool visible)
    {
        SetBackgroundMask(_youtubeMasks, display, visible);
        if (string.Equals(_liveVisualizationDisplay, display, StringComparison.OrdinalIgnoreCase))
            RefreshLiveVisualizations();
    }

    private void SetBackgroundMask(HashSet<string> owners, string display, bool visible)
    {
        var masked = HasBackgroundMask(display);
        if (!(visible ? owners.Add(display) : owners.Remove(display)) || masked == HasBackgroundMask(display)) return;
        if (!_windows.TryGetValue(display, out var window)) return;
        window.UpdateOptions(DisplayOptions(display));
        window.RefreshDisplay();
    }

    private bool HasBackgroundMask(string display) => _youtubeMasks.Contains(display) || _spotifyVisualizationMasks.Contains(display);

    private ExperienceOptions DisplayOptions(string display)
    {
        if (!HasBackgroundMask(display)) return _options;
        var backgroundKey = DisplayBackground.KeyFor(display, _options) ?? display;
        var backgrounds = new Dictionary<string, DisplayBackgroundOptions>(_options.DisplayBackgrounds, StringComparer.OrdinalIgnoreCase)
            { [backgroundKey] = new() { IsTransparent = true } };
        var screens = new Dictionary<string, List<ScreenOptions>>(_options.DisplayScreens, StringComparer.OrdinalIgnoreCase);
        var current = _options.ScreensFor(display);
        if (!current.Any(screen => screen.IsBackgroundMask))
            screens[display] = [new() { Id = "runtime-external-background-mask", Type = "background" }, .. current];
        return _options with { DisplayBackgrounds = backgrounds, DisplayScreens = screens };
    }
    private MainWindow[] _healthWindows = [];
    internal RenderHealth[] RendererHealth => Volatile.Read(ref _healthWindows).Select(w => w.RendererHealth).OfType<RenderHealth>().ToArray();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly VisualizationManager _visualizations = new();
    private readonly CaptureManager _captures = new();
    private readonly HomeAssistantManager _homeAssistant = new();
    private readonly LedOutputManager _leds = new();
    private readonly TextDisplayManager _textDisplay = new(_dispatcher);
    internal async Task AllowConfiguredBackgroundAsync(string display)
    {
        await _homeAssistant.SuppressAsync(display, false);
        await _captures.SuppressAsync(display, false);
        await _visualizations.SuppressAsync(display, false);
        Refresh();
    }
    internal LedOutputManager LedOutput => _leds;
    internal void ShowSpotifyVisualization(string? display, bool spotifyInFront)
    {
        _visualizations.SpotifyDisplay = display;
        _visualizations.SpotifyCovered = spotifyInFront;
        Refresh();
    }
    internal void ShowLiveVisualization(string? display, bool videoVisible = false)
    {
        if (string.Equals(_liveVisualizationDisplay, display, StringComparison.OrdinalIgnoreCase) &&
            (display is null || _visualizations.SpotifyCovered == videoVisible)) return;
        _liveVisualizationDisplay = display;
        if (display is not null) _visualizations.Allow(display);
        ShowSpotifyVisualization(display, videoVisible);
    }

    internal string LiveVisualization(string? display)
    {
        if (display is null || !string.Equals(display, _liveVisualizationDisplay, StringComparison.OrdinalIgnoreCase))
            return "idle";
        if (_visualizations.SpotifyVisible(display)) return "gforce";
        return _windows.TryGetValue(display, out var window) && window.LiveFallbackVisible ? "experience" : "idle";
    }
    internal void YieldToExternalPlayer(string? display)
    {
        foreach (var (name, window) in _windows)
            window.SetExternalPlayerVisible(string.Equals(name, display, StringComparison.OrdinalIgnoreCase));
    }
    internal async Task SuppressBackgroundSourceAsync(string display, bool suppressed, CancellationToken cancellation)
    {
        await _homeAssistant.SuppressAsync(display, suppressed).WaitAsync(cancellation);
        await _captures.SuppressAsync(display, suppressed).WaitAsync(cancellation);
        await _visualizations.SuppressAsync(display, suppressed).WaitAsync(cancellation);
        if (suppressed) return;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(35);
        while (_options.ScreensFor(display).Any(s => s.IsBackgroundSource))
        {
            cancellation.ThrowIfCancellationRequested(); Refresh();
            if (_visualizations.Ready(display) || _captures.Ready(display) || _homeAssistant.Ready(display)) return;
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("The background source did not become ready while restoring the background.");
            await Task.Delay(100, cancellation);
        }
    }
    private void UpdateLeds() => _leds.Update(_windows.Values.SelectMany(w=>w.LedScreens));
    internal int[] VisualizationProcessIds => _visualizations.ProcessIds;
    internal HomeAssistantHealth HomeAssistantHealth => _homeAssistant.Health;
    internal CaptureHealth[] CaptureHealth => _captures.Snapshot;
    internal Task ControlVisualizationAsync(ExperienceRequest request, ExperienceOptions options, CancellationToken token) => _visualizations.ExecuteAsync(request, options, token);
    private ExperienceOptions _options = new();
    private ScreenMediaCatalog _mediaCatalog = ScreenMediaCatalog.Empty;
    private bool _disposed;
    private bool _standby, _minimizedTogether;
    private Forms.NotifyIcon? _restoreIcon;
    private System.Drawing.Icon? _restoreIconImage;
    internal bool RestoreTrayVisible => _restoreIcon?.Visible == true;
    internal void SetStandby(bool standby, bool minimizedTogether = false)
    {
        standby |= minimizedTogether;
        if (_standby == standby && _minimizedTogether == minimizedTogether) return;
        var standbyChanged = _standby != standby;
        _standby = standby;
        _minimizedTogether = minimizedTogether;
        if (!minimizedTogether) RemoveRestoreIcon();
        if (standbyChanged)
        {
            if (standby) _textDisplay.CancelAll();
            _homeAssistant.SetStandby(standby);
            _captures.SetStandby(standby);
            _visualizations.SetStandby(standby);
            foreach (var window in _windows.Values) window.SetStandby(standby);
        }
        if (minimizedTogether && _restoreIcon is null)
        {
            using var stream = typeof(DisplayManager).Assembly.GetManifestResourceStream("Experience.Assets.Application.ico")
                ?? throw new InvalidOperationException("The Experience icon is missing.");
            _restoreIconImage = new System.Drawing.Icon(stream);
            _restoreIcon = new Forms.NotifyIcon { Icon = _restoreIconImage, Text = "SaftThings Experience" };
            _restoreIcon.MouseClick += (_, args) => { if (args.Button == Forms.MouseButtons.Left) RestoreFromTray(); };
            _restoreIcon.Visible = true;
        }
        RefreshLiveVisualizations();
        UpdateLeds();
    }
    internal void RestoreFromTray()
    {
        if (_minimizedTogether && RestoreTrayVisible) RestoreTogetherRequested?.Invoke();
    }
    private void RemoveRestoreIcon()
    {
        if (_restoreIcon is not null)
        {
            _restoreIcon.Visible = false;
            _restoreIcon.Dispose();
            _restoreIcon = null;
        }
        _restoreIconImage?.Dispose();
        _restoreIconImage = null;
    }
    private string? _displayInventory, _aliasInventory, _defaultDisplayFailure;
    private ConfigurationSubmenu _submenu;
    internal event Action? CancelSubmenuRequested;
    internal void SetSubmenu(ConfigurationSubmenu menu)
    {
        _submenu = menu;
        foreach (var window in _windows.Values) window.SetSubmenu(menu);
    }
    public IEnumerable<MainWindow> Windows => _windows.Values;
    public event Action? CloseRequested;
    internal event Action? RestoreTogetherRequested;
    public event Action<bool>? TextEditingChanged;
    public event Action<ScreenSurface, string, string>? RenameRequested;
    public Func<ScreenSurface, ScreenOptions, string, Task<bool>>? SelectMediaRequested { get; set; }
    internal Func<string, ScreenOptions, VideoFramingOptions, CancellationToken, Task>? SaveFramingRequested { get; set; }

    public void Start(ExperienceOptions options)
    {
        _options = options;
        SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Refresh();
    }
    public void UpdateOptions(ExperienceOptions options)
    {
        _options = options;
        foreach (var window in _windows.Values)
            window.UpdateOptions(DisplayOptions(window.DisplayName));
        Refresh();
    }
    public void UpdateMediaCatalog(ScreenMediaCatalog catalog)
    {
        _mediaCatalog = catalog;
        foreach (var window in _windows.Values) window.UpdateMediaCatalog(catalog);
    }
    public MainWindow? Select(string? requested)
    {
        Refresh();
        var display = OutputSelection.Display(requested, _options.DefaultDisplayName,
            Forms.Screen.AllScreens.Select(screen => screen.DeviceName).ToArray(), Forms.Screen.PrimaryScreen?.DeviceName, _options.DisplayAliases);
        return display is not null && _windows.TryGetValue(display, out var window) ? window : null;
    }
    internal bool ShowText(TextDisplayEvent request, CommandPriority priority,
        Func<CancellationToken, Task<string?>>? currentSpotifyTrack = null)
    {
        if (_disposed || _standby) return false;
        var screens = Forms.Screen.AllScreens;
        if (request.DisplayName != "*")
        {
            var display = OutputSelection.Display(request.DisplayName, _options.DefaultDisplayName,
                screens.Select(screen => screen.DeviceName).ToArray(), Forms.Screen.PrimaryScreen?.DeviceName, _options.DisplayAliases);
            screens = screens.Where(screen => screen.DeviceName.Equals(display, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        var accepted = false;
        foreach (var screen in screens)
            accepted |= _textDisplay.Show(screen.DeviceName, screen.Bounds, request, priority, currentSpotifyTrack);
        return accepted;
    }
    private void RefreshLiveVisualizations()
    {
        _visualizations.Refresh(_options, _windows.Values);
        foreach (var (display, window) in _windows)
        {
            var visualizer = _visualizations.SpotifyVisible(display);
            var fallback = UsesLiveFallback(
                string.Equals(_liveVisualizationDisplay, display, StringComparison.OrdinalIgnoreCase) &&
                ((IBackgroundSurface)window).Connected,
                _visualizations.SpotifyCovered || _youtubeMasks.Contains(display),
                visualizer);
            if (fallback) window.SetLiveFallback(true);
            SetBackgroundMask(_spotifyVisualizationMasks, display, visualizer || (fallback && window.LiveFallbackVisible));
            if (!fallback) window.SetLiveFallback(false);
        }
    }

    internal static bool UsesLiveFallback(bool connectedLiveDisplay, bool videoVisible, bool visualizerVisible) =>
        connectedLiveDisplay && !videoVisible && !visualizerVisible;

    public void Refresh()
    {
        if (_disposed)
            return;
        var screens = Forms.Screen.AllScreens;
        var inventory = string.Join("|", screens.Select(s => $"{s.DeviceName}:{s.Bounds}:{s.Primary}"));
        if (inventory != _displayInventory)
        {
            Telemetry.Info("DisplaysAvailable", new
            {
                Displays = screens.Select(s => new
                {
                    Name = s.DeviceName,
                    s.Primary,
                    s.Bounds.X,
                    s.Bounds.Y,
                    s.Bounds.Width,
                    s.Bounds.Height
                }).ToArray(),
                _options.DefaultDisplayName
            });
            _displayInventory = inventory;
        }
        foreach (var screen in screens)
        {
            if (_windows.ContainsKey(screen.DeviceName))
                continue;
            var window = new MainWindow(screen.DeviceName, DisplayOptions(screen.DeviceName));
            window.SetStandby(_standby);
            window.UpdateMediaCatalog(_mediaCatalog);
            window.AttachCalibration(_calibration);
            window.SetSubmenu(_submenu);
            window.CancelSubmenuRequested += () => CancelSubmenuRequested?.Invoke();
            window.LedGeometryChanged += UpdateLeds;
            window.TextEditingChanged += editing => TextEditingChanged?.Invoke(editing);
            window.RenameRequested += (surface, oldName, name) => RenameRequested?.Invoke(surface, oldName, name);
            window.SelectMediaRequested = (surface, screen, media) => SelectMediaRequested?.Invoke(surface, screen, media) ?? Task.FromResult(false);
            window.SaveFramingRequested = (screen, framing, token) => SaveFramingRequested?.Invoke(window.DisplayName, screen, framing, token) ??
                Task.FromException(new InvalidOperationException("Video framing persistence is unavailable."));
            _windows.Add(screen.DeviceName, window);
            Volatile.Write(ref _healthWindows, _windows.Values.ToArray());
            window.FormClosing += (_, args) =>
            {
                if (_disposed)
                    return;
                args.Cancel = true;
                CloseRequested?.Invoke();
            };
            window.Start();
            Telemetry.Info("DisplayWindowCreated", new
            {
                DisplayName = screen.DeviceName
            });
        }
        // Retain disconnected windows invisibly, ready for the same display to return.
        foreach (var window in _windows.Values)
            window.RefreshDisplay();
        RefreshLiveVisualizations();
        _captures.Refresh(_options, _windows.Values);
        _homeAssistant.Refresh(_options, _windows.Values);
        _textDisplay.Refresh(screens);
        UpdateLeds();
        var aliases = _options.DisplayAliases.Select(a => new
        {
            Alias = a.Key.Trim(),
            DisplayName = a.Value.Trim(),
            Available = screens.Any(s => string.Equals(s.DeviceName, a.Value.Trim(), StringComparison.OrdinalIgnoreCase))
        }).ToArray();
        var aliasInventory = JsonSerializer.Serialize(aliases);
        if (_aliasInventory != aliasInventory)
        {
            Telemetry.Info("DisplayAliasesAvailable", new
            {
                Aliases = aliases
            });
            foreach (var alias in aliases.Where(a => !a.Available))
                Telemetry.Warning("DisplayAliasUnavailable", alias);
            _aliasInventory = aliasInventory;
        }
        var defaultDisplay = OutputSelection.Display(null, _options.DefaultDisplayName,
            screens.Select(s => s.DeviceName).ToArray(), Forms.Screen.PrimaryScreen?.DeviceName, _options.DisplayAliases);
        if (defaultDisplay is null)
        {
            if (_defaultDisplayFailure != (_options.DefaultDisplayName ?? "<system-default>"))
                Telemetry.Warning("DefaultDisplayUnavailable", new
                {
                    _options.DefaultDisplayName,
                    RetrySeconds = 1
                });
            _defaultDisplayFailure = _options.DefaultDisplayName ?? "<system-default>";
        }
        else if (_defaultDisplayFailure is not null)
        {
            Telemetry.Info("DefaultDisplayRestored", new
            {
                DisplayName = defaultDisplay
            });
            _defaultDisplayFailure = null;
        }
    }

    private void DisplaySettingsChanged(object? sender, EventArgs args)
    {
        if (!_disposed && !_dispatcher.HasShutdownStarted)
            _dispatcher.BeginInvoke(new Action(Refresh));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
        _textDisplay.Dispose();
        RemoveRestoreIcon();
        SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        await _leds.DisposeAsync();
        await _homeAssistant.DisposeAsync();
        await _captures.DisposeAsync();
        await _visualizations.DisposeAsync();
        await Task.WhenAll(_windows.Values.Select(window => window.ShutdownWindowAsync()));
        _windows.Clear();
        Volatile.Write(ref _healthWindows, []);
    }
}
