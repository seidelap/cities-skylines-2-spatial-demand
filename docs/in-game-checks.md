# In-game checks

Record each check here with the game version, the build manifest from
`tools/build-windows.ps1`, and what was seen. The test city is the save `Pittston`
(Sunshine Peninsula, Normal mode, unlimited money), started with version 0.6.
Use a disposable test city. Saves made with versions 0.2 to 0.5 of the earlier code
contain mod data types that no longer exist; do not load them with this version.

## Version 0.6 — foundation

What exists: the entry point and the base for capabilities. No capability is
registered, so the game should behave exactly as without the mod.

1. Build with `tools/build-windows.ps1` and record the game version and hashes.
2. Start the game. `Modding.log` should show Spatial Demand loading, and
   `SpatialDemand.log` its 0.6 startup line.
3. Load a test city and let it run for a game day. No errors from Spatial Demand.
4. Quit to the menu and exit. No errors on unload.

Results, 2 December 2026, game 1.6.4f1 (Steam build 26404411), revision `1952217`,
`SpatialDemand.dll` SHA256 `03BE8F74…0B0E`:

1. Built with 0 warnings and 0 errors; 14 of 14 core tests passed.
2. `Modding.log`: loaded 0.6.0.0. `SpatialDemand.log`: the 0.6 startup line.
3. New city Pittston played for about 20 minutes, from empty to population 234. No
   errors or exceptions in `Player.log`.
4. Exit to desktop: `Disposed SpatialDemand, Version=0.6.0.0` and no errors.

## Version 0.6.1 — site records diagnostic

What exists: the site records service, nearby averaging, and the site records
diagnostic (Off / Observe). Nothing writes to the game.

Results, 2 December 2026, game 1.6.4f1, revision `2767124`, `SpatialDemand.dll`
SHA256 `DE5EC947…E5A0`:

- **Build:** 0 warnings, 0 errors; 24 of 24 core tests passed.
- **Settings:** a Spatial Demand tab with "Site records" (Off, Observe) and "Nearby
  radius". Off by default; the log is silent while Off.
- **Observe**, three readings about 70 seconds apart at top speed on Pittston (radius
  600 m): 25 records from 180–184 buildings, none skipped. Residential 19 segments,
  homes 159 → 165 → 166, occupied 140 → 140 → 133, under construction 3 → 1 → 0.
  Commercial 1 segment, 5 premises, 4 companies. Industrial 5 segments, 13 premises,
  all taken. No offices.
- **Unload:** `Disposed SpatialDemand, Version=0.6.1.0` and no errors.

Findings to settle before step 3 uses company figures:

- The game's company statistics look like running totals over the month, not rates:
  shop buying cost per company went 15,120 → 40,160 between readings while income
  stayed near 500. They need to be read at the month's end or as differences.
- Industrial buying cost is 0 and industrial customers are 0. Either industrial
  inputs are recorded elsewhere (for example the trade cost buffer) or not at all.
- Shop customers were 0, then 9, in the same month.

## Version 0.7.0 — the whole local demand model

What exists: business type by site, market land value and rents, construction by
fill price with the switch that ignores the citywide demand bars, and the demand
display, each Off / Observe / Apply (display Off / On), on the shared services from
0.6.1 plus the business book and site market, the home score adapter, the seeker
recorder, the housing projection and the proposal evaluator.

Results, 2 December 2026, game 1.6.4f1, on Pittston (population 234 falling to about
150: the city has no power or water, so residents leave). Land value checks were set to
16 a day so steps show within minutes.

- **Build:** 0 warnings and 0 errors after one fix (an ambiguous type name); 53 of 53
  core tests passed.
- **Settings:** every group and option renders in the Spatial Demand tab.
- **Observe** (all capabilities, about 8 minutes):
  - Market land value: 123 segments, 25 to 27 with buildings. Shadow values stepped
    up on full streets with a higher bid and down on streets empty at two checks in a
    row, for example 26.8 market against 26.8 game, 7.1 against 7.7. Checks took 6 to
    19 ms. 118 to 172 home seekers recorded.
  - Construction: judged the game's proposals; one house would build (fill price
    3,300 against a floor rent of 17).
  - Business type by site: 9 industrial and 11 shop seekers, but the only free premises
    fitted none of them, so nothing to place.
- **Apply** (all capabilities, about 6 minutes, ignoring the demand bars):
  - Market land value took the segments out of the game's update and set the
    lot-ranking weights from −0.50 to +0.50 (residential, industrial) and 0
    (commercial). Values stepped up and down; rents follow through the game's formula.
  - Construction judged 1,859 proposals made past the bars: 27 built (18 houses, 9
    industrial), 1,832 rejected, almost all the same top-ranked lot proposed again
    every 16 frames.
  - Demand display: bars set to local shares, residential-low 10 % and industrial 5 %.
  - Business type by site: in a second Apply run, with the two fixes below, it placed
    a Machinery company at a new industrial building where it does 2,371 a day better
    than its kind's usual margin (here: revenue 2,960, inputs 1,600, wages 5,000, rent
    2,248). The rent request went through and the receipt check confirmed the company
    moved in (proposed 1, submitted 1, settled 1, refused 0).
- **Release on unload** (after both Apply runs): every capability logged its release on exit; land value
  segments and lot-ranking weights were handed back; unloaded with no errors.
- **Save and reload:** an autosave made under Apply loaded with every capability Off,
  with no errors, and the mod did no work.
- **Faults:** none in any run.

Fixed during the session:

- The game's statistics show whole sectors losing money in a young city (industrial
  wages about 19,000 against income about 6,000 a day), so absolute margins rejected
  every site. Sites are now judged by their advantage over what companies of the same
  type make where they are now.
- The gate rejected houses on a sample of one recorded seeker just after loading. It
  now leaves homes to the game until 20 seekers have been recorded.
- A re-proposed lot is judged once and reused for 2,048 frames, and logged once.

Not yet checked in the game: the minimum-seeker and repeat-lot fixes under a stream of
proposals (no empty zoned lots were left in the later Apply runs), and an Observe
comparison of the mod's business choice with the game's. Switching off mid-game was
checked with 0.8.0 (below). Clicking through the remote desktop is unreliable
(a click often lands where the pointer was before), which made dropdowns, saving and
road building impractical; settings were changed by editing the settings file between
launches.

## Version 0.8.0 — the three later capabilities

What exists: site-led company entry, outside trade prices with depth, and local wages,
each Off / Observe / Apply, added to everything in 0.7.0.

Results, 2 December 2026, game 1.6.4f1, on the Pittston autosave (population about 150,
no utilities). Entry was set to act after 0.05 days empty and wages to check 16 times a
day, so effects show within minutes.

- **Build:** 0 warnings and 0 errors after one fix (an `EntityManager.CreateEntity`
  overload the toolchain could not resolve); 66 of 66 core tests passed.
