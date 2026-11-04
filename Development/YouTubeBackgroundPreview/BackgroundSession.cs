using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SaftThings.Development;

// Development proof of concept. Owns a separate browser process/profile, never the user's normal browser.
internal sealed class BackgroundSession : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _server;
    private readonly Process _browser;
    private readonly string _route = "/" + Guid.NewGuid().ToString("N") + "/";
    private readonly string _page;
    internal string Status { get; private set; } = "Waiting for YouTube";
    internal double Position { get; private set; }
    internal DateTime LastReport { get; private set; }
    internal nint Window => _browser.HasExited ? 0 : FindWindow(_browser.Id);
    internal bool SigningIn { get; }

    internal BackgroundSession(YouTubeVideo video, bool mute, bool loop, int volume, bool signIn, string profile)
    {
        SigningIn = signIn;
        // Bind loopback only, with an unguessable per-run route. No URL ACL or firewall setup.
        for (var attempt = 0; ; attempt++)
        {
            using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
            var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
            _listener.Prefixes.Clear(); _listener.Prefixes.Add($"http://127.0.0.1:{number}/");
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 4) { }
        }
        var origin = _listener.Prefixes.Single().TrimEnd('/');
        _page = video.Page(origin, _route, mute, loop, volume);
        _server = ServeAsync();
        try
        {
            Directory.CreateDirectory(profile);
            var chrome = new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe")
            }.FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("Install Google Chrome to run this sign-in prototype.");
            var start = new ProcessStartInfo(chrome) { UseShellExecute = false };
            foreach (var argument in new[] { "--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check", "--disable-background-mode",
                "--disable-backgrounding-occluded-windows", "--disable-features=CalculateNativeWinOcclusion",
                "--app=" + (signIn ? "https://www.youtube.com/" : origin + _route) }) start.ArgumentList.Add(argument);
            if (!signIn) start.ArgumentList.Add("--start-fullscreen");
            _browser = Process.Start(start) ?? throw new InvalidOperationException("Chrome could not start.");
        }
        catch { _lifetime.Cancel(); _listener.Close(); throw; }
    }
    private async Task ServeAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync().WaitAsync(_lifetime.Token);
                try
                {
                    context.Response.Headers["Cache-Control"] = "no-store";
                    if (context.Request.HttpMethod != "GET") context.Response.StatusCode = 405;
                    else if (context.Request.Url!.AbsolutePath == _route)
                    {
                        context.Response.ContentType = "text/html; charset=utf-8";
                        await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(_page), _lifetime.Token);
                    }
                    else if (context.Request.Url.AbsolutePath == _route + "report")
                    {
                        Status = context.Request.QueryString["state"] ?? "Unknown";
                        if (double.TryParse(context.Request.QueryString["time"], System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var seconds)) Position = seconds;
                        LastReport = DateTime.UtcNow;
                        context.Response.StatusCode = 204;
                    }
                    else context.Response.StatusCode = 404;
                }
                finally { context.Response.Close(); }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
        catch (Exception ex) { Status = "Preview server failed: " + ex.Message; }
    }
    internal void Place(Rectangle bounds, nint experience)
    {
        var hwnd = Window;
        if (hwnd == 0) return;
        var style = GetWindowLongPtr(hwnd, -16).ToInt64();
        SetWindowLongPtr(hwnd, -16, (nint)(style & ~(0x00C00000L | 0x00040000L | 0x00800000L)));
        SetWindowPos(hwnd, experience != 0 ? experience : (nint)(-2), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x4070);
    }
    internal void Interact(Rectangle workingArea)
    {
        var hwnd = Window;
        if (hwnd == 0) return;
        SetWindowPos(hwnd, -2, workingArea.X + 40, workingArea.Y + 60, Math.Max(640, workingArea.Width - 80), Math.Max(480, workingArea.Height - 120), 0x4040);
        SetForegroundWindow(hwnd);
    }
    internal static nint ExperienceWindow(string display)
    {
        nint result = 0;
        var pids = Process.GetProcessesByName("Experience").Select(p => {using(p)return p.Id;}).ToHashSet();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            var title = new StringBuilder(256); GetWindowText(hwnd, title, title.Capacity);
            if (pids.Contains((int)pid) && title.ToString() == "Experience — " + display) result = hwnd;
            return true;
        }, 0);
        return result;
    }
    private static nint FindWindow(int pid)
    {
        nint result = 0;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner == pid && IsWindowVisible(hwnd)) {result = hwnd; return false;}
            return true;
        }, 0);
        return result;
    }
    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel(); _listener.Close();
        var hwnd = Window;
        if (hwnd != 0) PostMessage(hwnd, 0x10, 0, 0);
        if (!_browser.HasExited)
        {
            try { await _browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { if (!_browser.HasExited) _browser.Kill(entireProcessTree: true); }
        }
        _browser.Dispose(); await _server; _lifetime.Dispose();
    }
    internal static void Minimize(nint hwnd) {if(hwnd != 0) ShowWindowAsync(hwnd, 6);}
    internal static void Restore(nint hwnd) {if(hwnd != 0) ShowWindowAsync(hwnd, 4);}
    internal static void ShowControls(nint hwnd) => SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x4013);
    private delegate bool Callback(nint hwnd, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
}
