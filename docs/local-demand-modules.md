# Local demand model — modules, callers and downstream effects

Companion to [local-demand-proposal.md](local-demand-proposal.md). It lists what
changes in this repository to build that proposal, how each module is called, and
what each change affects further down.

Nothing here is built. How the mod's own modules are called is read from the code on
this branch. How the game schedules and reads things is from the November 2025
decompiled source snapshot listed in [api-references.md](api-references.md), not the
current game.

## Progress

- **Step 1 is done (version 0.6), untested in the game.** Shopping, labor, payroll,
  Harmony, saved household preferences and the housing choice override are removed.
  Each remaining capability has one Off / Observe / Apply setting, and construction's
  citywide-demand bypass is a separate switch. Business quoting moved into a shared
  read-only `BusinessQuotes` service, so construction no longer calls the business
  capability, and business no longer asks construction about pending projects.
- The tables below describe the code as it was in 0.5, before step 1.

## How the mod was called in 0.5

Everything starts in `Mod.OnLoad` in [Mod.cs](../src/SpatialDemand.Mod/Mod.cs), which
registers each system against a game system and phase. The game then calls each
system's `OnUpdate` on its interval.

| Module | Registered | Interval |
|---|---|---|
| `HousingChoiceSystem` | Before the game's household home search | Every 16 frames |
| `BusinessChoiceSystem` | In the main simulation phase | Every 256 frames |
| `ShoppingChoiceSystem` | Before the game's purchase system; also before save loading | Every 16 frames |
| `LaborChoiceSystem` | After the game's workplace system | Every 4,096 frames |
| `ConstructionProposalSystem` and its restore partner | Immediately before and after the game's zone spawner | Every 16 frames, offset 13 |
| `ConstructionChoiceSystem` | Before the game creates objects from definitions | Every frame |
| `ConstructionHousingSystem` | Not scheduled; called directly by `ConstructionChoiceSystem` | On demand |
| `NegotiatedPayrollHooks.Install()` | Called once from `OnLoad`; currently returns without patching | Once |

The portable core in `src/SpatialDemand.Core` has no game references. The mod
compiles the same source files in, and the test runner in `tests/` exercises them on
any machine.

## Existing modules

### Change

