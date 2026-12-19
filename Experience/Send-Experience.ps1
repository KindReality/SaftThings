param(
    [Alias('ComputerName')][string]$BroadcastAddress = '255.255.255.255',
    [string]$InterfaceAddress,
    [string]$Device = [Environment]::MachineName,
    [ValidateRange(1,65535)][int]$Port = 42001,
    [ValidateSet('video', 'audio', 'youtube', 'background')][string]$Experience = 'video',
    [ValidateSet('play', 'pause', 'resume', 'stop', 'restart', 'fadeIn', 'fadeOut')][string]$Command = 'play',
    [ValidateRange(0,86400)][double]$DurationSeconds,
    [string]$Value = 'ping.mp4',
    [ValidateRange(0.5,2)][double]$PlaybackSpeed = 1,
    [string]$DisplayName,
    [string]$Screen,
    [string]$Roles,
    [string]$AudioDevice,
    [string[]]$AudioDevices,
    [ValidateRange(1,128)][int]$Channel,
    [ValidateRange(0,100)][double]$Volume,
    [switch]$Mute,
    [switch]$Loop
)

. (Join-Path $PSScriptRoot 'Broadcast-Protocol.ps1')
$request = @{ type = 'command'; device = $Device; experience = $Experience; value = $Value; mute = [bool]$Mute }
if ($PSBoundParameters.ContainsKey('PlaybackSpeed')) {
    if ($Experience -ne 'video' -or $Command -ne 'play' -or [double]::IsNaN($PlaybackSpeed)) { throw 'PlaybackSpeed applies only to video playback.' }
    $request.playbackSpeed = $PlaybackSpeed
}
if ($Command -in @('fadeIn', 'fadeOut')) {
    if ($Experience -notin @('video', 'background') -or $Loop -or !$PSBoundParameters.ContainsKey('DurationSeconds') -or [double]::IsNaN($DurationSeconds)) {
        throw 'Video/background fadeIn/fadeOut requires DurationSeconds from 0 to 86400 and cannot loop.'
    }
    $request.Remove('value'); $request.Remove('mute')
    $request.command = $Command; $request.durationSeconds = $DurationSeconds
} elseif ($Command -in @('pause', 'resume', 'stop', 'restart')) {
    if ($Experience -ne 'youtube' -or $Loop -or $PSBoundParameters.ContainsKey('DurationSeconds') -or $PSBoundParameters.ContainsKey('Value')) { throw 'YouTube controls use the current/last video, without Value, Loop or DurationSeconds.' }
    $request.Remove('value'); $request.Remove('mute'); $request.command = $Command
} elseif ($PSBoundParameters.ContainsKey('DurationSeconds')) { throw 'DurationSeconds is used only by fadeIn/fadeOut.' }
if ($Experience -in @('youtube', 'background')) {
    if ($Roles -or $Screen -or $AudioDevice -or $PSBoundParameters.ContainsKey('AudioDevices') -or $PSBoundParameters.ContainsKey('Channel')) { throw 'Background sources target Device and DisplayName only.' }
    if ($Experience -eq 'background' -and $Command -notin @('fadeIn', 'fadeOut')) { throw 'Background supports fadeIn/fadeOut only.' }
    if ($Experience -eq 'youtube' -and $Command -eq 'play' -and !$PSBoundParameters.ContainsKey('Value')) { throw 'YouTube play requires Value: a YouTube HTTPS URL or video ID.' }
    if ($Experience -eq 'youtube' -and $Command -notin @('play', 'pause', 'resume', 'stop', 'restart')) { throw 'YouTube supports play/pause/resume/stop/restart; use Experience background for background fades.' }
}
if ($Roles) {
    if ($Screen -or $DisplayName -or $AudioDevice -or $PSBoundParameters.ContainsKey('AudioDevices')) { throw 'Roles cannot include direct screen/display/audio targets.' }
    $request.roles = $Roles
}
if ($Loop) { if ($Experience -notin @('video', 'youtube')) { throw 'Loop is supported for video or YouTube only.' }; $request.loop = $true }
if ($AudioDevice -and $AudioDevices) { throw 'Use either AudioDevice or AudioDevices.' }
if ($DisplayName) { $request.displayName = $DisplayName }
if ($Screen) { $request.screen = $Screen }
if ($AudioDevice) { $request.audioDevice = $AudioDevice }
if ($PSBoundParameters.ContainsKey('AudioDevices')) { $request.audioDevices = @($AudioDevices) }
if ($PSBoundParameters.ContainsKey('Channel')) { $request.channel = $Channel }
if ($PSBoundParameters.ContainsKey('Volume')) { $request.volume = $Volume }
$bytes = ConvertTo-ExperienceBroadcastBytes -Request $request
$client = [System.Net.Sockets.UdpClient]::new()
try {
    $client.EnableBroadcast = $true
    if ($InterfaceAddress) { $client.Client.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Parse($InterfaceAddress),0)) }
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        [void]$client.Send($bytes, $bytes.Length, $BroadcastAddress, $Port)
        if ($attempt -lt 2) { [Threading.Thread]::Sleep(75) }
    }
    [pscustomobject]@{ Device=$Device; BroadcastAddress=$BroadcastAddress; Port=$Port; RequestId=$request.requestId; Attempts=3 }
} finally {
    $client.Dispose()
}
