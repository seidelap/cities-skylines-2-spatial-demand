# Local demand model — modules, callers and downstream effects

Companion to [local-demand-proposal.md](local-demand-proposal.md). It lists the
modules to build, how each is called, and what each write affects in the game.

This branch starts from an empty tree: the earlier code was deleted rather than
adapted. A few of its mechanics are worth keeping; they are listed below and are
copied in only when a step needs them. How the game schedules and reads things is
from the source snapshot in [references](references.md), not the current game.

## Progress

- **Step 1, the foundation (version 0.6), is done.** Build
  tooling, the project skeleton, the capability switch in the core with 14 portable
  tests, the capability base system in the mod, and an entry point that registers
  nothing yet. Checked in the game on 1.6.4f1.
- **Step 2, site records and nearby averaging (version 0.6.1), is done and checked in
  Observe.** Nearby averaging in the core with 10 tests, the site records service, and
  the site records diagnostic. The game's company figures need interpreting before
  step 3 relies on them. See [in-game checks](in-game-checks.md).
- **Steps 3 to 7 (version 0.7.0) are built and checked in the game in Observe and
  Apply,** including a business placement and its receipt, and switching off mid-game.
- **Version 0.9.0 adds the staffing projection for business quotes and a map view,**
  both checked in the game on 1.7.0f1. See "Built in 0.9.0" below.
- **The three later capabilities (version 0.8.0) are built and checked in the game in
  Observe and Apply:** site-led company entry, outside trade prices with depth, and
  local wages. Business sites are judged by their advantage over what the
  same type makes where its kind is now, because the game's statistics show whole
  sectors losing money in a young city.
- **Version 0.13 values a home by the game's home score plus its wellbeing from spare
  income,** in place of 0.12's spending estimate. See "Built in 0.13" below.
- **Version 0.14 has each household bid for one home only, sets each bid against
  one home on the street, and adds a preference against moving.** See "Built in
  0.14" below.
- **Version 0.15 settles the settings:** five capability switches, quotes always by
  the game's accounts, and two faults in how settings combine fixed. See "Built in
  0.15" below.
- **Version 0.16 fixes faults in how capabilities switch and cuts the work that grew
  with the size of the city.** See "Built in 0.16" below.
- **Version 0.17 adds two capabilities, both still being tuned:** business move-out
  by fit and job choice by pay and commute. See "Built in 0.17" below.
- **Version 0.18 has each household bid on every home it would rather have, and
  spreads the heavy checks over many updates as the game does.** See "Built in
  0.18" below.
- **Version 0.19 prices homes by an auction among the city's households, adds home
  choice, and counts the commute in what a home is worth.** Choosing a home and
  pricing one use the same figure and the same rule. See "Built in 0.19" below.
- **Review fixes (version 0.8.1)** came from a read of the whole mod against the game's
  source. Systems live for the whole game session, so every capability and service
  now forgets the loaded city before another save loads. See
  [in-game checks](in-game-checks.md) for what was confirmed in the game.

## How the mod is called

`Mod.OnLoad` registers each capability system against a game system and phase, and
the game calls the system's update on its interval. Every capability derives from
`CapabilitySystem`. On each update that base passes the capability's requested mode to
`CapabilitySwitch`, which:

- calls `Release` once whenever the capability leaves Apply, to undo what Apply changed;
- calls `Maintain` every time, even when Off, for bookkeeping such as receipts;
- calls `Run`, with apply on or off, unless the capability is Off;
- turns only that capability Off for the session if any of these throws.

`Mod.OnDispose` releases every capability still in Apply. Shared services are either
plain classes in the core or mod systems that capabilities create on demand; they are
not scheduled and never write to the game.

## Modules

### Foundation (done)

| Module | Where | What it does |
|---|---|---|
| `CapabilitySwitch`, `CapabilityMode` | Core, [Capability.cs](../src/SpatialDemand.Core/Capability.cs) | The switching rule, tested on any machine |
| `CapabilitySystem` | Mod, [CapabilitySystem.cs](../src/SpatialDemand.Mod/CapabilitySystem.cs) | Base for every capability: runs the switch, logs mode changes and faults, releases on unload |
| `Mod` | Mod, [Mod.cs](../src/SpatialDemand.Mod/Mod.cs) | Entry point; registers capabilities |
| Build tooling | [build-windows.ps1](../tools/build-windows.ps1), [SpatialDemand.Mod.csproj](../src/SpatialDemand.Mod/SpatialDemand.Mod.csproj) | Runs the core tests, builds against the installed game, stages safely and writes a manifest |

### Shared services (read-only)

| Module | What it does | Used by | Reads |
|---|---|---|---|
| Site records (mod) | Per street segment: the sales, costs and vacancy of what stands there. Refreshed on a slow interval after the game updates company statistics | Business type by site, market land value, construction | Each company's customers, income, buying cost, wages and rent paid; its recorded buy and sell cost per product; renters against capacity per building |
| Nearby averaging (core) | Distance-weighted average of site records; units under construction count as supply | All three capabilities | Site records |
| Home score adapter (mod) | Scores a real or proposed home for a household with the game's own happiness functions; a proposed building borrows its neighbours' crime, garbage, mail and utilities | Move-in projection | Building type, street coverage, pollution and noise maps, neighbouring buildings |
| Seeker recorder (mod) | Remembers every household that looked for a home over a recent window, including those that left without one. Reads completed searches just before the game's home search uses them, and never changes them | Move-in projection | Household size, income, workplace |
| Move-in projection (core) | Households take, in turn, the best-scoring home they can afford among free units, units under construction and the proposal | Fill price, market land value | Seeker recorder, home score adapter, site records |
| Fill price (core) | The highest rent at which a proposed building still fills | Construction, market land value | Move-in projection; for business premises, the margin from nearby averaging |
| Commute table (mod) | For a workplace, the time to work from every street with homes: one route search from the workplace to a home on each street, shared by workplaces on one street | Home choice, market land value | Travel times service |
| Home auction (core) | Each household takes the place worth most to it, counting staying and leaving; a place wanted by more households than it has homes goes up until it is not | Home choice, market land value | Home valuation |