| Module | Does today | Change | Called by | Downstream of the change |
|---|---|---|---|---|
| [Mod.cs](../src/SpatialDemand.Mod/Mod.cs) | Registers all systems; installs payroll hooks | New registration list; drop hook install and shopping restore | The game, at load and unload | Sets the order everything else runs in |
| [Settings.cs](../src/SpatialDemand.Mod/Settings.cs) | Options for housing, business, shopping, labor, construction | Replace with one Off / Observe / Apply switch per capability, plus step size and bounds, floor land value, seeker window | Every system reads it | Old saved settings keys become unused |
| [BusinessChoiceSystem.cs](../src/SpatialDemand.Mod/BusinessChoiceSystem.cs) | Every 256 frames, scans 16 vacant premises, scores types from in-flight orders, and in Apply creates one extra company a day | Run every 16 frames before the game's commercial and industrial property searches. For each company seeking premises, pick the best-margin site and submit the rent request. Keep the code that lists compatible types with capacity, wages and rent. Remove company creation, the order snapshot and the daily cap | The game; `ConstructionChoiceSystem` calls it for business fill prices | See "Rent request" below |
| [BusinessMarket.cs](../src/SpatialDemand.Core/BusinessMarket.cs) | Scores a business type from current buy orders and straight-line freight | Score from sales and input costs recorded nearby. Keep the type and site records and the pick-the-best routine | `BusinessChoiceSystem`, `ConstructionChoiceSystem` | Changes which type wins a site and every business fill price |
| `HousingChoiceSystem.cs` | Read completed home searches and, in Apply, replaced the game's choice | **Done in step 1:** removed. Its home-offer reader moved to [HomeOffers.cs](../src/SpatialDemand.Mod/HomeOffers.cs). The seeker recorder will be a new module in step 4 | — | The game's home choice is untouched |
| [HousingMarket.cs](../src/SpatialDemand.Core/HousingMarket.cs) | Households choose in turn among homes with limited capacity | Keep as the move-in projection. Remove moving cost and the waiting option as written | `HousingChoiceSystem` today; the projection afterwards | Feeds fill prices and land value steps |
| [Housing.cs](../src/SpatialDemand.Core/Housing.cs) | Household and home records; scores space minus rent share minus travel time | Keep the records. Replace the score with one supplied by the game's happiness functions, and the budget rule with the game's per-density affordability limit | `HousingMarket`, `DevelopmentMarket`, both housing systems | Every housing result changes |
| [ConstructionHousingSystem.cs](../src/SpatialDemand.Mod/ConstructionHousingSystem.cs) | Samples 512 households and 32 vacancies, estimates travel by straight line | Build the projection's inputs: recorded seekers, free units, units under construction, the proposal. Keep the travel estimate for proposed buildings | `ConstructionChoiceSystem` only | Feeds the construction decision |
| [DevelopmentMarket.cs](../src/SpatialDemand.Core/DevelopmentMarket.cs) | Tenant bids, payback period, project surplus | Replace with the fill-price search and the floor test. Its rent bisection can be reused | `ConstructionChoiceSystem`, `ConstructionHousingSystem` | Decides what gets built |
| [ConstructionChoiceSystem.cs](../src/SpatialDemand.Mod/ConstructionChoiceSystem.cs) | Intercepts proposed buildings before creation; allows one project at a time and one per game day | Decide by fill price against the floor. Replace the one-project cap with counting units under construction as supply. Stop syncing all jobs every frame while waiting for a batch | The game, every frame; the proposal system reads its `CanGenerate` and sets `ForcedBatch`; `BusinessChoiceSystem` reads `HasPendingProject` | See "Proposed buildings" below |
| [ConstructionProposalSystem.cs](../src/SpatialDemand.Mod/ConstructionProposalSystem.cs) | Sets the game's fast-spawn flag around the zone spawner so proposals appear without citywide demand | Keep, but only for the final stage that bypasses the citywide bars | The game; `Mod.OnDispose` restores the flag | See "Fast-spawn flag" below |
| [ShoppingPriceQuote.cs](../src/SpatialDemand.Mod/ShoppingPriceQuote.cs) | Quotes a seller's price including its recorded buy cost | Keep the recorded-cost read; move it into the new site records | `BusinessChoiceSystem`, shopping code | None |

### Remove

| Module | Why | What removing it affects |
|---|---|---|
| [ShoppingChoiceSystem.cs](../src/SpatialDemand.Mod/ShoppingChoiceSystem.cs), [ShoppingRouteQuotes.cs](../src/SpatialDemand.Mod/ShoppingRouteQuotes.cs), [ShoppingRouteState.cs](../src/SpatialDemand.Mod/ShoppingRouteState.cs), [ShoppingMarket.cs](../src/SpatialDemand.Core/ShoppingMarket.cs) | Shopping choice stays with the game | Three saved component types disappear; the load-time restore registration goes |
| [LaborChoiceSystem.cs](../src/SpatialDemand.Mod/LaborChoiceSystem.cs), [NegotiatedPayrollHooks.cs](../src/SpatialDemand.Mod/NegotiatedPayrollHooks.cs), [NegotiatedWage.cs](../src/SpatialDemand.Mod/NegotiatedWage.cs), [LaborMarket.cs](../src/SpatialDemand.Core/LaborMarket.cs), [LaborContractRules.cs](../src/SpatialDemand.Core/LaborContractRules.cs) | Wages stay with the game; the hooks crashed in the live test and are already switched off | One saved component type disappears; the Harmony dependency, its license file and unsafe code are no longer needed |
| [SavedPreferences.cs](../src/SpatialDemand.Mod/SavedPreferences.cs) | Households no longer have mod preferences, and the mod no longer submits home moves | Two saved component types disappear |

