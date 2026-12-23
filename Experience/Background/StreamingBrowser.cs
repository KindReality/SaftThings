using System.Drawing;
using System.IO;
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
    private BackgroundBrowserControl? _control;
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
        _browser=new BackgroundBrowser("",profile,"about:blank", BackgroundBrowserControl.RemoveStalePort,
            ["--remote-debugging-address=127.0.0.1","--remote-debugging-port=0","--autoplay-policy=document-user-activation-required"]);
        // Move the empty window before navigating to a signed-in provider.
        var deadline=DateTimeOffset.UtcNow.AddSeconds(20);
        while(!_browser.HasWindow){token.ThrowIfCancellationRequested();if(HasExited||DateTimeOffset.UtcNow>deadline)throw new TimeoutException("Provider browser window did not appear.");await Task.Delay(75,token);}
        Place(surface);
        _control=await BackgroundBrowserControl.ConnectAsync(profile,_browser,deadline,token);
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
    private Task Execute(string method,object parameters,CancellationToken token) => _control!.ExecuteAsync(method,parameters,token);
    private Task<JsonDocument> Call(string method,object parameters,CancellationToken token) => _control!.CallAsync(method,parameters,token);
    public async ValueTask DisposeAsync(){_control?.Dispose();if(_browser is not null){await _browser.DisposeAsync();_browser=null;}}
}