### Capabilities

| Capability | Setting | Scheduled | `Run` does | `Release` restores |
|---|---|---|---|---|
| Business type by site | Off / Observe / Apply | Every 16 frames, just before the game's commercial and industrial property searches | For each company seeking premises, finds the best positive-margin site. Apply submits the rent request and turns off that company's own search; `Maintain` checks the receipts | Nothing; the game's search takes over |
| Market land value | Off / Observe / Apply | Alongside the game's land value update; steps about once a game day | Holds one value per street segment and steps it. Apply writes it to the game, takes those segments out of the game's update, and sets the lot-ranking weights | Hands segments back to the game's formula; restores the weights |
| Construction by fill price | Off / Observe / Apply, plus a separate switch to ignore the citywide demand bars | Every frame, just before the game creates buildings from proposals; the bypass pair runs around the zone spawner | Judges each proposed building by its fill price against the floor. Apply deletes rejected proposals | The fast-spawn flag; stops rejecting |
| Demand display | Off / On | The game's interface update | Shows where a profitable fill price exists | Nothing |
| Home choice | Off / Observe / Apply | Every 16 frames, just before the game's home search | For each household with a home that starts looking, chooses among every free home, its own and leaving. Apply submits the rent request or has it leave, and turns off its own search | Nothing; the game's search takes over |

### Mechanics to copy from earlier code

Source: commit `87e7144` on this branch, the last state before the rewrite.

| Mechanic | File there | Needed by |
|---|---|---|
| Intercepting proposed buildings before they are created, removing their child definitions, and tracking a permit until completion | `ConstructionChoiceSystem.cs` | Construction |
| Setting and restoring the fast-spawn flag around the zone spawner, at its interval and offset | `ConstructionProposalSystem.cs` | Construction bypass |
| Submitting a rent request, then checking the renter actually arrived and re-enabling the search if not | `BusinessChoiceSystem.cs` | Business type by site |
| Reading a home's space, rent and free units | `HomeOffers.cs` | Seeker recorder, move-in projection |
| Reading stocked sellers and a seller's checkout price | `BusinessQuotes.cs`, `ShoppingPriceQuote.cs` | Site records |
| Listing the business types a building can hold, with capacity and wage bill | `BusinessQuotes.cs` | Business type by site |
| Households choosing in turn among homes with limited capacity, with rotating priority | `HousingMarket.cs` (core) | Move-in projection |

Not copied: business scoring from in-flight orders, the tenant-bid and payback model,
the money-weighted housing score, shopping routes and wages.

## Switches and isolation

Each capability is self-contained, as set out in the proposal. In module terms:

| Capability | What it owns | What it must restore when it leaves Apply |
|---|---|---|
| Business type by site | Its capability system; business margin in the core | Nothing; pending receipts are still checked |
| Market land value | Its capability system, its saved value per segment, the zone preference adjustment | Segments back to the game's formula; the zone preference weights |
| Construction by fill price | Its capability system, the bypass pair, its saved permits | The fast-spawn flag; stop rejecting proposals |
| Demand display | Its interface system | Nothing |

- **The switch enforces the rule.** `CapabilitySwitch` decides when to release,
  maintain and run, and its tests cover each case, including faults.
- **Shared services are read-only**, so any capability may use them in any mode.
- **No capability calls another.** Capabilities share services, never each other's
  state.
- **Each capability faults alone.** A fault turns that one Off; the others continue.

### Later capabilities (built in 0.8.0)

Each has modules of its own and touches nothing above.

| Capability | Modules | Writes | Main downstream effect |
|---|---|---|---|
| Site-led company entry | `CompanyEntrySystem`; entry choice in the core | New company entities, created the way the game's spawner creates them, and a rent request | The game's spawner skips a product while a company of it is still seeking, so the two do not double up |
| Outside trade prices with depth | `TradePriceSystem`; price targets and drift in the core | Each tradable product's price, from the game's running net trade per product | Every price in the game is anchored to that one figure, so all systems see the same price; prices are prefab data, set once when the game starts and never saved |
| Business move-out by fit | `CompanyExitSystem`; the limit in the core | The game's own way of making a company leave (`MovingAway`), and, while applied, the game's fixed limit switched off | The game's own move-away for high taxes and labour shortage still runs. The premises go on the market, where business sites and company entry can fill them |
| Job choice by pay and commute | `JobChoiceSystem`, `JobChoiceGate`; the choice in the core | A worker's workplace, the workplace's staff list, and the destination of the game's job search just before the game acts on it | The game's job search still decides who looks and when; its answer is replaced by the best choice |
| Local wages | `LocalWageSystem`; premium steps in the core | Money from each company to its workers' households, as a premium on the citywide wage | The game reads the citywide wage inside compiled jobs (pay, household income, wage bills, graduation), which a mod cannot safely change, so those figures and the game's job search still see the citywide wage |

