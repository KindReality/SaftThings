# Offline UDP broadcast protocol

Camera, Experience, and Controller share `Shared/Networking`. All peers use IPv4 UDP **54242 for events** and **54243 for commands** by default, inspired by Hitchhiker's Guide's 42. Send one UTF-8 JSON object per broadcast datagram, up to 1200 bytes. Control messages use no TCP, broker, authentication or playback acknowledgements. Controller discovery has a UDP event response; media transfer uses Windows SMB. Receipt is best effort; a successful send is not proof of execution. The original Experience application still uses its previous protocol and port 21324.

## Identity and routing

`DeviceName` is a user-managed machine alias. Missing, null or whitespace uses the hostname without writing a machine-specific name into distributed defaults. Matching ignores case and surrounding whitespace. Assign unique names to separate computers. Display and audio aliases select outputs inside that computer and are independent of device names. Camera and Experience can share a computer's identity and UDP ports; both receive broadcast messages, and only Experience executes audio/video commands. Camera observes/logs events without adding coordinator rules.

Controller remains an ordinary peer. It subscribes to events and creates explicit storyboard commands/events without becoming a required transport hub. Other peers do not automatically forward UDP messages. Controller also bridges events from registered USB serial devices to UDP, preserving each original event identity. It discovers USB devices through versioned serial announcements; named network commands targeting an attached board are bridged to that board when the command is advertised. Network wildcard commands are not forwarded to attached serial hardware. See [the serial discovery protocol](microcontroller/Arduino%20mega/README.md).

Every message requires `device`, `source`, and `requestId` (nonempty strings, maximum 128 characters). `device:"*"` explicitly targets everyone; a missing target is rejected. `source` identifies the originating peer and cannot be `*`. Use a new globally unique request ID for each intended action. Retries preserve the same ID and original body. `type` is `command` or `event`; omitted type means command. Events also require `event`. Unknown action/data fields are preserved by the envelope for the application to interpret.

```json
{"type":"command","device":"projection-pc","source":"coordinator","requestId":"b2a59231c156488ca8dde3ffbbd06008","experience":"video","value":"ping.mp4","screen":"Projector/screen1","mute":true}
```

```json
{"type":"event","device":"*","source":"entrance-sensor","requestId":"844265ff05af4a838c54633be56420b59","input":"front-door","event":"proximity.enter","data":{"distanceCm":30}}
```

An event is observed/logged, never interpreted as a playback command just because media fields are present. Coordinator event-to-action rules are a separate application concern. Camera's trigger 3/4/5 continue to request ping.mp4 on Display One/Projector/Display Two respectively.

Controller adds optional execution metadata to its playlist commands and events:

```json
"context": { "scene": "idle", "playlist": "media-loop", "item": "Eye", "isAmbient": true }
```

The playlist/item identify the step that actually sent the command, including nested playlists. Scene activation, ambient and manual runs retain their owning scene. `isAmbient` identifies ambient items; top-level `priority` controls arbitration: `"low"`, `"medium"` (default) or `"high"`. Controller scene commands are Low, triggered/manual/network storyboards Medium, and any looping video Low. Experience compares video priority per display/screen, including queued opens: lower cannot interrupt higher, equal can replace a different file. Same-file requests preserve the decoder/position; a loop request enables looping, and a one-shot never disables it. Remembered background loops resume after foreground completion and can be cleared by an explicit matching playback stop. Controller scene changes do not issue stops. Audio always mixes across priorities. Context never changes routing. Names, when provided, must contain 1–128 characters without control characters. Retries retain the same body and request ID.

Video/audio playback also accepts a comma-separated `roles` target instead of direct `screen`, `displayName`, `audioDevice` or `audioDevices` selectors. `device: "*"` broadcasts role playback to every Experience computer; a named device restricts it to that recipient. Each Experience locally selects outputs of the appropriate media type with any matching role, ignoring case and duplicate names. There is one playback per matching output, with no default fallback for unmatched roles. Discovery inventories include configured screen and speaker roles. Role requests retain ordinary deduplication, local-media requirements, video priority, looping and audio mixing behavior; they do not add acknowledgments.

