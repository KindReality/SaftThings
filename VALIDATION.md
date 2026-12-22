# Saft Things validation

Validated on Windows on October 29, 2026.

## Results

- `dotnet build SaftThings.sln -c Release -p:CopyBuildOutputToOneDrive=false`: passed, zero warnings and errors.
- Experience default fast test suite: passed.
- Telemetry test harness: passed.
- Controller `--scene-defaults` suite: passed.
- Controller default test suite: stops at an existing assertion in `Controller.Tests/PlaylistLifecycleChecks.cs` that expects `active-zone-1`, `active-zone-2`, and `active-zone-3` in the shipped defaults. Current defaults provide the idle/active activation and ambient playlists instead.

These checks do not certify every optional hardware integration. Media fixtures and operational hardware are supplied separately.

## Project scope

Saft Things includes Controller, the Experience application, shared source and assets, related tests, Arduino Mega firmware, and supporting guides. Media, build output, logs, and benchmark captures are supplied or generated separately.

The solution builds both applications and their executable test projects. License notices are packaged from the repository root. OneDrive deployment is opt-in; local builds do not update shared installations by default. See [BUILDING.md](BUILDING.md) for setup and deployment instructions.

## Deployment-folder checks

Validated on Windows on November 2, 2026:

- Release solution build: passed, zero warnings and errors.
- Both applications' `--deployment-root` checks: passed for a `SaftThings` folder without OneDrive, registered user values, hostname paths, special characters and invalid paths.
- Experience `--configuration`: passed, including live file watching, invalid-edit retention, default seeding and existing configuration preservation.
- Both applications' `--updates`: passed for complete/partial packages, DLL-only updates, settling, retry and shutdown handling.
- Windows PowerShell 5.1 deployment-root, individual restart and joint-restart checks: passed without OneDrive, including configuration/media preservation and failed-update protection.
- Installer `-Plan` checks: both selected the configured deployment root without changing machine settings.
- Isolated publishing: both applications produced verified manifests under a non-OneDrive `SaftThings` folder, retained working configuration/backups/media, and excluded build-output media. Relative publishing roots were rejected.

Shared OneDrive packages were not updated by these checks. Existing computers must set their own `SaftThings` variable before this version is deployed.

## Unified onboarding (November 2, 2026)

- Release build: zero warnings/errors; complete packages published under the registered SaftThings OneDrive root.
- Windows PowerShell 5.1: personal/kiosk selection, invocation-relative roots, missing OneDrive rejection, configuration/backup migration, atomic metadata replacement, local shortcuts, desktop audio icon and kiosk-only startup passed in isolated folders.
- Actual NTFS checks in an owned temporary subtree: packages readable but not writable; Configuration writable and atomically replaceable. DACL-only updates preserve ownership/auditing and avoid requiring auditing privileges for owned-folder checks.
- Individual and joint restart fixtures: verified staging before stop, incomplete/corrupt package rejection, cached offline starts, restoration after runtime/TEMP cleanup, retained media/configuration, and successful Controller relaunch after Experience startup failure passed.
- Both applications: deployment-root resolution, configuration replica and update-monitor checks passed. Replicas retain caches while shared settings are missing/invalid, preserve conflicting offline edits, and resume synchronization. Only onboarding creates missing shared files, protecting settings that have not yet arrived through OneDrive. Local restart/recovery runs independently of network polling.
- Offline Desktop Runtime: Microsoft's x64 .NET 9.0.22 installer matched its published SHA-512 and had a valid Microsoft Authenticode signature. Verified installer and pinned metadata are included in the deployment Prerequisites folder; clients need no online certificate retrieval.
- Existing deployment configurations were backed up under local DeploymentBackups before migration; all 28 inventoried files were verified unchanged in their new or retained locations. Sixteen active hostname settings/backup files now reside under Configuration. Media was not moved or overwritten.

Live SaftKiosk account/share preparation completed successfully on November 2, 2026. The deployment share is \\ALPHA\SaftThings; packages deny kiosk writes and Configuration permits Modify without a kiosk deny. Root/configuration ACLs are canonical. The full elevated application installer flow has not been rerun. No Controller or Experience processes were left running on ALPHA. Files published locally into OneDrive do not by themselves prove synchronization has finished on other computers. The older unrelated Controller default-suite assertion described above remains unchanged.

## Installer rerun regression

Fixed noncanonical access-rule ordering before modification and after inherited rules are made explicit. Windows PowerShell 5.1 checks cover reordering without losing ACE rights and applying deployment permissions twice. Verified repair of ALPHA's existing Configuration ACL and successful share preparation. Existing account passwords are retained; new kiosk passwords require at least nine characters, with symbols optional.

## Single share installer

