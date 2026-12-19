using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Experience;

internal static class HomeAssistantBackgroundChecks
{
    internal static async Task Run()
    {
        var settings = new HomeAssistantOptions { DashboardUrl = "http://homeassistant.example.test:8123/dashboard-nexus/0" }; settings.Validate();
        new HomeAssistantOptions().Validate();
        foreach (var invalid in new[] { "javascript:alert(1)", "file:///C:/data", "https://user:password@example.com", " http://example.com" })
        { try { (settings with { DashboardUrl = invalid }).Validate(); throw new Exception("Invalid dashboard URL accepted."); } catch (ArgumentException) { } }
        var folder = Path.Combine(Path.GetTempPath(), "SaftHomeAssistant-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "settings.json");
            var mask = ScreenOptions.New([], "capture") with { Points = new() { Enabled = true, TopLeft = new(.1, .2) } };
            var video = ScreenOptions.New([mask]);
            var options = new ExperienceOptions { HomeAssistant = settings, ConfigurationMode = true, DisplayScreens = new() { ["DISPLAY"] = [mask, video] } };
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(options));
            var store = new PointConfigurationStore(path);
            var added = await store.AddScreenAsync("DISPLAY", type: "homeAssistant");
            var updated = ExperienceOptions.Parse(await File.ReadAllTextAsync(path));
            Check(added.IsHomeAssistant && added.IsBackgroundSource && added.IsBackgroundMask && added.Id == mask.Id && added.Points == mask.Points && added.Name == "homeassistant",
                "Home Assistant replaces the previous background while retaining its mask geometry and identity.");
            Check(updated.HomeAssistant == settings && updated.ScreensFor("DISPLAY").Last().Id == video.Id && DisplayBackground.For("DISPLAY", updated).A == 0,
                "Nexus URL is preserved, the display is transparent, and foreground video stays above it.");
            try { await store.AddScreenAsync("DISPLAY", type: "homeAssistant"); throw new Exception("Duplicate HA accepted."); } catch (InvalidOperationException) { }
            var solid = ExperienceOptions.Parse(await store.SetBackgroundAsync("DISPLAY", false, "#FFFFFF"));
            Check(!solid.ScreensFor("DISPLAY").Any(s => s.IsHomeAssistant) && solid.ScreensFor("DISPLAY").First().IsBackgroundMask,
                "Black/white background selection stops Home Assistant and retains the global mask.");
            try { (updated with { HomeAssistant = new() }).Validate(); throw new Exception("Missing dashboard URL accepted with an active source."); } catch (ArgumentException) { }
        }
        finally { Directory.Delete(folder, true); }
        await BackgroundChecks.OnDispatcher(async () =>
        {
            var windows = new List<Window>();
            await using var manager = new HomeAssistantManager(_ => { var window = new Window(); windows.Add(window); return window; });
            var outputs = new[] { ("DISPLAY", new Rectangle(0, 0, 1920, 1080), (nint)0) };
            manager.Refresh(settings, outputs); manager.Refresh(settings, outputs);
            Check(windows.Count == 1 && manager.Ready("DISPLAY") && manager.Health.State == "WindowReady", "One persistent browser is monitored without claiming authentication or HA connectivity.");
            manager.SetStandby(true); manager.Refresh(settings, outputs);
            Check(windows[0].Standby && !windows[0].Disposed && !manager.Ready("DISPLAY"), "Minimize hides the existing dashboard while retaining its browser and session.");
            manager.SetStandby(false); manager.Refresh(settings, outputs);
            Check(windows.Count == 1 && !windows[0].Standby && manager.Ready("DISPLAY"), "Restore reuses the dashboard window and its state.");
            await manager.SuppressAsync("DISPLAY", true); manager.Refresh(settings, outputs);
            Check(windows[0].Disposed && windows.Count == 1, "YouTube suppression closes only the owned Home Assistant browser.");
            await manager.SuppressAsync("DISPLAY", false); manager.Refresh(settings, outputs);
            Check(windows.Count == 2, "Stopping YouTube restores the configured Home Assistant source.");
            manager.Refresh(settings with { DashboardUrl = settings.DashboardUrl + "?view=1" }, outputs); manager.Refresh(settings with { DashboardUrl = settings.DashboardUrl + "?view=1" }, outputs);
            Check(windows[1].Disposed && windows.Count == 3, "Changing the URL replaces the source using the same saved browser profile.");
            manager.Refresh(settings, []); Check(windows[2].Disposed, "Deleting/disconnecting the screen closes its owned browser.");
            int additions = 0;
            using var keys = new ApplicationHotkeys(() => { }, () => { }, () => { }, () => true) { AddHomeAssistantScreen = () => additions++ };
            void Send() => SendMessage(keys.Handle, 0x312, ApplicationHotkeys.HomeAssistantId, (nint)(0x48 << 16));
            keys.Register(true); Send(); Check(additions == 0, "Bare H does not create a background.");
            keys.Register(true, submenu: ConfigurationSubmenu.AddScreen); Send();
            Check(additions == 1 && ConfigurationSubmenuChoices.Text(ConfigurationSubmenu.AddScreen).Contains("H: Home Assistant"), "A then H creates Home Assistant and appears in the Add submenu.");
            keys.Register(true, editingText: true); Send(); Check(additions == 1, "Typing releases the Home Assistant shortcut.");
            await manager.DisposeAsync(); manager.Refresh(settings, outputs); Check(windows.Count == 3, "Disposed background managers cannot reopen windows.");
        });
    }
    internal static async Task Connect(string url)
    {
        await using var window = new HomeAssistantWindow(new() { DashboardUrl = url });
        Console.WriteLine("Home Assistant sign-in window opened. Close it after signing in; the local browser profile retains the session.");
        var placed = false;
        while (!window.HasExited)
        {
            if (!placed && window.HasWindow) { window.Place(System.Windows.Forms.Screen.PrimaryScreen!.Bounds, 0); placed = true; }
            await Task.Delay(250);
        }
    }
    internal static async Task HostSmoke()
    {
        await BackgroundChecks.OnDispatcher(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "SaftHomeAssistantHost-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            var network = Environment.GetEnvironmentVariable(PhotoBooth.Networking.LocalTestNetwork.Variable);
            Environment.SetEnvironmentVariable(PhotoBooth.Networking.LocalTestNetwork.Variable, "127.0.0.3");
            var served = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var page = new BackgroundPageServer(uri =>
            {
                if (uri.AbsolutePath != "/nexus-fixture") return ("text/plain", []);
                served.TrySetResult();
                return ("text/html", System.Text.Encoding.UTF8.GetBytes("<!doctype html><title>Saft Things Dashboard Test</title><body style='background:#174d8a;color:white'>Home Assistant background fixture</body>"));
            });
            page.Start();
            try
            {
                int Port() { using var udp = new System.Net.Sockets.UdpClient(0); return ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port; }
                var commands = Port(); var events = Port(); while (commands == events) events = Port();
                var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); tcp.Start(); var inventory = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port; tcp.Stop();
                var display = System.Windows.Forms.Screen.PrimaryScreen!.DeviceName;
                var mask = ScreenOptions.New([], "homeAssistant"); var mat = ScreenOptions.New([mask], "mat");
                var options = new ExperienceOptions
                {
                    HomeAssistant = new() { DashboardUrl = page.Origin + "/nexus-fixture" }, ConfigurationMode = false, GraphicsDebugLayerEnabled = false,
                    Spotify = new() { Enabled = false }, ControllerSupervisionEnabled = false, LocalController = new() { Enabled = false },
                    VideoDirectory = root, AudioDirectory = root, UdpCommandsPort = commands, UdpEventsPort = events, InventoryPort = inventory, UdpSendAttempts = 1,
                    DisplayScreens = System.Windows.Forms.Screen.AllScreens.ToDictionary(s => s.DeviceName, s => s.DeviceName == display ? new List<ScreenOptions> { mask, mat } : []),
                    DisplayBackgrounds = System.Windows.Forms.Screen.AllScreens.ToDictionary(s => s.DeviceName, _ => new DisplayBackgroundOptions { IsTransparent = true })
                };
                var path = Path.Combine(root, "settings.json"); await File.WriteAllTextAsync(path, JsonSerializer.Serialize(options));
                await using var host = new ExperienceHost(System.Windows.Threading.Dispatcher.CurrentDispatcher, path, () => false);
                host.Start(); await served.Task.WaitAsync(TimeSpan.FromSeconds(30));
                var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (host.HomeAssistantHealth.State != "WindowReady") { if (DateTimeOffset.UtcNow >= deadline) throw new Exception("HA fixture window not ready."); await Task.Delay(100); }
                Check(host.DisplayWindows.Single(w => w.DisplayName == display).State != RendererState.Failed,
                    "Actual Experience host opens the configured dashboard URL beneath its display and mat layers.");
                host.SetStandby(true); await Task.Delay(100); host.SetStandby(false); await Task.Delay(1200);
                Check(host.HomeAssistantHealth.State == "WindowReady", "Actual dashboard browser survives coordinated minimize and restore.");
            }
            finally { Environment.SetEnvironmentVariable(PhotoBooth.Networking.LocalTestNetwork.Variable, network); Directory.Delete(root, true); }
        }, timeoutSeconds: 50);
    }
    private sealed class Window : IHomeAssistantWindow
    {
        internal bool Disposed, Standby;
        public bool HasExited => Disposed;
        public bool HasWindow => !Disposed;
        public bool IsHung => false;
        public void Place(Rectangle bounds, nint experience) { }
        public void SetStandby(bool standby) => Standby = standby;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, uint message, nint w, nint l);
}
