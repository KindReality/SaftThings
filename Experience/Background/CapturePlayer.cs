using System.Drawing;
using System.Text;
using System.Text.Json;
using PhotoBooth.Configuration;

namespace Experience;

internal interface ICapturePlayer : IAsyncDisposable
{
    bool HasExited { get; }
    string Status { get; }
    long Frames { get; }
    DateTimeOffset LastProgressUtc { get; }
    void Place(Rectangle bounds, nint experience);
    void Update(CaptureOptions options);
}

// Browser capture stays in the browser's media/GPU pipeline, beneath Experience.
internal sealed class CapturePlayer : ICapturePlayer
{
    private readonly BackgroundPageServer _server;
    private readonly BackgroundBrowser _browser;
    private readonly string _route = "/" + Guid.NewGuid().ToString("N") + "/";
    private readonly string _page;
    private volatile CaptureOptions _options;
    private volatile string _status = "Opening capture";
    private long _frames, _progressTicks;
    private int _audioActive;
    internal bool AudioActive => Volatile.Read(ref _audioActive) != 0;
    private bool _disposed;
    internal int ProcessId => _browser.ProcessId;
    internal string SelectedVideoName { get; }
    public bool HasExited => _disposed || _browser.HasExited;
    public string Status => _status;
    public long Frames => Interlocked.Read(ref _frames);
    public DateTimeOffset LastProgressUtc => new(Interlocked.Read(ref _progressTicks), TimeSpan.Zero);
    internal CapturePlayer(CaptureOptions options, string display, params string[] browserArguments)
    {
        options.Validate(); _options = options;
        SelectedVideoName = browserArguments.Contains("--use-fake-device-for-media-stream") ? options.VideoDeviceName : CaptureSources.ResolveVideoName(options.VideoDeviceName);
        _page = CapturePage.Create(options with { VideoDeviceName = SelectedVideoName });
        _server = new(Respond); _server.Start();
        try
        {
            var name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(display.ToUpperInvariant())))[..16];
            var profile = System.IO.Path.Combine(ApplicationPaths.DataRoot(), "Capture", "BrowserProfiles", name);
            // No fake-device flag is supplied in production: this is the real capture input.
            _browser = new(options.ExecutablePath, profile, _server.Origin + _route,
                p => CapturePermissions.Prepare(p, _server.Origin), browserArguments);
        }
        catch { _ = _server.DisposeAsync(); throw; }
    }
    private (string, byte[]) Respond(Uri uri)
    {
        if (uri.AbsolutePath == _route) return ("text/html", Encoding.UTF8.GetBytes(_page));
        if (uri.AbsolutePath == _route + "settings") return ("application/json", JsonSerializer.SerializeToUtf8Bytes(new { mute = _options.Mute, volume = _options.Volume }));
        if (uri.AbsolutePath == _route + "report")
        {
            var fields = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            if (fields.TryGetValue("state", out var state)) _status = state[..Math.Min(state.Length, 200)];
            Volatile.Write(ref _audioActive, fields.GetValueOrDefault("audio") == "1" ? 1 : 0);
            if (fields.TryGetValue("frames", out var text) && long.TryParse(text, out var frames) && frames > Interlocked.Read(ref _frames))
            { Interlocked.Exchange(ref _frames, frames); Interlocked.Exchange(ref _progressTicks, DateTimeOffset.UtcNow.Ticks); }
            return ("text/plain", [79, 75]);
        }
        return ("text/plain", []);
    }
    public void Place(Rectangle bounds, nint experience) => _browser.Place(bounds, experience);
    public void Update(CaptureOptions options) => _options = options;
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return; _disposed = true;
        try { await _browser.DisposeAsync(); }
        finally { await _server.DisposeAsync(); }
    }
}