The current installation entry is \\ALPHA\SaftThings\install.cmd. OneDrive/account-mode detection has been removed. Both apps continue to run locally and use that share for configuration/update synchronization. No sign-in startup entry is created; previous owned entries are backed up and removed. Windows PowerShell 5.1 installer and module-environment checks pass, including the canonical UNC plan and manual startup behavior. Release solution build passed with zero warnings/errors; both published package manifests verified. The live owner share grant completed successfully. ALPHA\kindr has explicit Full share access and owner NTFS full control; \\ALPHA\SaftThings\install.cmd is accessible. Controller and Experience were left stopped on ALPHA.

## Manifest encoding and repeated restarts

November 3, 2026: staging now preserves the manifest's exact bytes, including its UTF-8 BOM, instead of decoding and rewriting it with a different encoding. The final staging check also compares the exact source bytes. Windows PowerShell 5.1 restart fixtures pass for both applications with and without a UTF-8 BOM, checking identical source/runtime/durable-cache manifest hashes. Partial-update rejection, offline cached restarts, missing-runtime recovery and configuration/media retention also pass. This addresses a repeated-update loop where an unchanged deployed manifest never matched the staged runtime manifest.

## Share credential account selection

November 3, 2026: removed leftover installer validation that accepted only the dedicated SaftKiosk account. The single install flow accepts permitted Microsoft and server-local accounts and explains automatic current-user Credential Manager persistence in the prompt. Bare email addresses become MicrosoftAccount identities; unqualified local names are qualified with the deployment server. Windows PowerShell 5.1 installer checks cover these identities and credential-save dispatch using an isolated writer, without opening authentication prompts or changing real saved credentials. Share/NTFS permissions and existing working connections are unchanged.

Setup now establishes a deviceless Windows share connection using the supplied credentials before saving them, rather than treating credential storage as authentication. The actual native wrapper compiles under Windows PowerShell 5.1. Isolated installer checks verify the deployment/media share targets and preserve saved credentials on errors 1326 (logon failure) and 1219 (conflicting server sessions), with explicit error-code reporting. No live password testing or forced share disconnections were performed on ALPHA.

## Host-independent primary and secondary installation

November 3, 2026: Setup-Primary.cmd explicitly prepares a locally hosted SaftThings deployment on any machine, then delegates to the same normal-user installer used by secondaries. Secondary installation takes its source from the UNC invocation location, with no account classification or ALPHA default. Prepared local deployment metadata and cached repair state retain the primary address. Normal client installation never provisions a software share. ALPHA's existing share, passwords, configuration and media were preserved.

Windows PowerShell 5.1 installation checks pass for multiple primary names, explicit-root precedence, local/cached source resolution, rejection of remote primary preparation, wrapper success/failure delegation without actual elevation, partial-deployment rejection, existing-session and saved-credential reuse, and separate unreachable-host/authentication diagnostics. The existing actual-NTFS/configuration retention/shortcut checks and isolated PowerShell module/deployment-root checks pass. The primary wrapper's elevated share/account flow is simulated in these tests; no live provisioning was rerun.

## Experience product identity

November 3, 2026: the presentation project, test project, namespaces, XAML/resources, assembly/executable, process detection, package/configuration/data/log identities, scripts and documentation consistently use Experience. No retired product-name references remain in the active source tree. The solution builds cleanly after removing prior generated output to a local backup. Configuration checks and isolated installer/identity migration checks pass. Migration discovers previous identities from existing local runtime/package metadata, retains settings/media and sync baselines, and archives conflicting files and superseded packages rather than overwriting data. Existing computers should rerun the network installer once to adopt the new package identity.

## Standard Windows storage and development workflow

November 3, 2026: application paths are centralized around per-user Programs/SaftThings binaries and LocalAppData/SaftThings data, packages, launcher, media and durable logs. TEMP holds disposable staging only. Preview uses separate Preview program/data roots and process-local source/profile settings, loopback routing/ports and disabled Arduino/peer discovery/LED streaming. Installed shortcuts and profile settings are not changed by preview. Production installation/launchers explicitly clear preview overrides.

Ordinary builds produce complete artifacts/preview packages and never publish through the installed SaftThings variable. Build.cmd records verified package fingerprints; Preview.cmd runs the local package; Publish.cmd promotes the exact verified files without rebuilding, preserving configuration/media and publishing all app manifests last. Standard primary deployment is ProgramData/SaftThings/Deployment; the UNC share name stays unchanged. Primary setup stages the verified package and existing configuration, migrates local data with rollback copies and combines share/firewall/media preparation in a separate elevated step for the original user.

Release build, configuration/telemetry checks, both deployment-path checks, Windows PowerShell installer/module checks, offline cached restart and joint restart fixtures pass. Isolated storage, identity, publication and share-relocation checks cover data preservation, retained originals/conflicts, preview isolation, complete-package rejection, identical manifest bytes, access-entry preservation and share rollback. Preview smoke confirmed new executable/log paths, loopback HTTP listeners, renderer startup and local Controller connectivity; preview processes were stopped afterward. Live primary share relocation requires the Windows administrator step; its outcome is recorded separately below.

