# Build, preview and publish

Keep the repository at its existing location. Windows x64 and the .NET 10 SDK are required for development; installed apps use the x64 .NET 10 Desktop Runtime. Optional Arduino, WLED and licensed SoundSpectrum G-Force integrations remain separate.

## Development workflow

- `Build.cmd` builds the Release solution and verifies a complete package under `artifacts\preview`. Ordinary `dotnet build SaftThings.sln -c Release -m:1` also creates preview packages. Builds never write to the installation share, regardless of the registered SaftThings variable.
- `Preview.cmd` starts the preview Controller and Experience with separate configuration, caches, programs and logs. Close installed copies first: preview shares the normal single-instance and global-shortcut behavior. Attach a debugger to these preview processes when needed.
- `Preview.cmd -Action StopPreview` stops only the preview processes.
- `Publish.cmd` promotes the exact verified preview package to `%PROGRAMDATA%\SaftThings\Deployment` for explicit preview promotion. It does not rebuild, overwrite host settings/media, or require a preview to be running. A changed/incomplete package is rejected before touching deployment. Both app manifests are published after all payload files, including the managed streaming catalog. It warns when the package is not a verified committed release or differs from the last known GitHub main.
- `Release.cmd` is the production release command. Commit and push changes first, then run it in a clean checkout of current GitHub main. It fetches main, builds both apps with that exact commit embedded, runs the release checks, rechecks the source and package, publishes the verified package and confirms its identity. The release fails if source or package verification fails. Both `Build.cmd` and `Publish.cmd` report published version drift using the locally known remote revision.
- `Release.cmd -CheckOnly` refreshes GitHub main and checks the deployed app versions, manifest integrity and managed streaming catalog without building or publishing. Use `-Destination "\\ALPHA\SaftThings"` to check the actual network share. A missing, stale, mixed or unverified release produces a warning and nonzero exit code. Cached remote information still permits a useful warning when GitHub is unavailable.

For automation, call `Development\Workflow.ps1 -Action Build|Preview|StopPreview|Publish|Release`. Publishing accepts an explicit `-Destination` for an isolated test or authorized remote destination. The build records the verified manifest fingerprints and the release checks the clean source commit against each DLL's product version. The installed updater still relies on manifest verification and the configured LAN deployment source. Secondary computers require no GitHub access.

Preview uses only process-local settings: SaftThings points at the preview package and SaftThingsProfile is Preview. The installed user environment setting is unchanged. UDP traffic and catalog endpoints use loopback addresses and ports 54342-54345. Arduino access, peer media discovery and LED streaming are disabled. Put sample media in `%LOCALAPPDATA%\SaftThings\Preview\Controller\Media`; preview Experience copies it locally through the normal local-controller path.

Launch setup and preview from File Explorer or a standalone Windows terminal. Packaged developer tools can redirect AppData writes into private storage even when their child processes report no package identity. Setup and preview check the physical storage location and reject that context before running the applications or migrating data.

## Installation and folders

Run `Setup-Primary.cmd` locally once on the primary, from the repository after building or from a complete deployment package. It publishes to ProgramData, prepares the share and installs both applications. Secondary machines run `\\<PrimaryName>\SaftThings\install.cmd`. Any host name or Windows account is supported; no OneDrive installation mode is used.

