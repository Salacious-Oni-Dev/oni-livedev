# oni-livedev: Kanim Studio and LiveDev hot reload for Oxygen Not Included mods

*Oxygen Not Included: now with actual reasons for the oxygen to be not included.*

**Kanim Studio** ships inside the `OniLiveDev` host mod alongside hot reload. Open it from
the **Kanim Studio** button on the main menu or under **Resume** in the pause menu.
Create projects and symbols, paint with brushes, manage atlas pages and reference images,
edit a property-track timeline and dope sheet, generate pulse animations, and export GIFs.
The studio includes undo and themes, building creation and overrides, a view of the base
building's game code, an editable copy of that code that the studio compiles into the
building's own assembly, and export to a separate mod. Kanim2 stores animations as YAML or JSON plus PNGs;
the framework supplies conversion and the runtime for exported studio buildings.

Edit a mod's `.cs`, save, and about a second later the change is live in a running Oxygen Not
Included. There is no restart and no save reload. A failed compile never replaces the version that
is running, and a change LiveDev cannot apply safely is refused with the running version kept.

LiveDev is a developer tool. It is a prototype (Mode A), it runs only on a development install, and
it changes nothing in the game's own files.

## Beta 1 (current release)

First public release (`0.1.0-beta.1`), for development installs targeting U60, build 764025,
Spaced Out.