ALPHA migration completed on November 3, 2026. The software share points to ProgramData/SaftThings/Deployment and the media share points to LocalAppData/SaftThings/Controller/Media. Both installed manifests match the published preview package; Start Menu launchers and the desktop Sound Control Panel shortcut use the intended native Windows paths. All 73 Controller and 77 Experience media files match their retained originals in size and UTC modification time. Both applications started successfully and were then stopped. The short smoke run logged one unavailable random-audio target for the existing whispers playlist; no eligible online speaker had been discovered at dispatch time.

The initial media-share failure was caused by MSIX AppData write redirection inherited from the developer terminal: directory handles resolved into the terminal package's private LocalCache, invisible to the Windows sharing service. The copied data was moved into native storage and setup completed in a normal Windows user context. Setup and preview now check a newly created directory's physical path before migration/launch and reject redirected storage. Windows PowerShell 5.1 native-path, installer, identity and share-relocation checks pass; the Release solution builds with zero warnings/errors. Temporary diagnostic shares and the temporary interactive installation task were removed.

## Screen handle selection (November 3, 2026)

Overlapping point and edge handles follow the existing one-second pause/rapid-click selection rule. A paused click retains the selected screen; rapid clicks cycle through overlapping items. Double-clicking a shared edge inserts a point into the selected screen. The experimental Desktop screen feature was removed; the generic editing improvements remain.

The Release solution builds with zero warnings/errors. Native handle-selection and existing overlap-selection checks pass using ordinary video screens. Preview configuration was backed up before removing only experimental Desktop entries; Experience preview was rebuilt and restarted. The published installation share was unchanged.

## Shared background fade and YouTube commands (November 3, 2026)

Transport follow-up: YouTube pause/resume/restart are available through UDP, storyboard/Live command editors and the PowerShell helper. Rebuilt preview and three targeted native suites passed: Controller `--background`, Experience `--background`, and Experience `--youtube-controls`. Real-browser checks confirmed a stable paused position, pause retained across standby/restore, advancing resume and seek-to-zero restart in the same process. Manager checks cover restart after stop, repeated loop commands retaining pause, unavailable-player no-op and priority rejection. Test browser processes were closed; the user's preview session was restarted with sound enabled and Controller minimized outside configuration. Evidence: `artifacts/youtube-{editor,manager,controls}.out.log` and `artifacts/update-youtube-preview.log`. Published files were unchanged.

Full Release/preview build passes with zero warnings/errors. Five targeted suites pass in the native interactive Windows session: Experience `--background`, Controller `--background`, Experience `--background-visualization`, Controller `--loop-announcements`, and Experience `--youtube-browser`. Checks cover URL/command validation, Controller editor round trips, global-mask preservation, source readiness/cancellation/replacement, duplicate loop requests, priority rejection, standby and failure handling. GPU readback verifies partial black opacity, presentation-based completion, retained outside masking, and foreground video/mat ordering.

The real host smoke test used isolated configuration/media paths and loopback UDP. Public muted YouTube playback reached the iframe Playing state after automatic fades, a repeated loop command preserved playback, and stop closed the owned browser and restored the underlying background. The second smoke evidence is in `%TEMP%\YouTubeCommands-005dea45f72a49898df2c6f2a3eab68a`; test summaries are in `artifacts/check-*.out.log` with exit code 0 for all five suites. Chrome also wrote updater IPC access-denied diagnostics; these did not prevent playback. This was a single-display playback smoke, not a long-duration or multi-display browser soak. Applications/test processes were stopped and the temporary test task removed. The preview package is ready; the published installation share was not changed.

Follow-up: configuration exit now minimizes only Controller, without coordinated standby. Native `Controller.Tests --window-startup` passes, including configuration exit, continued Experience availability, deliberate taskbar restore and the separate Minimize Both action. The rebuilt preview logged `ControllerConfigurationClosed`, then confirmed YouTube playback on DISPLAY2 with `Mute=false`, `Volume=100`, `BrowserStatus=Playing` at 18:26:20 Central. Its dedicated browser uses the process-local autoplay switch documented by [Chrome](https://developer.chrome.com/blog/autoplay); ordinary profiles/policies are unchanged. Preview Controller and Experience were left running at the user's request. Published files were unchanged.

## Local configuration authority (December 22, 2026)

- Release solution build passed with zero warnings and errors.
- Controller and Experience configuration-backup and deployment-root checks passed. Local edits remain authoritative; unchanged backups are skipped, prior backup bytes are retained, invalid local settings are excluded, and unavailable or locked destinations recover without modifying local files.
- Windows PowerShell 5.1 installation, application identity and actual-package publication checks passed. Fresh setup restores a valid host backup or defaults without writing to the share. Existing local configuration and media are preserved, including legacy migration and preview isolation.
- Physical BETA capture and its network backup operation require verification from BETA after publication.
