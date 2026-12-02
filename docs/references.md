# References

Claims in these documents about how the game works come from the sources below. None
of them is distributed in this repository.

- **Game source snapshot.** A decompiled snapshot of the game's code from November
  2025, before patches 1.6.2f1 (September 2026) and 1.6.4f1 (November 2026):
  [bworthy89/roadmod at 5b49a4f](https://github.com/bworthy89/roadmod/tree/5b49a4fc0c572f2b5133df83083ebb4afe2f76a6/New%20folder).
  Anything read there must be confirmed against the installed game, first by
  compiling and then in play.
- **Game source for the installed version.** From version 0.9.0 the checks were made
  against the game's own code for 1.7.0f1 (2 December 2026), decompiled locally from
  an installed game with `tools/decompile-game.sh`. It is kept outside this
  repository. The formulas the mod relies on were unchanged from the snapshot above.
- **Official mod template.** Entry point, settings and localization, including
  dropdown settings from enum properties:
  [StockModTemplatesDiffer](https://github.com/CitiesSkylinesModding/StockModTemplatesDiffer/tree/main/dotnet).
- **Earlier code in this repository.** Version 0.5 is on `codex/simple-cim-economy`;
  the pruned version just before this rewrite is commit `87e7144`. The first
  prototype, with the original design document, is on `claude/cs2-mod-design-plan-wxqpk7`.
