using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Experience;

// Loopback TCP avoids HTTP.sys URL ACLs and never exposes browser controls on LAN.
internal sealed class BackgroundPageServer(Func<Uri, (string Type, byte[] Body)> page) : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _slots = new(8);
    private readonly List<Task> _clients = [];
    private Task? _accept;
    public string Origin { get; private set; } = "";
    internal void Start()
    {
        _listener.Start(8);
        Origin = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }
    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                if (!_slots.Wait(0)) { client.Dispose(); continue; }
                lock (_clients) { _clients.RemoveAll(t => t.IsCompleted); _clients.Add(ServeAsync(client)); }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                var stream = client.GetStream(); var bytes = new byte[8192]; var used = 0; var complete = false;
                while (!complete && used < bytes.Length)
                {
                    var count = await stream.ReadAsync(bytes.AsMemory(used), timeout.Token).ConfigureAwait(false);
                    if (count == 0) return;
                    used += count;
                    complete = Encoding.ASCII.GetString(bytes, 0, used).Contains("\r\n\r\n", StringComparison.Ordinal);
                }
                if (!complete) return;
                var request = Encoding.ASCII.GetString(bytes, 0, used).Split("\r\n")[0].Split(' ');
                var response = request is ["GET", var target, _] && target.StartsWith('/') ? page(new Uri(Origin + target)) : ("text/plain", Array.Empty<byte>());
                var status = response.Item2.Length > 0 ? "200 OK" : "404 Not Found";
                var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {response.Item1}; charset=utf-8\r\nContent-Length: {response.Item2.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, timeout.Token).ConfigureAwait(false);
                if (response.Item2.Length > 0) await stream.WriteAsync(response.Item2, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or UriFormatException or ArgumentException) { }
            finally { _slots.Release(); }
        }
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        if (_accept is not null) await _accept.ConfigureAwait(false);
        Task[] clients; lock (_clients) clients = _clients.ToArray();
        await Task.WhenAll(clients).ConfigureAwait(false);
        _slots.Dispose(); _stop.Dispose();
    }
}