Removing saved component types matters for existing test saves. Whether the game
loads a save that contains components from types that no longer exist is untested,
so old test saves should be treated as disposable.

### Supporting files

| File | Change |
|---|---|
| [SpatialDemand.Mod.csproj](../src/SpatialDemand.Mod/SpatialDemand.Mod.csproj) | Remove the Harmony package, the license copy and the unsafe-code switch |
| [build-windows.ps1](../tools/build-windows.ps1) | Lines 60–76 require and hash the Harmony library; remove them or the build fails |
| [PublishConfiguration.xml](../src/SpatialDemand.Mod/Properties/PublishConfiguration.xml) | Update the description; the `AccessLevel` line may be the field removed in game patch 1.6.4f1 |
| `tests/SpatialDemand.Tests` | Remove the shopping, labor and payroll tests; rework housing and business tests; add tests for land value steps, fill price and nearby averaging |
| `docs/` and `README.md` | Replace the housing, business, construction and shopping pages with the proposal |

## New modules

| Module | What it does | Called by | Reads | Writes |
|---|---|---|---|---|
| Site records (mod) | Gathers, per street segment, the sales, costs and vacancy of what stands there | The game, on a slow interval after the company statistics update | Each company's customer count, income, buying cost, wages and rent paid; its recorded buy and sell cost per product; free units per building | Mod memory only |
| Nearby averaging (core) | Distance-weighted average of site records; units under construction count as supply | Business scoring, fill price, land value steps | Site records | Nothing |
| Home score adapter (mod) | Scores a real or proposed home for a household using the game's happiness functions | The move-in projection | Building type, street coverage, pollution and noise maps, neighbours' crime, garbage, mail and utilities | Nothing |
| Fill price (core) | Finds the highest rent at which a proposed building still fills | `ConstructionChoiceSystem`, land value steps | The projection | Nothing |
| Market land value (mod and core) | Holds one value per street segment and steps it | The game, in step with its own land value update | Vacancy, fill price for one more unit, neighbours for new streets | The game's land value on each segment; one saved value per segment |
| Zone preference adjustment (mod, part of market land value) | Changes the three land-value weights used to rank lots | Whenever market land value enters or leaves Apply, and at unload | Settings | The game's zone preference record |
| Demand display (mod, last) | Shows where a profitable fill price exists | The game's interface update | Fill prices | Interface only |

## Switches and isolation

Each capability is self-contained and has its own Off / Observe / Apply setting, as
set out in the proposal. In module terms:

| Capability | Modules it owns | What it must restore when switched off |
|---|---|---|
| Business type by site | `BusinessChoiceSystem`, `BusinessMarket` | Nothing to restore; it stops submitting rent requests and the game's own search takes over. Pending receipts are still checked |
| Market land value | Market land value system and its saved per-segment value; zone preference adjustment | Hand segments back to the game's update, so its formula takes over again; restore the zone preference weights |
| Construction by fill price | `ConstructionChoiceSystem`, `ConstructionProposalSystem`, `ConstructionHousingSystem`, fill price | The fast-spawn flag; stop rejecting proposals |
| Demand display | Demand display system | Nothing; interface only |

- **Shared services are read-only.** Site records, nearby averaging, the home score
  adapter, the seeker recorder and the move-in projection never write to the game,
  so they can run whenever any capability needs them.
- **No cross-calls between capabilities.** Today `BusinessChoiceSystem` asks
  `ConstructionChoiceSystem` whether a project is pending, and construction calls
  into business scoring. Capabilities should reach shared services only, never each
  other's state.
- **Cleanup still runs when off.** Checking receipts and restoring game data must
  happen even with a capability switched off, as the current systems already do.
- **Each capability faults alone.** An error in one disables that one and leaves the
  others and the game running, which is the pattern the current systems use.

### Later capabilities

Each would add modules of its own and touch nothing above.

