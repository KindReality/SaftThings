# Build, preview and publish

Keep the repository at its existing location. Windows x64 and the .NET 9 SDK are required for development; installed apps use the x64 .NET 9 Desktop Runtime. Optional Arduino, WLED and licensed SoundSpectrum G-Force integrations remain separate.

## Development workflow

- `Build.cmd` builds the Release solution and verifies a complete package under `artifacts\preview`. Ordinary `dotnet build SaftThings.sln -c Release -m:1` also creates preview packages. Builds never write to the installation share, regardless of the registered SaftThings variable.
- `Preview.cmd` starts the preview Controller and Experience with separate configuration, caches, programs and logs. Close installed copies first: preview shares the normal single-instance and global-shortcut behavior. Attach a debugger to these preview processes when needed.
- `Preview.cmd -Action StopPreview` stops only the preview processes.
- `Publish.cmd` promotes the exact verified preview package to `%PROGRAMDATA%\SaftThings\Deployment`. It does not rebuild, overwrite working configuration/media, or require a preview to be running. A changed/incomplete package is rejected before touching deployment. Both app manifests are published after all payload files.

For automation, call `Development\Workflow.ps1 -Action Build|Preview|StopPreview|Publish`. Publishing accepts an explicit `-Destination` for an isolated test or authorized remote destination. A failed build cannot publish a partially updated preview: Build.cmd records both verified manifest fingerprints.

Preview uses only process-local settings: SaftThings points at the preview package and SaftThingsProfile is Preview. The installed user environment setting is unchanged. UDP traffic and catalog endpoints use loopback addresses and ports 54342-54345. Arduino access, peer media discovery and LED streaming are disabled. Put sample media in `%LOCALAPPDATA%\SaftThings\Preview\Controller\Media`; preview Experience copies it locally through the normal local-controller path.

Launch setup and preview from File Explorer or a standalone Windows terminal. Packaged developer tools can redirect AppData writes into private storage even when their child processes report no package identity. Setup and preview check the physical storage location and reject that context before running the applications or migrating data.

## Installation and folders

Run `Setup-Primary.cmd` locally once on the primary, from the repository after building or from a complete deployment package. It publishes to ProgramData, prepares the share and installs both applications. Secondary machines run `\\<PrimaryName>\SaftThings\install.cmd`. Any host name or Windows account is supported; no OneDrive installation mode is used.

- Source: existing repository, outside OneDrive.
- Preview packages: `artifacts\preview`, excluded from Git.
- Published package/settings: `%PROGRAMDATA%\SaftThings\Deployment`, exposed as `\\<PrimaryName>\SaftThings`.
- Installed binaries: `%LOCALAPPDATA%\Programs\SaftThings\Controller` and `Experience`.
- Durable local state: `%LOCALAPPDATA%\SaftThings` (Configuration, Packages, Launcher, Logs, Controller\Media, Experience\Media).
- Preview state: Preview beneath those per-user program/data roots.
- TEMP: disposable verification/update staging only.

The persistent user SaftThings variable identifies the published UNC source, not the repository or executable cache. Preview overrides it only in its own processes. See INSTALLATION.md for credentials, migration and primary preparation.

## Checks

Run the executable Controller.Tests, Experience.Tests and Telemetry.Tests harnesses from their build outputs. Targeted PowerShell checks under Shared.Tests cover installation, storage migration, publication, offline restarts and package verification. Use Windows PowerShell 5.1 for installer compatibility. Compile changed shaders with Experience\Compile-Shaders.ps1; compiled shaders are included in source.
