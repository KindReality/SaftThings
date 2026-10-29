# Build and run SaftThings

## Prerequisites

- Windows x64, Git, and a .NET SDK supporting `net9.0-windows`.
- The x64 .NET 9 Desktop Runtime for running the applications.
- OneDrive configured for the current application configuration workflow.
- A working GPU for Experience video. Arduino, WLED, and SoundSpectrum G-Force are optional integrations.

Compiled shaders are included. A Windows SDK with `fxc.exe` is needed only when changing HLSL; use `experiencex/Compile-Shaders.ps1`.

## Build

Run from the repository root:

```powershell
dotnet build SaftThings.sln -c Release
```

To build only the applications:

```powershell
dotnet build Controller/Controller.csproj -c Release
dotnet build experiencex/ExperienceX.csproj -c Release
```

NuGet restores dependencies during the build. Outputs are under each project's `bin/Release/net9.0-windows` folder. Existing namespaces, executable names, configuration locations, and network protocols are retained.

Debug builds select Controller's Development environment; Release builds select Production.

## Installation and configuration

The current apps use configuration templates and per-hostname files under `%OneDrive%\Home Technologies\Bin\Controller` and `%OneDrive%\Home Technologies\Bin\ExperienceX`. `OneDriveConsumer` and `OneDriveCommercial` are fallbacks. Machine-specific settings and media stay outside the source repository.

Builds in this repository do not copy into OneDrive unless explicitly requested. For a deliberate deployment from your development machine:

```powershell
dotnet build Controller/Controller.csproj -c Release -p:CopyBuildOutputToOneDrive=true
dotnet build experiencex/ExperienceX.csproj -c Release -p:CopyBuildOutputToOneDrive=true
```

This publishes build output to the shared OneDrive Bin, where running installations may detect and apply updates. Use the opt-in only when you intend to update those installations. Override `PhotoBoothBinRoot` to choose a different deployment destination; this existing property name remains compatible with the launchers.

For first installation, use `Install-Controller.cmd` and `Install-Experience.cmd` in the corresponding deployed package folders. The scripts check runtime prerequisites and configure network access. Use `Restart-Controller.cmd` and `Restart-Experience.cmd` for subsequent launches and updates. See the application guides for network setup, configuration paths, local runtime locations, media, and optional hardware.

## Tests

These projects are executable test harnesses. After building the solution:

```powershell
dotnet Controller.Tests/bin/Release/net9.0-windows/Controller.Tests.dll
dotnet ExperienceX.Tests/bin/Release/net9.0-windows/ExperienceX.Tests.dll
dotnet Telemetry.Tests/bin/Release/net9.0/Telemetry.Tests.dll
```

Additional suites are selected by arguments in each harness's `Program.cs`. Hardware and integration suites may require connected displays, audio endpoints, local fixtures, or licensed software. Media fixtures are excluded from Git and must be supplied locally. Read a suite's prerequisites before running it against operational hardware.

See [VALIDATION.md](VALIDATION.md) for the extraction checks and an existing Controller test limitation.
