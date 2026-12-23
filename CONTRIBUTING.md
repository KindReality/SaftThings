# Contributing

Have an idea for a new trigger, playback feature, hardware integration, or a better show-building experience? Open an issue and describe what you want to build and how you would use it.

For code contributions:

1. Create a branch for a focused change.
2. Follow [BUILDING.md](BUILDING.md). Local builds do not publish to the LAN share. Production releases are built and verified with Release.cmd from committed GitHub main.
3. Run the relevant executable test harnesses and report which checks passed. Mention hardware or fixtures needed to reproduce your results.
4. Submit a pull request explaining the behavior change and how you verified it.

Keep media, generated output, logs, credentials, and per-machine configurations out of Git. Preserve existing user configurations when changing installation or update behavior. Hardware integrations should document the devices and wiring they require.

Project-authored source is distributed under `AGPL-3.0-only`; preserve copyright and third-party notices.
