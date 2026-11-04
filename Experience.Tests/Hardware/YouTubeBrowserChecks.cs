using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Experience;
using PhotoBooth.Diagnostics;
using PhotoBooth.Networking;
using Forms = System.Windows.Forms;

internal static class YouTubeBrowserChecks
{
    internal static async Task Run()
    {
        var previous = Environment.GetEnvironmentVariable(LocalTestNetwork.Variable);
        Environment.SetEnvironmentVariable(LocalTestNetwork.Variable, "127.0.0.3");
        try { await BackgroundChecks.OnDispatcher(Check); }
        finally { Environment.SetEnvironmentVariable(LocalTestNetwork.Variable, previous); }
    }
    private static async Task Check()
    {
        var root = Path.Combine(Path.GetTempPath(), "YouTubeCommands-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        using var events = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        using var commands = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var inventory = new TcpListener(IPAddress.Loopback, 0); inventory.Start();
        var display = Forms.Screen.PrimaryScreen!.DeviceName;
        var options = new ExperienceOptions
        {
            DeveloperMode = true, DeviceName = "background-client", LocalController = new() { Enabled = false },
            VideoDirectory = root, AudioDirectory = root, UdpCommandsPort = ((IPEndPoint)commands.Client.LocalEndPoint!).Port,
            UdpEventsPort = ((IPEndPoint)events.Client.LocalEndPoint!).Port, InventoryPort = ((IPEndPoint)inventory.LocalEndpoint).Port,
            TransitionOutSeconds = .2, TransitionInSeconds = .2, YouTube = new() { BrowserProfileDirectory = Path.Combine(root, "Browser"), ReadyTimeoutSeconds = 35 },
            DisplayBackgrounds = Forms.Screen.AllScreens.ToDictionary(s => s.DeviceName, _ => new DisplayBackgroundOptions { IsTransparent = true }),
            DisplayScreens = Forms.Screen.AllScreens.ToDictionary(s => s.DeviceName, _ => new List<ScreenOptions>())
        };
        commands.Dispose(); inventory.Stop();
        var path = Path.Combine(root, "appsettings.json");
        var config = JsonSerializer.SerializeToNode(options)!; config["Telemetry"] = JsonSerializer.SerializeToNode(new TelemetryOptions { Directory = Path.Combine(root, "logs") });
        await File.WriteAllTextAsync(path, config.ToJsonString()); Telemetry.Start("Experience-YouTubeTest", path);
        try
        {
            await using (var host = new ExperienceHost(System.Windows.Threading.Dispatcher.CurrentDispatcher, path))
            {
                host.Start();
                var sender = new BroadcastOptions { DeviceName = "background-controller", UdpCommandsPort = options.UdpCommandsPort, UdpEventsPort = options.UdpEventsPort, UdpSendAttempts = 1 };
                async Task Send(object body, string id) => await UdpBroadcastSender.SendAsync(BroadcastEnvelope.Create(sender, "command", options.DeviceName, body, id), sender);
                async Task WaitEvent(string name)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                    while (true)
                    {
                        var received = await events.ReceiveAsync(timeout.Token);
                        var packet = BroadcastEnvelope.Parse(received.Buffer);
                        if (packet.Type != "event") continue;
                        if (packet.Body.TryGetProperty("event", out var value))
                        {
                            if (value.GetString() == "youtube.failed") throw new Exception("YouTube playback failed; inspect the isolated test log in " + root);
                            if (value.GetString() == name) return;
                        }
                    }
                }
                await Send(new { experience = "background", command = "fadeOut", durationSeconds = .1, displayName = display }, "manual-black");
                await Task.Delay(250);
                await Send(new { experience = "background", command = "fadeIn", durationSeconds = .1, displayName = display }, "manual-clear");
                await Task.Delay(250);
                await Send(new { experience = "youtube", value = "L3Dp4oGkn3k", displayName = display, loop = true, mute = true, volume = 20 }, "youtube-play");
                await WaitEvent("youtube.playing");
                BackgroundChecks.Check(true, "Real UDP YouTube play starts the browser and confirms actual Playing after the automatic fades.");
                await Send(new { experience = "youtube", value = "L3Dp4oGkn3k", displayName = display, loop = true, mute = true, volume = 20 }, "youtube-repeat");
                await Task.Delay(2000);
                await Send(new { experience = "youtube", command = "stop", displayName = display }, "youtube-stop");
                await WaitEvent("youtube.stopped");
                BackgroundChecks.Check(true, "Real UDP YouTube stop closes the owned browser and restores the underlying background.");
            }
            Telemetry.Stop();
            var lines = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).SelectMany(File.ReadLines).ToArray();
            BackgroundChecks.Check(lines.Count(l => l.Contains("\"Event\":\"YouTubePlaybackConfirmed\"")) == 1 && lines.Any(l => l.Contains("YouTubePlaybackAlreadyRequested")) && lines.Any(l => l.Contains("BackgroundFadeCompleted")),
                "Real host logs background fades and preserves playback on a repeated loop command.");
            Console.WriteLine("YouTube smoke-test evidence: " + root);
        }
        finally { Telemetry.Stop(); }
    }
}
