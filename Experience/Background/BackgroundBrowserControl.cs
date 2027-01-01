using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace Experience;

// Sequential CDP requests to this browser's private loopback endpoint only.
internal sealed class BackgroundBrowserControl : IDisposable
{
    private readonly ClientWebSocket _socket = new();
    private int _id;

    internal static void RemoveStalePort(string profile)
    {
        var path = Path.Combine(profile, "DevToolsActivePort");
        if (File.Exists(path)) File.Delete(path);
    }

    internal static async Task<BackgroundBrowserControl> ConnectAsync(string profile, BackgroundBrowser browser,
        DateTimeOffset deadline, CancellationToken token)
    {
        var portFile = Path.Combine(profile, "DevToolsActivePort");
        int port = 0;
        while (port == 0)
        {
            CheckReady(browser, deadline, token);
            if (File.Exists(portFile))
            {
                var lines = await File.ReadAllLinesAsync(portFile, token);
                if (lines.Length >= 2 && int.TryParse(lines[0], out var number) && number is >= 1 and <= 65535)
                    port = number;
            }
            if (port == 0) await Task.Delay(75, token);
        }
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        Uri? endpoint = null;
        while (endpoint is null)
        {
            CheckReady(browser, deadline, token);
            try
            {
                using var pages = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", token));
                var page = pages.RootElement.EnumerateArray().FirstOrDefault(p => p.GetProperty("type").GetString() == "page");
                if (page.ValueKind != JsonValueKind.Undefined) endpoint = new(page.GetProperty("webSocketDebuggerUrl").GetString()!);
            }
            catch (HttpRequestException) when (DateTimeOffset.UtcNow < deadline) { }
            if (endpoint is null) await Task.Delay(75, token);
        }
        if (!endpoint.IsLoopback || endpoint.Scheme != "ws" || endpoint.Port != port)
            throw new InvalidOperationException("Browser control must remain on its private loopback endpoint.");
        return await ConnectAsync(endpoint, token);
    }

    private static async Task<BackgroundBrowserControl> ConnectAsync(Uri endpoint, CancellationToken token)
    {
        var result = new BackgroundBrowserControl();
        try
        {
            result._socket.Options.Proxy = null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await result._socket.ConnectAsync(endpoint, timeout.Token);
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static async Task RequestCloseAsync(string profile, CancellationToken token)
    {
        var lines = await File.ReadAllLinesAsync(Path.Combine(profile, "DevToolsActivePort"), token);
        if (lines.Length < 2 || !int.TryParse(lines[0], out var port) || port is < 1 or > 65535 ||
            !lines[1].StartsWith("/devtools/browser/", StringComparison.Ordinal)) return;
        using var control = await ConnectAsync(new UriBuilder("ws", "127.0.0.1", port, lines[1]).Uri, token);
        // Keep the connection open until Chromium acknowledges the shutdown
        // or closes its socket. Disposing sooner can drop the close request.
        try { await control.ExecuteAsync("Browser.close", new { }, token); }
        catch (Exception error) when (error is IOException or WebSocketException) { }
    }

    private static void CheckReady(BackgroundBrowser browser, DateTimeOffset deadline, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (browser.HasExited || browser.IsHung || DateTimeOffset.UtcNow >= deadline)
            throw new TimeoutException("The owned browser control channel did not start.");
    }

    internal async Task ExecuteAsync(string method, object parameters, CancellationToken cancellation)
    {
        using var response = await CallAsync(method, parameters, cancellation);
    }

    internal async Task<int> GetOwnedWindowIdAsync(CancellationToken token)
    {
        using var result = await CallAsync("Browser.getWindowForTarget", new { }, token);
        return result.RootElement.GetProperty("windowId").GetInt32();
    }

    internal Task SetOwnedWindowFullscreenAsync(int windowId, bool fullscreen, CancellationToken token) =>
        SetOwnedWindowStateAsync(windowId, fullscreen ? "fullscreen" : "normal", token);

    internal Task SetOwnedWindowStateAsync(int windowId, string state, CancellationToken token) =>
        ExecuteAsync("Browser.setWindowBounds", new { windowId, bounds = new { windowState = state } }, token);

    internal async Task<string?> GetOwnedWindowStateAsync(int windowId, CancellationToken token)
    {
        using var result = await CallAsync("Browser.getWindowBounds", new { windowId }, token);
        return result.RootElement.GetProperty("bounds").GetProperty("windowState").GetString();
    }

    internal async Task<bool> IsOwnedWindowFullscreenAsync(int windowId, CancellationToken token) =>
        await GetOwnedWindowStateAsync(windowId, token) == "fullscreen";

    internal async Task<JsonDocument> CallAsync(string method, object parameters, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var id = ++_id;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
        await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, token);
        var buffer = new byte[16384];
        while (true)
        {
            using var data = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await _socket.ReceiveAsync(buffer, token);
                if (part.MessageType == WebSocketMessageType.Close) throw new IOException("Browser control disconnected.");
                data.Write(buffer, 0, part.Count);
                if (data.Length > 1024 * 1024) throw new IOException("Browser control response exceeds limit.");
            } while (!part.EndOfMessage);
            using var message = JsonDocument.Parse(data.ToArray());
            var root = message.RootElement;
            if (!root.TryGetProperty("id", out var received) || received.GetInt32() != id) continue;
            if (root.TryGetProperty("error", out _)) throw new InvalidOperationException("The owned browser rejected a control command.");
            return JsonDocument.Parse(root.GetProperty("result").GetRawText());
        }
    }

    public void Dispose()
    {
        _socket.Abort();
        _socket.Dispose();
    }
}
