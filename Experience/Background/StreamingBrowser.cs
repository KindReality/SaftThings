using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;

namespace Experience;

internal interface IStreamingBrowser : IAsyncDisposable
{
    bool HasExited { get; }
    Task OpenAsync(StreamingProvider provider, IBackgroundSurface surface, CancellationToken token);
    Task ParkAsync(CancellationToken token);
    Task ActivateAsync(IBackgroundSurface surface, CancellationToken token);
    void Place(IBackgroundSurface surface);
}

// A normal, owned Chrome/Edge window plays DRM video itself: no capture or iframe.
// The private profile's loopback-only control channel never reads cookies/passwords.
internal sealed class StreamingBrowser : IStreamingBrowser
{
    private BackgroundBrowser? _browser;
    private ClientWebSocket? _socket;
    private int _id;
    private const string Guard = """
        (()=>{if(globalThis.__saftStreaming)return;
          const s=globalThis.__saftStreaming={hidden:document.hidden,mutes:new WeakMap()};
          s.park=()=>{s.hidden=true;for(const m of document.querySelectorAll('video,audio')){
            if(!s.mutes.has(m))s.mutes.set(m,m.muted);m.muted=true;m.pause();}
            return [...document.querySelectorAll('video,audio')].every(m=>m.paused);};
          s.activate=()=>{s.hidden=false;for(const m of document.querySelectorAll('video,audio')){
            if(s.mutes.has(m)){m.muted=s.mutes.get(m);s.mutes.delete(m);}};return true;};
          document.addEventListener('play',e=>{if((s.hidden||document.hidden)&&e.target instanceof HTMLMediaElement){
            if(!s.mutes.has(e.target))s.mutes.set(e.target,e.target.muted);e.target.muted=true;e.target.pause();}},true);
          document.addEventListener('visibilitychange',()=>{if(document.hidden)s.park();});
        })();
        """;
    public bool HasExited => _browser is null || _browser.HasExited || _browser.IsHung;
    public async Task OpenAsync(StreamingProvider provider, IBackgroundSurface surface, CancellationToken token)
    {
        var profile=Path.Combine(ApplicationPaths.DataRoot(),"Streaming","BrowserProfiles",provider.Id);
        _browser=new BackgroundBrowser("",profile,"about:blank", p=>{
            var stale=Path.Combine(p,"DevToolsActivePort");if(File.Exists(stale))File.Delete(stale);
        }, ["--remote-debugging-address=127.0.0.1","--remote-debugging-port=0","--autoplay-policy=document-user-activation-required"]);
        // Move the empty window before navigating to a signed-in provider.
        var deadline=DateTimeOffset.UtcNow.AddSeconds(20);
        while(!_browser.HasWindow){token.ThrowIfCancellationRequested();if(HasExited||DateTimeOffset.UtcNow>deadline)throw new TimeoutException("Provider browser window did not appear.");await Task.Delay(75,token);}
        Place(surface);
        var portFile=Path.Combine(profile,"DevToolsActivePort");
        while(!File.Exists(portFile)){token.ThrowIfCancellationRequested();if(HasExited||DateTimeOffset.UtcNow>deadline)throw new TimeoutException("Provider browser control channel did not start.");await Task.Delay(75,token);}
        var lines=await File.ReadAllLinesAsync(portFile,token);
        if(lines.Length<2||!int.TryParse(lines[0],out var port)||port is <1 or >65535)throw new InvalidOperationException("Invalid private browser control endpoint.");
        using var http=new HttpClient(new HttpClientHandler {UseProxy=false}) {Timeout=TimeSpan.FromSeconds(2)};
        Uri? endpoint=null;
        while(endpoint is null){
            token.ThrowIfCancellationRequested();
            if(HasExited||DateTimeOffset.UtcNow>deadline)throw new TimeoutException("Provider page did not appear.");
            using var pages=JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list",token));
            var page=pages.RootElement.EnumerateArray().FirstOrDefault(p=>p.GetProperty("type").GetString()=="page");
            if(page.ValueKind!=JsonValueKind.Undefined)endpoint=new Uri(page.GetProperty("webSocketDebuggerUrl").GetString()!);
            if(endpoint is null)await Task.Delay(75,token);
        }
        if(!endpoint.IsLoopback||endpoint.Scheme!="ws"||endpoint.Port!=port)throw new InvalidOperationException("Provider control must remain on its private loopback endpoint.");
        _socket=new();_socket.Options.Proxy=null;await _socket.ConnectAsync(endpoint,token);
        await Execute("Page.enable",new{},token);
        await Execute("Page.addScriptToEvaluateOnNewDocument",new{source=Guard,worldName="SaftStreaming"},token);
        await Execute("Page.navigate",new{url=provider.Url},token);
        while(true){
            token.ThrowIfCancellationRequested();
            if(HasExited||DateTimeOffset.UtcNow>deadline)throw new TimeoutException("Provider page did not finish opening.");
            try{
                using var ready=await Call("Runtime.evaluate",new{expression="location.href !== 'about:blank' && ['interactive','complete'].includes(document.readyState)",returnByValue=true},token);
                if(ready.RootElement.TryGetProperty("result",out var result)&&result.TryGetProperty("value",out var value)&&value.ValueKind==JsonValueKind.True)break;
            }catch(InvalidOperationException)when(DateTimeOffset.UtcNow<deadline){ }
            await Task.Delay(100,token);
        }
        // Readiness means an owned window, not an authenticated or playing video.
    }
    public async Task ParkAsync(CancellationToken token)
    {
        if(HasExited)return;
        await Media("park",token);
        await Execute("Page.setWebLifecycleState",new{state="frozen"},token);
        _browser!.SetStandby(true);
    }
    public async Task ActivateAsync(IBackgroundSurface surface,CancellationToken token)
    {
        if(HasExited)throw new InvalidOperationException("Provider browser exited.");
        await Execute("Page.setWebLifecycleState",new{state="active"},token);
        await Media("activate",token);
        _browser!.SetStandby(false);Place(surface);
        // Returning to a provider restores its page; playback stays paused until chosen.
    }
    private async Task Media(string operation,CancellationToken token)
    {
        using var tree=await Call("Page.getFrameTree",new{},token);
        var frames=new List<string>();
        void Visit(JsonElement frame){frames.Add(frame.GetProperty("frame").GetProperty("id").GetString()!);if(frame.TryGetProperty("childFrames",out var children))foreach(var child in children.EnumerateArray())Visit(child);}
        Visit(tree.RootElement.GetProperty("frameTree"));
        foreach(var frame in frames){
            using var world=await Call("Page.createIsolatedWorld",new{frameId=frame,worldName="SaftStreaming"},token);
            var contextId=world.RootElement.GetProperty("executionContextId").GetInt32();
            using var result=await Call("Runtime.evaluate",new{expression=Guard+$"globalThis.__saftStreaming.{operation}()",contextId,returnByValue=true},token);
            if(result.RootElement.TryGetProperty("exceptionDetails",out _) ||
                !result.RootElement.GetProperty("result").TryGetProperty("value",out var value)||value.ValueKind!=JsonValueKind.True)
                throw new InvalidOperationException("Provider media could not be paused safely.");
        }
    }
    public void Place(IBackgroundSurface surface)=>_browser?.Place(surface.Bounds,surface.Handle);
    private async Task Execute(string method,object parameters,CancellationToken token)
    {
        using var response=await Call(method,parameters,token);
    }
    private async Task<JsonDocument> Call(string method,object parameters,CancellationToken cancellation)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token=timeout.Token;var id=++_id;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{id,method,@params=parameters});
        await _socket!.SendAsync(bytes,WebSocketMessageType.Text,true,token);
        var buffer=new byte[16384];
        while(true){
            using var data=new MemoryStream();WebSocketReceiveResult part;
            do{part=await _socket.ReceiveAsync(buffer,token);if(part.MessageType==WebSocketMessageType.Close)throw new IOException("Provider browser control disconnected.");data.Write(buffer,0,part.Count);if(data.Length>1024*1024)throw new IOException("Provider control response exceeds limit.");}while(!part.EndOfMessage);
            using var message=JsonDocument.Parse(data.ToArray());var root=message.RootElement;
            if(!root.TryGetProperty("id",out var got)||got.GetInt32()!=id)continue;
            if(root.TryGetProperty("error",out _))throw new InvalidOperationException("Provider browser rejected a lifecycle command.");
            return JsonDocument.Parse(root.GetProperty("result").GetRawText());
        }
    }
    public async ValueTask DisposeAsync(){_socket?.Abort();_socket?.Dispose();if(_browser is not null){await _browser.DisposeAsync();_browser=null;}}
}
