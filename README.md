# Gather Buddy Evolved — Personal Development Fork

> **This is a personal, experimental fork, not an official upstream release.**
> Maintained by [baanderson40](https://github.com/baanderson40). Releases are published through a personal
> custom plugin repository. Features may be incomplete or unstable.

This repository forks [FFXIV-CombatReborn/GatherBuddyReborn](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn),
which builds on the original [GatherBuddy](https://github.com/Ottermandias/GatherBuddy) plugin for Final Fantasy XIV.
Upstream maintainers do not support changes made in this fork, and their projects are not implied to endorse it.

For the upstream project, its documentation, and its installation options, visit the
[upstream repository](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn).
Installing an upstream release does **not** install the changes in this fork.

## Installation

1. In game, open `/xlsettings` → **Experimental**.
2. Under **Custom Plugin Repositories**, add:
   `https://raw.githubusercontent.com/baanderson40/dalamud_plugins/main/repo.json`
3. Save, then install **Gather Buddy Evolved** from `/xlplugins`.

Load only one GatherBuddy build at a time: unload GatherBuddy Reborn or a dev build first.

## Fork Status

The fork inherits upstream gathering, resource-list, and navigation functionality. Automated navigation requires
NavReborn, [vnavmesh](https://github.com/awgil/ffxiv_navmesh) or MappingTheRealm.

See the [fork documentation](docs/README.md) for commands, IPC, setup, and feature guides.

### Upgrade a local Reborn build

Unload the old dev plugin and run `.\tools\Migrate-EvolvedConfig.ps1` in Windows
PowerShell before the first launch. It copies the config and saved data from
`%APPDATA%\XIVLauncher\pluginConfigs`, updates the saved assembly references,
and refuses to overwrite existing Evolved files.
Update the Dalamud dev-plugin entry to `GatherBuddy\bin\Debug\GatherBuddyEvolved.dll`
in your checkout. Load only one build at a time. See the
[commands and IPC reference](docs/commands-and-ipc.md) for the Evolved API.

## Support and Changes

This is a personal development repository, not a supported release channel. Keep fork-specific reports and changes
in [this repository](https://github.com/baanderson40/GatherBuddyEvolved); do not ask upstream maintainers to debug this fork.
When reporting an upstream issue, first reproduce it on an unmodified upstream build and follow upstream's reporting guidance.

## License and Acknowledgements

See [LICENSE](LICENSE) for the Apache License 2.0. Existing attribution and license terms remain applicable.
Credit belongs to the upstream maintainers and the contributors whose work this project builds on:

- [GatherBuddyReborn](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn): the Combat Reborn team and contributors.
- All contributors to Dalamud and FFXIVLauncher.
- [Artisan](https://github.com/PunishXIV/Artisan): Taurenkey, pksage, Limiana, et al.
- [GatherBuddy](https://github.com/Ottermandias/GatherBuddy): Ottermandias, et al.
- [vnavmesh](https://github.com/awgil/ffxiv_navmesh): awgil, xanderscore, et al.

Acknowledgement does not imply endorsement or support for this fork.