What changed from the plan: trade depth moves the product's price rather than the
charge at outside connections, because exports are paid at the product's price and
never read that charge; and local wages are a premium paid on top, not a change to the
wage the game reads, for the reason in the table.

### Built in 0.9.0

| Addition | Modules | Setting | What it changes |
|---|---|---|---|
| Staffing in business quotes | `LabourMarket`, `StaffingDiagnosticSystem`; the fill model in the core | Off / Observe / Apply | Nothing in the game by itself. On Apply a business type's quote at a site uses the staff it could expect there instead of its kind's usual wage bill and income, so it changes what business sites, company entry, construction and market land value decide |
| Local demand map view | `LocalDemandViewSystem` | Off / On, read when the game starts | Adds one info view to the game's menu. While it is open it writes street and junction colours each frame, after the game has coloured them. Two prefabs for the view and three for its layers are added to the game's prefab list |
| Entrants in the fill price of premises | `BusinessSiteMarket` | Follows company entry on Apply | A proposed business premise is also bid for by the business types the city already has, not only by companies seeking now |

- **Staffing projection.** Jobs are what the type fits in the building by the game's
  formula, at the two thirds or more a company starts with. The mix of education
  levels, output per day and wages come from the game's formulas too. Who fills the
  jobs is worked out without the game's route search: residents out of work by
  education take the best job at or below their level, from the top level down,
  shared with the free jobs at existing workplaces. A site's share is tilted by the
  game's own per-street figure for how reachable less educated and educated
  residents are, relative to the city's workplaces. Jobs at the top three levels
  that residents leave unfilled are filled by commuters up to the room the game's
  commuter limit leaves; the bottom two levels never draw commuters.
- **The comparison.** A projected quote is compared with the type's own companies
  on the same footing: their output at full building efficiency from the staff they
  have now, the inputs for it, and the wages and rent they actually pay.
- **Left out.** Employed residents moving to a better job, the random part of the
  game's choice of workplace, and building efficiency below full at a new site.
- **Why entrants count for premises.** With construction applied and the citywide
  bars ignored, the fill price of a proposed premise came only from companies already
  seeking. Where the game had no citywide demand it created none, so nothing was
  built, and company entry had no premise to fill.
- **Map view.** The layers are vacancy (share of homes and premises on the street
  that are empty), rent pressure (which way market land value last stepped; needs
  market land value on Observe or Apply) and local wage premium (needs local wages on
  Observe or Apply). The game's own views already cover land value, profitability,
  wealth, population, workplaces, building level, and vacant against occupied
  buildings and suitability per zone type.

### Built in 0.10

| Addition | Modules | Setting | What it changes |
|---|---|---|---|
| Business quotes by the game's accounts | `BusinessBook`, `SalesMeterSystem`; the ledger in the core | Off / Observe / Apply | Nothing in the game by itself. On Apply a quote counts money by the rules the game settles accounts with instead of from the game's company statistics, so it changes what business sites, company entry, construction and market land value decide |
| Prediction check | `PredictionCheckSystem` | Off / Observe | Nothing. It reads every company's money each simulation frame and logs predictions beside results four times a game day |

- **Why.** The game's company statistics are its own estimate, not its ledger: income
  there is what the staff could make or serve, and input cost has no transport in it.
  The old quote also counted a buyer's recorded transport as a cost, though the game
  never bills the buyer's own trip.
- **A shop's revenue.** Units times the retail price plus the shop's recorded stocking
  cost, times the game's price factor for how busy the shop is. Purchases made by
  people who stop on another trip are settled by the game at the producer price, with
  no factor; their share is worked out from what shops take per unit.
- **Units a shop sells.** Measured from the falls in its stock, because the game
  records customers but not units, and sells from stock whatever its staff could
  serve.
- **Inputs.** Producer price plus only what the seller adds on top: nothing from a
  factory or extractor, something from a warehouse or an outside connection.
- **Other costs.** Wages with commuters at their own rate, the renter's share of the
  building's upkeep, city fees by what occupied buildings of the sector pay, and tax
  at the product's rate on what the game taxes.
- **Output.** At the efficiency that occupied company buildings around the site get
  from the place itself, leaving out the factors that belong to a company's own staff
  and stock.
- **Staffing, changed in 0.10.2.** The supply of workers is everyone working at a job
  level plus those out of work, and the competition is every job at that level, so a
  new workplace is expected to hold about the share of its jobs that the city's
  workplaces hold. Counting only people out of work predicted about 1 worker where
  companies had 4 to 11 within a day.
- **Rent bids, changed in 0.10.2.** While quotes follow the game's accounts, a
  business's bid for premises also stops at what it has left before rent, and company
  entry only brings in a company that would have money left after rent. Measured only
  against its kind's usual margin, the bid rose as rents rose.
- **Left out.** The mod's own local wage premium, which is a real cost to a company;
  the game's efficiency penalty for missing staff; tax on a shop is taken on units
  served, where the game taxes the service its staff produce.

### Built in 0.11

No new setting. These change what existing capabilities do while quotes follow the
game's accounts, and how market land value and the staffing projection work.

- **Profit, not peers.** With quotes that follow the game's accounts, business sites
  and company entry go by the money a business would have left after rent. A site is
  taken only if that is above zero, and the best site is the one that leaves most.
  Without those quotes the old measure stands: the advantage over what the kind
  usually has left, because the game's statistics alone cannot say what is profitable.