internal static class CapturePage
{
    internal static string Create(CaptureOptions options) => Page.Replace("__CONFIG__", JsonSerializer.Serialize(new { video = options.VideoDeviceName, audio = options.AudioDeviceName, mute = options.Mute, volume = options.Volume }));
    private const string Page = """
<!doctype html><html><head><meta charset="utf-8"><title>Saft Things — Capture</title>
<style>html,body{margin:0;width:100%;height:100%;overflow:hidden;background:#000}video{width:100%;height:100%;object-fit:fill}</style></head>
<body><video id="picture" autoplay playsinline muted></video><script>
'use strict';
const config=__CONFIG__, video=document.getElementById('picture');
let stream=null, camera=null, audioTrack=null, state='Opening capture', frames=0, busy=false, changingAudio=false;
const stop=()=>{if(stream)stream.getTracks().forEach(t=>t.stop());};
const report=()=>fetch('report?'+new URLSearchParams({state,frames:String(frames),width:String(video.videoWidth),height:String(video.videoHeight),audio:audioTrack?'1':'0'})).catch(()=>{});
const named=(devices,kind,name)=>{
 const candidates=devices.filter(d=>d.kind===kind && d.deviceId!=='default' && d.deviceId!=='communications');
 const plain=label=>label.replace(/\s*\([0-9a-f]{4}:[0-9a-f]{4}\)$/i,'').toLowerCase();
 const matches=name ? candidates.filter(d=>plain(d.label)===plain(name)) : candidates;
 if(matches.length!==1)throw Error((name ? 'Capture input unavailable or ambiguous: '+name : 'Choose a capture input name')+'; available: '+candidates.map(d=>d.label||'[unnamed]').join(', '));
 return matches[0];
};
async function settings(){
 if(busy)return;busy=true;
 try{
  const s=await(await fetch('settings')).json();config.mute=s.mute;config.volume=s.volume;
  video.muted=config.mute;video.volume=Math.max(0,Math.min(1,config.volume/100));
  if(!stream)return;
  if(config.mute && audioTrack){stream.removeTrack(audioTrack);audioTrack.stop();audioTrack=null;}
  if(!config.mute && !audioTrack && !changingAudio){
   changingAudio=true;
   try{
    const devices=await navigator.mediaDevices.enumerateDevices();
    const paired=devices.filter(d=>d.kind==='audioinput' && camera.groupId && d.groupId===camera.groupId && d.deviceId!=='default' && d.deviceId!=='communications');
    const source=config.audio ? named(devices,'audioinput',config.audio) : paired.length===1 ? paired[0] : null;
    if(!source)throw Error('Choose the capture audio input; no unique paired input was found');
    const audio=await navigator.mediaDevices.getUserMedia({video:false,audio:{deviceId:{exact:source.deviceId},echoCancellation:false,noiseSuppression:false,autoGainControl:false}});
    audioTrack=audio.getAudioTracks()[0];stream.addTrack(audioTrack);await video.play();
   }finally{changingAudio=false;}
  }
 }catch(e){state='Capture error: '+e.message;report();}
 finally{busy=false;}
}
async function start(){
 try{
  const devices=await navigator.mediaDevices.enumerateDevices();camera=named(devices,'videoinput',config.video);
  stream=await navigator.mediaDevices.getUserMedia({audio:false,video:{deviceId:{exact:camera.deviceId},width:{ideal:1920},height:{ideal:1080},frameRate:{ideal:30,max:60}}});
  camera=(await navigator.mediaDevices.enumerateDevices()).find(d=>d.kind==='videoinput' && d.deviceId===stream.getVideoTracks()[0].getSettings().deviceId)||camera;
  stream.getVideoTracks()[0].addEventListener('ended',()=>{state='Capture disconnected';report();});
  video.srcObject=stream;await video.play();
  const frame=()=>{frames++;if(state==='Opening capture'||state==='Playing')state='Playing';video.requestVideoFrameCallback(frame);};
  video.requestVideoFrameCallback(frame);await settings();
 }catch(e){state='Capture error: '+e.message;report();stop();}
}
window.addEventListener('pagehide',stop);
setInterval(report,1000);setInterval(settings,500);start();
</script></body></html>
""";
}
