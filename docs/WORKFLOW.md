# LiveDev developer workflow (Mode A prototype)

Edit a mod's C#, save, and about a second later the change runs in a live Oxygen Not Included. You
don't restart or reload a save. A change LiveDev can't apply safely is refused, and the version that
is already running stays active.

Every number and behaviour marked VERIFIED below was measured over 17 reloads on a live game
on the reference dev machine, in one scripted demo run that passed 41 checks with 0 failures. The run used the test
mod LiveDevTest on Unity 6000.3.5f2 (Mono) with ONI's own 0Harmony 2.4.2. Anything that run didn't
exercise is marked UNVERIFIED.

## 1. One-time setup

1. **Opt the mod in.** Import this repo's `Directory.Build.props` `OniLiveDev` block, or copy it into
   the mod. The block applies only when the build passes `-p:OniLiveDev=true`. It defines
   `ONI_LIVE_DEV` and sets `Optimize=false` and `Deterministic=true`. A normal build is unchanged and
   ships nothing LiveDev-related.
2. **The mod needs `mod.yaml` with a `staticID`.** LiveDev keys the mod's Harmony patches on that ID.
3. **`OnLoad` hook.** If the mod's `UserMod2` overrides `OnLoad`, add
   `static void OnLiveReload(Harmony h)` to a plain static class. It must apply the patches and
   nothing else: no registrations, no Db, no strings. A reload runs it in place of `OnLoad`.
4. **Build the boot DLL** with `oni-dev build <mod-dir>`. This is the DLL you deploy as the mod. The
   command prints its md5. Every later reload is checked against this exact file, so deploy what
   `oni-dev build` made, not a normal Release build.
