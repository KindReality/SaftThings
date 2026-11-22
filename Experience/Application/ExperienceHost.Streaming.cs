using System.Text.Json;
using PhotoBooth.Networking;

namespace Experience;

internal sealed partial class ExperienceHost
{
    private StreamingManager? _streaming;
    private bool _streamingTickAttached;
    private void StreamingTick(object? sender, EventArgs args)=>_streaming?.Refresh();

    private void ReceiveStreamingEvent(BroadcastEnvelope message)
    {
        if(message.Event!="streaming.requested")return;
        _tasks.Run(async token=>{
            StreamingState? state=null;string? reason=null;string? display=null;
            try{
                if(message.Device=="*"||message.IsExpired(DateTimeOffset.UtcNow))throw new ArgumentException("Streaming requires one named, live target.");
                var action=message.Body.TryGetProperty("action",out var command)?command.GetString():null;
                if(action is not ("select" or "stop" or "status"))throw new ArgumentException("Unknown streaming action.");
                var catalog=StreamingCatalog.Load();
                display=catalog.Display(_options,System.Windows.Forms.Screen.AllScreens.Select(s=>s.DeviceName).ToArray());
                _streaming??=new();
                if(!_streamingTickAttached){_audioPoll.Tick+=StreamingTick;_streamingTickAttached=true;}
                if(action=="select"){
                    if(_standby)throw new InvalidOperationException("Experience is in standby.");
                    var id=message.Body.TryGetProperty("providerId",out var provider)?provider.GetString():null;
                    var selected=catalog.Provider(id??"");
                    var surface=_displays.Select(display)??throw new InvalidOperationException("Streaming display window is unavailable.");
                    await _youtube.ReleaseAsync(display,token);
                    await _configuration.Store.EnsureBackgroundMaskAsync(display,token);
                    await _configuration.ReloadAsync();
                    await _displays.SuppressVisualizationAsync(display,true,token);
                    state=await _streaming.SelectAsync(selected,surface,()=>message.IsExpired(DateTimeOffset.UtcNow),token);
                }else if(action=="stop"){
                    var wasActive=_streaming.State.ActiveProviderId is not null;
                    await _streaming.StopAsync(token);
                    if(wasActive)await _displays.SuppressVisualizationAsync(display,false,token);
                    state=_streaming.State;
                }else state=_streaming.State;
            }catch(OperationCanceledException)when(token.IsCancellationRequested){return;}
            catch(Exception ex){
                reason=ex.Message;
                PhotoBooth.Diagnostics.Telemetry.Warning("StreamingRequestFailed",new{Reason=reason,Display=display},message.RequestId);
                if(display is not null&&_streaming?.State.ActiveProviderId is null)
                    try{await _displays.SuppressVisualizationAsync(display,false,token);}catch(Exception){ }
            }
            var reply=BroadcastEnvelope.Create(_options,"event","*",new{
                input="streaming",@event=reason is null?"streaming.completed":"streaming.failed",
                commandRequestId=message.RequestId,stateVerified=reason is null,
                activeProviderId=state?.ActiveProviderId,retainedProviderIds=state?.RetainedProviderIds??[],
                windowReady=state?.WindowReady??false,displayName=display,reason,
            },chain:BroadcastChain.From(message),context:message.Context);
            await UdpBroadcastSender.SendAsync(reply,_options,token);
        },"Handle streaming provider event");
    }
}
