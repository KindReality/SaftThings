using System.Text.RegularExpressions;

namespace PhotoBooth.Networking;

internal sealed record YouTubeVideo(string Id)
{
    internal static YouTubeVideo Parse(string input)
    {
        input = input.Trim();
        if (ValidId(input)) return new(input);
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("Enter a YouTube HTTPS URL or an 11-character video ID.");
        string? id = null;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase)) id = uri.AbsolutePath.Trim('/');
        else if (new[] { "youtube.com", "www.youtube.com", "m.youtube.com" }.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["embed" or "shorts" or "live", var segment]) id = segment;
            else if (uri.AbsolutePath == "/watch")
                id = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
                    .Where(p => p.Length == 2 && p[0] == "v").Select(p => Uri.UnescapeDataString(p[1])).FirstOrDefault();
        }
        return id is not null && ValidId(id) ? new(id) : throw new ArgumentException("This is not a supported YouTube video URL.");
    }
    private static bool ValidId(string id) => Regex.IsMatch(id, "\\A[A-Za-z0-9_-]{11}\\z", RegexOptions.CultureInvariant);

    internal string Page(string origin, string route, bool mute, bool loop, int volume) => $$"""
        <!doctype html><html><head><meta charset="utf-8"><meta name="referrer" content="strict-origin-when-cross-origin">
        <title>Saft Things — YouTube Background</title>
        <style>html,body,#player{width:100%;height:100%;padding:0;margin:0;background:black;overflow:hidden}</style>
        </head><body><div id="player"></div><script>
        let player, settingsBusy=false, appliedRestart=0;
        async function settings(){
          if(settingsBusy||!player?.getPlayerState)return;
          settingsBusy=true;
          try{
            const s=await fetch('{{route}}settings').then(r=>r.json());
            player.setVolume(s.volume);s.mute?player.mute():player.unMute();player.setLoop(s.loop);
            const restart=s.restart!==appliedRestart;
            if(restart){appliedRestart=s.restart;player.seekTo(0,true);}
            const state=player.getPlayerState();
            if(s.paused){if(state===1)player.pauseVideo();}
            else if(restart||state===2||s.loop&&state===0)player.playVideo();
          }finally{settingsBusy=false;}
        }
        setInterval(()=>settings().catch(()=>{}),500);
        function report(state){fetch('{{route}}report?state='+encodeURIComponent(state)+'&time='+encodeURIComponent(player?.getCurrentTime?.()||0)+'&duration='+encodeURIComponent(player?.getDuration?.()||0)).catch(()=>{});}
        function onYouTubeIframeAPIReady(){player=new YT.Player('player',{
          width:'100%',height:'100%',videoId:'{{Id}}',playerVars:{autoplay:1,playsinline:1,origin:'{{origin}}',loop:{{(loop ? 1 : 0)}},playlist:'{{Id}}'},
          events:{onReady:e=>{e.target.setVolume({{volume}});{{(mute ? "e.target.mute();" : "e.target.unMute();")}}e.target.playVideo();report('Ready');},
          onStateChange:e=>report(({0:'Ended',1:'Playing',2:'Paused',3:'Buffering',5:'Cued'})[e.data]||'Waiting'),
          onError:e=>report('YouTube error '+e.data),onAutoplayBlocked:()=>report('Autoplay blocked by the browser')}
        });setInterval(()=>report(({0:'Ended',1:'Playing',2:'Paused',3:'Buffering',5:'Cued'})[player.getPlayerState()]||'Waiting'),1000);}
        </script><script src="https://www.youtube.com/iframe_api"></script></body></html>
        """;
}
