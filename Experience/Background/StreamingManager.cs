namespace Experience;

internal sealed record StreamingState(string? ActiveProviderId,string[] RetainedProviderIds,bool WindowReady,
    AntennaControls? Antenna = null, BroadcastTvControls? BroadcastTv = null);

// Dispatcher-owned and serialized: park the previous provider before showing another.
internal sealed class StreamingManager(Func<StreamingProvider,IStreamingBrowser>? create=null):IAsyncDisposable
{
    private readonly Dictionary<string,IStreamingBrowser> _pages=new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate=new(1);
    private string? _active;
    private IBackgroundSurface? _surface;
    private bool _disposed;
    internal StreamingState State=>new(_active,_pages.Where(p=>!p.Value.HasExited).Select(p=>p.Key).ToArray(),
        _active is not null&&_pages.TryGetValue(_active,out var browser)&&!browser.HasExited,
        _active == CaptureStreamingBrowser.ProviderId && _pages.TryGetValue(_active, out var capture) && capture is CaptureStreamingBrowser antenna ? antenna.Controls : null,
        _active == BroadcastTvPlayer.ProviderId && _pages.TryGetValue(_active, out var network) && network is BroadcastTvPlayer tv ? tv.Controls : null);
    internal async Task<StreamingState> SelectAsync(StreamingProvider provider,IBackgroundSurface surface,Func<bool> expired,CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try{
            if(_disposed||expired())throw new InvalidOperationException("Streaming request expired.");
            if(!surface.Available)throw new InvalidOperationException("Streaming display is unavailable.");
            if (_active == provider.Id && _pages.TryGetValue(provider.Id, out var current) && !current.HasExited)
            {
                if (current is BroadcastTvPlayer tv) await tv.TuneAsync(provider.Url, surface, token);
                current.Place(surface);
                return State;
            }
            await ParkActive(token);
            if(expired())throw new InvalidOperationException("Streaming request expired.");
            if(_pages.TryGetValue(provider.Id,out var stale)&&stale.HasExited){_pages.Remove(provider.Id);await stale.DisposeAsync();}
            if(!_pages.TryGetValue(provider.Id,out var page)){
                page=(create??(_=>new StreamingBrowser()))(provider);_pages.Add(provider.Id,page);
                try{await page.OpenAsync(provider,surface,token);}catch{_pages.Remove(provider.Id);await page.DisposeAsync();throw;}
            }
            try{await page.ActivateAsync(surface,token);}
            catch{_pages.Remove(provider.Id);await page.DisposeAsync();throw;}
            _active=provider.Id;_surface=surface;return State;
        }finally{_gate.Release();}
    }
    private async Task ParkActive(CancellationToken token)
    {
        if(_active is not { } id)return;
        _active=null;_surface=null;
        if(!_pages.TryGetValue(id,out var page))return;
        try
        {
            if (page is BroadcastTvPlayer)
            {
                _pages.Remove(id);
                await page.DisposeAsync();
            }
            else await page.ParkAsync(token);
        }
        catch{_pages.Remove(id);await page.DisposeAsync();throw;}
    }
    internal async Task StopAsync(CancellationToken token, string? display = null)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (display is null || string.Equals(_surface?.DisplayName, display, StringComparison.OrdinalIgnoreCase))
                await ParkActive(token);
        }
        finally { _gate.Release(); }
    }
    internal async Task<StreamingState> AntennaCommandAsync(string action, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (action == "antenna_stop")
            {
                if (_active == CaptureStreamingBrowser.ProviderId) await ParkActive(token);
            }
            else
            {
                if (_active != CaptureStreamingBrowser.ProviderId || !_pages.TryGetValue(_active, out var page) ||
                    page is not CaptureStreamingBrowser antenna)
                    throw new InvalidOperationException("Select Antenna first.");
                antenna.AdjustVolume(action);
            }
            return State;
        }
        finally { _gate.Release(); }
    }
    internal async Task<StreamingState> BroadcastTvCommandAsync(string action, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (action == "broadcast_tv_stop")
            {
                if (_active == BroadcastTvPlayer.ProviderId) await ParkActive(token);
            }
            else
            {
                if (_active != BroadcastTvPlayer.ProviderId || !_pages.TryGetValue(_active, out var page) ||
                    page is not BroadcastTvPlayer tv)
                    throw new InvalidOperationException("Select TV first.");
                tv.AdjustVolume(action);
            }
            return State;
        }
        finally { _gate.Release(); }
    }
    internal void Refresh(){if(_surface is {Available:true} surface&&_active is not null&&_pages.TryGetValue(_active,out var page)&&!page.HasExited)page.Place(surface);}
    public async ValueTask DisposeAsync(){_disposed=true;await _gate.WaitAsync();try{foreach(var page in _pages.Values)await page.DisposeAsync();_pages.Clear();_active=null;}finally{_gate.Release();_gate.Dispose();}}
}