- **Observe** (the 0.7.0 capabilities on Apply alongside):
  - Company entry: the one empty premise called for a Petrochemicals shop (advantage
    47 over its kind's usual margin), with the game's citywide demand for
    Petrochemicals at 0.
  - Trade prices: the city is a net importer of Timber (net −36,454 and growing), so
    Timber would drift up toward 1.19 times its base price, 0.5 % per log interval.
  - Local wages: 32 workplaces, 6 to 7 adults out of work; every premium would step
    up (2 % to 4 %).
- **Apply:**
  - Company entry created the Petrochemicals shop in that premise; the rent request
    went through and the company moved in (created 1, settled 1, refused 0).
  - Trade prices wrote Timber's price: 1.005, 1.010, 1.015 times base at successive
    logs, heading to 1.23.
  - Local wages paid real money each check: 181, 458, 728, 738 to 128–158 workers
    (2,936 in all over five checks); premiums ranged from −8 % to +10 % and fell at
    workplaces with people out of work nearby.
- **Apply to Off mid-game** (through the options screen): trade prices restored all 32
  product prices, and market land value handed its segments and the lot-ranking
  weights back to the game.
- **Unload:** every capability released on exit; no errors from the mod.

## Version 0.8.1 — review fixes

What changed: fixes from a read of the whole mod against the game's source.

- Every capability and service forgets the loaded city before another save loads.
  Before, a second load in one session made market land value treat every street as
  new and give it its neighbours' average.
- Market land value runs on the same frames as the game's land value update, just
  before it, so its segments are taken back before the game's first update after a load.
- The pieces of a split street keep that street's value. The game splits a street by
  deleting its segment and making new ones whose land value starts at 0.
- Business sites leave extractor companies and extractor premises to the game.
- Local wages count nearby adults out of work through a grid, and business quotes
  reuse per-place figures within a refresh.
- The industrial pass stops after a failure, and trade prices start from the game's
  prices when Apply begins.

Results, 2 December 2026, game 1.6.4f1, everything on Apply.

- **Build:** 0 warnings and 0 errors, both builds; 72 of 72 core tests passed.
- **First load** (the newest autosave): all capabilities ran as in 0.8.0. Market land
  value logged "first sight of this city: 123 segments keep their own values".
- **Second load in the same session** (the Pittston save, from the pause menu): all
  seven capabilities logged that they cleared what they remembered. Market land value
  again logged first sight with 123 segments keeping their own values; recorded home
  seekers dropped from 177 to 1 and trade prices started again from the originals.
  No errors.
- **Construction with few seekers:** just after that load 25 proposed homes were let
  through as "too-few-seekers-recorded", none rejected.
- **Road split:** see the 1.7.0f1 results below. On 1.6.4f1 one road was built across
  an existing street; it added 4 segments and changed no existing one, so nothing was
  split and the first build's matching was never exercised.

Results on game 1.7.0f1 (the update released that day, which Steam required before it
would start the game again), everything on Apply, final build.

- **Build:** 0 warnings and 0 errors against the updated game, with no source changes
  needed; 72 of 72 core tests passed.
- **Running:** every capability started and ran as before. The private fields the mod
  reaches by reflection (the land value segment list, the trade balances, the demand
  bars) are still there. Company entry again created a Petrochemicals shop and it
  moved in; local wages paid 989 over three checks. No errors.
- **Road split:** a road built across the middle of an 84 m segment. The game deleted
  that segment and made two new ones, 44 m and 40 m, both with land value 0. The mod
  logged "2 new segments kept the value of the street they were part of" and gave
  both the old street's 14.1. The new road's own pieces started at their neighbours'
  average (14.5 for the one logged in full).
- **Crossings that split nothing:** two earlier crossings added only the new road's
  own pieces (game value 0, started at their neighbours' average) and changed no
  existing segment, so the road tool had evidently joined them at points where the
  crossed street already had a junction point.
- **Exit:** every capability released; trade prices restored 32 prices and market
  land value handed its segments and weights back.

Not checked: a second load in one session on 1.7.0f1 (checked on 1.6.4f1 only),
extractor companies (the test city has none), and speed in a large city. The 0.7.0
and 0.8.0 results above were not repeated on 1.7.0f1 beyond what is listed here.

## Version 0.9.0 — staffing in business quotes, and a map view

What exists: the staffing projection for business quotes (Off / Observe / Apply) with
its self-check, a "Local demand" info view with three layers (Off / On), and entrants
counted in the fill price of proposed premises while company entry is applied.

Results, 2 December 2026, game 1.7.0f1, on the Pittston city (now with water and
power), everything else on Apply. The formulas were first read in the game's own
1.7.0f1 code and matched the older snapshot.

- **Build:** 0 warnings and 0 errors after one missing import; 82 of 82 core tests
  passed.
- **Self-check of the formulas (Observe)** on 18 companies:
  - Wages: 299,300 recorded by the game, 287,600 by the staffing formula.
  - Income: 1,006,355 recorded, 1,194,870 by the output formula at full building
    efficiency. The recorded figure includes each building's actual efficiency.
  - Jobs: 238 actual; the buildings fit 346; new companies would start with 229.
  - One company in full: a Petrochemicals shop with 2 staff of 2 jobs (building fits
    3, a new one would start with 2), wages 2,700 recorded and by formula, income
    4,550 recorded against 4,935 at full efficiency.
- **Labour market it read:** residents out of work by education 0/0/19/1/0, free jobs
  by level 31/22/1/5/0, room for 9 more commuters.
- **Apply:** business sites placed a Petrochemicals company with "projected staff 6.0
  of 6 jobs, 3.6 from outside": revenue 39,740, inputs 2,484, wages 14,500, rent
  3,026, an advantage of 1,315 over its kind's 18,415. The rent request settled.
- **Entrants in the fill price of premises:**
  - Before: with no company seeking, every proposal on a newly zoned commercial block
    was rejected as "fill price none (0 seeking companies)".
  - After: "fill price 639 vs floor rent 300 (4 companies seeking or types that could
    enter)", and the building was built.
- **Map view:**
  - It appears in the game's info view menu beside Land value, with its own panel,
    legend and labels. Only one layer shows at a time.
  - Vacancy coloured 25 streets, green where full and yellow-green where units were
    empty ([picture](images/local-demand-view-vacancy.jpg)).
  - Rent pressure showed nothing until the first land value check, then red on the
    streets that had stepped up ([picture](images/local-demand-view-rent-pressure.jpg)).
  - Local wage premium coloured the streets with workplaces
    ([picture](images/local-demand-view-wage-premium.jpg)).
  - A save made with the view on loaded with the view off, with nothing about missing
    prefabs in the game's logs.
- **The game's own views,** as the mod listed them: 36, including Land value,
  Profitability, Wealth, Population, Workplaces, Level, Happiness, and one per zone
  type showing vacant against occupied buildings and suitability.
- **Exit:** every capability released; no errors from the mod.

Not checked: the diagnostic's comparison of the best type at a free premise with and
without the projection (no premise was free when it ran); company entry using the
projection (only business sites did); how well projected staff matches the staff a
placed company ends up with; speed and behaviour in a large city; any effect on
outcomes over time.

Seen and not fixed: under construction past the bars, a lot the game keeps proposing
with different building types logs a rejection line for each type, several a second.

## Version 0.10 — quotes by the game's accounts, and the prediction check

What exists: business quotes that follow the game's accounts (Off / Observe / Apply),
a meter of what shops sell, and the prediction check (Off / Observe).

Results, 2 December 2026, game 1.7.0f1, on the Pittston city with new residential,
commercial, industrial and office lots zoned, every capability on Apply and the check
on Observe. Land value and wage checks ran 16 times a game day, the test pace. Three
runs of 0.7 to 1.5 game days, each from the previous run's autosave.

- **Build:** 0 warnings and 0 errors; 91 of 91 core tests passed. The mod also
  compiles on the Mac against the game's libraries, which catches compile errors
  before the VM.
- **0.10.0, first run.** Wages, rent, upkeep, fees and tax came to 97–109% of
  predicted. Shops took about three times the predicted revenue, because the quote
  held sales to what the staff could serve. Purchases and industry sales arrive in
  truckloads, so money alone could not be compared in under a day.
- **0.10.1, 1.4 days,** with shop sales measured and stock counted:
  - Industry, 16 companies: revenue 93% of predicted, inputs 92%, other costs 100%.
  - Shops, 18: revenue 78%, inputs 99%, other costs 93%.
  - Three companies the mod placed had 4 of 6, 11 of 17 and 8 of 16 jobs filled where
    about 1 each was predicted.
  - Industrial rent went from about 4,500 to about 14,000 a company; industry was
    losing 88,000 a day.
- **0.10.2, 1.2 to 1.5 days,** with the staffing, passing-purchase and rent-bid changes:
  - Shops, 18: revenue 101% of predicted (271,791 against 273,151 received), inputs
    98%, other costs 110%. The share sold in passing came out at 17%.
  - Industry, 16: revenue 107%, inputs 68%, other costs 103%.
  - Offices: one company, too few to say.
  - Three placed companies followed over a quarter day: revenue 95% of predicted,
    costs 98%, left after everything −23,502 predicted against −26,000 measured;
    staff 14 predicted, 21 actual.
- **Buildings the construction gate let through** (first run): 16 home buildings and
  15 business premises, all filled within half a game day.
- **Exit:** no errors from the mod in any run.

Seen and not fixed:

- **Costs rise until business loses money.** Land value on built streets went from
  about 10 to about 250 over the three runs and was still rising, more slowly after
  0.10.2. Industrial rent reached about 20,000 a company against 12,700 in wages.
  Local wage premiums averaged 32% and were still climbing, with almost nobody out of
  work. Shops were losing about 50,000 a day and industry about 125,000; 2 of 5 placed
  companies were gone within a day and a half. The test lots put homes and industry
  on the same streets, and a home's bid is the income of the richest household that
  would take it.
- The other-costs figure runs 3–10% over predicted, about the size of the local wage
  premium, which the quote does not count.
- Industry inputs swing between runs (92%, 68%) even with stock counted.
- Tax on shops: 24,861 predicted against the game's 16,096 before the passing share
  was counted, 10,024 against 15,904 after.

Not checked: the move-in projection against where households moved (no home was free
when the check ran); buildings the gate turned down (they are never built under
Apply); the predicted fill rent for homes (it sat at its cap); company entry (no
premise stood empty long enough); extractors; a large or congested city; the intended
pace of one land value and wage check a game day.

## Version 0.11 — profit instead of peers, and who sets a street's value

What exists: decisions by money left after rent while quotes follow the game's
accounts; companies with no site that pays kept out of the game's search; a street's
land value set by the strongest use on it (0.11.1; the weakest in 0.11.0); household
bids that leave room for shopping; staffing counted by source; the mod's own wage
premium in the quote.

Results, 2 December 2026, game 1.7.0f1, the same city and settings as 0.10, started
from the last 0.10 autosave with land value near its cap. 0.11.0 ran 0.7 game days,
0.11.1 ran 1.4 to 1.75.

- **Build:** 0 warnings and 0 errors; 96 of 96 core tests passed.
- **Predictions against results, 0.11.1:**
  - Shops, 16: revenue 101% of predicted (240,997 against 242,413 received), inputs
    98%, other costs 81%.
  - Industry, 13: revenue 102%, inputs 76%, other costs 96%.
  - Offices: one company; revenue 96%, left after everything −9,646 predicted against
    −9,560 measured.
- **Staffing, 0.11.0:** two companies placed that session were predicted 20 and 28
  staff and had 16 and 19 after half a day, none of them commuters. The labour reading
  showed no free homes and 46 people working below their education.
- **Profit rule:** in 0.11.1 no company was placed in 1.75 days and none was created
  by company entry: no site left any type money after rent. Two premises had come
  free by the end and their streets were stepping down.
- **Land value:** the average on built streets stopped rising and fell from 259 to
  253. Streets full of homes sat at the cap of 300.
- **Exit:** every capability released; no errors from the mod.

Seen and not fixed:

- **Waiting does not work.** The game removes a company that has no premises and is
  not searching: 862 companies were held in the 0.11.1 run and all but a handful were
  gone within seconds, each replaced by a new one the game created. No unprofitable
  company got premises, which is the intent, but it is churn, and the log gets one line
  for each.
- **One empty home sinks a street.** A street with 13 of 14 homes taken stepped down
  at 28 checks in a row, to a land value of 0, and the last home still did not fill.
  Any empty unit pulls a street down however many are full.
- **Full home streets go to the cap.** At the last check 26 of 27 priced streets still
  had a higher bid. A household's bid is its income less a day's shopping, in a city
  where home rents are a few percent of income.
- **Business is still losing money** at these land values: industry about 124,000 a
  day, shops about 56,000. Four industrial companies and two shops went in the run.
- **Other costs for shops** came out at 81% of predicted: the quote takes the wage
  premium as it stands at the end, and it had been climbing from zero all run.

Not checked: a street where one use is priced out beside another that fills it (none
arose); whether a priced-out building decays to abandoned; whether a proposal turned
down on a held street blocks building elsewhere; the intended pace of one check a
game day; a larger city with shops along residential streets.

## Version 0.12 — street averaging, household bids by cost: homes broken

**Do not run 0.12.0 or 0.12.1 with market land value on Apply.** The household
spending estimate is wrong and pulls every home street down.

Results, 2 December 2026, game 1.7.0f1, a few minutes of 0.12.1 on the same city.

- **Build:** 0 warnings and 0 errors; 100 of 100 core tests passed.
- **Household census** (new in the prediction check), 194 households, 393 residents,
  188 in work, per game day:
  - Income after tax 492,470. Wages before tax: 337,900 from company jobs, 12,400
    from city jobs, none from outside.
  - Rent 87,485 (18% of income) and home bills 51,560 (10%).
  - Money and goods held in all: 291,610. Middle household: 1,464. No household at
    or above 5,000.
  - Shopping by the game's consumption rule: 5,740,155, about twelve times income.
- **The fault.** The rule gives what a household would consume if it could keep
  restocking, not what it spends; households run out of money first. Counted as a
  cost it left every household nothing, so no home had a bid and every occupied home
  pulled its street down.
- **First land value check:** 28 streets down, 1 up; average pull −0.53; one street
  with one empty home already at 0. The game was stopped there.
- **Not checked:** the averaging rule for businesses over any length of time, the
  turn-away log, and anything about homes.

## Version 0.13 — homes valued by score and wellbeing: the minimum blocks every offer

**Do not run 0.13.0 with market land value or construction on Apply.** The minimum
consumption it holds back is more than anyone earns, so no household offers anything
for a home: home streets cannot rise, and by the code every proposed home building is
rejected as one that would not fill.

Results, 2 December 2026, game 1.7.0f1, the same city, market land value on Observe
and everything else on Apply, about half a game day per run.

- **Build:** 0 warnings and 0 errors; 101 of 101 core tests passed.
- **The game's live settings** (they are not the defaults in its code):
  - Wages a day by job level 1,200, 1,500, 2,000, 2,500, 3,000; pension 1,200,
    unemployment benefit 800, family allowance 400.
  - Goods used per person per day: 256 times 20 times a factor from 0.5 to 6.5 that
    rises with wealth. The least is 2,560; with 5,000 held it is 33,280.
  - Income after tax is about 1,300 a resident. So the game's consumption rate is not
    a day mistaken for a month in our reading: households want far more than they
    earn and run out of goods (1,300 to 9,700 held across 194 households).
- **Offers with the minimum:** none of 300 recent seekers offers anything.
- **Offers without it, read only,** for one more home like each of 60 occupied
  buildings: middle 1,899 to 2,086 a day against 57 paid there, all 60 above the rent.
  - Holding back 782 a person (where the game's consumption wellbeing is zero) gives
    almost the same, 1,899 to 2,058. The minimum decides who can offer, not how much
    the most eager household offers.
  - Middle seeker income is 1,600. No homes are free and about 155 of 300 seekers
    would be left with none. Rents paid were low because the game's own land value
    had taken over while ours only watched.
- **Businesses, predicted against measured at half a day,** stock counted: shops
  revenue 102%, inputs 87%, other costs 101%; industry revenue 89%, other costs 88%;
  offices revenue 88%, other costs 89%; the one placed company followed long enough
  revenue 106%, costs 123%. Industry inputs are still unreliable (40% to 227%).
- **Not checked:** anything with market land value on Apply; homes taken against the
  projection, since no home was free; extractors.

## Version 0.13.1 — no minimum: home rents climb while no home is free

Results, 3 December 2026, game 1.7.0f1, the same city, everything on Apply, three
quarters of a game day over two sessions.

- **Build:** 0 warnings and 0 errors; 101 of 101 core tests passed.
- **The city has a housing shortage and no way to build out of it.** No home was
  free, about 165 of the 300 most recent seekers had been left with none and all of
  them had since left the city, and the game proposed no building for the
  construction gate to judge, so nothing is zoned and empty.
- **Home rents climb.** 25 or 26 of 32 built streets stepped up at every check.
  Average land value on built streets went from 44.5 to 58.7 and home rents from
  13,558 to 16,637 a day in the first half day. Nothing in the run would have
  stopped it short of the highest land value allowed.
- **Why, read from the log:**
  - The highest offer sets the price. For one more home in the middle building: rent
    paid 53 to 65, highest offer 1,479 to 2,073, middle offer 219 to 253, and about
    155 of 165 seekers offering more than the rent.
  - The middle seeker offers the going rate, which follows rents up: the typical
    home's cost went from 343 to 366 a day and the middle offer went with it.
  - No other yardstick would hold rents down either. Asked what they would pay for
    their own homes before their wellbeing from spare income turned negative, the
    sitting tenants' middle answer was 1,179 a day, against 65 paid.
  - Bills are most of what a home costs here: 53,000 a day in all against 15,000 of
    rent, and land value moves only the rent.
- **Letting each building afresh to its tenants and the seekers** (read only) gave
  the same level, 1,847 in the middle building, because most buildings hold one
  home, where the rent at which it fills is the highest offer.
- **Businesses, predicted against measured at half a day,** stock counted: shops
  revenue 101%, inputs 85%, other costs 98%; industry revenue 104%, other costs 90%;
  offices revenue 103%, other costs 88%. Industry inputs 49%, still unreliable.
- **Fixed on the way:** a seeker that had found a home since it was recorded was
  still counted as having none. It made no difference here, since all had left.
- **Not checked:** a city with free homes or with land to build on, which is where
  this valuation would set rents; homes taken against the projection.

## Version 0.14 — one bid per household, each bid against one home

Results, 3 December 2026, game 1.7.0f1, the same city, everything on Apply, one game
day (16 land value checks). The city still has no free home and nothing to build on.

- **Build:** 0 warnings and 0 errors; 103 of 103 core tests passed.
- **Bids gather on a few streets.** At each check 146 to 194 households bid, on 3 to
  7 of the 19 or 20 full home streets, with 70 to 100 of them on one street. In
  0.13.1 every seeker bid on every street.
- **The climb is slower and narrower.**
  - Average pull on built streets: +0.04 to +0.26, against +0.66 to +0.76 in 0.13.1.
  - Home rents: 16,637 to 18,906 a day over the day, 14%, against 23% in half a day.
  - The typical home's cost held at 370 to 372 a day; in 0.13.1 it rose with rents.
  - Average land value on built streets: 59.3 to 70.1. That counts streets of
    business premises, which the change does not touch; industry's rent rose from
    about 82,000 to 125,000 a day over the day, not looked into.
- **The favoured streets are still far below their bids.** Bids ran from just over
  the rent to 39 times it, middle 7 to 12 times; the highest fell to 23 times as that
  street stepped up. By the game's own numbers a better home is worth far more
  than rents are: residents' homes span about 170 score points, 17 points of
  wellbeing, which the game's curve prices at several hundred a day for each person,
  against rents of 60 to 100. So the best streets would go to the highest land value
  allowed one after another, which the run was too short to show.
- **Businesses, predicted against measured at one day,** stock counted: shops revenue
  101%, inputs 91%, other costs 96%; industry revenue 107%, inputs 70%, other costs
  85%; offices revenue 102%, other costs 90%.
- **Not checked:** the preference against moving on its own; a city with free homes
  or land to build on; how far a favoured street climbs before its bids stop.

## Version 0.14.1 — land zoned for homes, and leaving the city as a limit on bids

Results, 3 December 2026, game 1.7.0f1, the same city with residential land zoned by
hand, everything on Apply. Two runs; the first was spoiled part-way.

- **Build:** 0 warnings and 0 errors; 104 of 104 core tests passed.
- **Leaving the city.** About 170 of the seekers that can bid would leave before
  paying all their income allows. For the middle one of those a home may cost 1,500
  to 1,800 a day, rent and bills together; a typical home costs about 310. So the
  limit is real but far above rents now. Middle happiness of seekers was 49.
- **Construction answers bids.** Whenever land was zoned the game proposed
  buildings and the gate passed them on fill prices far above the floor rent
  (2,300 to 4,400 against 25 to 300); they filled within a fraction of a day.
- **Second run (natural disasters off, about 1.1 game days):** four blocks of
  low-density land and one small block of medium density, then two more of low.
  - 48 buildings built; households 194 to 288; free homes 0 to 2 throughout.
  - 260 proposals were rejected as ones that would not fill, mostly in the first
    minutes after loading, when few seekers had been recorded yet.
  - Seekers left with no home fell from 124 to 77 a day. The city is still short.
  - 125 to 170 households bid at each check, on 4 to 8 of about 20 full streets.
    Average pull +0.13 to +0.28; average land value on built streets 70.7 to 86.5.
  - Home rent in all 18,918 to 28,796 a day; per household about 100 throughout,
    since new homes come in at low land values.
  - Favoured streets climb and others do not: one of 17 homes went from 94.6 to
    126.7, one of 7 homes from 23.7 to 34.6.
- **First run, while homes were free** (about eight checks): 14 apartment buildings
  went up at once, households 216 to 360, free homes 219 to 353.
  - Bidders fell from about 180 to between 19 and 74, on 2 to 5 streets.
  - 11 to 18 streets stepped down at each check; average pull +0.03 to +0.14.
  - The gate rejected every further proposal as one that would not fill.
  - The move-in projection was far too fast: it had 164 of 219 free homes taken in
    a quarter day, and 5 were.
- **What spoiled the first run.** A forest fire, a game disaster that began in an
  earlier session, reached the town and burned about 40 homes. Before that, zoning
  medium density over a block with houses on it had the game condemn and demolish
  about 12 of them: filling a block rezones all of it. The same mistake in the
  second run was undone before the game ran on.
- **Businesses at three quarters of a day:** shops revenue 104%, inputs 94%, other
  costs 107%; industry revenue 99%, other costs 91%. Industry's rent rose to about
  188,000 a day as it took on staff; not looked into.
- **Not checked:** rents settling over days with homes free; the preference against
  moving on its own; why the typical home's score fell as the town grew (−49 to −140).

## Version 0.14.2 — the world outside at neutral happiness, and two days with homes free

Results, 3 December 2026, game 1.7.0f1, the same city continued from the 0.14.1
second run, natural disasters off, four empty blocks zoned for apartments,
everything on Apply, about two game days (31 land value checks).

- **Build:** 0 warnings and 0 errors; 104 of 104 core tests passed.
- **The world outside.** The game's neutral happiness is 50 here, not the 45 in its
  code. Of about 220 seekers that can bid, 73 to 117 were already less happy than
  that and bid for nothing. For the middle one of the rest a home may cost about
  400 to 470 a day, rent and bills together, against a typical 260 to 300; that
  fell to nothing late in the run as seekers' middle happiness fell from 50 to 45.
- **Bidders:** 43 to 109 at each check, against 125 to 170 in 0.14.1.
- **Construction is rationed by the bids.** 2 buildings passed in the first minutes,
  9 by the end, each time seekers with no home had piled up; over 31,000 repeat
  proposals were rejected as ones that would not fill.
- **Homes free and rents nearly flat.**
  - Households 284 to 479; free homes 0 at first, then 20 to 52; after the first
    quarter day every recent seeker had a home or would take a free one.
  - Home rent in all 29,695 to 35,371 a day; per household about 105 to 75.
  - Average land value on built streets rose from 86.5 to 106 while homes were
    short, held at 108 for eight checks, then crept to 112.9.
  - Streets stepping up fell from 11 to 13 a check to 3 to 9; stepping down rose
    from 4 or 5 to 7 to 11.
- **One favoured street still climbs a full step every check:** nine homes, 34 to 46
  households bidding for them at 4 to 5 times the rent, land value 48 to 139. The
  bidders are residents who would move there; the reluctance to move is small
  beside what the difference in score is worth by the game's curve.
- **Where industry's rent comes from.** With company entry applied, the bid for a
  full street of business premises counts every type of company the city has as a
  bidder, whether or not one is looking, and takes nothing off for where else it
  could go. The highest such bid is then set against every unit on the street.
  - 9 or 10 of 11 full business streets had a bid above the rent at every check, at
    3 to 6 times the rent. Counting only companies really looking, 1 to 3 did.
  - Industry's rent reached 373,031 a day for 14 companies and stayed there: its
    streets are at the highest land value allowed. Two days of play earlier it was
    about 73,000 for 17. Predicted left after everything: −33,000 to −61,000 a day.
- **Businesses at two days:** industry revenue 96%, other costs 100%; shops revenue
  107%, other costs 105%.
- **Zoning by hand:** fill only spreads over cells of the zone clicked on, so it is
  safe on unzoned cells; the rectangle tool needs a drag, which could not be done
  with the remote window in the background.
- **Not checked:** the favoured street reaching its limit; the typical home's score
  falling as the town grew; a business rule changed to match the one for homes.

## Version 0.14.3 — bids by happiness in the home; business bids from real seekers

Results, 3 December 2026, game 1.7.0f1, the same city continued from the 0.14.2
run, everything on Apply, about three quarters of a game day.

- **Build:** 0 warnings and 0 errors; 104 of 104 core tests passed.
- **A fault that swamped the run.** With fewer than 20 home seekers recorded, as
  just after any load, the construction gate lets every proposal through. 21
  buildings went up at once and about 500 homes stood empty beside 550 households.
- **Homes, with that many empty.**
  - Average land value on built streets barely moved, 111.7 to 111.1; 12 to 14
    streets stepped down at each check and 4 to 10 up.
  - Home rent in all 38,771 to 39,453 a day while households rose from 505 to 550.
  - One favoured street of 11 homes still climbed, 26.7 to 41.2.
  - The move-in projection stayed too fast: 141 predicted against 61, and 134
    against 36, in a quarter day.
- **The outside option.** Of about 200 seekers that can bid, 68 to 97 were held by
  the world outside and the rest by another home here; 23 to 133 bid. Residents
  averaged happiness 43 to 48, below the 50 taken for outside.
- **Business bids from real seekers.** 6 to 8 companies bid, on 1 or 2 of 11 full
  streets. Industry's rent came down from 373,031 to about 327,000 a day, and what
  industry has left turned from a predicted loss to a predicted 70,000 to 100,000.
- **Businesses at three quarters of a day:** industry revenue 96%, other costs
  106%; shops revenue 105%, other costs 110%; offices revenue 92%.
- **Not checked:** rents settling with a sensible number of homes free; the long
  fall of industry's rent.

## Version 0.15.0 — what the mod remembers saved with the city

3 December. All five capabilities on Apply, local wages on Observe, 16 land value
checks a day. Loaded, run a quarter day, left, reloaded the autosave, run a quarter
day, then loaded the next autosave with the mod removed.

- **Settings** show the two tabs, Main and Advanced.
- **Construction after a load** no longer lets everything through. Nothing was
  proposed in the first minutes; then one lot of 9 homes was approved three times
  (fill price 216 to 367 against a rent of 12).
- **Reload read back** 665 home seekers, 25 shops' measurements, 28 workplaces'
  premiums, 140 streets' records and 32 products' price drift (company entry had
  no timers to save). Streets were not seen as new, premiums carried on, and trade
  prices went on from x1.043 to x1.047.
- **Without the mod** the save loaded and ran for about a minute with no errors.
  The player log lists each of the six systems as "Not serializable type" and the
  game skips its data.
- **Construction changed across the reload, cause not known.** The lot approved
  before saving was then refused for six minutes ("fill price none": no seeker
  would bid), until a 6-home proposal there passed at 46. About 2,200 proposals
  were judged, nearly all repeats. The typical home score read about -190 after
  and -202 before. Whether the load changes what is judged, or the market moved,
  was not tested.
- **The same lot was approved three times before the save,** for the same
  building, within three minutes. A building let through should take its lot. In
  the second session the one building let through was built and filled. Not
  explained, and that session's log was not kept.
- **Homes.** Average land value on built streets held at 109 to 113; 11 to 14
  streets stepped down and 3 to 5 up at each check; 94 to 150 households bid, on
  3 to 5 of 17 to 19 full home streets. One favoured street of 5 homes reached
  297, just under the cap of 300.
- **Local wages (Observe).** About 25 of 28 workplaces drifted down; premiums
  ranged from -20% (the floor) to +20%, averaging -16%.
- **Businesses a quarter day after the reload:** industry revenue 91% of
  prediction, shops 139% (105% in 0.14.3). Not investigated.
- **Not checked:** save and reload with capabilities on Observe or Off; loading,
  with the mod, a save made after it was removed.

## Version 0.16.0 — the first large city

3 December, game 1.7.0f1. First the small city again for five minutes, as in 0.15.0;
then the benchmark city that ships with the game, about 17 minutes at full speed,
with all five capabilities on Apply, four land value checks a day, citywide demand
bars respected, local wages and both diagnostics off.

- **How the large city was loaded.** The game keeps its benchmark city as a save in
  `Cities2_Data\Content\Game\Benchmark` and hides it from the load list. Started
  with `--startGame=9b18906ee9ca2ef3073e3cb3eb44114d` it loads as an ordinary game,
  and the launcher passes the option on. Nothing was downloaded. The city, Lornoston,
  has 106,139 people and 4,125 road segments, 1,131 of them with buildings. It uses
  content from Bridges & Ports and the San Francisco Set, which this installation
  does not have: loaded from the load list the game warns that missing content shows
  as grey boxes and can make the simulation behave erratically. Started with the
  option there is no warning, only "Unknown prefab ID" lines in the game's log.
- **Small city:** no errors in five minutes. The mod's work took 0.8% of the time,
  more than half of it the prediction check. With 735 seekers recorded, each one
  looked at stood for 2.5.
- **Large city, no errors.** One line in the log now gives the time each system
  took. Over each stretch of 16,384 frames the mod's work took 13 to 19% of the
  time: the industrial pass of business sites about 21 ms at each update, the
  commercial pass 7 ms and the seeker recorder 6 ms. Nearly all of that was waiting
  for the game's jobs before reading anything, at passes with no premises free.
  Everything else together was under 1%.
- **Land value check on the large city: 318 ms.** 578 full home streets, 664 full
  business streets of which 400 were looked at. 8 streets stepped up and 120 down.
- **Home bids gather on very few streets.** 23,208 seekers were recorded in the
  first 13 minutes, so each of the 300 looked at stood for 77. All of them bid on 8
  of the 578 full home streets, at 10 to 113 times the rent there. Each household
  bids for the one street worth most to it, and they agree on which. At 5% a check
  the favoured streets will take many checks to stop being favourites, and the rest
  get no bid meanwhile. Not changed; it is how the rule was set in 0.14.
- **Business sites placed 20 companies in 17 minutes, all settled,** and turned 97
  away. None was being kept waiting at the end: with no premises free a company has
  no quote and is left to the game.
- **Not exercised in this city as it stands:** construction and company entry. The
  city has no vacant zoned lot: the game proposed no building in over an hour, with
  the citywide demand bars respected and, later, ignored. At most one premises was
  free at a time. Construction was exercised later by clearing lots (below).
- **Two more builds in the same session cut the waiting.** A pass is skipped while
  nothing has changed since one that placed nobody, and before any wait where no
  premises are free; the seeker recorder reads one update in four where the wait is
  long; company entry does nothing where no premises are free. The mod's work fell
  to 7.9% and then to between 3.8% and 5.9% of the time over three stretches. What
  is left is the sales meter and the seeker recorder at about 1.2% each and the two
  business passes at 0.6 to 1.6% each, more as premises come free. Most
  of that is still waiting: whichever system reads first in a frame waits for the
  game's jobs, so the sales meter's share rose as the others' fell.

- **Switching market land value off and on in the running game.** Off: the log
  says the segments and lot-ranking weights were handed back to the game. On again
  two and a half minutes later: "first sight of this city", 4,125 segments keeping
  the game's values, average 40.68 against 39.34 at the start, so nothing of the
  earlier values was stamped back. The weights were restored and set again from
  the game's own (-0.50).
- **Save and reload on the large city.** The autosave made after that was loaded
  from the load list. Read back: 24,886 home seekers, 756 shops' measurements, 4,125
  streets' records, 32 products' price drift. Market land value carried on from its
  records with no first-sight line.
- **The check after the reload** ran as before it: 33,178 seekers recorded by then,
  each one looked at standing for 111; bids on 7 of 590 full home streets; 7 streets
  up and 93 down; 422 ms.
- **At normal speed the mod's work took 1.0% of the time,** over three stretches of
  16,384 frames at about 35 frames a second. The 4 to 6% above was at the fastest
  speed, about 80 frames a second: the waits for the game's jobs are longer when
  more simulation frames share a rendered one.
- **Two things about the game found on the way.** Started with
  `--continuelastsave`, as the launcher's Resume does, the game stops at the main
  menu when the last save is this one. And a setting changed in the options screen
  and changed back was written to the settings file after the first change only,
  when the game was then closed by force.
- **Another 53 minutes at the fastest speed, no errors,** until the test machine
  stopped at its time limit. The mod's work took 4.4 to 6.7% of the time over each
  stretch. 52,156 seekers were recorded by the end, so each one looked at stood for
  175; bids were still on 8 of 591 full home streets.
- **Switching the other four capabilities off and on in the running game,** after
  loading that last autosave. Off: business sites and company entry logged their
  mode change and, once both were off, "the game's search for industrial premises
  handed back as it was"; trade prices logged "32 product prices restored";
  construction logged its mode change. No company was being held at the time. On
  again three minutes later: the industrial search was narrowed again, business
  sites placed a company within a minute, and trade prices started from the game's
  own, x1.004 where they had been x1.114 before the switch. Market land value was
  left on throughout and ran its check as usual.
- **Construction in the large city, by bulldozing six houses.** With the demand
  bars ignored the game proposed a house on each cleared lot within a minute, and
  the gate judged all six: fill prices of 5,826 to 10,554 against street rents of
  54 to 80, so all six were let through as "fills-above-floor" and none rejected.
  Each judgment took at most 7 ms; the demand display's reading of them took 98 ms
  once. No shop, factory or office lot was cleared, so business proposals are still
  unjudged at this size, and company entry found no premises empty long enough.

## Version 0.16.1 — judging and placing in the large city

4 December, game 1.7.0f1, the benchmark city again, all five capabilities on Apply,
demand bars ignored, fastest speed. Lots were cleared with the bulldozer so that the
game would propose buildings; five builds in one session, each run a few minutes.

- **Shops and flats judged at this size, first with 0.16.0.** Clearing three
  downtown lots brought two shop proposals (fill prices 1,104,402 and 1,150,135
  against rents of 1,140 and 5,684) and a block of 72 homes (5,672 against 31). All
  were let through. No factory or office lot was cleared.
- **What it showed: every building let through made the next proposal read the
  whole market again.** Nine judgments cost 488 ms, 185 ms of it in one frame.
  The view of homes or premises was dropped after each approval so that the next
  proposal would count the new building.
- **0.16.1 adds the approved building to the view instead.** Eleven judgments then
  read the homes three times, 42 to 63 ms each, and cost 301 ms in all. The parts
  are in the timing line: finding the street and its rent 71 ms for the eleven (32
  the first time), a home's fill price 32 ms for nine, premises' fill price 47 ms
  for two. Waiting for the game's jobs at that point in the frame took nothing.
- **A proposal was rejected and replaced.** One shop building for a cleared lot had
  no company that would take it ("would-not-fill", one compatible type); the game
  proposed another building for the lot, which passed.
- **Placing companies: most passes waited and then had nobody to place.** With
  timers on the parts of a pass, one stretch of 16,384 frames had 816 of 2,048
  passes wait for the game's jobs, 9.6 ms each, and 42 with anyone to quote.
  Premises still being built counted as free, and a company of the other sector as
  looking. Now a pass waits only where premises of its sector are free now and a
  company of its sector is looking; what is free is asked first, since asking who
  is looking is what waits (4 ms a pass when asked first).
- **The mod's share after that:** 5.6% in the stretch after lots were cleared, then
  4.4% and 4.5%; the same stretches before were 7.3 to 10.3% and 7.8%. 13 to 50
  passes a stretch waited. What is left is mostly the sales meter and the seeker
  recorder, about 3 s a stretch each, nearly all of it waiting for the game's jobs.
- **Still there: one long frame when the company records are read again,** 130 to
  220 ms every 8,192 frames, in whichever system asks first.
- **A lot was approved twice in one run.** The second click of the bulldozer acts
  where the pointer was before it, so it most likely cleared the building site the
  first approval had just made. Not seen in the runs where each lot was clicked once.
- **No errors in any run.** Not exercised: factory and office proposals, company
  entry (no premises stood empty long enough), and a city that grows by itself.

## Version 0.16.1 — a city of 200,000 (Granit)

4 December, game 1.7.0f1. "Granit - Vanilla City 200k Inhabitans" by Tandurin92 from
Paradox Mods (made on 1.6, no mods, no DLC), 198,208 people, 4,496 road segments,
2,161 with buildings. All five capabilities on Apply; the game ran it at about 22 to
34 simulation frames a second at the fastest speed.

- **Loads and runs, no errors.** Market land value took first sight of the city
  (average 95.65). After the mod's own autosave was loaded, it read back 27,200
  home seekers, 1,190 shops' measurements and 4,496 streets' records.
- **No building proposed in 18 minutes,** with the citywide demand bars respected
  and then ignored: this city has no vacant zoned lot either. Company entry found no
  premises empty long enough. Construction and company entry were not exercised.
- **The mod's share: 1.1 to 2.7% of the time,** the largest part being the
  business-sites passes asking whether any premises were free, 4.2 to 4.8 s a
  stretch. A "none free" answer is now kept until a building comes onto or goes off
  the market, or for 256 frames: that part fell to 0.5 to 0.8 s and the share to
  1.9%. What is left is the sales meter and the seeker recorder, 3 to 4 s a stretch
  each.
- **The land value check took 940 ms once,** in a single frame. Bids for homes fell
  on 9 of 1,461 full home streets, as in the benchmark city. Of 760 full business
  streets 400 were looked at, and no company looking for premises bid on any.

## Version 0.17.0 — business move-out and job choice in a city of 200,000

4 December, game 1.7.0f1, the Granit city (208,000 people, 2,246 companies), the
five earlier capabilities on Apply, at the fastest speed. Two short runs with the
new capabilities on Observe, then about 50 minutes over two runs on Apply.

- **Move-out and refill worked end to end.** After a quarter day below their
  limits eight companies left, four at a check: four restaurants, three recreation
  shops and an oil company. Each shop was losing money (20,018 to 251,395 a day
  expected, a rolling year of -290,219 to -3,790,031), had a worth of -13,399 to
  -136,368 against a limit of nothing, and stood where another type would keep
  11,369 to 1,039,991 a day. Business sites refilled five of the premises within
  two minutes, at the figure the comparison had given: where the best type would
  keep 1,039,991 a day, a convenience food shop was placed with 1,039,991 left.
- **About 30 of 2,246 companies were below their limit** at any time; the game's
  own -5,000,000 would have caught none of them.
- **A fault found: the oil company had no quote** and was judged by its record
  alone. A company the mod cannot quote was meant to keep the game's limit. Fixed
  after the run; the fix is compiled but has not been run in the game.
- **Company entry did not get its turn:** premises have to stand empty a quarter
  day first, and the test machine stopped before that.
- **Records come back from a save:** 2,211 companies' rolling year and 29 below
  their limit. The average of company money that job choice keeps was added later
  and its reload was not checked.
- **Job choice, first try: 149 of 179 people would have changed jobs.** A fault:
  the job a person had was costed by the commute the game measured and every
  other by distance, with a time per metre 35 times too low before any worker had
  been seen. Every commute is now estimated the same way, and nobody is judged
  before the time per metre is known (0.21 to 0.22 game units a metre here).
- **Job choice on Apply moves far too many people.** With payout averaged over a
  day, the score without limits and the commute cost rising with its square, the
  sweep still moved about a third of those it judged: 1,148 changed jobs and 167
  quit of 3,253 in eleven minutes. Workplaces with jobs open rose from 3 to 291.
  The sweep then judged only 73 people in the next eleven minutes, for a reason
  not found. Whether switching settles after everyone has been looked at once was
  not seen: a full round of the city takes about 2.7 game days.
- **People quit for the benefit:** a level 1 job paying 1,475 with a commute of 1.8
  hours each way lost to not working on a benefit of 800, though the benefit ends.
- **The count of the game's job search answers changed (99%) overstated it:** a
  person kept in the job they had counted as a change. Fixed after the run.
- **Cost.** Judging the game's job search answers took 13.7 to 26.5 s a stretch
  of 16,384 frames, 2.3 to 3.9% of the time, about 2 ms an answer; the mod's work
  in all was 4.0 to 7.5%. Too much; not yet cut.
- **Not built:** travel to work in the mod's home model. Not exercised: the two
  capabilities switched off again in a running game.
- **Travel times by the game's route search** (a later build the same day, kept per
  pair of streets): of 607 people judged, 12 moved, 89 quit and 412 stayed. All
  129,856 answers found a route, taking 63 frames each on average. But the
  simulation ran about a third slower (865 s for 16,384 frames against 527 to 692 s
  before), with 12,949 searches still in line. Too slow as it stands.
- **Changed since and not yet run:** the reluctance to leave a job, none for taking
  one from out of work, checks every three days, a new job kept for a year, and the
  benefit counted only for the days left of it.

- **Via points and landmarks measured** (the via survey, two runs on Granit, at
  night game time). From 600 car commutes over a kilometre the streets most routes
  pass were chosen, and 200 other commutes tested; 20,580 route searches took 5,264
  frames, none given up.
  - Share of test routes passing a chosen street: 8 streets 63 to 67%, 16 68 to 75%,
    32 79 to 80%, 64 82 to 85%.
  - Time through the best via point within 5% of the direct search: with 8 points,
    45 to 47% for 1 to 2 km, 89 to 98% for 2 to 4 km, 97 to 100% over 4 km; with 32
    points 83 to 85%, 96 to 97% and 100%.
  - Eight streets at the city's edge as landmarks give a lower bound of a median
    0.36 of the direct cost (10th percentile 0.14, 90th 0.67). It never failed.
  - The via cost came out more than 2% below the direct search's for 6% of trips,
    so the direct search is not always the cheapest route, or a trip split at a
    street can do something a whole trip cannot (such as turning back on a two-way
    street). The cause is not known; until it is, a via figure is not a safe bound.
  - Pruning, for 20 homes with 30 workplaces each, via points bounding from above
    and landmarks from below: for the fastest commute, a median of 9 workplaces
    searched (90th percentile 15), best found every time; with made-up pay
    differences of up to a typical commute, a median of 4 (90th 7), best found for
    19 of 20 homes. The miss comes from the via figure under the direct one above.
    Always searching the 5 nearest as well raised the count to 7 to 14 and found
    nothing more.
  - **The 32 via points used as landmarks as well** (a third run, 33,380 searches in
    8,480 frames): the lower bound rose to a median 0.75 of the direct cost (10th
    percentile 0.58, 90th 0.96; at least half for 96% of trips), against 0.41 from
    the edge streets alone. Pruning then searched a median of 2 of 30 workplaces
    (at most 4 or 5) and found the best for all 20 homes, for the fastest commute
    and with pay differences alike. The bound failed (above the direct cost by more
    than 2%) for 1% of trips, and the via cost was under the direct cost for 10%:
    the same gap as above.
  - **Why a via can come out cheaper** (a fourth run, checking the 15 trips whose
    via cost was more than 2% under the direct search). The direct search again
    with the game's guess of the way ahead turned off was no cheaper for 14 of the
    15, so the direct search does find the cheapest route. The car turned back at
    the via street for 3; for the other 12 it went on the same way but on another
    lane, and the via was mostly off the direct route. A trip that ends on a street
    may end on any of its lanes, and one that starts there may start on any, so a
    split trip changes lane or carriageway, or turns back, for nothing in the
    middle of a street, which a whole trip cannot do. The saving was about 20 cost
    units, around 5%, and mostly through one via street. Ending and starting each
    leg on one chosen lane would close it.

- **One search a person** (a later build the same evening, with searches let out
  at any hour for the test). The mod hands the game's search queue the lanes in
  front of the home and of each workplace the person compares, and reads the time
  to each from one answer.
  - It works: 6,005 searches in a stretch of 16,384 frames, all but 32 answered and
    none given up, an answer in 47 frames on average. The first try was refused by
    the game (more than one kind of access restriction among the ends); lanes
    behind a restriction are now left out, as the game's own setup does.
  - But it was no faster at first: the stretch took 892 s, against 627 to 682 s
    with no searches sent and 865 s with one search a trip. Granit had only 4 to 10
    workplaces with jobs open, so a person's nearest openings lay across the city
    and each search covered most of it.
  - With each search stopped at about two hours one way: 4,491 searches, 59,886 of
    the 131,655 places asked for reached in that time, an answer in 57 frames; the
    stretch took 735 s (about 10% slower than with no searches) and the line of
    homes waiting was empty. The mod's own work was 4.6% of the time, a third of
    it judging the game's job search answers.
  - People: of 93 judged, 1 moved, none quit, 68 stayed; of 24 job search answers
    judged, 17 were changed. Pay offered ran to 8,000 to 12,500 a day, most of it
    the company payout, against a benefit of up to 667.
  - In the stretch before the cap, 10 of 108 judged quit: not looked into.

- **Searching only the jobs that could still win** (5 December, two runs of three
  stretches of 16,384 frames on later Granit autosaves of 213,000 people, searches
  let out at any hour). Stretch times swung by over 200 s within a run (421 to
  683 s with every job searched), so the mod's own time is the better measure.
  - With the speed curve stuck at 200 km/h (first run): about 18,000 places asked
    for a stretch, against 690,000 to 980,000 with every job searched; about 7,150
    searches, 2.5 places each. The mod's work was about 34 s a stretch (5 to 7% of
    the time; travel times 9.5 s), against 54 to 72 s (8 to 17%; travel times 19 to
    30 s). Of 1,324 jobs open to the 113 people judged, 1,174 were never searched
    for, and 2 people needed a second search: nearly all the pruning came from the
    scores (the reluctance to change, and the flat top of the wellbeing curve), not
    the commute bound.
  - The curve was stuck because a few trips came out next to no time, most likely
    to workplaces on the home's own street; with those left out and the fifth
    fastest taken, it read 77, 111 and 162 km/h at 1, 2 and 5 km or more (second
    run, margin included). No job timed came out quicker than its best case (0 of
    86).
  - Second run: 6 workplaces with jobs open at most, about 3 jobs a person; 506 of
    603 never searched for, and nobody needed a second search, so timing the first
    search's places again has not run in the game yet. The mod's work was 37 to
    46 s a stretch (6 to 8%). Of 100 job search answers judged, 57 were changed;
    6,393 were left as given for want of a travel time.
  - Timing the first search's places again (a third run of about 55 minutes, a
    second search forced for every judged person): only 2 second searches came
    back, re-timing 5 places, with no time changed (0.0%) and no choice changed.
    Too few to judge: only 17 or 18 jobs were timed in the run, while 27,000 to
    37,000 people waited for travel times.
  - The curve kept as exact steps (a trip kept where it was faster than every
    shorter one) read 160, 160 and 192 km/h at 1, 2 and 5 km, then 88 to 92, 99 and
    187 km/h from 16,010 trips in 11 steps; none faster than 200 km/h.
  - Why the curve climbs so fast: every step was a car trip by road, and the
    straight line between the street fronts was within 1 to 3% of that between the
    buildings, so it is not the length of the home or workplace street. The routes
    ran 1.5 to 2 times the straight line and the game timed them at 140 to 210 km/h
    along the road; the fastest, 3,076 m apart, took a 4,156 m route in 71 units.
    The curve was then replaced by the highest speed limit of any road or track in
    the city, plus a fifth.
  - The highest speed limit (three runs on the same Granit copy, rush-hour searches
    only): first 1,000 km/h, from lanes for aircraft; with only lanes cars may use,
    400 km/h on the game's "Highway Drive Lane 4", and 320 km/h on tracks. No job
    timed came out quicker than its best case (0 of 87, 94 and 54). The bound is
    loose: the game timed car routes at 210 km/h at most.
  - Holding the game's answers for everyone without travel times: 51,611 held in
    50 minutes against 55 judged, and workplaces with jobs open rose from 7 to 621.
    Searches run only in the two game hours before the day shift: one rush hour
    searched for about 2,900 homes, and the line then grew from 2,744 to 6,732.
    Holding only people in work, the next run held none, 2,300 to 5,800 answers a
    stretch were left as given, and 1 to 3 workplaces had jobs open.