- Source: existing repository, outside OneDrive.
- Preview packages: `artifacts\preview`, excluded from Git.
- Broadcast TV uses the dynamically loaded x64 VideoLAN LibVLC runtime and LibVLCSharp, under LGPL 2.1 or later. The matching sources and licenses are available from the [VideoLAN VLC](https://code.videolan.org/videolan/vlc/-/tree/3.0.24) and [LibVLCSharp](https://code.videolan.org/videolan/LibVLCSharp) projects.
- Published package/configuration backups: `%PROGRAMDATA%\SaftThings\Deployment`, exposed as `\\<PrimaryName>\SaftThings`.
- Installed binaries: `%LOCALAPPDATA%\Programs\SaftThings\Controller` and `Experience`.
- Durable local state: `%LOCALAPPDATA%\SaftThings` (Configuration, Packages, Launcher, Logs, Controller\Media, Experience\Media).
- Preview state: Preview beneath those per-user program/data roots.
- TEMP: disposable verification/update staging only.

The persistent user SaftThings variable identifies the published UNC source, not the repository or executable cache. Preview overrides it only in its own processes. See INSTALLATION.md for credentials, migration and primary preparation.

## ALPHA and BETA development

ALPHA is the primary development and publishing machine. Use the same Controller and Experience release for both computers; their hardware and screen settings belong in each computer's local `%LOCALAPPDATA%\SaftThings\Configuration\<App>\appsettings.<HOST>.json`. The matching deployment files are one-way backups. BETA owns the USB Antenna capture card and its single HDMI display (matrix input 2); keep its capture device names, transparent idle background, mute and quiet test volume in BETA's configuration. ALPHA has its own display mapping and theater hardware. The Nexus viewer and Home Assistant bridge remain in KindReality/SaftTechnologies and must target BETA for Antenna.

1. Develop and test in a clean checkout or isolated worktree. Commit and push the intended stable release to SaftThings main, then run `Release.cmd -ReconcileHostOverrides ALPHA,BETA` on ALPHA from that committed revision. The common pair and managed catalog are published to `C:\ProgramData\SaftThings\Deployment` (`\\ALPHA\SaftThings`). Explicitly selected, existing host-specific package folders receive the same verified bytes. The publisher preserves host configuration and media and promotes manifests last. No new override folder is created. Do this for stable releases even when testing a host-specific package.
2. On BETA, use the normal Windows account and run the share installer from a standalone Windows terminal or Explorer. If the share requires authentication, use a permitted ALPHA share credential; setup saves working network credentials for this Windows user. A BETA installation currently using a local deployment can run its existing `install.cmd -Root "\\ALPHA\SaftThings"` to transition safely. This keeps its authoritative local configuration and uses the normal updater. Shared configuration backups are refreshed from the local files and never applied automatically to an existing installation. See [installation](INSTALLATION.md#beta-and-antenna).
3. The automatic updater checks the selected package and restarts from verified local binaries when it changes. A local deployment root is useful when the share is unavailable, but updates there require the corresponding release locally. A folder such as `Experience.ALPHA` or `Controller.BETA` with a manifest is an intentional host-specific override. Ordinary `Publish.cmd` preserves overrides. Use the explicit `-ReconcileHostOverrides` release option to standardize selected hosts. Drift warnings identify remaining mismatched overrides.
4. The versioned `Setup\streaming-catalog.json` is the deployment asset copied from `house/home-assistant/streaming/experience-catalog.json` in SaftTechnologies. When provider/display mappings change, synchronize that file in SaftThings as part of the release. Build and publish automatically install it at `Configuration\Experience\streaming-catalog.json`; Experience reads it before refreshing its own offline cache. BETA does not need a second repository or manual cache copying to install the current catalog.
5. Verify the share with `Release.cmd -CheckOnly -Destination "\\ALPHA\SaftThings"`. Compare the running Controller and Experience `/release` responses on LAN TCP 54244 and 54245 on ALPHA and BETA with the published commit and each corresponding `build-manifest.sha256` SHA-256. The returned process ID and start time establish that the updater restarted the application. Also verify BETA's Controller catalog and Experience inventory, one available physical display, and the `streaming.requested` BETA status response. Verify Antenna picture and audio at or below 5% volume, then stop and confirm completion. Keep the current HDMI routing unless the owner authorizes a change.

## Checks

Run the executable Controller.Tests, Experience.Tests and Telemetry.Tests harnesses from their build outputs. Targeted PowerShell checks under Shared.Tests cover installation, storage migration, publication, offline restarts and package verification. Use Windows PowerShell 5.1 for installer compatibility. Compile changed shaders with Experience\Compile-Shaders.ps1; compiled shaders are included in source.
