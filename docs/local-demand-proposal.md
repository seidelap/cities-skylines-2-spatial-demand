# Local demand model — proposal

Status: design outline agreed in discussion on 1 December 2026. Nothing here is built.
Claims about how the game works were checked against the November 2025 decompiled
source snapshot listed in [references](references.md), not against the
current game (1.6.4f1, with a free update due 2 December 2026).

## The idea in one paragraph

Every street segment gets one market-driven land value. It steps down while units on
that street sit empty and steps up while more people or businesses want to be there
than fit. The game's own rent formula turns land value into rent, so rents follow.
Households keep choosing homes the way the game already has them choose: by
happiness, with rent only as an affordability limit. Businesses choose sites by
profit, using sales and costs recorded near each site, so the type of business that
opens somewhere depends on that place. A new building is built only when the question
"at what rent would this fill?" has an answer that covers its cost.

## What stays as the game has it

- **How households score a home.** Space per person, building level, services,
  parks, pollution, noise, crime, utilities, garbage, mail, taxes. Rent is not in the
  score; it only decides what a household can afford.
- **How many households arrive.** Driven by happiness, taxes, jobs and homelessness.
- **How many companies try to enter, and of which products.** Citywide demand per
  product still creates the companies that go looking for premises.
- **The rent formula.** Rent per unit = (land value × zone modifier + base × level)
  × lot size × space multiplier ÷ number of units.
- **Wages, taxes, goods prices, trade, shopping trips, happiness, building levels.**

## What changes

### 1. Land value becomes a market price

- **Today:** land value on a street is a formula of six inputs (health, education and
  police coverage, nearby shops, bus, tram or subway), recalculated 32 times a day.
  It ignores vacancy and occupancy.
- **Proposed:** the mod owns the value for each street segment.
  - Steps down while units on the street are empty and would not fill at the current rent.
  - Steps up while the street is full and one more unit there would fill at a rent
    above the current one.
  - Small steps, about once a game day, within fixed bounds.
  - A new street starts at the average of its neighbours.
  - A street with buildings under construction does not step up until they fill.
- **Why the game's formula can go:** services, pollution, crime and the rest already
  reach households through the home score. Streets that make people happy fill and
  step up; streets people avoid empty and step down.
- **Applies to all rents on the street,** homes and businesses alike.

### 2. Business type is chosen by site

For a company looking for premises and each vacant site it may legally use:

    margin = expected sales near the site
           − cost of inputs delivered to the site
           − wages for that business type
           − rent at the site's land value

- Sales come from customers served and income recorded at nearby sellers of the same
  product. Input cost comes from buy costs recorded at nearby buyers of that input.
- The company takes its best positive-margin site. A site ends up with whichever
  seeking type earns most there.
- If no site has a positive margin, the company is left to the game's own placement
  at first, so companies do not pile up.

### 3. Construction answers "at what rent would this fill?"

For a proposed building:

1. **Options:** every unit free now, every unit under construction, and the proposal.
2. **Takers:** for homes, every household that looked for a home over a recent
   window, including those who left without one. For business premises, the
   companies currently seeking.
3. **Choice:** households take the best-scoring home they can afford; companies take
   their best-margin site.
4. **Fill price:** the highest rent at which the proposed building still fills.
5. **Decision:** build if the fill price is at least the rent this building would
   charge on floor-value land. Rank lots by how far above that floor they are. If no
   such price exists, do not build and do not show demand there.

"Floor-value land" is a setting, defaulting to the game's baseline land value, so a
new city or new street builds by default and stops only once the market says no.

### 4. The demand bars mean something local

A lot has demand when a profitable fill price exists for it. A citywide bar can
count the zoned lots where that is true. Until the bars are replaced they keep
showing the game's citywide number, which will be misleading once construction no
longer follows it.

## Every capability is self-contained and switchable

This is a design rule, not a nicety. Each capability below is its own unit with its
own setting, and the game must behave as vanilla for that capability when it is off.