- **Hot home streets priced toward their bidders** (the same day, Granit, land
  value checked 4 and then 16 times a day for the test). A full home street with at
  least as many bids as homes went half the way, as a ratio of rents, toward the
  rent of its Nth highest bid.
  - At the first check 7 of 1,454 full home streets had bids, all 7 stepped toward
    their bidders, and the one with most (1 home) went to land value 725.
  - Over the next four checks the bids spread to 9, 14, 13 and 14 streets. The
    street with most bids was a different one at each check (36, 1, 8 and 14
    homes), at land values of 622 to 1,042. No street stepped up came back down.
  - Bids stayed far above rents: from 1.6 to 88 times the rent, the middle one 16
    to 19 times, so prices have a long way to rise before bidders spread widely.
    How far, and whether residents can then stay, was not seen in an hour.
- **Travel searches stay at rush hour only**, even in big cities: many people's
  commutes go unjudged there, by choice.
- **Extractors** (the same runs, business sites on Apply and the industrial search
  swapped): 9 extractor companies without premises and no extractor premises free
  at every summary, so the swap leaves the game's own extractor search working.
- **Company entry at scale** (business sites Off, so that only the game's own search
  and company entry fill premises; 50 minutes on Granit): company exit moved 7 shops
  out, mostly recreation shops losing 23,000 to 89,000 a day where the best type
  would keep 260,000 to 540,000, and the game's search filled their premises within
  minutes. At most 3 premises were free at a time and none stood empty the quarter
  day company entry waits for, so it made no call: in a busy city it has nothing to
  do.