- **Waiting for a site that pays.** A company the game created that has no such site
  is kept waiting, its own search off, as long as business sites, quotes by the game's
  accounts and market land value are all applied. Premises that stay empty step their
  street's land value down, rents follow, and the company is placed once a site pays.
  The game creates no second company of a product while one waits. If any of the
  three settings leaves Apply, waiting companies go back to the game's search.
- **Rent bids.** A business's bid for premises is what it would have left before rent,
  less what it could keep at its best other site.
- **One street, several uses (0.11.1).** A street has one land value and every rent
  on it follows, so the strongest use sets it. Homes, shops, industry and offices on a
  street are each priced. The street steps up while any use that fills it would pay
  more, and steps down only when no use fills it. A use that cannot pay what another
  does stands empty there, and its empty units do not pull the value down: the street
  has become unsuitable for it. The construction gate follows: a proposed building of
  one use on a street another use fills has to fill at the street's rent as it
  stands, not at the floor rent. 0.11.0 let the weakest use decide instead, which one
  misfit building could use to hold a whole street's rents down.
- **Household bids.** The game lets a household rent anything below its whole income,
  and its home score does not weigh rent at all, so "what would this home fetch" came
  out as the income of the richest household that wanted it. A household's bid is now
  its income less what it spent in shops over the last day, and a household the game
  supports does not bid. The projection of who takes which home still follows the
  game's own rule.
- **Staffing by source.** A job seeker in the game ranks workplaces by route cost plus
  a penalty for how full they are, so workplaces end up about equally full at each
  level. The projection keeps that equal share and counts into the supply: newcomers,
  as many as the city's free homes can take; people working below their education,
  whom the game lets look for a better job only while more than 100 such jobs are
  free; and commuters for the top three levels. Nobody in the game changes to a job
  of the same level because it is nearer.
- **The mod's own wage premium** is counted as a cost in the quote while local wages
  are applied.
- **Left as it is.** The local wage premium still climbs wherever jobs stay open and
  nobody nearby is out of work, and the game's job search does not react to it.
- **Workers choosing jobs by pay (built in 0.17, job choice).** Pay at a workplace
  counts the game's payout as well as the wage and the premium: once a day a
  company with cash pays an eighth of it to its workers' households in equal shares.

### Built in 0.12

No new setting. These change how market land value moves a street, what a household
would offer for a home, and how an unprofitable company is kept from taking premises.

- **A street moves by the average pull of its units.** Each unit pulls between -1 and
  1, weighted by the rent it stands for, and the street's value moves by the step size
  times the average. One building can neither hold a street up nor drag it down, and
  over- and under-priced units balance out. This replaces 0.11's single deciding use.
  - An empty unit pulls down in full.
  - An occupied unit pulls up when someone outside would pay more for a unit like it,
    by how much more as a share of the rent, and only where its use fills the street.
  - An occupied unit pulls down when its own occupant cannot cover the rent, by the
    shortfall as a share of the rent. For a company that is what it has left before
    rent by the game's accounts; for a household, its income less its other costs.
  - While more units are being built on the street it does not rise.
- **What a household would offer for a home.** Its income less what it spends in a day
  apart from rent, less the home's own bills:
  - Shopping, by the game's own rule. A household's stock of goods is counted in the
    money it paid and runs down at a rate set by its wealth and size, so what it
    spends in shops in a day is that rate whatever the shops near it charge.
  - Other spending in shops, which the game pays for separately (meals out and the
    like): what the city's shops take beyond that rule, shared per resident.
  - School fees, and a twelfth a day of what it lacks of the 1,000 the game wants a
    household to have after rent before it shops. A game day stands for a month, so
    that is a year to build the cushion.
  - The home's bills: its share of the building's upkeep and of city fees.
  - A household only offers for a home that scores better than the one it has and
    than any other it could get, as before. A household the game supports does not.
- **Buildings on a street with tenants.** A proposed building there has to fill at
  the street's rent as it stands, since standing empty it would pull the street down
  only by its share. On a street with no tenants the test is still the floor rent.
- **Turning away.** The game removes a company that has no premises and is not
  searching, so a company with no site that pays is turned away, not kept waiting; the
  game creates another later while it still sees demand. The log counts them by
  product in each summary and shows the one that came nearest to paying.
- **Left out of a household's costs:** fares, parking and doctor's fees.
- **The game's own yardstick.** The game treats rent between 30% and 70% of income as
  the ideal band: a household outside it looks for another home up to four times as
  often. In the test city home rents were 1% to 7% of income.

### Built in 0.13

No new setting. This replaces 0.12's household spending estimate, which was wrong, with
a valuation of a home built from the game's own two measures.

- **What a home is worth to a household.** The game's home score, which has no rent
  in it, plus ten times the wellbeing the game's happiness gives for what income
  leaves each person after the home is paid for:
  `score + 10 × W((income − rent − bills) / household size)`.
  - `W` is the game's own curve, held between −40 and 40. The game's happiness counts
    it beside the parts of a home's quality, which the home score weights by ten.
  - Bills are the home's share of the building's upkeep and of city fees.