Role targets are evaluated in order, left to right. The first matching positive rule includes an output, and the first matching `^name` rule excludes it. `*` matches everyone, including outputs without roles; unmatched outputs are unselected. `"roles":"^subwoofer,*"` excludes subwoofers then includes the rest, while `"roles":"*,^subwoofer"` includes everyone. `"roles":"Front,^subwoofer,*"` includes Front outputs first, even if also subwoofers, then rejects other subwoofers and includes the rest. `^*` denies any output reaching it. Operators are target syntax, not assignable roles, and preserve device/media-type filtering. Controller preserves negative-rule order relative to the chosen positive rule in random role mode and uses the same first-match logic for random endpoint eligibility.

Controller and Experience JSON logs include a root `Context` object on entries with a known request ID: source/target, experience, media filename (`Value`), scene, playlist, item and correlation ID. Experience adds the resolved local `Path` once media is found, so playback confirmation, fade, completion and failure entries remain traceable without looking up a separate receive entry. Telemetry retains context for the most recent 4096 requests with bounded memory. The root `RequestId` identifies the same command in both applications.

## Reliability and boundaries

Camera and Experience senders repeat a packet three times, 75 ms apart by default; Controller defaults to one best-effort attempt. Receivers suppress matching logical source + request ID for `RequestDeduplicationSeconds` (60 by default), regardless of sender IP or ephemeral port. Source names are compared without case. The bounded cache holds 4096 entries and resets on restart, so suppression is not an exactly-once guarantee. Unavailable media/outputs are not queued; a deliberate new attempt needs a new ID. Ignored targets log at Debug; duplicate suppression logs at Information; accepted messages, invalid input, expired requests and send failures have separate telemetry.

`processingTimeoutSeconds` defaults to ten seconds and bounds the delay from local receipt to dispatch using a monotonic clock. It prevents commands sitting in a busy application's dispatcher queue from executing much later, without requiring synchronized clocks on the offline LAN. It cannot measure how long a packet spent before reaching the application. Send attempts are also time limited. An optional `expiresAt` ISO 8601 timestamp with an offset provides an absolute deadline for clients whose clocks are aligned; our default senders omit it. `hopCount` defaults to zero and must be 0–8. Controller preserves event ancestry and increments this count when creating derived storyboard messages, rather than automatically reflecting UDP packets.

The size cap avoids large control packets; use virtual audio group aliases when many endpoint names would exceed it. Sensors should debounce input and announce state changes instead of continuously streaming readings. Broadcast recipients must be on the same subnet with inbound UDP allowed and Wi-Fi client isolation disabled if applicable.

## Configuration

```json
{
  "DeviceName": "projection-pc",
  "UdpEventsPort": 54242,
  "UdpCommandsPort": 54243,
  "UdpBroadcastAddress": "255.255.255.255",
  "UdpInterfaceAddress": "",
  "UdpSendAttempts": 3,
  "UdpRetryDelayMilliseconds": 75,
  "RequestLifetimeSeconds": 10,
  "RequestDeduplicationSeconds": 60
}
```

The default broadcast address and empty interface broadcast on every active IPv4 subnet. On PCs with Ethernet and Wi-Fi, optionally set `UdpInterfaceAddress` to the dedicated LAN's local IPv4 address and `UdpBroadcastAddress` to that subnet's broadcast address (for example 192.168.1.255 with a 255.255.255.0 mask). All peers use the same two destination ports: UDP 54242 for events and UDP 54243 for commands. Receivers reject messages sent to the wrong port. Multiple cooperating local listeners use socket address reuse for broadcast delivery; do not depend on unicast delivery reaching every process sharing the port.

Experience adds missing settings to the existing per-user configuration and applies alias/port changes live. Camera reloads its networking settings from its appsettings.json every second and before sending, retaining the last valid configuration on an invalid edit. Camera's `ExperienceDeviceName` selects the destination alias; blank targets the local hostname. Set it to the remote Experience device's effective name for remote playback, or explicitly `*` for every receiver. `ExperienceIpAddress` is no longer used; the former shared `UdpPort`/`ExperienceUdpPort` settings are replaced by `UdpEventsPort` and `UdpCommandsPort`. Existing Experience configuration migrates automatically.

Retries are bounded to 1–5 attempts, delays to 20–1000 ms and lifetimes to 300 seconds. Duplicate retention must cover the request lifetime and be at most 3600 seconds. Avoid duplicate aliases: Controller discovery does not resolve device-name collisions.