- **A second and third load in one session** (1.7.0f1): Granit, then Pittston from
  the pause menu, then Pittston's own autosave. Before each load all seven
  capabilities that keep a record of the city cleared it; Pittston, saved before
  the mod saved its records, started from first sight (123 streets), and its
  autosave read back 123 streets, 182 home seekers, 17 companies' rolling year and
  65 recent job changes. No errors. A fault found: the status lines' counts ran on
  from the city before (job choice reported 320 people looked at in a town of 234);
  every capability now starts its counts again at a load. Compiled, not yet run.
- **Factory and office proposals were not tested at scale:** Granit has no free
  zoned lots (construction judged nothing with the demand bars ignored), and over
  the remote desktop the bulldozer twice aimed at the cargo harbour instead of the
  office chosen, so nothing was demolished.

## Version 0.18.0 — every household bids on every home it prefers

7 December, game 1.7.0f1, revision `4ff94c4`, `SpatialDemand.dll` SHA256
`52BE11DC…`, Granit (213,000 people), every capability on Apply, land value checked
16 times a day. Two checks, about 15 minutes; stopped before the third.

- **Every household outbid every street's rent many times over.** 4,800 seekers in
  16 groups (each standing for about 19 of 90,115 households) made 3.3 million bids,
  covering all 1,432 full home streets. On every street the Nth highest bid was 8 to
  1,613 times the rent, the middle one 170. The street with most bidders had 2
  homes and 61,148 households bidding.