- **What a household would offer.** The rent at which the home stops being better
  than what the household gets otherwise.
  - A household with a home, or one the projection gives a free home, compares
    against that home at what it costs.
  - A household left with none compares against the average resident's home at the
    average cost, as that would be for a household of its own income and size.
  - No offer is more than income leaves after the home's bills. 0.13.0 also held
    back the least the game has a household consume; with the game's live settings
    that is 2,560 a person, about twice income, so nobody offered anything, and
    0.13.1 removed it. See [in-game checks](in-game-checks.md).
  - It offers only for a home the game's own score ranks above what it gets
    otherwise. A household the game supports offers nothing.
- **Where it is used.** For the rent one more home on a full street would fetch, and
  for the rent at which a proposed building fills. The game still decides where
  households move, by its own score and its rule that rent is below income.
- **Sitting tenants.** A household pulls its street down only when its income, less
  the home's bills, no longer covers the rent, which is when the game has it leave.
- **Removed:** the shopping estimate, other spending per resident, school fees and
  the cushion. The game's consumption rule is not spending: it is what a household
  would use if it could keep restocking, and households run out of money first.
- **What holds the level of rents.** Free homes do: a household that could take a
  free home offers for a full street only that home's cost plus what the difference
  in quality is worth to it. With no free homes anywhere, households left with none
  compare against the average home, so rents can climb together until offers reach
  what incomes allow. More homes end that. The test city has no free homes and no
  land to build on, and there home rents climbed at every check; see
  [in-game checks](in-game-checks.md).
- **Prediction check.** The household census no longer uses a spending estimate. It
  reports income left after rent and bills, the game's own count of goods used, and
  the average wellbeing from spare income. New lines report what recent seekers
  would offer for a home like the average resident's, and how the offers for one
  more home spread beside the rent paid. The game's live economy settings are
  logged once per city.

### Built in 0.14

No new setting. This changes who bids for homes on a full street and how those bids
move it. What a home is worth to a household is as in 0.13.

- **One bid per household.** A household bids for one home at most: among the full
  streets whose homes the game's score ranks above what it gets otherwise, the one
  worth most to it at the rent there now, and only if that is worth more than what
  it gets otherwise. Its bid is the rent at which that home would stop being worth
  more. Before, every household bid on every street, and the highest bid on each
  street moved all of it.
- **Each bid is set against one home.** A street's bids, highest first, are set one
  each against its occupied homes: the home's tenant stays, but its rent is pulled
  up by what the household that would take its place would pay. Homes with no bid
  against them are not pulled up. So a street of ten homes needs ten bidders to
  take a full step, and one rich newcomer moves it by a tenth of one.
- **A preference against moving.** A household that would stay where it is counts
  staying as worth 20 points of the home score more, two points of wellbeing,
  before it bids for another home. The game has no such preference: it moves a
  household to any better-scoring home it finds. The figure is the mod's own.