Video commands address a region with `screen:"displayAlias/screenName"`, for example `Projector/screen1`. Screen names are unique within each display and case insensitive. Omitting `screen` uses the first video screen on the default display; an optional `displayName` selects another display's first video screen. `screen:"*"` selects all video screens on all connected displays, `Projector/*` selects that display's videos, and `*/screen1` selects videos with that name across displays. Mats are excluded. A missing display/screen is rejected without fallback or creating hardware/configuration. Replacing video affects only the targeted screens.

## Shared role suggestions

Controllers include a sorted, case-insensitive distinct `roles` name list in their existing HTTP `/definitions` and combined `/catalog` snapshots. It combines roles referenced by every configured playlist item and command (including nested, disabled and scene-independent playlists) with roles assigned in discovered Experience inventories. The UDP announcement still carries only the existing definitions revision; role changes use the normal revision download and local catalog polling. Controllers publish only their original roles, never republish a peer's combined catalog as their own definitions.

Controller's playlist role selector and Live role list, and Experience's new/edit screen dialog, combine these shared names with assigned roles. `^Subwoofer` contributes the suggestion `Subwoofer`; `*` and `^*` contribute no name. The original routing rules retain their order and exclusions. Suggestions never assign roles automatically, manual entry remains available, and unassigned roles show zero eligible outputs in Live. Experience retains last-known role suggestions in its existing Controller definitions cache.

## Video playback speed

Video play commands accept optional `playbackSpeed` from 0.5 to 2.0; omitted/null means 1.0 (normal). For example, `{"experience":"video","value":"Ghosts/Ghost2.mp4","screen":"*","playbackSpeed":0.5,"loop":true}` plays at half speed. A permitted new request for the same playing video changes its speed without seeking or restarting; existing priority and media-binding rules still apply. Requests that omit speed restore 1.0. Each screen has its own decoder rate. Controller's typed Video editor, pinned actions and Live media controls support speed; role targeting preserves it. Estimated video duration is divided by speed, while storyboard delays, minimum/maximum durations and fade durations remain real-time values. Audio-only playback, still images and fade commands do not accept a speed setting. Faster playback can increase decoding load; no frame interpolation or additional rendering pass is added.

## Timed display text

A `text.display` event (`input: "text"`) presents literal, word-wrapped text on Experience. Controller exposes **Display text** in its event composer and storyboard editor, including pinned actions. Use the existing UDP events port and the standard source, request ID and device fields.

```json
{"type":"event","device":"BETA","input":"text","event":"text.display","value":"Welcome!\nThe show starts shortly.","durationSeconds":10}
```

`displayName` can name a physical display or configured alias. Omit it for the configured default or use `"*"` for all connected displays on the targeted device. Each phase allows up to 320 characters and eight explicit lines. `durationSeconds` accepts 1–120 seconds and defaults to 10. The complete event must fit the standard 1,200-byte datagram limit.

An optional `followUp` object with its own `value` and `durationSeconds` replaces the first text when its duration ends. Each display owns one timed sequence. Equal or higher priority text replaces it, including the pending follow-up. The card sits over the presentation and passes pointer input through. Entering standby, disconnecting the display or exiting Experience clears its text. Experience acknowledges an accepted or skipped event with `text.displayed`, `commandRequestId`, and `shown`.

Nexus can ask a named Experience for `spotify_trivia_status` through the existing streaming event/snapshot channel. That status uses the local Windows Spotify session and returns the current playing title, artist, display, and opaque `trackKey` when available. A `text.display` event with that `trackKey` is valid only for the still-playing song on that display. Experience checks the identity during both phases and cancels the sequence when the song or display changes. This uses the same text event for Spotify-backed Live and Spotify outside Live.

## Background sources and fades

YouTube is a full-display background source beneath ordinary video/mat screens. It uses the standard command envelope, priority, scene/playlist context and duplicate suppression. `device` selects Experience; `displayName` selects a physical display/alias, `"*"` selects every connected display, and omission uses the usual default display. It does not accept screen/role/audio-endpoint targeting. Examples (normal source/requestId/envelope fields omitted):

```json
{"type":"command","device":"*","experience":"youtube","command":"play","value":"https://youtu.be/L3Dp4oGkn3k","displayName":"*","loop":true,"mute":true,"volume":20}
{"type":"command","device":"*","experience":"youtube","command":"stop","displayName":"*"}
{"type":"command","device":"*","experience":"youtube","command":"pause","displayName":"*"}
{"type":"command","device":"*","experience":"youtube","command":"resume","displayName":"*"}
{"type":"command","device":"*","experience":"youtube","command":"restart","displayName":"*"}
{"type":"command","device":"*","experience":"background","command":"fadeOut","durationSeconds":1.5,"displayName":"*"}
{"type":"command","device":"*","experience":"background","command":"fadeIn","durationSeconds":1.5,"displayName":"*"}
```