| Capability | Setting |
|---|---|
| Business type by site | Off / Observe / Apply |
| Market land value | Off / Observe / Apply |
| Construction by fill price | Off / Observe / Apply, with a separate switch for bypassing the citywide bars |
| Demand display | Off / On |
| Later capabilities (see below) | Off / Observe / Apply each |

- **Off means vanilla.** Turning a capability off hands that decision back to the
  game and restores anything the capability changed: the zone preference weights,
  ownership of land value, the fast-spawn flag.
- **Observe changes nothing.** It logs what the capability would do beside what the
  game did, so each one can be judged before it is trusted.
- **No capability needs another to be applied.** They share read-only services (site
  records, nearby averaging, the home score adapter, the move-in projection), which
  never change the game. Business site choice and construction work with either the
  game's land value or the market one.
- **Each keeps its own saved data.** A save made with a capability on must still load
  and run with it off.
- **The lot-ranking weights belong to market land value.** The game ranks lots for
  new buildings with land value as a penalty. Under market land value that would send
  construction toward vacant streets, so the market land value capability changes the
  weights whenever it is applied, and restores them when it is not. With the game's
  own land value the weights stay as the game has them. Construction does not need to
  be on.
- **Switching off mid-game has visible effects.** Handing land value back lets the
  game's formula pull values to its own targets within about a day, and rents move
  with them.

## How each building type behaves

| Type | Who fills it and how they choose | Rent | When it gets built |
|---|---|---|---|
| Low-density homes | Households, by home score. A home is affordable only if rent is at most half of income. | One household carries the whole lot's land value, so rent rises fastest on contested streets. | When enough recent seekers who can afford it would rank it above their alternatives. |
| Medium and high-density homes | Same score. Affordable up to 70% of income (medium) or all of it (high). | Land value is split across many units, so rent per home rises slowly. Expensive streets stay reachable in apartments. | Same test, but the building needs many takers, so it waits for deeper demand. |
| Zones that ignore land value | Same score. | Fixed by the formula's base part; market steps do not reach it. | Same test at that fixed rent. |
| Mixed-use | Homes as above; the shop as a commercial site. | Both read the same street's land value. | Decided by the homes. |
| Commercial | Companies, by margin. Sales are local, so nearby customers and competing shops dominate. | Rises where more than one type could profit, falls while empty. | When the best type's margin supports the floor rent, after subtracting sales that shops under construction will take. |
| Industrial (manufacturing) | Companies, by margin. Output can be exported, so input cost and transport dominate. | Same stepping. | When the best type's margin supports the floor rent. |
| Office | Companies, by margin. Products are weightless, so there is little that ties a product to a place. | Same stepping. | Same test. |
| Extractors, warehouses, signature buildings | Left to the game. | Read the street's land value like anything else. | Left to the game. |

### What "logical behaviour" should look like

- **Rents.** A street's rent rises only while people or businesses keep taking space
  there, and falls while space sits empty. Houses on contested land get expensive;
  apartments on the same land stay cheaper per home.
- **Vacancies.** An empty unit lowers its street's land value until someone takes it.
  An empty suburb no longer blocks building in a full centre, and a half-empty tower
  blocks further building near it.
- **Business type.** A corner with many nearby customers and no grocer gets a grocer.
  A site next to cheap inputs gets the manufacturer that uses them. A site where
  nothing earns its rent stays empty and gets cheaper.
- **Sorting by income.** Because households chase happiness within a budget, the
  best streets end up with those who can afford them. Nobody trades happiness for
  savings.

## Known weak points

- **Offices.** Almost nothing in an office's sales or costs depends on location
  beyond rent and staffing. Office type will mostly follow citywide demand.
- **Products with no nearby seller.** There is no recorded sales signal for a product
  nobody sells nearby. Households record total spending, not what they bought.
- **Commute for a proposed building.** The game gets commute from a real route search
  that starts at the workplace. A proposed building has no route, so travel time is
  estimated from distance.
- **Crime, garbage, mail, utilities for a proposed building.** These are stored per
  building and driven by the area. A proposed building borrows the average of its
  neighbours on the same street, or assumes none where the street is empty.
