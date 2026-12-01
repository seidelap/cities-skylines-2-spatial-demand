# Spatial Demand — Cities: Skylines II

A local demand model for Cities: Skylines II. The aim is that rents, vacancies,
construction and the type of business at each place respond to what actually happens
nearby, instead of to citywide demand bars.

- [The proposal](docs/local-demand-proposal.md): what changes for each building type
  and why.
- [Modules and downstream effects](docs/local-demand-modules.md): what to build, how
  each piece is called, and what it affects in the game.
- [In-game checks](docs/in-game-checks.md): what has been tried in the game.
- [References](docs/references.md): where claims about the game come from.

**Status: version 0.6, foundation only, untested in the game.** This is a rewrite from
an empty tree. It loads and does nothing: no capability is registered yet.

## The rule every capability follows

Each capability has one setting:

- **Off:** the game decides, as if the capability did not exist.
- **Observe:** the capability logs what it would do; nothing in the city changes.
- **Apply:** the capability acts.

Leaving Apply always undoes what Apply changed. Bookkeeping continues when Off. A fault
turns only that capability Off; the others keep running. No capability calls another.
This is enforced by `CapabilitySwitch` in the core, which every capability runs
through, and covered by portable tests.

## Run local checks

Install .NET SDK 10, then:

```sh
dotnet run --project tests/SpatialDemand.Tests -c Release
```

The core targets **.NET Standard 2.1**; the mod compiles the same source with the
official toolchain. The checks do not test the game: there is no ECS, serialization,
pathfinding or in-game effect here.

## Build the actual mod

Use the Windows test machine with a licensed game installation. The script builds
against an existing installation; it does not provision a machine, sign in, or
publish anything to Paradox Mods.

1. Install the game and its modding toolchain, and set `CSII_TOOLPATH` if needed.
   Install .NET SDK 10 and the Windows x64 .NET 6 runtime, which the official
   postprocessor needs.
2. Check out this branch on that machine.
3. Run:

   ```powershell
   .\tools\build-windows.ps1 -GameDirectory 'D:\Steam\steamapps\common\Cities Skylines II'
   ```

   The script runs the core checks, builds the real mod, and writes a package with a
   manifest of the game assembly version and hashes. Close the game first if
   installing. Add `-NoDeploy` to build into an isolated staging folder instead,
   leaving the installed mod untouched.
4. Follow the [in-game checks](docs/in-game-checks.md) and record the results.

The project's copy step refuses an unspecified destination, and staging can never
write into the installed mods folder.

## Where to read the code

| File | Responsibility |
| --- | --- |
| `src/SpatialDemand.Core/Capability.cs` | The switching rule |
| `src/SpatialDemand.Mod/CapabilitySystem.cs` | Base for every capability in the game |
| `src/SpatialDemand.Mod/Mod.cs` | Entry point |
| `tests/SpatialDemand.Tests/` | Portable checks |

## Earlier work

Version 0.5 is on `codex/simple-cim-economy`. The first prototype and its original
design document are on `claude/cs2-mod-design-plan-wxqpk7`.
