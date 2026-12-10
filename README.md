## ProjectEP (BarotraumaEP)

ProjectEP is an unofficial, source-available fork of [Barotrauma](https://github.com/FakeFishGames/Barotrauma) focused on client and dedicated-server performance and compatibility with the base game and community mods.

**Active ProjectEP contributors:** [NotAlwaysTrue](https://github.com/NotAlwaysTrue), [4-S-H](https://github.com/4-S-H), and [LYAN0526](https://github.com/LYAN0526).

- [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3629459376)
- [Development branch](https://github.com/NotAlwaysTrue/BarotraumaEP/tree/Dev)
- [Releases and Nightly builds](https://github.com/NotAlwaysTrue/BarotraumaEP/releases): Standard archives are patches for a matching Barotrauma installation, not standalone copies of the game.
- [Issue tracker](https://github.com/NotAlwaysTrue/BarotraumaEP/issues): Search existing reports first. To report a crash, performance regression, or mod compatibility problem, use the [ProjectEP bug report template](https://github.com/NotAlwaysTrue/BarotraumaEP/issues/new?template=projectep-bug-report.md).

ProjectEP is a modified version of Barotrauma. The upstream [Barotrauma EULA](EULA.txt) applies.

---

# Barotrauma

Copyright © FakeFish Ltd 2017-2026

Before downloading the source code, please read the [EULA](EULA.txt).

If you have a question or an issue to report, please check our [Contribution Guideline](https://github.com/Regalis11/Barotrauma/blob/master/CONTRIBUTING.md).

If you're interested in working on the code, either to develop mods or to contribute something to the repository, you will also find instructions in the [Contribution Guideline](https://github.com/Regalis11/Barotrauma/blob/master/CONTRIBUTING.md).

## EP thread placement

The client and dedicated server accept these launch options independently.

| Option | Effect |
| --- | --- |
| `-corecount 2` | Select the first two available physical cores. |
| `-forceusephysiccore 0,2,4,6` | Select physical cores by ID, including their allowed SMT siblings. |
| `-forceuselogiccore 1,4,5` | Select logical CPUs by ID. On Windows and Linux, EP affinity masks include only the listed CPUs. |
| `-enablehyperthreading` | On Windows and Linux, use one EP compute worker per allowed logical CPU on each eligible compute core. Applies only with automatic selection or `-forceusephysiccore`. |

When several core selectors are supplied, only the last occurrence of `-corecount`, `-forceusephysiccore`, or `-forceuselogiccore` takes effect. For example, `-forceusephysiccore 2,3 -forceuselogiccore 1,4` selects logical CPUs 1 and 4. The `-enablehyperthreading` switch works independently of selector order.

IDs are zero-based. Windows orders physical cores by processor group and core index; a logical CPU ID is its processor group multiplied by 64 plus its index in that group. Linux orders online physical cores by their first logical CPU and uses the kernel CPU number for logical IDs. Only CPUs available to the process can be selected on these platforms. When a logical list includes siblings, EP groups them by physical core in order of first appearance. The usual client reservations and compute-worker policy apply within that selection.

The client reserves physical cores for simulation and rendering when available. The dedicated server has no such reservation. With automatic core selection on a hybrid CPU, compute workers use the fastest cores and dedicated threads use the remaining performance classes. On homogeneous CPUs or with manual core selection, EP packs dedicated threads in pairs where possible. Dedicated threads release their allocation when they exit. Ordinary .NET background tasks use the runtime scheduler.

By default, EP starts up to one compute worker per eligible physical core. With `-enablehyperthreading`, each worker binds to one logical CPU. Small batches use one worker per physical core before using additional SMT siblings. Client reservations and dedicated-thread allocations still apply to whole physical cores. For example, four eligible compute cores with two allowed logical CPUs each can run up to eight workers. On macOS, EP uses one worker per eligible physical core.

On macOS, the OS chooses the actual CPUs. With either ID list, EP reports the resulting physical-core budget. A physical list contributes one core per ID, capped at the available count. A logical list is converted using the ratio of enabled physical to logical CPUs, rounded up and capped at the available physical count. For example, three logical IDs on a 4-core, 8-thread Mac give a two-core budget; on a Mac with one logical CPU per core they give a three-core budget.

## Links:

**Official Website:** www.barotraumagame.com

**Steam Forums:** https://steamcommunity.com/app/602960/discussions/

**Discord:** https://discordapp.com/invite/undertow

**Wiki:** https://barotraumagame.com/wiki/Main_Page

## Prerequisities:
### Windows
- [Visual Studio](https://www.visualstudio.com/vs/community/) with C# 10 support (VS 2022 or later recommended)
### Linux
- [.NET 8 SDK](https://docs.microsoft.com/en-us/dotnet/core/install/linux)
### macOS
- [Visual Studio 2022 for Mac](https://visualstudio.microsoft.com/vs/mac/)
