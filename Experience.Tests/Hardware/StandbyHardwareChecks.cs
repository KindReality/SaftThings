using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Threading;
using Experience;
using PhotoBooth.Networking;
using PhotoBooth.Windows;
using Forms = System.Windows.Forms;

internal static class StandbyHardwareChecks
{
    internal static async Task Run(bool visualization = false, bool pairedMinimizeOnly = false)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = Environment.GetEnvironmentVariable(LocalTestNetwork.Variable);
        Environment.SetEnvironmentVariable(LocalTestNetwork.Variable, "127.0.0.3");
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                var root = Path.Combine(Path.GetTempPath(), "Standby-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
                Dictionary<string, byte[]>? preferences = null;
                try
                {
                    if (visualization)
                    {
                        Check(!Process.GetProcesses().Any(p => { using (p) return p.ProcessName.StartsWith("G-Force Standalone", StringComparison.OrdinalIgnoreCase); }), "No independent G-Force process is disturbed");
                        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundSpectrum", "G-Force");
                        preferences = Directory.GetFiles(directory, "*.txt").ToDictionary(p => p, File.ReadAllBytes);
                        var standalone = Path.Combine(directory, "Preferences (Standalone).txt");
                        var original = System.Text.Encoding.Latin1.GetString(preferences[standalone]);
                        File.WriteAllBytes(standalone, System.Text.Encoding.Latin1.GetBytes(original.Replace("G-Force.AutoLaunchToolbar = 1", "G-Force.AutoLaunchToolbar = 0")));
                    }
                    Forms.Form? controllerWorkspace = null;
                    Action? restoreTogether = null;
                    using var controller = new ConfigurationShortcut("Controller", () => false, _ => { }, () => { controllerWorkspace?.Activate(); controllerWorkspace?.Focus(); }, restoreTogether: () => restoreTogether?.Invoke());
                    int restoreRequests = 0;
                    restoreTogether = () => { restoreRequests++; controller.SetStandby(false); };
                    controller.SetStandby(true, minimizedTogether: true);
                    if (!pairedMinimizeOnly)
                        File.Copy(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.tools/priority-fixture.mp4")), Path.Combine(root, "Sample.mp4"));
                    var display = Forms.Screen.PrimaryScreen!.DeviceName;
                    var options = new ExperienceOptions { DeveloperMode = !visualization, ConfigurationMode = true, DeviceName = "standby-client", LocalController = new() { Enabled = false }, VideoDirectory = root,
                        UdpCommandsPort = FreeUdp(), UdpEventsPort = FreeUdp(), InventoryPort = FreeTcp(), TransitionInSeconds = .05, TransitionOutSeconds = .1,
                        DisplayScreens = new() { [display] = [new() { Id = "video", Name = "video" }] } };
                    if (visualization) options.DisplayScreens[display].Add(new() { Id = "visual", Name = "gforce", Type = "visualization" });
                    var path = Path.Combine(root, "appsettings.json"); await File.WriteAllTextAsync(path, JsonSerializer.Serialize(options));
                    await using (var host = new ExperienceHost(dispatcher, path))
                    {
                        host.Start();
                        host.FocusExperience();
                        bool PairedMinimized() => host.InStandby && host.DisplayWindows.All(w => !w.Visible) && host.RestoreTrayVisible;
                        Check(PairedMinimized(), "Experience starting during paired minimize retains a notification-area restore icon");
                        await Task.Delay(150);
                        Check(restoreRequests == 0, "Programmatic startup focus does not restore a minimized pair");
                        controller.SetStandby(true); await Until(() => !host.RestoreTrayVisible && host.DisplayWindows.All(w => !w.Visible));
                        Check(host.InStandby, "Explicit pause remains hidden after paired minimize ends");
                        controller.SetStandby(false);
                        await Until(() => !host.InStandby && host.DisplayWindows.All(w => w.Visible && w.WindowState == Forms.FormWindowState.Normal));
                        controller.SetStandby(true, minimizedTogether: true);
                        await Until(PairedMinimized);
                        await Task.Delay(1200);
                        Check(restoreRequests == 0 && PairedMinimized(), "Paired minimize retains the notification-area restore icon across display polling");
                        host.RestoreFromTray(); // Same action as clicking the Experience notification-area icon.
                        await Until(() => restoreRequests > 0 && !host.InStandby && !host.RestoreTrayVisible && host.DisplayWindows.All(w => w.Visible && w.WindowState == Forms.FormWindowState.Normal));
                        Check(true, "Restoring the Experience notification-area icon requests paired restore and restores all display windows");
                        if (pairedMinimizeOnly) { done.TrySetResult(); return; }
                        var renderer = host.DisplayWindows.Single(w => w.DisplayName == display).Renderer!;
                        var visualId = 0;
                        if (visualization)
                        {
                            await Until(() => host.VisualizationProcessIds.Length == 1 && GForceWindow.Find(host.VisualizationProcessIds[0], GForceWindow.FullscreenClass) != 0, 30);
                            visualId = host.VisualizationProcessIds[0];
                        }
                        await Send("start"); await PlaybackReady();
                        controller.SetStandby(true); await Until(() => host.InStandby);
                        await Task.Delay(200); var paused = (await renderer.SnapshotAsync()).Single(s => s.Id == "video");
                        await Send("ignored-during-standby");
                        await Task.Delay(5200);
                        foreach (var window in host.DisplayWindows) window.RefreshDisplay();
                        var held = (await renderer.SnapshotAsync()).Single(s => s.Id == "video");
                        Check(Math.Abs(held.Position - paused.Position) < .04 && held.Frames == paused.Frames && held.RequestId == "start", "Native decoder and frame transfers pause; incoming commands do not replace paused playback");
                        Check(host.DisplayWindows.All(w => !w.Visible) && host.RendererHealth.All(h => h.Suspended && h.Status != "Stalled"), "All displays stay hidden across polling and standby is excluded from stall recovery");
                        if (visualization) Check(host.VisualizationProcessIds.Single() == visualId && GForceWindow.Find(visualId, GForceWindow.FullscreenClass) == 0, "Owned G-Force is hidden during standby without terminating its process");
                        using var workspace = new Forms.Form { Text = "Standby restore focus check", ShowInTaskbar = false, TopMost = true, Size = new(240, 100) };
                        controllerWorkspace = workspace;
                        workspace.Show(); workspace.Activate(); workspace.Focus();
                        await GForceFullscreenChecks.FocusForTest(workspace.Handle);
                        await Until(() => GetForegroundWindow() == workspace.Handle);
                        controller.SetStandby(false); await Until(() => !host.InStandby);
                        await Until(async () => (await renderer.SnapshotAsync()).Single(s => s.Id == "video").Frames > held.Frames + 3);
                        if (visualization) Check(host.VisualizationProcessIds.Single() == visualId && GForceWindow.Find(visualId, GForceWindow.FullscreenClass) != 0, "G-Force returns in fullscreen using the same process");
                        Check(host.DisplayWindows.All(w => w.Visible), "Restore resumes existing playback and reveals available display windows");
                        await Until(() => GetForegroundWindow() == workspace.Handle);
                        await Task.Delay(500);
                        Check(GetForegroundWindow() == workspace.Handle, "Restoring Experience in configuration mode leaves focus on the Controller workspace");
                        controller.SetStandby(true); await Until(() => host.InStandby);
                        Check(true, "Experience can shut down cleanly while paused");

                        async Task PlaybackReady() => await Until(async () => (await renderer.SnapshotAsync()).Any(s => s.Frames > 3 && s.Opacity > .95));
                        async Task Send(string id)
                        {
                            var sender = new BroadcastOptions { DeviceName = "standby-controller", UdpCommandsPort = options.UdpCommandsPort, UdpEventsPort = options.UdpEventsPort, UdpSendAttempts = 1 };
                            await UdpBroadcastSender.SendAsync(BroadcastEnvelope.Create(sender, "command", options.DeviceName,
                                new { experience = "video", value = "Sample.mp4", screen = display + "/video", loop = true, mute = true }, id), sender);
                        }
                    }
                    controller.SetStandby(false);
                    await CheckAudio(root);
                    done.TrySetResult();
                }
                catch (Exception ex) { done.TrySetException(ex); }
                finally
                {
                    if (preferences is not null) foreach (var (path, content) in preferences) File.WriteAllBytes(path, content);
                    Directory.Delete(root, true); dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        try { await done.Task.WaitAsync(TimeSpan.FromSeconds(65)); }
        finally { thread.Join(3000); Environment.SetEnvironmentVariable(LocalTestNetwork.Variable, previous); }
    }
    private static async Task CheckAudio(string root)
    {
        var inventory = AudioManager.ReadInventory();
        if (inventory.Devices.Length == 0) { Console.WriteLine("SKIP Native audio: no render endpoint"); return; }
        var device = inventory.Devices.FirstOrDefault(d => d.Id == inventory.DefaultId) ?? inventory.Devices[0];
        var path = Path.Combine(root, "Silence.wav");
        using (var file = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(48000, 16, 1))) file.Write(new byte[48000 * 2 * 10], 0, 48000 * 2 * 10);
        var request = new ExperienceRequest { Experience = "audio", Value = "Silence.wav", Mute = true, RequestId = "standby-audio" };
        var options = new ExperienceOptions();
        using (var playback = new AudioPlayback(device, path, request, options))
        {
            playback.Start((_, _) => { }); await Until(() => playback.PositionSeconds > .1);
            playback.SetPaused(true); await Task.Delay(100); var position = playback.PositionSeconds;
            await Task.Delay(350); Check(Math.Abs(playback.PositionSeconds - position) < .01, "WASAPI single-output audio pauses at its existing position");
            playback.SetPaused(false); await Until(() => playback.PositionSeconds > position + .1);
            Check(true, "Single-output audio resumes without restarting");
        }
        using (var group = new CoordinatedAudioPlayback([device, device], path, request, options))
        {
            await group.Prepared; group.Start((_, _) => { }); await Until(() => group.PositionSeconds > .15);
            group.SetPaused(true); await Task.Delay(150); var position = group.PositionSeconds;
            await Task.Delay(400); Check(Math.Abs(group.PositionSeconds - position) < .02, "Coordinated outputs pause their common timeline together");
            group.SetPaused(false); await Until(() => group.PositionSeconds > position + .15);
            Check(group.ActiveOutputCount == 2, "Coordinated audio resumes both streams with no clock timeout");
            group.SetPaused(true);
        }
    }
    private static Task Until(Func<bool> ready, int seconds = 10) => Until(() => Task.FromResult(ready()), seconds);
    private static async Task Until(Func<Task<bool>> ready, int seconds = 10)
    { var clock = Stopwatch.StartNew(); while (!await ready()) { if (clock.Elapsed.TotalSeconds > seconds) throw new TimeoutException("Standby state did not arrive."); await Task.Delay(15); } }
    private static int FreeUdp() { using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)socket.Client.LocalEndPoint!).Port; }
    private static int FreeTcp() { using var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); return ((IPEndPoint)socket.LocalEndpoint).Port; }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
