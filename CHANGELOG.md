# Changelog

Notable changes to this repository, newest first. All SDK repositories share one version
number per release; see [Compatibility](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/guides/compatibility.md).

## 0.1.0-beta.1

*Oxygen Not Included: now with actual reasons for the oxygen to be not included.*

First public release.

- **Kanim Studio + Kanim2.** The studio ships inside the `OniLiveDev` host mod alongside hot reload: project and symbol
  creation, painting, atlas pages, reference images, a property-track timeline and dope sheet,
  Generate pulse, Generate fill meter (a level part becomes the meter bank a storage
  building fills), GIF export, undo and themes. Open it from the main menu or under Resume
  in the pause menu. Create or override buildings, view their game code, edit a copy of it
  that the studio compiles into the building's own assembly, and export to a separate mod using the framework's Kanim2 and studio runtime.
  A copied building's fill meter glides to each new level instead of snapping.
- `oni-dev`, a .NET command-line tool: watches a mod project, builds it, checks the change
  against the DLL the game booted with, and stages a renamed copy for loading.
- `OniLiveDev`, a development-only mod that runs inside the game, loads the staged copy and
  swaps the mod's Harmony patches, on the main thread, about a second after the save.
- Binds 127.0.0.1 (or the WSL adapter when present) only, with a per-session token.
- Install through [oni-dev-environment](https://github.com/Salacious-Oni-Dev/oni-dev-environment)'s
  `LIVEDEV.md`.