5. **Copy the host mod into mods/dev and enable it**, with your mod; see LIVEDEV.md in
   [oni-dev-environment](https://github.com/Salacious-Oni-Dev/oni-dev-environment). Then start ONI.
   The host's line in `mods/dev/OniLiveDev/livedev.log` reads `LIVEDEV-HOST up` and names the
   address it bound. The measured run bound `127.0.0.1:9790` (mode=loopback) (VERIFIED).

The CLI needs the .NET 9 SDK in WSL
(`export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH`).

## 2. The loop

```text
oni-dev watch <mod-dir>          # leave running; edit and save any .cs under the mod
```

Each save prints one block:

```text
Compiling...
Compilation successful (0.8 s)
Applying: 1 changed, 0 added, 0 removed method(s); 1 pinned type(s) bound to the boot assembly
Hot reload successful (LiveDevTest-ld2: 1 patch(es) live, 2 static(s) carried,
  host apply 45.4 ms, save→active 1.14 s, 2 copies loaded since ONI started)
```

(From the measured run, VERIFIED.)

The other commands:

| Command | What it does |
|---|---|
| `oni-dev reload <mod-dir>` | Does one reload now and doesn't watch. |
| `oni-dev check <mod-dir>` | Builds and runs the guard against the boot DLL. It touches neither staging nor the game, so it answers "would this reload?" with ONI closed. |
| `oni-dev status` | Shows the host's state. |
| `oni-dev patches [--mod ID]` | Lists the Harmony patches that are live now. |
| `oni-dev assemblies` | Lists the copies loaded since ONI started. |
| `oni-dev errors [--since N]` | Shows exceptions the host captured after a reload. |
| `oni-dev selftest <mod-dir>` | Offline: checks the guard and the rewriter against the test-mod fixtures. Needs no game. |

Options:
- `--json` prints one JSON object per line: `compiling`, `compiled`, `applying`, `applied`, `compile_failed`, `error`, `kept`, `refused` and `refusal`. This is the interface for an AI agent driving the loop.
- `--quiet` drops the per-method lines.
- `--host IP` and `--port N` (default 9790) point the CLI at the host.
- `--mods DIR` and `--lib DIR` set the KMod dev mods folder and the folder of the game's assemblies
  (or `ONI_LIVEDEV_MODS` and `ONI_LIVEDEV_LIB`; `ONI_GAME_ROOT`, the game install, gives both). There are
  no built-in defaults: without one of these the CLI stops and says which is missing.

Every attempt appends one line to `<mod>/bin/livedev/latency.jsonl`.

## 3. What happens on a save

1. **Build:** `dotnet build -c Debug -p:OniLiveDev=true`. A compile error prints the `CSxxxx` lines
   and then `Previous version remains active.` Nothing reaches the game.
2. **Guard:** compares the new DLL with the **boot** DLL. If anything about a pinned type changed,
   the result is `Reload REFUSED: restart ONI to apply. Previous version remains active.` and one
   `refusal` line per reason. Pinned types are components, state machines, serializable types,
   prefab/config types, the `UserMod2` subclass, and their nested and field-closure types.
3. **Rewrite:** Mono.Cecil renames the assembly to `<Name>-ld<N>`. References to pinned types are
   redirected to the boot assembly, the copy's own definitions of those types are deleted, and every
   boot reference is checked to resolve.
4. **Stage and apply:** the CLI writes the copy to `mods/dev/OniLiveDev/staging/<staticID>/` and
   sends the host a GET request carrying the session token in the `X-LiveDev-Token` header. On
   Unity's main thread, the host then:
   - checks the copy's MVID;
   - runs `Assembly.Load(bytes)`;
   - runs `UnpatchAll(staticID)`, then `PatchAll(copy)`;
   - migrates statics by name and type;
   - refreshes KMod's books.

   If `PatchAll` throws, the host re-applies the previous copy and reports `ROLLED_BACK`.

## 4. Measured latency (VERIFIED, measured on the reference dev machine)

There were 19 reload attempts: 17 applied, 1 failed to compile on purpose, and 1 was refused on
purpose. Times are in milliseconds, with n=17 for the applied rows.

| Stage | Median | Min | Max |
|---|---:|---:|---:|
| `dotnet build` | 834 | 788 | 1432 |
| guard | 67 | 63 | 75 |
| rewrite (Cecil) | 61 | 56 | 67 |
| stage | 14 | 12 | 16 |
| host round trip | 99 | 85 | 532 |
| host apply (main thread) | 46 | 43 | 484 |
| **save → change running** | **1139** | **1086** | **1732** |

- **The build is about 73% of the loop.** The max build (1432 ms) is the first reload of the session, a cold
  `dotnet build`. Every reload after it built in 788–854 ms.
- **Apply spikes.** Three host applies took 277–484 ms; the other 14 took 43–55 ms. The cause
  is UNVERIFIED. A GC or a long game frame landing on the main-thread apply is a guess and has not
  been measured.
- **Watch mode.** The one save under `oni-dev watch` measured 1587 ms including the watcher's
  debounce. Some of that is the 277 ms apply spike above.
- **Where to cut next.** In-process Roslyn could replace the external build. The design estimate is a 0.3–0.5 s build, but
  the external `dotnet build` stays because it compiles with exactly the SDK and references the mod
  ships with. Nothing else in the pipeline is above 100 ms at the median.

## 5. What reloads and what doesn't

These results are from the measured run:

| Change | Result | What showed it |
|---|---|---|
| Body of a static helper | APPLIED | the marker changed from v1 to the new value |
| Body of a Harmony postfix | APPLIED | the postfix's output changed |
| Add a patch, then remove it | APPLIED both | `patches` before and after each |
| An unchanged rebuild | APPLIED (a no-op reload) | the reload report |
| Static field values | carried over | the `calls` counter kept climbing across copies (24 → 208 → 1432) |
| A compile error | NOT applied; the old version stays active | the `CS1525` lines, and the old marker still running |
| A component's field type or method body | REFUSED; the old version stays active | `LiveDevProbe.probeValue` int→float and the `Doubled` body |
| A changed one-line helper called from a changed caller | APPLIED (`compute` went from 42 to 43) | the probe's value |
| 10 reloads in a row | APPLIED; copies loaded went from 6 to 16 | the `assemblies` count |
| Save under `watch` | APPLIED | the watcher's output |

These limits come from the design and **cannot work in Mode A**:
- the body of `Update()`, `Sim200ms()` and similar methods on a live **component**. These are
  refused. They need Mode B, which is planned;
- `GameStateMachine` graphs and their lambdas. Restart ONI for these;
- prefabs, building configs, Db, strings and element registration (refused);
- `OnLoad` and `OnAllModsLoaded` changes (refused);
- OniFramework, the SimDLL and other mods, which are out of scope.

These are still **UNVERIFIED**:
- **Inlining across the boot/copy boundary.** The measured run replaced both the caller and the helper, so a
  stale inline into a caller that was not replaced was never exercised. The test mod has no such
  caller.
- **Running coroutines and iterators.** By design they finish on the old code, but no run has
  exercised this.

## 6. Cost of a long session

Mono cannot unload an assembly, so every applied reload loads one more copy and keeps it. The CLI
prints the count as "N copies loaded since ONI started".

The measured run took the cost of 10 reloads (INDICATIVE: one run, and no forced collection):
- each copy DLL was 5120 bytes;
- working set grew 0.1 MiB;
- private bytes fell 2.0 MiB, because GC noise is larger than the effect.

A real mod's copy is as large as its DLL. On a long session, restart ONI now and then.

## 7. Security model

The endpoint loads code into the game, so:

- **Bind address.** The host binds the `vEthernet (WSL)` adapter's Windows address when that adapter
  exists (WSL NAT mode). Otherwise it binds `127.0.0.1` only (WSL mirrored mode, the setting of the
  measured machine). It never binds `0.0.0.0` or a LAN address. If it can't read the adapter, it logs
  `LIVEDEV-HOST NOT LISTENING` and serves nothing.
- **CLI target.** The CLI picks its target from `wslinfo --networking-mode`. `--host` or
  `ONI_LIVEDEV_HOST` overrides it.
- **Session token.** Every ONI start writes a new 32-byte random token to
  `mods/dev/OniLiveDev/token`. The CLI sends it in a header, never in a URL. The host compares it in
  constant time. A missing or wrong token gets **403** and one log line that never contains the
  token.
- **Firewall.** If Windows Firewall shows a prompt, the person at the machine answers it. Nothing here
  scripts netsh or firewall rules.

The measured run VERIFIED that:
- only `127.0.0.1:9790` was listening;
- a request with no token and a request with a wrong token each got 403 and a log line;
- the token appeared in no log or output file.

## 8. Troubleshooting

| Symptom | Meaning |
|---|---|
| `no session token at …/OniLiveDev/token` | ONI isn't running with OniLiveDev, or the host never started listening. Check `livedev.log` for `LIVEDEV-HOST`. |
| `cannot reach the OniLiveDev host at …` | The CLI and the host disagree on the address. The message names the WSL mode. Compare it with the `LIVEDEV-HOST up` line, or pass `--host`. |
| `the host refused the session token (403)` | The token file came from another ONI session. Restart ONI with OniLiveDev to rewrite it. |
| `Reload REFUSED: restart ONI to apply` | A pinned type changed. The `refusal` lines name the field or method and the rule. |
| Every reload refused after a redeploy | The boot DLL in the game isn't the one `oni-dev build` made. Rebuild with `oni-dev build` and redeploy. |

## 9. Not yet done

- **Mode B** would let the body of a method on a live component reload. It would redirect the boot
  method with a Harmony transpiler, because 0Harmony 2.4.2 keeps MonoMod's detour types internal.
  It is planned, not shipped.
- **Access-check demo item.** It needs a test-mod change and a new live run.
