# Install Saft Things

## Primary

Run `Setup-Primary.cmd` locally on the intended primary. When run from the repository, build first; setup uses artifacts\preview. A complete package obtained elsewhere also works. Setup verifies both applications, promotes them to `%PROGRAMDATA%\SaftThings\Deployment`, preserves shared configurations, and prepares `\\<PrimaryName>\SaftThings`. It then installs both applications using the same normal-user path as secondaries.

The initial Windows administrator step creates/reuses the nonadministrator SaftKiosk share account, prepares share/NTFS access, firewall rules and local media sharing. Existing passwords are retained; new passwords require at least nine characters, with symbols optional. The publisher/folder owner retains full access. Clients read packages and can update Configuration; other permitted Windows accounts also work. Primary setup reuses the bundled offline .NET runtime or obtains and verifies it from Microsoft when absent. Secondary installation needs no Internet access.

Rerunning primary setup can relocate an existing SaftThings share to the standard ProgramData location. Working configuration is retained, original data stays available for rollback, and share access entries are preserved. Failed share relocation attempts restore the previous share. Ordinary client installation never creates a software deployment share.

## Secondary

Run `\\<PrimaryName>\SaftThings\install.cmd` as the Windows user who will use the apps. The invocation path determines the primary. No account classification or OneDrive identity check is involved. An explicit -Root is available for controlled staging/repair.

Windows must authenticate before opening the network installer. Use an account permitted on the primary and select Remember my credentials when offered. The installer's Saft Things share access prompt accepts a server-local account (`<PrimaryName>\username`) or Microsoft account (`MicrosoftAccount\your-email`; a bare email is expanded). Use the account password, not a Windows Hello PIN. The installer authenticates before automatically saving credentials in the current user's Windows Credential Manager. Working connections and saved credentials are reused across reboots. Each different Windows user authenticates once.

Failures distinguish unreachable hosts, missing shares, authentication/permission problems and incomplete packages. Windows error 1219 means another account already has a connection to that server; setup does not forcibly disconnect other shares or replace saved credentials after failed authentication.

Accept the Windows administrator prompt for initial machine preparation. Application installation, shortcuts and saved credentials belong to the original user; alternate administrator credentials do not need access to the network source.

Open the installer from File Explorer or a standalone Windows terminal. Some packaged developer terminals redirect AppData into their private storage, which Windows file sharing cannot see. Setup checks the physical data-folder location and rejects that context before migrating data or changing shares.

## Local operation

Binaries run from `%LOCALAPPDATA%\Programs\SaftThings\Controller` and `Experience`. They monitor the shared source in the background and restart from verified local copies after updates. A complete package is verified before a working app is stopped. TEMP is used only for disposable staging. Durable verified packages allow offline startup and recovery if an executable cache is cleared.

Local settings, media and logs use `%LOCALAPPDATA%\SaftThings`:

- `Configuration\<App>\appsettings.<HOST>.json`
- `Controller\Media` and `Experience\Media`
- `Logs\Controller` and `Logs\Experience` (renderer diagnostics beneath Experience)
- `Packages\<App>` and `Launcher`

Each computer owns its local hostname configuration. Applications periodically back up valid local settings to `\\<PrimaryName>\SaftThings\Configuration\<App>\appsettings.<HOST>.json`, keeping the previous backup as `.bak`. Editing a shared backup does not change the running application. On a fresh installation, if neither a local file nor a recoverable local backup exists, setup may restore a valid backup for that hostname or seed the defaults. A read-only or temporarily unavailable backup destination does not prevent local operation. Publishing retains machine backups, media and logs and updates the managed `Configuration\Experience\streaming-catalog.json`.

Existing computers should rerun the shared installer once for the standard Windows folder layout. Migration preserves previous local data as rollback copies, copies settings/media to the new data root, and keeps historical diagnostics out of TEMP. Renamed application identities are discovered from previous runtime/package metadata. Existing data is not silently overwritten on conflicts. A previous media share is relocated only when it points at the recognized former application media folder; unrelated shares are preserved.

Startup after Windows sign-in is manual. Start Menu shortcuts launch the local cached launcher, and a desktop Sound Control Panel shortcut is provided. Previous owned sign-in startup entries are backed up and removed. Installation starts the apps once. On success, File Explorer selects Controller so it can be pinned manually to Start and the taskbar.

`install.cmd -Plan` and `Setup-Primary.cmd -Plan` report their choices without authentication prompts, elevation or installation. The repository's Build.cmd, Preview.cmd and Release.cmd provide the development and production release workflow described in BUILDING.md. Preview settings are process-local, isolated from installed state, and are not published as show configuration.

## BETA and Antenna

ALPHA publishes the common current package pair. BETA runs the same application binaries and uses its own `appsettings.BETA.json`. To keep BETA updated automatically, run `\\ALPHA\SaftThings\install.cmd` under BETA's normal Windows account after ALPHA has published the current release. If BETA is using a local deployment, run the local `install.cmd -Root "\\ALPHA\SaftThings"` from a normal Windows session. Complete share authentication if prompted using an authorized account, such as `ALPHA\SaftKiosk`; the installer remembers successful credentials. Verify the persistent user `SaftThings` variable points at the share. The installer retains the existing local hostname configuration, including unsent local edits. The applications periodically back it up to the share. Local application binaries and verified cached packages continue to support offline operation.

Use `Release.cmd -CheckOnly` on ALPHA to detect version drift between GitHub main and the published pair. Each installed app reports its running release commit and local manifest SHA-256 through its existing LAN HTTP server at `/release`. For BETA use ports 54244 (Controller) and 54245 (Experience). If the share cannot be reached, the existing verified local installation and cached packages continue working. Rebind BETA to ALPHA's share when connectivity is restored so subsequent releases arrive without manual builds. The managed streaming catalog is supplied automatically. Use the existing ALPHA share permissions rather than storing credentials in scripts or source code.

BETA's Experience uses the USB video capture and paired audio input, one physical display, and the transparent idle background. Keep capture muted and its test volume at or below 5%. Antenna is directed to BETA and HDMI matrix input 2 by the current Nexus/HA release. Use the deployed catalog in `Configuration\Experience\streaming-catalog.json`; Experience creates and refreshes its offline cache in `%LOCALAPPDATA%\SaftThings\Streaming\catalog.json` on demand. Verify capture, audio and stop with the current matrix routing.
