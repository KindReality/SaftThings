using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Experience;

internal static class CaptureChecks
{
    internal static async Task Run()
    {
        var defaults = new CaptureOptions(); defaults.Validate();
        Check(defaults.Mute && defaults.Volume == 100, "Capture uses the existing Mute/Volume convention and starts muted.");
        foreach (var value in new[] { -1d, 101, double.NaN })
        { try { (defaults with { Volume = value }).Validate(); throw new Exception("Invalid capture volume accepted."); } catch (ArgumentException) { } }
        var folder = Path.Combine(Path.GetTempPath(), "SaftCapture-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            var browser = Path.Combine(folder, "browser");
            CapturePermissions.Prepare(browser, "http://127.0.0.1:40123");
            CapturePermissions.Prepare(browser, "http://127.0.0.1:40124");
            using (var preferences = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(browser, "Default", "Preferences"))))
            {
                var camera = preferences.RootElement.GetProperty("profile").GetProperty("content_settings").GetProperty("exceptions").GetProperty("media_stream_camera");
                Check(camera.EnumerateObject().Count() == 1 && camera.GetProperty("http://127.0.0.1:40124,*").GetProperty("setting").GetInt32() == 1,
                    "Capture permissions are limited to its current loopback origin without accumulating old ports.");
            }
            try { CapturePermissions.Prepare(browser, "https://example.com"); throw new Exception("External capture permission allowed."); } catch (ArgumentException) { }
            var path = Path.Combine(folder, "settings.json");
            var mask = ScreenOptions.New([], "visualization") with { Points = new() { Enabled = true, TopLeft = new(.1, .2) } };
            var video = ScreenOptions.New([mask]);
            var options = new ExperienceOptions { ConfigurationMode = true, DisplayScreens = new() { ["DISPLAY"] = [mask, video] } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(options));
            var store = new PointConfigurationStore(path);
            var capture = await store.AddScreenAsync("DISPLAY", type: "capture");
            var updated = ExperienceOptions.Parse(await File.ReadAllTextAsync(path));
            Check(capture.IsCapture && capture.IsBackgroundMask && capture.Id == mask.Id && capture.Points.Vertices.SequenceEqual(mask.Points.Vertices) && capture.Name == "capture" && updated.ScreensFor("DISPLAY").Last().Id == video.Id,
                "Capture replaces the existing background source, preserves its mask points/identity, and stays behind videos.");
            Check(DisplayBackground.For("DISPLAY", updated).A == 0, "A capture background automatically makes the Experience display transparent.");
            try { await store.AddScreenAsync("DISPLAY", type: "capture"); throw new Exception("Duplicate capture accepted."); } catch (InvalidOperationException) { }
            var solid = ExperienceOptions.Parse(await store.SetBackgroundAsync("DISPLAY", false, "#000000"));
            Check(!solid.ScreensFor("DISPLAY").Any(s => s.IsCapture) && solid.ScreensFor("DISPLAY").First().IsBackgroundMask,
                "Choosing a solid background stops capture while preserving the global mask.");
            var fresh = ScreenOptions.New([], "capture");
            Check(fresh.Points.TopLeft == new ScreenPoint(0, 0), "New capture masks begin full display.");
        }
        finally { Directory.Delete(folder, true); }
        await BackgroundChecks.OnDispatcher(async () =>
        {
            var radioPlayers = new List<Player>();
            var antennaProvider = new StreamingProvider(CaptureStreamingBrowser.ProviderId, "Antenna", "");
            var antennaSurface = new CaptureSurface();
            await using (var streaming = new StreamingManager(_ => new CaptureStreamingBrowser(defaults, (settings, _) =>
            {
                var player = new Player { Options = settings };
                radioPlayers.Add(player);
                return player;
            })))
            {
                var state = await streaming.SelectAsync(antennaProvider, antennaSurface, () => false, CancellationToken.None);
                Check(state.ActiveProviderId == "antenna" && state.WindowReady && radioPlayers[0].Options?.Mute == false,
                    "Antenna activates the existing capture player and paired audio at full display size.");
                state = await streaming.AntennaCommandAsync("antenna_volume_down", CancellationToken.None);
                Check(state.Antenna?.Volume == 95 && radioPlayers[0].Options?.Volume == 95, "Antenna volume changes live without reopening capture.");
                state = await streaming.AntennaCommandAsync("antenna_mute", CancellationToken.None);
                Check(state.Antenna?.Muted == true && radioPlayers[0].Options?.Mute == true, "Antenna mute uses the existing capture audio control.");
                await streaming.AntennaCommandAsync("antenna_stop", CancellationToken.None);
                Check(radioPlayers[0].Disposed && streaming.State.ActiveProviderId is null, "Returning to normal Alpha releases the capture player.");
                state = await streaming.SelectAsync(antennaProvider, antennaSurface, () => false, CancellationToken.None);
                Check(radioPlayers.Count == 2 && state.Antenna?.Volume == 95 && state.Antenna?.Muted == true,
                    "Reopening capture retains its volume and mute preferences.");
            }
            var players = new List<Player>();
            await using var manager = new CaptureManager((_, _) => { var player = new Player(); players.Add(player); return player; });
            var output = new[] { ("DISPLAY", new Rectangle(0, 0, 1920, 1080), (nint)0) };
            manager.Refresh(defaults, output); manager.Refresh(defaults, output);
            Check(players.Count == 1 && manager.Ready("DISPLAY"), "One capture player is retained across refreshes.");
            manager.Refresh(defaults with { Mute = false, Volume = 37 }, output);
            Check(players.Count == 1 && players[0].Options?.Mute == false && players[0].Options?.Volume == 37, "Mute and volume change without restarting capture.");
            await manager.SuppressAsync("DISPLAY", true); manager.Refresh(defaults, output);
            Check(players[0].Disposed && players.Count == 1, "A YouTube background can suppress capture and release the input.");
            await manager.SuppressAsync("DISPLAY", false); manager.Refresh(defaults, output);
            Check(players.Count == 2, "Stopping YouTube can restore the configured capture background.");
            manager.SetStandby(true); manager.Refresh(defaults, output);
            Check(players[1].Disposed && players.Count == 2, "Minimize/standby releases the capture device and hides its browser.");
            manager.SetStandby(false); manager.Refresh(defaults, output);
            Check(players.Count == 3, "Restore reopens capture.");
            manager.Refresh(defaults, []); Check(players[2].Disposed, "Removing/disconnecting the display stops the owned player.");
            var captures = 0; var switches = 0;
            using var keys = new ApplicationHotkeys(() => switches++, () => { }, () => { }, () => true) { AddCaptureScreen = () => captures++ };
            void Send(int id) => SendMessage(keys.Handle, 0x312, id, (nint)(0x43 << 16));
            keys.Register(true); Send(ApplicationHotkeys.CaptureId); Send(ApplicationHotkeys.ConfigurationId);
            Check(captures == 0 && switches == 1, "Bare C continues switching to Controller outside the Add submenu.");
            keys.Register(true, submenu: ConfigurationSubmenu.AddScreen); Send(ApplicationHotkeys.ConfigurationId); Send(ApplicationHotkeys.CaptureId);
            Check(captures == 1 && switches == 1 && ConfigurationSubmenuChoices.Text(ConfigurationSubmenu.AddScreen).Contains("C: capture"), "A then C adds capture without switching applications and is shown in the submenu.");
            keys.Register(true, editingText: true); Send(ApplicationHotkeys.CaptureId);
            Check(captures == 1, "Capture shortcuts are released while typing.");
        });
    }
    internal static async Task HostLive()
    {
        await BackgroundChecks.OnDispatcher(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "SaftCaptureHost-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            var priorNetwork = Environment.GetEnvironmentVariable(PhotoBooth.Networking.LocalTestNetwork.Variable);
            var priorProfile = Environment.GetEnvironmentVariable("SaftThingsProfile");
            Environment.SetEnvironmentVariable(PhotoBooth.Networking.LocalTestNetwork.Variable, "127.0.0.3");
            Environment.SetEnvironmentVariable("SaftThingsProfile", "Preview");
            try
            {
                int UdpPort() { using var socket = new System.Net.Sockets.UdpClient(0); return ((System.Net.IPEndPoint)socket.Client.LocalEndPoint!).Port; }
                var commands = UdpPort(); var events = UdpPort(); while (commands == events) events = UdpPort();
                int inventory; var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start(); inventory = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
                var display = System.Windows.Forms.Screen.PrimaryScreen!.DeviceName;
                var mask = ScreenOptions.New([], "capture"); var mat = ScreenOptions.New([mask], "mat");
                var options = new ExperienceOptions
                {
                    ConfigurationMode = false, GraphicsDebugLayerEnabled = false,
                    Spotify = new() { Enabled = false }, ControllerSupervisionEnabled = false, LocalController = new() { Enabled = false },
                    VideoDirectory = root, AudioDirectory = root, UdpCommandsPort = commands, UdpEventsPort = events, InventoryPort = inventory, UdpSendAttempts = 1,
                    DisplayScreens = System.Windows.Forms.Screen.AllScreens.ToDictionary(s => s.DeviceName, s => s.DeviceName == display ? new List<ScreenOptions> { mask, mat } : []),
                    DisplayBackgrounds = System.Windows.Forms.Screen.AllScreens.ToDictionary(s => s.DeviceName, _ => new DisplayBackgroundOptions { IsTransparent = true })
                };
                var path = Path.Combine(root, "appsettings.json"); await File.WriteAllTextAsync(path, JsonSerializer.Serialize(options));
                await using (var host = new ExperienceHost(System.Windows.Threading.Dispatcher.CurrentDispatcher, path, () => false))
                {
                    host.Start(); var deadline = DateTimeOffset.UtcNow.AddSeconds(35);
                    while (!host.CaptureHealth.Any(h => h.Display == display && h.State == "Playing" && h.Frames >= 30))
                    {
                        if (DateTimeOffset.UtcNow >= deadline) throw new Exception("Capture host failed: " + JsonSerializer.Serialize(host.CaptureHealth));
                        await Task.Delay(100);
                    }
                    var window = host.DisplayWindows.Single(w => w.DisplayName == display);
                    Check(window.Visible && window.Bounds == System.Windows.Forms.Screen.PrimaryScreen.Bounds && window.State != RendererState.Failed,
                        "Experience presents physical capture beneath its full-display surface and foreground mat.");
                    Check(ExperienceOptions.Parse(await File.ReadAllTextAsync(path)).ScreensFor(display).First().IsCapture,
                        "Host startup preserves the capture definition and source mask.");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(PhotoBooth.Networking.LocalTestNetwork.Variable, priorNetwork);
                Environment.SetEnvironmentVariable("SaftThingsProfile", priorProfile); Directory.Delete(root, true);
            }
        }, timeoutSeconds: 50);
    }
    internal static async Task Live(bool fake = false)
    {
        var profile = Environment.GetEnvironmentVariable("SaftThingsProfile"); Environment.SetEnvironmentVariable("SaftThingsProfile", "Preview");
        try
        {
            await using var player = new CapturePlayer(new() { Mute = true }, "capture-smoke", fake ? ["--use-fake-device-for-media-stream"] : []);
            Console.WriteLine("Selected capture source: " + player.SelectedVideoName);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (player.Frames < 30)
            {
                player.Place(new(80, 80, 640, 360), 0);
                if (player.HasExited || player.Status.StartsWith("Capture error") || DateTimeOffset.UtcNow >= deadline) throw new Exception("Capture smoke failed: " + player.Status);
                await Task.Delay(100);
            }
            Check(player.Frames >= 30, $"{(fake ? "Synthetic" : "Physical USB")} capture delivered {player.Frames} frames; mute is enabled.");
            if (!fake)
            {
                player.Update(new() { Mute = false, Volume = 0 });
                deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!player.AudioActive)
                {
                    if (player.Status.StartsWith("Capture error") || DateTimeOffset.UtcNow >= deadline) throw new Exception("Capture audio smoke failed: " + player.Status);
                    await Task.Delay(100);
                }
                Check(player.AudioActive, "Unmuting opens the paired capture audio input; test volume is zero.");
                player.Update(new() { Mute = true });
                deadline = DateTimeOffset.UtcNow.AddSeconds(5);
                while (player.AudioActive && DateTimeOffset.UtcNow < deadline) await Task.Delay(100);
                Check(!player.AudioActive, "Muting releases capture audio while video keeps playing.");
            }
        }
        finally { Environment.SetEnvironmentVariable("SaftThingsProfile", profile); }
    }
    private sealed class CaptureSurface : IBackgroundSurface
    {
        public string DisplayName => "DISPLAY";
        public Rectangle Bounds => new(0, 0, 1920, 1080);
        public nint Handle => 0;
        public bool Available => true;
        public Task FadeAsync(bool fadeOut, double seconds, CancellationToken cancellation) => Task.CompletedTask;
    }
    private sealed class Player : ICapturePlayer
    {
        internal bool Disposed; internal CaptureOptions? Options;
        public bool HasExited => Disposed;
        public string Status => "Playing";
        public long Frames => 1;
        public DateTimeOffset LastProgressUtc => DateTimeOffset.UtcNow;
        public void Place(Rectangle bounds, nint experience) { }
        public void Update(CaptureOptions options) => Options = options;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, uint message, nint w, nint l);
}
