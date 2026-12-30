# Saft Things

Saft Things coordinates interactive shows across Windows computers, displays, speakers, and connected hardware. Use Controller to build scenes, schedule playlists, and respond to triggers; use Experience to play the resulting video and audio, map projections, and drive lighting.

Check out the source code and build your own. Let's work together! What exciting features would you add?

## Projects

| Folder | Purpose |
| --- | --- |
| `Controller/` | Windows show controller, scene and playlist editor, discovery, media distribution, and serial hardware integration. |
| `Experience/` | Current Experience application (`Experience.exe`), with Direct3D video, audio routing, projection calibration, lighting, and visualization integration. |
| `Shared/` | Source and assets linked into the applications: networking, media, configuration, updates, timing, appearance, and telemetry. |
| `Controller.Tests/`, `Experience.Tests/`, `Telemetry.Tests/`, `Shared.Tests/` | Executable test harnesses and shared test support. |
| `microcontroller/` | Arduino Mega firmware and setup instructions used by Controller. |

## Build your own

Use Windows x64 and a .NET SDK that supports `net10.0-windows`. Running the applications also requires the x64 .NET 10 Desktop Runtime. From the repository root:

```powershell
dotnet build SaftThings.sln -c Release
```

Builds create a complete local package in `artifacts\preview`. Use `Build.cmd` and `Preview.cmd` during development. After committing and pushing, use `Release.cmd` to build, test and publish the exact GitHub main revision to `%PROGRAMDATA%\SaftThings\Deployment`. `Release.cmd -CheckOnly` reports version drift. Ordinary builds never update the network share. Run `Setup-Primary.cmd` locally once to prepare a primary, then `\\<PrimaryName>\SaftThings\install.cmd` on secondary computers. Any host name or Windows account can be used. See [INSTALLATION.md](INSTALLATION.md) and [BUILDING.md](BUILDING.md) for application setup, optional deployment, and test commands. Media files and machine-specific configurations are supplied separately. The `SaftThings` environment variable selects the shared deployment/configuration folder; optional visualization features use a separately licensed SoundSpectrum G-Force installation.

## Learn and contribute

- [Controller guide](Controller/README.md)
- [Experience guide](Experience/README.md) and [architecture](Experience/ARCHITECTURE.md)
- [Networking protocol](NETWORKING.md) and [telemetry](TELEMETRY.md)
- [Arduino Mega setup](<microcontroller/Arduino mega/README.md>)
- [Contributing](CONTRIBUTING.md)

Open an issue to suggest a feature or share what you are building. Pull requests are welcome.

## License

Copyright (C) 2026 Michael Saft.

Original project-authored source code is licensed under the GNU Affero General Public License, version 3 only (SPDX: `AGPL-3.0-only`). See [LICENSE](LICENSE) for the full terms. Third-party software, libraries, assets, and media retain their respective copyrights and licenses; this notice does not relicense them.