- **Displacement.** The game sets a sitting tenant's rent from the same formula as
  the asking rent, and a household whose rent exceeds its income leaves. Steps must
  stay small.
- **Only seeking types can be placed.** The mod places company types the city
  already has demand for. It does not invent a type the game never offers.
- **The 2 December update.** Shops are due to share customers more evenly, which may
  flatten the sales signal.

## How it plugs into the game

| Change | Mechanism | Risk |
|---|---|---|
| Business site choice | Run just before the game's company property search and submit the rent request for the chosen site. Same pattern the housing adapter used successfully in the live test. | Low |
| Market land value | Make the game's segment update skip segments the mod owns, by swapping the list it runs over, so the overlay map keeps working. Fallback: overwrite after each update. | Medium: one write to a private field; can break on a patch |
| Lot ranking (part of market land value) | Change the land-value weights in the zone preference settings: residential and industrial positive, so contested streets rank first; commercial to zero, because the same weight also stands in for rent when the game places companies. | Low |
| Construction gate | Reuse the existing interception of proposed buildings before they are created. | Medium: tested in observe mode only |
| Bypassing the citywide bars | Reuse the temporary fast-spawn flag. | Medium: the same flag makes construction finish instantly if anything else reads it while set |

No Harmony patches, no disabled game systems and no mod-created companies are needed.

## Build order

1. **Observe.** Record sales, costs, seekers and vacancies. Log the mod's choice
   beside the game's for business sites, the market land value beside the game's, and
   the fill price for each proposed building. Change nothing.
2. **Business type by site.** Shops first, then industry, then offices.
3. **Market land value.** All rents follow, and lot ranking switches with it.
4. **Construction by fill price.** The gate first, then bypass the bars.
5. **Demand display.** Replace the bars and add a per-lot answer to "will this fill,
   and at what rent?".

## Later capabilities

Built in version 0.8.0; see the module map for how each was done and where it differs
from the outline below.

Three more places where the game uses one citywide formula. Each would be a separate
capability under the rule above: its own switch, vanilla when off, and no dependence
on the others being applied. None is needed for the build order above.

1. **Site-led company entry.** Today citywide demand per product decides which
   company types go looking for premises, so the mod can only place types the city
   already wants. This capability lets a vacant site call for its best type even
   when the citywide number is zero. It requires the mod to create companies.
2. **Outside trade prices with depth.** Today each product has one fixed outside
   price at unlimited quantity. This capability makes the price fall as export
   volume rises and rise as imports grow. It is self-contained and the older branch
   already designed it.
3. **Local wages.** Today pay is five fixed numbers, one per job level, citywide, so
   every business type pays the same everywhere. This capability lets pay respond to
   how hard jobs are to fill near a workplace. It is the most valuable for realism
   and the riskiest: pay is read by eight game systems, and the earlier attempt on
   this branch crashed in the live game.

Left alone on purpose: service coverage, tourism, what households buy, and crime.

## Starting point

The mod is rebuilt from an empty tree rather than adapted from the earlier code. Only
mechanics are carried over, each when a step needs it; the list is in
[the module map](local-demand-modules.md#mechanics-to-copy-from-earlier-code).

- **From the 0.5 code:** build tooling; listing the business types a building can
  hold; households choosing in turn among homes with limited capacity (with the
  game's home score instead of the old one); intercepting proposed buildings; the
  submit-then-verify receipt.
- **From the first prototype:** the rule that units under construction count as
  supply, the distance weighting for "nearby", and its tests for both.
- **Left behind:** the replacement housing utility, shopping routes, wage negotiation
  and payroll hooks, the tenant-bid construction finance, and demand read from
  in-flight orders.

## Open questions

- Step size, bounds and how long a unit must be empty or a street full before a step.
- The length of the window for counting home seekers.
- Whether the home score's helpers behave the same in the current game.
- Cost of the move-in projection in a large city.
- How strongly positive the residential and industrial ranking weights should be.
- Whether each capability really restores vanilla behaviour when switched off mid-game.
- Which of the three later capabilities to build, and in what order.