YouTube `value` accepts an 11-character ID or HTTPS watch/short/embed/live URL on YouTube. `loop`/`mute` default false; `volume` is 0–100, default 100. The Controller picker defaults to looped playback with sound enabled at volume 20. Audio uses the browser's Windows output; independent audio-endpoint routing is not supported. YouTube playback speed is not exposed. Playback requires Chrome or Edge and Internet access, using the official [iframe player API](https://developers.google.com/youtube/iframe_api_reference). It does not download/extract videos or bypass sign-in, embedding or DRM restrictions. The owned browser enables unattended autoplay only for its dedicated process.

`pause` freezes the current picture and audio at the current position. `resume` continues it. `restart` seeks the active video to zero and resumes it in the same browser; after stop it reopens the last selected video from this Experience session, using the normal source-change fades. These controls take no URL, do not loop, preserve existing mute/volume/loop settings and obey priority. Pause/resume on an unavailable or stopped player is a logged no-op. A paused video stays paused through loop reannouncements and standby/restore. Pausing/resuming/restarting an open player does not fade or replace it. Control dispatch emits `youtube.pauseRequested`, `youtube.resumeRequested` or `youtube.restartRequested`; these acknowledge the requested action, not a browser state confirmation. The browser normally applies controls on its next 500-ms settings poll. Use the same device/display targeting as play/stop. Controller exposes each action in both storyboard and Live/pinned-action editors. Helper example: `Experience/Send-Experience.ps1 -Experience youtube -Command pause -DisplayName '*'` (also `resume`, `stop`, `restart`).

A play/source-change presents an opaque black background fade, prepares the shared inverse background mask, pauses/stops owned G-Force, opens the dedicated browser, waits for actual Playing, then fades black to transparent. Automatic fade times use Experience's `TransitionOutSeconds` and `TransitionInSeconds`. Stop closes the owned browser and restores the configured background behind the same fades. The global mask retains existing G-Force geometry. Browser failure/timeout emits `youtube.failed`, closes the owned player and reveals the restored background. Nexus Live uses a muted normal YouTube watch page over the active BETA Spotify visualization and restores that visualization on failure or completion. Playing/stopped events are `youtube.playing`/`youtube.stopped`, with input `background`, the video value and displayName, and original command context. Logs retain request and correlation context. Public muted playback is the simplest unattended option.

Repeated commands for the same video preserve browser/playback position while updating mute/volume and retaining looping once enabled. Loop requests have low priority and use Controller's existing periodic announcements; lower-priority replacements emit `playback.priorityRejected`. Background priority is independent of foreground screen video. New accepted source requests cancel stale pending changes. `playbackRequestId` optionally restricts YouTube stop to the original play request. Scene cancellation still cancels future commands rather than stopping active playback.

Background fades require `durationSeconds` 0–86400, hold until another fade, and reverse from current opacity. Fade out is transparent→black; fade in is black→transparent. They affect G-Force, YouTube and desktop backgrounds together, without altering foreground screen opacity. These commands have no media filename or loop. Controller offers typed YouTube/Stop YouTube/Background fade in/Background fade out actions in storyboards and Live. Example helper: `Experience/Send-Experience.ps1 -Experience youtube -Value 'https://youtu.be/L3Dp4oGkn3k' -DisplayName '*' -Mute -Loop`; use `-Experience youtube -Command stop`, or `-Experience background -Command fadeOut -DurationSeconds 1.5`.

## Video screen fades

`fadeOut` makes a video screen transparent; `fadeIn` restores full screen opacity. Each requires `durationSeconds` (0–86400; zero is immediate) and no media filename. For example:

```json
{"type":"command","device":"*","source":"controller","requestId":"fade-1","experience":"video","command":"fadeOut","durationSeconds":1.5,"screen":"Projector/screen1"}
```