| Capability | New modules | Writes | Main downstream effect |
|---|---|---|---|
| Site-led company entry | A company entry system; reuses the company creation code being removed from `BusinessChoiceSystem` | New company entities | The game's company spawner counts seeking companies per product, so the two must not double up |
| Outside trade prices with depth | A trade price system and saved volume per product | Prices seen at outside connections | Changes import and export profit for every trading company |
| Local wages | A wage system and saved pay per workplace | The wage each system reads | Eight game systems read pay; all must see the same figure |

## Downstream effects of each thing the mod writes

### Rent request

The mod submits the same request the game's own property search submits, then turns
off the company's search.

- **Tenancy processing** (every 16 frames) is the final arbiter. It can refuse a
  request if another renter got there first, so the mod must check afterwards and
  turn the search back on. The existing receipt pattern does this.
- **The game's commercial and industrial property searches** skip a company whose
  search is off, so the two never both place the same company.
- **Company spawning** creates a new seeking company for a product only when none is
  already seeking. Placing companies faster or slower changes how often it spawns.
- **Company move-away** later judges each company on its income. A badly placed
  company leaves, which then shows up as a vacancy.

### Land value on a street segment

This is the widest-reaching write.

- **Rent adjustment** (16 times a day) sets the asking rent and every sitting
  tenant's rent from land value.
- **Rent payment** then moves money from households and companies.
- **Household behaviour and home search**: a household whose income falls below its
  rent leaves the city; affordability limits decide which homes a searcher can take.
- **Company move-away**: higher rent lowers profit.
- **High-rent warning icons** appear from the same rent figures.
- **Listing a property** uses land value for the first asking rent.
- **Lot ranking for new buildings** and **company site scoring** both read it.
- **Road editing** copies land value to replaced or split segments. The mod's saved
  value must follow the same way or it is lost.
- **The land value map** behind the overlay and tooltip is rebuilt from segment
  values, and the info panel averages them.

The game's home score, citizen happiness, building levelling and the demand systems
do not read land value.

To stop the game overwriting it, the plan is to make the game's segment update skip
segments the mod owns by replacing the private list it runs over. That is one write
to a private field and can break on a patch.

### Zone preference weights

Owned by market land value and applied only while it is applied. Residential and
industrial become positive; commercial becomes zero.

- **Lot ranking** is the intended effect: contested streets rank first.
- **Commercial company site scoring** shares the commercial weight, where it stands
  in for rent. That is why commercial goes to zero rather than positive: companies
  the game places stop avoiding expensive land, but do not seek it out.
- **The zoning tool's suitability display** uses the same weights, so what it shows
  the player changes too.
- The record is shared game data, so it must be restored when the mod unloads.

### Proposed buildings

The mod deletes proposals it rejects before the game turns them into buildings.

- The game proposes at most one building per zone type every 16 frames, always the
  top-ranked lot. With the weights changed, that ranking leans toward contested
  streets, so a rejected top lot is less likely to hide a better one. It is not
  guaranteed: the game's ranking also uses access, lot fit and citywide demand.
- Other mods that create the same kind of proposal would also be intercepted.
- Accepted buildings pass to the game's normal construction, which the mod reads
  back as units under construction.

### Fast-spawn flag

- **The zone spawner** ignores citywide demand while the flag is set.
- **The construction system** reads the same flag and completes buildings instantly
  when it is set. The mod sets it only between two systems that run back to back, so
  this is safe only while nothing else runs between them.
- With demand ignored, every proposal the mod does not reject gets built. The gate
  must be trusted before this stage is enabled.

## Order of work

1. Remove shopping, labor, payroll and saved preferences; fix the build script and
   project file. The mod should load and do nothing.
2. Add site records and nearby averaging, read-only, with logs.
3. Rework business scoring and `BusinessChoiceSystem`, observe mode first.
4. Add the home score adapter and a new seeker recorder.
5. Add market land value, observe mode first (log beside the game's value).
6. Rework the construction path: fill price, the gate, then bypass.
7. Demand display.

Each step can be compiled only on the Windows machine with the game installed. The
core pieces in steps 2, 3, 5 and 6 can be tested on any machine.
