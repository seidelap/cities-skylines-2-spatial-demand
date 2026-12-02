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

## For every capability that is added

1. **Off:** the game behaves as without the mod. The log shows no work.
2. **Observe:** the log shows what the capability would do beside what the game did.
   Nothing in the city changes.
3. **Apply:** the capability acts. Its effect is visible and explained in the log.
4. **Apply to Off mid-game:** the log shows a release, and whatever Apply changed
   returns to the game.
5. **Save and reload** in each mode. The save also loads with the capability Off.
6. **A fault** in one capability turns only that one Off; the others keep running.