- **Why:** a bid is the rent at which the home stops beating what the household has
  now. The game's money term in a home's worth is held between -40 and 40
  wellbeing (±400 score points), less than the score gap between most streets, so
  for most bids no rent short of the household's whole income closes the gap. The
  same richest households are then the top N bidders on every street, though each
  can live in only one home.
- **Rents shot up and the gap barely closed:** at the second check the middle Nth
  bid was still 13.9 times the rent (√170 is 13.0, the step alone). The average
  land value on built streets rose from 1,198 to 3,944, and the typical home from
  305 to 617 a day. The next check would have moved rents toward incomes.
- **The spread check was still slow:** 17 to 19 s over 50 updates. The household
  bids took 1.1 s an update, the longest 1,316 ms: 300 seekers against 1,432
  streets each. The other stages took at most 84 ms an update, apart from finding
  the full streets and the business bids at 324 ms once. Elsewhere the longest updates were business sites 318 ms,
  company exit 289 ms (its first sixteenth, which reads the business book) and the
  business book's reading of companies 241 ms. The mod's work in all was 8.9% of
  the time.
- **Company exit by sixteenths worked:** 12 companies judged by fit, 3 by the
  game's limit, 2 moved out in the first stretch.

## For every capability that is added

1. **Off:** the game behaves as without the mod. The log shows no work.
2. **Observe:** the log shows what the capability would do beside what the game did.
   Nothing in the city changes.
3. **Apply:** the capability acts. Its effect is visible and explained in the log.
4. **Apply to Off mid-game:** the log shows a release, and whatever Apply changed
   returns to the game.
5. **Save and reload** in each mode. The save also loads with the capability Off.
6. **A fault** in one capability turns only that one Off; the others keep running.