- **Leaving the city (0.14.3).** Leaving is always open to a household. The world
  outside is taken to offer the happiness at which the game's own demand for homes
  counts the city as neither drawing people nor putting them off (50 in the test
  city; the game's code says 45). No household bids a rent at which it would be
  less happy in that home than outside.
  - What counts is how happy it would be there, not how happy it is now: a better
    home makes it happier, a dearer one less. Happiness is half health and half
    wellbeing, so a home worth 20 points more, score and wellbeing together, makes
    a household one point happier.
  - A household with a home is as happy as it is now with what that home is worth
    to it, and puts up with one point less before leaving, its reluctance to move.
  - A household with no home yet is taken to be as happy as the average resident is
    with a home worth what theirs is. That replaces the comparison with the typical
    home at the typical cost, which followed rents up.
  - Everyone outside is taken to be equally happy, whatever they earn.
  - 0.14.1 used 30, where the game itself starts making unhappy households leave.
    0.14.2 used neutral happiness but held a household to its happiness today,
    which shut out anyone below it however much a better home would lift them.
- **Business premises the same way (0.14.3).** Only companies looking for premises
  now bid for premises on a full street. Each bids for one street at most, the one
  where it would have most left after the rent there now, and only if that beats
  the best premises free or being built; its bid is what it would have left before
  rent, less what it could keep at that other place. Each bid is set against one
  unit. Before, every type of company the city has counted as a bidder on every
  street whether or not one was looking, and the highest bid moved every unit; that
  took industry's streets to the highest land value allowed. Those types still
  count when a proposed building or a vacant premise is judged.
- **Unchanged:** an empty home pulls its street down in full; a tenant pulls it down
  only when income less bills no longer covers the rent; a proposed building is
  judged by the rent at which all its homes would be taken.

### Built in 0.15

No new capability. This settles which switches there are and fixes two faults in
how they combine.

- **Five capability switches,** each Off, Observe or Apply, on the first settings
  tab: business sites, market land value, construction, company entry and trade
  prices; with the two displays beside them.
- **Quotes always follow the game's accounts and project staffing.** Both were
  switches while they were checked against the game. With accounts off, a business
  tenant never pulled its street down, bids went by how its kind was doing and
  ratcheted, and turning on the prediction check changed what was decided.
- **Construction without market land value** compares a proposal's fill price with
  the rent the game sets on that street. Before, it compared with the rent on
  floor-value land, which only market land value ever brings a street down to.
- **Local wages is marked experimental** and moved to the second tab. On Apply the
  premium draws nobody, since the game's job search does not look at pay.
- **The second tab** holds the numbers that tune each capability, local wages, and
  the two diagnostics.
- **Construction just after a load.** Proposals are judged on the seekers recorded
  so far, however few. Before, with fewer than 20 recorded, every proposal was let
  through; after a load that built 21 buildings and left about 500 homes empty.
- **What the mod remembers is saved with the city.** The record of home seekers, the
  shop sales measurements, each workplace's wage premium, how far each trade price
  has drifted, each street's market value and last step, and how long each premises
  has stood empty are written into the save the way the game writes its own
  systems' state, and read back on load. Before, a loaded city had to wait a game
  day for the seeker record and a quarter day for sales, premiums restarted from
  nothing, trade prices from the game's, and in Observe every street from the
  game's value. A capability that is Off when a city loads does not keep its part.
  A save made with the mod still loads without it: the game skips the data of a
  system it does not have. Only the diagnostics' tracking and the list of companies
  being kept waiting for a site still start again on a load.

### Built in 0.19

New setting: home choice (Off / Observe / Apply).

- **One figure for choosing a home and for pricing one.** What a home is worth to a
  household is the game's home score plus ten times the game's wellbeing for what
  its income leaves each member after rent, the home's bills and the commute. Where
  the wellbeing curve is flat or held at its limit, more money left still counts a
  little (job choice's tie-break), so of two homes otherwise equal the cheaper always
  wins. Home choice decides with it, and the land value check prices with it.
- **The commute counts, from the game's own route searches.** Each worker's trip is
  valued as job choice values it: time at half the job's hourly pay, growing with
  the square of the time beyond an hour. The times come from one search a work
  street, from the workplace to a home on every street with homes, at the morning
  rush, kept for half a day; with and without a car. A street not reached within
  two hours counts as two and a half. Before, no commute was counted: the game's
  own score has only the household's commute now, the same for every home.
- **Homes are priced by an auction, sitting tenants included.** About 3,000
  residents take part, at least one from each street with any, each standing for an
  equal share of its own street's residents, so each street starts as full as it
  is; up to 300 households with no home stand for those. Each weighs the 24 home
  streets worth most to it at the rents now, its own, and leaving. A street wanted
  by more households than it has homes goes up to the most its marginal household
  would pay rather than take its next choice; rounds repeat until no street is over,
  40 at most, one an update. The most a household pays is what makes it no better
  off than its next choice, so the richest take the best streets at the price of
  the next household down, and are counted once. A street the auction raised goes
  half the way there as a ratio of rents, as before.
- **Households that sit out keep their homes:** supported households, and ones
  whose commute is not known yet. Their homes are taken off what the street offers.
- **Home choice takes a household with a home as it starts to look,** just before
  the game's search, and compares every free home at its asking rent, its own at its
  rent, and leaving the city, by the same rule: the best wins, staying counts the
  reluctance to move, and leaving wins where the household would be happier outside
  (by the happiness at which the game's demand counts the city neutral). Households
  with no home, supported households and ones whose commute is not known yet are
  left to the game. Observe logs what households would do and, later, what the game
  had them do.
- **The residents' average worth counts their commute,** as the game last timed it,
  so a household with no home is weighed against residents on the same terms.

### Built in 0.18

No new setting.

- **Each household bids on every home it would rather have.** Before, a household
  bid only for the one full street worth most to it, so households that agreed on
  the best streets bid on 7 to 14 of 1,450 at a check and the rises spread a few
  streets at a time. Now it bids on every full street whose home the game's score
  ranks above what it gets otherwise and that is worth more to it at the rent there
  now, staying counting for a little more as before. Its bid on each is the rent at
  which that home would stop being worth more: the most it would pay.
- **A bid counts by how much rent it would add, not by how much happier the move
  would make the household.** The two reach nothing at the same rent, but only the
  rent measures how far away that is. The game's wellbeing from spare money is flat
  over a wide range and falls quickly after it, so a gain in happiness stays the same
  as the rent rises and then drops at once: a street pushed by it would run past
  its bidders. Happiness would also need a rate to turn it into rent, and the same
  gain is worth little rent to a poor household and much to a rich one. The rent a
  bid would add shrinks as the rent nears it, is in the street's own units, and is
  capped by what the household can pay.
- **A street still goes toward its Nth highest bid, half the way as a ratio of
  rents.** More bidders, or bidders further above the rent, take it further; one
  keen household moves a one-home street and no more. Adding bids together instead
  would let many slightly keen households, or one household counted on hundreds of
  streets, push a street past what any of them would pay.
- **The land value check is spread over about 50 updates, 16 frames apart.** It
  had taken up to a second in one frame. The buildings are read a sixteenth at a
  time; households bid in 16 groups of up to 300 recorded seekers, each group
  starting its count of the record at a different place (by the golden ratio), so a
  check sees up to 4,800 households instead of the same 300; and the streets step a
  sixteenth at a time. Each bid counts for its seeker's share of all the recorded
  seekers, kept as a weight rather than copies.
- **Company exit looks at a sixteenth of the companies at each update,** picked by
  their number, as the game does: each is still looked at 16 times a day, and at
  most four leave in a sixteenth of a day.
- **Construction reads a different group of recorded seekers each time** it reads
  the market of homes, where there are more than it looks at.
- **The log times reading the companies' accounts and the sites,** which a
  business-sites pass, company entry or company exit sets off when they are due.

### Built in 0.17

Two new capabilities, each Off / Observe / Apply. Both run without errors in a city
of 200,000; neither is tuned yet (see the [in-game checks](in-game-checks.md)).

- **Business move-out by fit.** The game removes a company once its worth (money
  and stock) has stayed below a fixed -5,000,000 for a quarter day, whatever the
  company. Rent cannot move a company either: it is a hundredth of takings or less.
  Here the limit is the company's own prospects:
  - a year (12 game days) of the profit after rent it is expected to make where it
    is, or of the profit it has made, whichever is more, and never less than nothing;
  - times its fit: that same daily profit against the best type the city has that
    could be at its premises, from 0 to 1.
  So a best-fit company may go a year of its profit into the red; a poor fit a small
  share of that; one not expected to make money, not recently making money and with
  no worth left has no room at all. Where nothing would make money at the premises
  there is no room either. A quarter day below the limit, as in the game, and it
  leaves the game's own way; at most four a check.
- **The actual year is a rolling one,** forgetting with a time constant of a year,
  from each company's day by the game's accounts. It and the time each company has
  been below its limit are saved with the city.
- **A company the mod cannot quote** (a warehouse, an extractor, a type with no
  company to go by) is held to the game's -5,000,000 here, since Apply switches
  the game's own rule off; Release switches it back on.
- **A new company starts with worth of exactly nothing:** the game gives it stock
  and takes the stock's value from its money. So a limit of nothing would remove a
  poor fit a quarter day after it opened; that is intended for one with no prospects.
- **Job choice by pay and commute.** The game gives a job seeker the nearest open
  job by route and never looks at pay; people in work look again only while working
  below their education. Here a person compares up to 24 of the nearest workplaces
  with a job open at their level, the job they have, and not working (with the
  unemployment benefit while it lasts), by the game's own curve of wellbeing from
  spare money a day per person in the household, without the limits the game puts
  on the result. Leaving a job takes two points of wellbeing to beat, the same
  reluctance as moving home; taking one from out of work takes none. The benefit
  counts only for the days a person has left of it, averaged over a year.
  - Pay is the wage after income tax, the local wage premium where local wages are
    applied, and the worker's share of the company's payout, judged by the company's
    money averaged over about a day (saved with the city).
  - Commuting costs time at a share of the job's hourly pay (0.5 by default), and
    more than in proportion: an hour each way costs twice its time, five hours six
    times.
  - Every commute, the current job's included, comes from the game's own route
    search, so that they compare like for like. The search slows each road by its
    traffic at the hour it runs, so searches are sent only in the two game hours
    before the day shift starts, and ask for stable results (without the random
    cost the game otherwise puts on roads). Answers are kept per pair of home and
    workplace streets until the next morning; a person waits until theirs are in.
  - Two ways of asking, chosen in the settings: one search a person (the default),
    which reaches all the workplaces a person compares at once and stops at about
    two hours one way, or one search a trip. A test switch lets searches out at
    any hour.
  - One search a person searches only for jobs that could still win. A job's best
    case is its score at the shortest commute its straight-line distance allows,
    at the highest speed limit of any road or track in the city (plus a fifth, for
    the short links the game times at next to nothing). The first search
    times the job the person has and the two best best cases; a second, only where
    some other job's best case beats the best found, times those jobs and the first
    search's again, as far as any of them could still win, so that the choice
    compares times of one moment.
  - A separate measurement, off by default, checks whether times through a few much
    used streets ("via points") would be close enough to direct searches.
  - It acts in two places: the answers of the game's own job search, just before the
    game hires on them (under Apply, a move for someone in work whose commute
    times are not in yet is held, and the sweep decides once they are; someone out
    of work takes the game's job), and a sweep that looks at a person in work every
    three game days and at one out of work every day, at most 300 judged every 1,024
    frames.
  - A change of job, or a first job, is kept for 12 days (a game year): the person
    is not looked at, and the game's search cannot move them.
- **Popular home streets priced toward their bidders.** In a full city every
  household bids for the one street worth most to it, and they agree: all bids
  landed on 8 of 578 full home streets, at 10 to 113 times the rent, while each
  street rose 5% a check at most and stopped at land value 300. A full home street
  with more bidders than homes now goes toward the rent its Nth highest bid would
  pay (N its homes), half the way as a ratio of rents each check, so it closes in
  on that rent without passing it; more bidders above the rent take it further.
  The game's rent is linear in land value, so the land value for a rent is exact.
  The highest land value is now 10,000. Fewer bidders than homes, and every other
  street, move by the pull of their units as before.
- **Not built:** travel to work in the mod's own home model. The game's home search
  does count it: it searches by route from the workplace of the household's first
  worker, with each home's score as part of the cost. The mod ranks homes by score
  and money only.

### Built in 0.16

No new capability. The whole mod was read for faults and for what a large city would
cost it; until now it had only run on a city of about 550 households. It then ran
on the game's benchmark city: see the [in-game checks](in-game-checks.md).

- **Off forgets.** A capability switched to Off drops what it had worked out about
  the city: street values, wage premiums, trade price drift, how long premises have
  stood empty. It already did so when a city was loaded with it Off. Before, market
  land value switched back on stamped its days-old values over the game's.
- **Construction's mark for a batch proposed past the demand bars lasts one update.**
  The spawner's proposals arrive at the end of the frame they were made in, so the
  batch is there by then or was never made. Before, the mark stayed set until a batch
  came, and after Apply was switched off the next batch the game proposed by its own
  demand was deleted.
- **The seeker record keeps to its window** whether or not a household is looking at
  that moment, and is dropped while nothing uses it.
- **Save formats are checked.** A record in a format this version does not read is
  left unread, with a line in the log.
- **Each seeker looked at stands for several in a large city.** The projection looks
  at 300 recorded seekers at most. Where more are recorded, those looked at are
  spread over the whole window; free homes are counted in the same proportion, each
  building rounded by a draw fixed by where it stands; a proposal fills when its
  homes in that proportion are taken; and each bid for a full street counts for as
  many households as its seeker stands for. Before, 300 seekers were set against up
  to 400 buildings' free homes whatever the size of the city, so a large city looked
  short of demand. The record holds up to 100,000 seekers; it held 4,000.
- **A home being rebuilt to a higher level** counts only its homes not taken. Before,
  all of them counted as free.
- **Less depends on the order the game lists things in,** which a load can change. A
  proposal borrows its per-building figures from the nearest finished home along its
  street, not the first one listed. The typical home is taken from 2,000 residents,
  not 200.
- **Work that grew with the city is kept or cut down:**
  - a quote, and the averages around a place, are kept until the company records
    are next read;
  - the company records are read every 256 frames up to 400 companies and in
    proportion less often above that, at least 32 times a game day;
  - free homes and premises are read from buildings with something on the market or
    being built, not from every building;
  - a company kept waiting for a site is quoted every 256 frames, not every 16;
  - the construction gate keeps the two markets it judges by for up to 256 and 64
    frames, and reads one again as soon as it lets a building of that kind through;
  - the road segment nearest a proposal is found by map square;
  - each land value check looks at up to 3,000 full home streets and 400 full
    business streets, a different set each time; a street not looked at holds;
  - company entry considers 12 empty premises a run;
  - a household still looking is read again every 1,024 frames;
  - the prediction check reads only the companies it follows once it follows 800.
- **Industry and offices are placed and kept waiting as shops are.** The game's
  industrial search ignored whether a company's search was off, so it placed
  companies the mod had just placed or was keeping out. See "Rent request" below.
- **A sector with no company yet is left to the game.** A business is judged by how
  its kind does; before one company of the sector has a day's figures there is
  nothing to judge by. Before, construction on Apply refused every such building, so
  a new city could not get its first shop, and business sites kept such companies
  waiting for good.
- **A company is kept waiting only if the mod could quote for it** and no free
  signature building would suit it. The mod does not place companies in signature
  buildings; before, it also kept away the companies the game would have put there.
- **Turning companies away follows market land value being in force,** not its
  setting: after a fault there, nothing would lower rents to meet them.
- **An empty unit pulls its street down only from the second check in a row** at
  which the street has empty units. The rule was stated and counted but not applied
  since 0.12, so a building just finished pulled its street down at once.
- **Shop sales are measured from when a shop has premises.** Before, time spent
  waiting for premises counted, and such a shop read low for good.
- **Smaller ones:** the industrial pass reads the setting itself, so it cannot run
  once more after business sites is switched off; lot-ranking weights are set and
  restored one by one, leaving the game's other weights alone; the prediction check
  no longer stops when a company it follows is gone.
- **Less waiting for the game's jobs.** Reading the game's data from the main thread
  waits for its jobs to finish, and in a large city that wait was most of the mod's
  cost. A business-sites pass is skipped while nothing has changed since one that
  placed nobody, and before any wait where no premises are free or being built;
  company entry likewise; the seeker recorder reads one update in four where the
  wait is long.
- **Timing in the log.** About every 16,384 frames one line says how long each
  system's updates took in that stretch, how many there were and the longest.
- **0.16.1: a building let through is added to the market as it was read.** Before,
  the view of homes or premises was dropped and the next proposal read the whole
  market again, up to 185 ms in one frame in a city of 100,000.
- **0.16.1: a business-sites pass waits only where a company of its sector can be
  placed now.** Premises still being built no longer count as free, nor a company
  of the other sector as looking; company entry likewise. The timing line also
  shows the parts of judging a proposal and of a placement pass.

## Downstream effects of each thing the mod writes

### Rent request

The mod submits the same request the game's own property search submits, then turns
off the company's search.

- **Tenancy processing** (every 16 frames) is the final arbiter. It can refuse a
  request if another renter got there first, so the mod must check afterwards and
  turn the search back on. The receipt mechanic copied from earlier code does this.
- **The game's commercial property search** skips a company whose search is off, so
  the two never both place the same shop.
- **The game's industrial property search** looks at every company without premises,
  whether or not its search is on. While business sites or company entry submits
  requests, the mod gives that search a query like the commercial one (the private
  field `m_IndustryQuery`), and hands the original back on Release. Without this the
  game placed a company again in the frame the mod placed it, and one company could
  end in two buildings' tenant lists. The game's company update switches a waiting
  company's search back on, as it does for shops. Warehouse companies have no such
  update, so the mod switches theirs back on.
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
- **Road editing** replaces a split segment with new ones whose land value starts at
  0 (seen in 1.7.0f1), and a new road starts at 0 too. The mod gives the pieces of a
  split street the value that street had, and a new street its neighbours' average.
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

1. **Foundation.** Done.
2. **Site records and nearby averaging,** with an Off / Observe diagnostic that logs
   them, so they can be checked in the game before anything depends on them. Done.
3. **Business type by site,** Observe first, then Apply. Done.
4. **Home score adapter, seeker recorder and move-in projection.** Done.
5. **Market land value,** Observe first (logged beside the game's value), then Apply. Done.
6. **Construction by fill price:** the gate, then the bypass. Done.
7. **Demand display.** Done: it sets the zoning demand bars; no per-lot answer yet.

Each step can be compiled only on the Windows machine with the game installed. The
core pieces of every step can be tested on any machine.