[Changelog](CHANGELOG.md) ·
[Release notes](https://github.com/Salacious-Oni-Dev/oni-livedev/releases/tag/v0.1.0-beta.1)

## The two parts

| Path | What | Runs where |
|---|---|---|
| `host/` | **OniLiveDev**, a dev-only mod. It listens on port 9790 on the WSL adapter's address, or on 127.0.0.1 when there is none (see Security below), checks a per-session token on every request, and swaps a mod's Harmony patches to a new copy on Unity's main thread | inside ONI (net48, Mono) |
| `cli/` | **oni-dev**: watch, build, guard, rename and pin (Mono.Cecil), stage, and ask the host to apply | WSL (.NET 9) |
| `testmod/` | **LiveDevTest**: one postfix on `Game.Update`, one helper, one pinned component. The fixture for the offline self-test | inside ONI |

LiveDev touches no other mod and adds nothing to the game's simulation.

## Install

Setup is part of the SDK's development environment: see `LIVEDEV.md` in
[oni-dev-environment](https://github.com/Salacious-Oni-Dev/oni-dev-environment). In short:

1. Clone this repository, and install the .NET 9 SDK in WSL.
2. Build the CLI (`dotnet build cli/oni-dev.csproj`) and the host mod (`dotnet build host/OniLiveDev.csproj`).
   The host and the test mod reference the game's own assemblies: copy them from the game's
   `OxygenNotIncluded_Data/Managed` folder into `../lib` beside this checkout, or pass
   `-p:ModLibDir=<that folder>/`. They are read at build time and never redistributed.
3. Copy the host mod into the game's `mods/dev` folder and enable it.
4. Tell `oni-dev` where the game is. It has no built-in paths:
   - `--mods DIR` or `ONI_LIVEDEV_MODS`: the KMod `dev` mods folder the game loads from;
   - `--lib DIR` or `ONI_LIVEDEV_LIB`: the folder with the game's `Assembly-CSharp.dll` and `0Harmony.dll`;
   - or `ONI_GAME_ROOT`, the game install, which gives both
     (`DevData/OxygenNotIncluded/mods/dev` and `OxygenNotIncluded_Data/Managed`).

The developer loop, the commands and the measured latency are in [docs/WORKFLOW.md](docs/WORKFLOW.md).

## How a reload works

```text
save .cs ─▶ oni-dev: dotnet build -c Debug -p:OniLiveDev=true      (fails? print CSxxxx, stop: old code stays)
          ─▶ guard vs the BOOT DLL                                  (pinned-type change? REFUSED: restart)
          ─▶ rename to <Name>-ld<N>, retarget pinned types to boot, (unresolvable ref? REFUSED)
             delete their copies, verify every boot reference
          ─▶ stage into mods/dev/OniLiveDev/staging/<staticID>/
          ─▶ GET http://<host addr>:9790/livedev/reload?...     (header X-LiveDev-Token from the token file)
host (main thread): MVID check ─▶ Assembly.Load(bytes) ─▶ UnpatchAll(staticID) + PatchAll(copy)
          (throws? re-apply previous: ROLLED_BACK) ─▶ migrate statics ─▶ refresh KMod books ─▶ LIVEDEV-VERDICT
```

- **Pinned types** are components (anything derived from `UnityEngine.Object`), state machines,
  serializable types, prefab/config types and the `UserMod2` subclass, plus their nested and
  field-closure types. A reloaded copy uses the boot assembly's versions of these. So
  `GetComponent<MyComp>()` still finds the live objects, and saves keep binding to the boot types.
- **What reloads (Mode A):** Harmony patch bodies, adding, removing and retargeting patches, static
  helpers, new methods and new non-pinned types. Statics are carried over by name and type.
- **What is refused:** anything about a pinned type changing, including a method body. The message
  ends with "restart ONI to apply. Previous version remains active."

## Limits

- The body of `Update()`, `Sim200ms()` and similar methods on a live component cannot reload in
  Mode A; such a change is refused. Redirecting those (Mode B) is planned, not shipped.
- `GameStateMachine` graphs and their lambdas, prefabs, building configs, Db, strings, element
  registration and `OnLoad` / `OnAllModsLoaded` changes need a restart.
- Mono cannot unload an assembly, so every applied reload keeps one more copy in memory. The CLI
  reports "N copies loaded since ONI started"; restart ONI now and then on long sessions.
- The CLI runs in WSL. Running `oni-dev` natively on Windows has not been tested.

## Security model

The endpoint loads code into the game, so it is never open to the network:

- The host binds the Windows-side IPv4 address of the `vEthernet (WSL...)` adapter when one exists
  (WSL NAT mode). With no such adapter (WSL mirrored networking) it binds `127.0.0.1` only. It never
  binds `0.0.0.0` or a LAN address. If it cannot read the adapter, it logs `LIVEDEV-HOST NOT LISTENING`
  and serves nothing. The `LIVEDEV-HOST up` line in `mods/dev/OniLiveDev/livedev.log` names the address.
- Each game start writes a new 32-byte random token to `mods/dev/OniLiveDev/token`. The CLI sends it
  in the `X-LiveDev-Token` header, never in a URL. A request without it, or with the wrong one, gets
  403 and a log line that never contains the token.
- If Windows Firewall shows a prompt, the person at the machine answers it. Nothing here creates or changes
  firewall rules.

## Offline test

`oni-dev selftest testmod/` builds the test mod once per `LIVEDEV_VARIANT_*` fixture. It checks
the guard (determinism, BODY, NEWPATCH, FIELD, PROBEBODY, NEWPINNED) and the rewriter (rename, pins
deleted, `typeof(LiveDevProbe)` bound to the boot assembly, every boot reference resolvable). It
needs no running game.

## Credits

- **Harmony** (MIT, Andreas Pardeike): the game's own bundled 0Harmony 2.4.2. It is referenced, not shipped.
- **Mono.Cecil** (MIT, Jb Evain): a NuGet dependency of the CLI only. Nothing of it runs inside ONI.
  Its license notice goes with any binary distribution of the CLI.
- **Ideas and patterns, no code copied:**
  - Fast Script Reload (MIT, handzlikchris): the old→new method redirect idea, planned for Mode B.
  - BepInEx ScriptEngine (LGPL-3.0): the rename-and-load pattern, a renamed copy loaded from bytes.
  - unity-cli-loop (MIT, hatayama): the CLI → in-process server → JSON shape for AI agents.

Oxygen Not Included is developed and published by Klei Entertainment. This project is not
affiliated with or endorsed by Klei.
How this project follows Klei's modding guidelines, rule by rule: [COMPLIANCE](https://github.com/Salacious-Oni-Dev/oni-sdk-docs/blob/main/COMPLIANCE.md).

Development of this project uses AI coding assistants. All changes are reviewed and released
by the maintainer.

## License

MIT.
