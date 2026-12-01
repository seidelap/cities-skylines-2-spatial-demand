# Business choices

> **Version 0.6:** this capability is now `BusinessSites` (Off / Observe / Apply).
> Its quoting code moved to the shared `BusinessQuotes` service, and the shopping and
> labor diagnostics described in earlier versions were removed. Its behaviour is
> otherwise unchanged from 0.4, and it will be reworked to use sales and costs
> recorded near each site; see [the proposal](local-demand-proposal.md).

The same small market evaluator serves retail, manufacturing and office activities.
At each vacant compatible property it chooses the activity with the greatest
positive projected surplus. No entry is an explicit option. Existing companies
keep their original templates, employees, stock and accounts.
Version 0.4 improved the observable price and stock inputs. All 68 portable check groups passed on Mac and Windows, and
the real game build/postprocessing passed at revision `74c066f`. It is staged only;
in-game acceptance remains pending. See [validation evidence](game-validation.md).

## Decisions and accounting

The adapter reads current `ResourceBuyer` orders, the payer's available cash,
stocked sellers, premises asking rent and compatible recipes. Retail and producer
buyers use separate markets. Buyers prefer the lowest quoted cost; incumbents win
equal-cost ties and their stock is finite. Inputs are purchased cheapest first.
Each partial shipment is quoted for its actual feasible quantity, and suppliers
are reranked after each allocation. This is a small greedy forecast, not a global
optimization over every possible basket split. Per-unit budgets conservatively
retain the original order's ceiling; retail cash excludes the game's shopping reserve.
Missing inputs cap output; no usable input stock prevents the activity.

Existing seller quotes share `ShoppingPriceQuote`: the game's market/industrial
price plus that seller's embedded buying cost, with the retail service multiplier
where applicable. This mirrors checkout price terms before total rounding. It does
not change prices. A prospective company has no trading history or service state,
so its own opening price remains the prefab resource price.

Eligible stocked warehouses and outside sellers can supply observed resources.
Offers respect stored/output resource masks and subtract resources already reserved
by buying trucks. They are finite observed stock, not an unlimited import backstop.
Unsupported sellers, inactive buildings and transport stops are excluded.

The new freight leg uses `EconomyUtils.GetTransportCost` with resource weight,
shipment quantity and straight-line distance. Embedded upstream buying cost is
already in the seller quote and is not added again. Retail buyers instead compare
checkout cost plus estimated trip time valued in currency; time affects preference,
not the cash affordability check. The shared time-value setting defaults to
1 currency/hour, and estimated travel speed to 30 km/h. Neither is a charged fare.
`BusinessRangeMetres` is an optional forecast limit: **0, the default, means no
distance cutoff** within the bounded snapshot. It does not limit actual shopping.

Projected surplus is sales revenue minus delivered input cost, rent and wages.
The game supplies production capacity and its existing education-based wage bill.
Resource amounts follow
the template's recipe. Candidate evaluation does not mutate the planning book. Committing a choice
reserves its buyers and inputs before another site is evaluated.

With business Apply enabled, the adapter creates a company using the selected
template's actual archetype and initial property. The game's company initialization
owns stock, brand, employment setup and the initial rent action. The mod verifies
the company's appearance in the destination renter buffer. A refused entrant is
returned to vanilla property search with its chosen activity. The receipt and
entry frame are saved components. Reconciliation runs even with evaluation disabled.

## Forecast limits

- Entry is **additional to vanilla**, with a cap of one mod-created entrant per
  game day. It does not replace vanilla firm entry, exit, exports or warehouse
  operations.
- Freight cost comes from the game, but distance is estimated. A nearby site across
  an unconnected river is not proved reachable. Actual routes, purchases, delivery,
  stock, money and trade-cost updates remain owned by the game.
- Demand consists of current orders. It is not extrapolated into a daily demand
  curve. The forecast conservatively asks those orders to cover a day's rent and
  wages and caps output by a day's estimated production. Demand observation over a
  full day and verification of rent/wage periods remain necessary for calibration.
- Taxes, utilities, financing, hiring delays and the entrant's future adaptive
  pricing are not included. Full staffing is assumed when quoting capacity and
  the vanilla wage bill.
- Only observable stock supplies inputs, including supported stocked outside offers.
  Future replenishment and persistent import commitments are not inferred. A city
  without an observable supply chain can legitimately produce no entry proposals.
- The snapshot takes at most 512 buyer entities and 512 seller entities and scans 16
  rotating premises per update. Large-city coverage and performance are unvalidated.
- Reservations are planning reservations within a batch, not actual purchases or
  persistent customer contracts. The entry cooldown bounds repeat commitments
  across snapshots; it does not replace a future persistent pipeline ledger.
- Industrial templates producing weightless resources are reported as office
  activities. Actual compatibility is controlled by the building's resource masks,
  not by that diagnostic sector label. Extractors, storage and signature buildings
  are delegated to vanilla.

## Diagnostics and acceptance

`business status` reports observed buyers, stock offers, sampled premises,
compatible activities, rejection reasons, proposals, submissions, settlements,
recoveries, cooldown and elapsed time. `business choice` identifies the activity,
resource, premises and every projected cost term. `business settlement` is emitted
when a receipt is checked; it does not depend on another business being proposed.

Start in observe mode. Test retail, industrial and office premises separately.
Change buyer demand, competitor stock, input availability and travel costs and
check the ranking. Then enable business Apply on a disposable save; verify template,
stock, workforce and renter registration after initialization. Test rejection,
save/reload during entry, and disabling evaluation with a receipt outstanding.
Do not infer a successful company spawn from a proposal log or compilation.

Portable checks cover business no-entry, affordability, finite stock and freight
quotes. They do not test game initialization or serialization. Construction has its
own [notes](construction-model.md); see also the
[in-game acceptance procedure](game-validation.md).
