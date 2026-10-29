# Extraction validation

Validated on Windows on October 29, 2026. The source was copied from the current Controller and ExperienceX working tree in `KindReality/Golf`, based on commit `78302e8309f5c7e0fd2765d14327bb197c207c74`, including its pending changes and required new source files.

## Results

- `dotnet build SaftThings.sln -c Release -p:CopyBuildOutputToOneDrive=false`: passed, zero warnings and errors.
- ExperienceX default fast test suite: passed.
- Telemetry test harness: passed.
- Controller `--scene-defaults` suite: passed.
- Controller default test suite: stops at an existing assertion in `Controller.Tests/PlaylistLifecycleChecks.cs` that expects `active-zone-1`, `active-zone-2`, and `active-zone-3` in the shipped defaults. Current defaults provide the idle/active activation and ambient playlists instead. This assertion and the source defaults were preserved from the original working tree.

These checks do not certify every optional hardware integration. Media fixtures and operational hardware are supplied separately.

## Repository changes

The repository includes Controller, the current ExperienceX application, shared source and assets, related tests, Arduino Mega firmware, and supporting guides. Legacy Camera and Experience implementations, unrelated Golf projects, media, build output, logs, benchmark captures, and the original repository's Git history are excluded.

The new solution builds the two applications and their executable test projects. License packaging paths now resolve from this repository root. OneDrive deployment is opt-in rather than automatic. The legacy Camera restart was removed from `experiencex/Verify-Outputs.ps1`, and top-level build and contribution instructions were added. Application source, configuration templates, executable names, and protocols are retained.
