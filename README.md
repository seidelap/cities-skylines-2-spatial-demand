# Spatial Demand — Cities: Skylines II

A local demand model for Cities: Skylines II. The aim is that rents, vacancies,
construction and the type of business at each place respond to what actually happens
nearby, instead of to citywide demand bars. The design is in
[the proposal](docs/local-demand-proposal.md); the code changes it needs are mapped in
[modules and downstream effects](docs/local-demand-modules.md).

**Status: version 0.6, foundation only, untested in the game.** This version removes
the earlier shopping, wage and housing-choice experiments and gives each remaining
capability its own Off / Observe / Apply setting. It has not been compiled against
the game yet. The behaviour of the two remaining capabilities is unchanged from 0.5.

## Capabilities

Every capability is self-contained. Off hands the decision back to the game, Observe
only logs what it would do, and Apply acts. No capability depends on another being
applied.

| Capability | Setting | What it does today |
|---|---|---|
| Business type by site | `BusinessSites` (default Observe) | Compares compatible business types at vacant premises using current buy orders and stocked suppliers. Apply opens at most one extra company per game day; the game's own entry continues. |
| Construction gate | `Construction` (default Off), plus `ConstructionIgnoresCitywideDemand` | Forecasts tenant-supported rents for proposed buildings and, in Apply, lets only the best funded project go ahead, one at a time. The separate switch lets proposals through even when the citywide demand bar is empty. |

Shared read-only services, which never change the game, are `BusinessQuotes`
(buyers, sellers and compatible business types) and `ConstructionHousingSystem`
(household quotes for proposed homes).

Shopping, wages, household home choice, migration and rent all stay with the game.
Planned capabilities (market land value, construction by fill price, a local demand
display, and three later ones) are described in the proposal and have no setting
until they exist.

## Run local checks

Install .NET SDK 10, then:

```sh
dotnet run --project tests/SpatialDemand.Tests -c Release
```

The portable core targets **.NET Standard 2.1**. The mod compiles the same core
source using the official toolchain's target (**.NET Framework 4.8** in the tested
version). Only the test runner uses .NET 10. It checks business choices, freight quotes,
construction forecasts, capacity competition and randomized housing markets.
It does not pretend to test ECS, game serialization, pathfinding or in-game effects.

## Build and test the actual mod

Use your Windows/GCP test machine with a licensed game installation. The script
below checks and builds an existing installation; it does not provision a VM,
install Steam, sign in, or publish anything to Paradox Mods.

1. Finish installing the game and its modding toolchain. Set `CSII_TOOLPATH` if the
   installer has not made it available in the current shell. Install .NET SDK 10.
   The tested official postprocessor also requires the Windows x64 .NET 6 runtime,
   installed alongside the SDK. If using a portable SDK, ensure its directory comes
   first in this shell's PATH; a runtime-only installation cannot run SDK commands.
2. Check out this branch on that machine.
3. Run:

   ```powershell
   .\tools\build-windows.ps1 -GameDirectory 'D:\Steam\steamapps\common\Cities Skylines II'
   ```

   The script runs core tests, builds the **real** mod, and creates a local package
   plus a manifest recording the installed game assembly version and hash. The
   official toolchain may also deploy the build into the local Mods directory.
   Close the game first for installation. Add `-NoDeploy` to compile and package
   into an isolated staging directory while the game remains open; this does not
   update the installed mod. The package includes the generated native libraries.
   Install the whole package.
4. Follow [the in-game acceptance procedure](docs/game-validation.md) on a test city,
   first observing and then applying choices. Record the game version and results.

Direct game build:

```powershell
dotnet build src/SpatialDemand.Mod -c Release -p:CSIIToolPath='C:\path\to\toolchain' -p:SpatialDemandStageDirectory='D:\mod-staging\SpatialDemand'
```

The current adapter was checked against the source references listed in
[API references](docs/api-references.md), including a November 2025 game source
snapshot. Compilation and official postprocessing against game 1.6.0f1 passed for
versions 0.2 through 0.5. **Version 0.6 has not been compiled against the game**;
it needs a build on the Windows machine before anything else. The game has since
moved to 1.6.4f1, with a free update due on 2 December 2026. Compilation does not
establish gameplay behavior.

The copy target refuses an unspecified destination. The wrapper verifies the
resolved staging path before compiling; actual installation requires the game's
files to be unlocked and explicit `SpatialDemandAllowInstall=true` from the wrapper.

## Where to read the code

| File | Responsibility |
| --- | --- |
| `src/SpatialDemand.Mod/Mod.cs`, `Settings.cs` | Entry point, system registration and the per-capability settings |
| `src/SpatialDemand.Mod/BusinessChoiceSystem.cs` | Capability: business type by site |
| `src/SpatialDemand.Mod/BusinessQuotes.cs` | Shared: buyers, stocked sellers, compatible business types |
| `src/SpatialDemand.Mod/ShoppingPriceQuote.cs` | Shared: a seller's checkout price terms |
| `src/SpatialDemand.Core/BusinessMarket.cs` | Buyer and supplier choices and business surplus |
| `src/SpatialDemand.Mod/ConstructionChoiceSystem.cs` | Capability: construction gate, saved permit and completion checks |
| `src/SpatialDemand.Mod/ConstructionProposalSystem.cs` | Optional bypass of the citywide demand threshold |
| `src/SpatialDemand.Mod/ConstructionHousingSystem.cs`, `HomeOffers.cs` | Shared: household quotes for proposed and existing homes |
| `src/SpatialDemand.Core/DevelopmentMarket.cs` | Tenant bids, posted-rent choice and project argmax |
| `src/SpatialDemand.Core/Housing.cs`, `HousingMarket.cs` | Household and home records; sequential choice among limited homes |
| `tests/SpatialDemand.Tests/Program.cs` | Portable checks |

## Next implementation steps

Following the order of work in [the module map](docs/local-demand-modules.md):

1. Build 0.6 on the Windows machine and confirm it loads with both capabilities Off.
2. Add site records and nearby averaging, read-only, with logs.
3. Rework business scoring to use sales and costs recorded nearby.
4. Add the home score adapter and the home-seeker recorder.
5. Add market land value, observe mode first.
6. Rework construction around the fill price.
7. Add the local demand display.

The earlier economy prototype is preserved at commit
[`67f4b1c`](https://github.com/seidelap/cities-skylines-2-spatial-demand/tree/67f4b1cf31567196ac230f119c398e94db31f970)
and on `claude/cs2-mod-design-plan-wxqpk7`. Version 0.5, with shopping and wage
experiments, is on `codex/simple-cim-economy`.
