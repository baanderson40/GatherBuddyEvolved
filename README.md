# Gather Buddy Evolved — Personal Development Fork

<img src="images/icon.png" alt="Gather Buddy Evolved icon" width="96" align="right">

Simplify Gathering and Fishing to the extreme.

[![Latest version](https://img.shields.io/github/v/release/baanderson40/GatherBuddyEvolved?style=for-the-badge&label=Latest%20version&color=2972B6)](https://github.com/baanderson40/GatherBuddyEvolved/releases/latest)
[![Total downloads](https://img.shields.io/github/downloads/baanderson40/GatherBuddyEvolved/total?style=for-the-badge&label=Total%20downloads&color=2972B6)](https://github.com/baanderson40/GatherBuddyEvolved/releases)
[![Last release](https://img.shields.io/github/release-date/baanderson40/GatherBuddyEvolved?style=for-the-badge&label=Last%20release&color=2972B6)](https://github.com/baanderson40/GatherBuddyEvolved/releases/latest)

> **This is a personal, experimental fork, not an official upstream release.**
> Maintained by [baanderson40](https://github.com/baanderson40). Releases are published through a personal
> custom plugin repository. Features may be incomplete or unstable.

This repository forks [FFXIV-CombatReborn/GatherBuddyReborn](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn),
which builds on the original [GatherBuddy](https://github.com/Ottermandias/GatherBuddy) plugin for Final Fantasy XIV.
Upstream maintainers do not support changes made in this fork, and their projects are not implied to endorse it.

For the upstream project, its documentation, and its installation options, visit the
[upstream repository](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn).
Installing an upstream release does **not** install the changes in this fork.

## Features

- Find gathering nodes and fish by item name, with uptime, weather and bait information.
- Timers and alarms for timed nodes and fish.
- AutoGather: gather the items on your lists automatically, including timed nodes and fishing.
- Vulcan crafting: crafting lists with Raphael or Adaptive solvers, and material acquisition from retainers,
  vendors, the Market Board and aetherial reduction.
- Collectables turn-in and purchases.

See the [fork documentation](docs/README.md) for feature guides.

## Installation

1. In game, open `/xlsettings` → **Experimental**.
2. Under **Custom Plugin Repositories**, add:

   ```
   https://raw.githubusercontent.com/baanderson40/dalamud_plugins/main/repo.json
   ```

3. Save, then install **Gather Buddy Evolved** from `/xlplugins`.

Load only one GatherBuddy build at a time: unload GatherBuddy Reborn or a dev build first.

## Requirements

- Automated navigation: [NavReborn](https://github.com/FFXIV-CombatReborn/NavReborn) or MappingTheRealm.

## Usage

| Command | Description |
|---|---|
| `/gbe` | Toggle the Gather Buddy Evolved window. |
| `/gbe auto` | Toggle AutoGather. |
| `/gather <item name>` | Find, teleport to and mark the best location for an item. |
| `/vulcan` | Toggle the Vulcan crafting window. |

See the [commands and IPC reference](docs/commands-and-ipc.md) for the full list.

## Configuration

Settings are in the Gather Buddy Evolved window (`/gbe`) and the Vulcan window (`/vulcan`), including navigation,
AutoGather, gathering lists, and crafting and material-acquisition options.

## Building from source

See the [build guide](https://github.com/baanderson40/dalamud_plugins/blob/main/BUILDING.md). Crafting with Raphael
also needs the Raphael CLI staged first; see [Raphael development](docs/raphael-development.md).

```powershell
dotnet build .\GatherBuddy\GatherBuddy.csproj -c Release -p:Platform=x64
```

## Support

This is a personal development repository, not a supported release channel. Report fork-specific issues on
[GitHub Issues](https://github.com/baanderson40/GatherBuddyEvolved/issues); do not ask upstream maintainers to debug this fork.
When reporting an upstream issue, first reproduce it on an unmodified upstream build and follow upstream's reporting guidance.

This plugin is independent and is not affiliated with any Discord server, including [Puni.sh](https://discord.com/channels/1001823907193552978/1001831016773730314), [Combat Reborn](https://discord.com/channels/1064448004498653245/1246635621506617375), and [XIVLauncher & Dalamud](https://discord.com/channels/581875019861328007/585958820061249537).

Please don’t ask questions about this plugin or request support on Discord. Use [GitHub Issues](https://github.com/baanderson40/GatherBuddyEvolved/issues) instead.

## License and Acknowledgements

See [LICENSE](LICENSE) for the Apache License 2.0. Existing attribution and license terms remain applicable.
Credit belongs to the upstream maintainers and the contributors whose work this project builds on:

- [GatherBuddyReborn](https://github.com/FFXIV-CombatReborn/GatherBuddyReborn): the Combat Reborn team and contributors.
- All contributors to Dalamud and FFXIVLauncher.
- [Artisan](https://github.com/PunishXIV/Artisan): Taurenkey, pksage, Limiana, et al.
- [GatherBuddy](https://github.com/Ottermandias/GatherBuddy): Ottermandias, et al.
- [vnavmesh](https://github.com/awgil/ffxiv_navmesh): awgil, xanderscore, et al.

Acknowledgement does not imply endorsement or support for this fork.