Use `command:"fadeIn"` to reveal it again. Existing wildcard screen and ordered role targets also apply, including media-bound screens. Fades affect only video/image content: the display background and lower layers determine what shows through. Chroma key, source alpha and ordinary playback fades still apply. Playback continues without restarting, and the final screen opacity holds through later playback/loops until another fade command; it resets on application restart or screen recreation. Reversing a fade starts from its current opacity. Equal/higher-priority commands can fade current playback; lower-priority fades emit `playback.priorityRejected` and are ignored. Fades do not change playback ownership or priority, and audio is unaffected. Controller's typed command picker offers **Fade in** and **Fade out** for storyboard and Live actions; use item roles for grouped targeting.

## Looping video

Controller sends a playlist's looping video command at its scheduled step, then reannounces that resolved command every 15 seconds (after each send attempt, without catch-up bursts). Every announcement has a fresh request ID and retains the selected destination/roles, media settings, low priority and scene/playlist context. Random destinations are not chosen again. Scene activation and ambient loops remain announced until their owning scene changes or is stopped, even after the activation/item run completes. Manual/triggered storyboard loops are announced only while that playlist run is active; completion or cancellation removes their announcements. No stop command is sent as part of cancellation. A newer loop for an identical target replaces its old announcement entry. Different Controllers or overlapping selectors still follow normal per-screen priority/replacement rules.

Experience ignores an unchanged request for an already-playing loop without restarting, fading or replacing its playback owner/request ID; `VideoLoopAlreadyPlaying` records this against the incoming command ID. Deliberately changed mute/speed settings still apply without reopening the video. Higher-priority playback continues to block low-priority loop commands with the existing conflict event and remembered-background behavior. A late-starting or restarted Experience can therefore start from a later announcement. Delivery remains best effort, and missing media/outputs can be retried by a later announcement. `VideoLoopCommandReannounced` logs resends; Controller health includes the retained loop target count.

Video commands optionally set `loop:true`; Experience repeats locally, fading in once. Cancelling a Controller scene terminates only its unsent commands. It sends no automatic stop for looping or one-shot video/audio. Experience handles replacement per screen using existing priority rules. Explicit `experience:"video", command:"stop", playbackRequestId:"original-play-id"` remains supported: it matches source plus original playback ID, fades out, and ignores newer replacements. No playback acknowledgements are introduced.

## Controller discovery and media

Experience broadcasts a normal command envelope at startup:

```json
{"type":"command","device":"*","source":"projection-pc","requestId":"discovery-id","command":"discover","service":"controller"}
```

Each Controller broadcasts an event addressed to the requester, with a fresh response ID:

```json
{"type":"event","device":"projection-pc","source":"coordinator","requestId":"response-id","event":"controller.discovered","input":"controller","hostname":"ALPHA","discoveryRequestId":"discovery-id"}
```

The hostname is the actual Windows hostname, independent of `source` aliases. Clients accept only responses correlated with their discovery requests, then access `\\ALPHA\media` using ordinary Windows file-sharing credentials. Discovery does not acknowledge playback or change its best-effort semantics. Root files are cached locally in the background; subdirectories are excluded. Controller's installer provisions the read-only share and Private/local-subnet firewall allowances.

## Command-line examples

```powershell
./Experience/Send-Experience.ps1 -Device projection-pc -Value ping.mp4 -Screen Projector/screen1 -Mute
./Experience/Send-Experience.ps1 -Device projection-pc -Experience audio -Value sound.mp3 -AudioDevice Room -Volume 60
./Experience/Send-Event.ps1 -Source entrance-sensor -Input front-door -Event proximity.enter -Data @{distanceCm=30}
```

Existing clients must add device/source/requestId to their old playback bodies. There is deliberately no fallback that treats an untargeted legacy message as a command to every device.

When `UdpBroadcastAddress` is `255.255.255.255` and `UdpInterfaceAddress` is empty, senders bind each active IPv4 adapter and send to its subnet broadcast address. This includes LANs without a gateway and avoids a virtual adapter capturing all requests. Every adapter/retry uses the same request ID, so receivers execute once. Set `UdpInterfaceAddress` to restrict the sender to one local adapter; an explicit subnet broadcast destination is retained. Logs include the actual source interface and destination. A failure on one adapter is logged and does not prevent sending through the others. If every send fails, the request reports an error.

Run `dotnet run --project Experience.Tests/Experience.Tests.csproj -- --network` for focused broadcast and receive checks. These validate adapter selection with virtual and physical subnets, explicit overrides, real local UDP reception, and duplicate suppression. Local reception does not prove another PC permits inbound traffic; the receiving app needs an inbound UDP firewall allowance on the active network profile.

