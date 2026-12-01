# In-game checks

Nothing in this rewrite has been run in the game yet. Record each check here with the
game version, the build manifest from `tools/build-windows.ps1`, and what was seen.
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

Results: not yet recorded.

## For every capability that is added

1. **Off:** the game behaves as without the mod. The log shows no work.
2. **Observe:** the log shows what the capability would do beside what the game did.
   Nothing in the city changes.
3. **Apply:** the capability acts. Its effect is visible and explained in the log.
4. **Apply to Off mid-game:** the log shows a release, and whatever Apply changed
   returns to the game.
5. **Save and reload** in each mode. The save also loads with the capability Off.
6. **A fault** in one capability turns only that one Off; the others keep running.
