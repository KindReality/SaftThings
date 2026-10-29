# SaftThings

SaftThings coordinates interactive shows across Windows computers, displays, speakers, and connected hardware. Use Controller to build scenes, schedule playlists, and respond to triggers; use Experience to play the resulting video and audio, map projections, and drive lighting.

Check out the source code and build your own. Let's work together! What exciting features would you add?

## Projects

| Folder | Purpose |
| --- | --- |
| `Controller/` | Windows show controller, scene and playlist editor, discovery, media distribution, and serial hardware integration. |
| `experiencex/` | Current Experience application (`ExperienceX.exe`), with Direct3D video, audio routing, projection calibration, lighting, and visualization integration. |
| `Shared/` | Source and assets linked into the applications: networking, media, configuration, updates, timing, appearance, and telemetry. |
| `Controller.Tests/`, `ExperienceX.Tests/`, `Telemetry.Tests/`, `Shared.Tests/` | Executable test harnesses and shared test support. |
| `microcontroller/` | Arduino Mega firmware and setup instructions used by Controller. |

## Build your own

Use Windows x64 and a .NET SDK that supports `net9.0-windows`. Running the applications also requires the x64 .NET 9 Desktop Runtime. From the repository root:

```powershell
dotnet build SaftThings.sln -c Release
```

Builds stay in the local project output folders by default. See [BUILDING.md](BUILDING.md) for application setup, optional deployment, and test commands. Media files and machine-specific configurations are supplied separately. OneDrive is required by the current application configuration workflow; optional visualization features use a separately licensed SoundSpectrum G-Force installation.

## Learn and contribute

- [Controller guide](Controller/README.md)
- [Experience guide](experiencex/README.md) and [architecture](experiencex/ARCHITECTURE.md)
- [Networking protocol](NETWORKING.md) and [telemetry](TELEMETRY.md)
- [Arduino Mega setup](<microcontroller/Arduino mega/README.md>)
- [Contributing](CONTRIBUTING.md)

Open an issue to suggest a feature or share what you are building. Pull requests are welcome.

## Source and license

This focused repository was extracted from [KindReality/Golf](https://github.com/KindReality/Golf), including the current working source for Controller and Experience. It starts with a fresh history containing these projects and their supporting files.

Copyright (C) 2026 Michael Saft.

Original project-authored source code is licensed under the GNU Affero General Public License, version 3 only (SPDX: `AGPL-3.0-only`). See [LICENSE](LICENSE) for the full terms. Third-party software, libraries, assets, and media retain their respective copyrights and licenses; this notice does not relicense them.