## Controller event chains

Experience broadcasts `playback.priorityRejected` when an otherwise eligible
video request cannot take an output because a higher priority owns it. The event
uses `input: "playback"` and includes the media value, display/screen, requested
and blocking priority, original `commandSource`/`commandRequestId`, and the
original scene/playlist/item context and causal ancestry. The event itself has a
fresh request ID. `deferred: true` means a looping background request was retained
for later playback. Controller displays a concise Ignored/Deferred line in its
activity feed and logs full context. Reports are deduplicated per original
request/output; transmission uses a bounded background queue and ordinary
best-effort UDP, never the render thread. Screen locks, unavailable outputs,
eligible screens and mixed audio are not reported as priority rejections. Conflicts known at command admission are announced without waiting for renderer work, including blocked looping requests. Controller classifies their readable activity as Events. If the incoming causal chain is exhausted, the notification retains its correlation at the maximum hop count so it remains observable without enabling further trigger feedback.

Controller event triggers match `source` (device alias), `input` (named sensor or switch), and `event`. `input` is required by Controller. Derived playlist commands/events use new request IDs and retain `correlationId`, `originSource`, `causationId`, `actionHistory` (device/action identities), and incremented `hopCount`. An action is suppressed if its identity already occurs in the ancestry or the chain reaches eight hops; triggers also suppress causal branches that fired previously. This bounds scene/playlist feedback loops across controllers. The size cap includes ancestry. No acknowledgements are added.

Controller accepts `command:"scene", value:"scene-name"` and `command:"playlist", value:"storyboard-playlist-name"` in ordinary command envelopes. Scene changes immediately cancel the previous scene's unsent work and start destination activation, then ambient scheduling. They never send playback stops or wait for remote playback completion. New video commands replace existing playback only at equal or higher priority; audio mixes. A newer scene request cancels unfinished activation immediately; repeated requests for the selected scene are ignored. Commands sent to the source Controller or `*` also apply locally if networking fails, using the same request ID to suppress UDP echoes. Local nested storyboard references are distinct from network playlist commands: only local nesting can await send completion. A scene may choose either an ambient playlist or a `Transition` with `Scene` and `Device` (default `*`). Its activation storyboard owns `MinimumDurationMilliseconds` (default 5000) and optional `MaximumDurationMilliseconds`. The automatic scene command is sent after the later of the minimum and latest estimated non-looping activation media end, capped by the maximum and measured from scene entry. Matching bounds give a fixed duration. The deadline sends a scene command; it never issues playback stops. Triggers and explicit scene commands bypass this countdown immediately. This reuses the ordinary scene-command protocol and causal loop protection; it does not synchronize scene definitions or wait for playback acknowledgements. See [Controller](Controller/README.md) for the scene/playlist model, timing, serial framing, environments, and configuration.
## Controller discovery and local Experience connection

Controllers broadcast `command: "discover", service: "controller"` on UDP 54243 and `controller.announced` events on UDP 54242 every twenty seconds. Announcements contain the permanent controller ID, hostname, own-definitions SHA-256 `revision`, separate `mediaRevision`, and TCP definitions port. Changed original definitions are fetched from `/definitions` (4 MB maximum), checked against that identity/revision, and retained on download failure. A first discovery or changed `mediaRevision` fetches `/media` on the same TCP port (4 MB maximum). Its revision fingerprints only the sorted relative paths, sizes and UTC modification times; no media content hashes are computed. Matching inventories are cached, and failed file copies retry without downloading that inventory again. Controllers copy missing/newer files from peer `\\hostname\media` shares into their local Controller library, preserving timestamps. Older files never overwrite newer copies; equal dates with different sizes are logged as conflicts. No automatic deletions are supported. Controllers never fetch or recursively redistribute another Controller's combined definitions catalog.

Each Controller offers its own and discovered peers' definitions at `/catalog` on the same TCP port (default 54244, 16 MB maximum). Experience polls **only** `http://127.0.0.1:54244/catalog`, with ETag/304 support, and requires the catalog's local Controller hostname to match this computer. Experience does not send LAN Controller discovery requests or consume Controller announcements. Its media source is the current user's local Controller media folder; playback always uses local cached files. An unavailable local Controller is retried without remote fallback. Existing UDP playback commands, event routing and Experience inventory announcements remain unchanged.
