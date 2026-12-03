# How HellForge runs on macOS

<!-- diataxis: explanation -->

On a Mac, HellForge's Windows parts run on Obelisk's Linux engine, and `macos/hellforge-macos.sh` starts them the way
Obelisk's own launcher does. This page records the recipe as facts, where each fact comes from, and what is still
unknown. Players read [HellForge on macOS](macos.md) instead.

Obelisk references are to [Zagrios/obelisk](https://github.com/Zagrios/obelisk) at `7cd3c63`, under
`crates/game-runtime/src`. Engine references are to voile-lkd, and the layout is that of Obelisk's Voile runtime
`v26.3.0-26`, which holds the engine in its `linux` folder.

## The parts

| Part | What it does | Where it is |
|---|---|---|
| `fexdarwin-run` | One macOS process per guest process: FEX translates x86-64 to arm64 and LKD serves the Linux system calls | `<voile>/linux/engine/` |
| Guest root | Read-only Debian x86-64 root (`dash`, `curl`, glibc; no `bash`, no `grep`) | `<voile>/linux/root` |
| Wine | voile-wine built for Linux x86-64, bound at `/opt/wine` | `<voile>/linux/wine` |
| `wsd` | Window server: Cocoa windows, Metal presentation, audio | `<voile>/linux/engine/wsd` |
| Render server | Neptune's `virgl_render_server`; its test server owns the socket | `<voile>/linux/graphics/` |
| `obelisk-input` | Gamepads for Wine's input bus | `<voile>/linux/engine/obelisk-input` |
| Neptune DLLs | `d3d11.dll`, `dxgi.dll`, `d3d12.dll`, copied into the prefix | `<voile>/linux/windows/` |
| `steam-hostpid.so` | Gives Valve's steamclient the macOS pid of its process | `<voile>/linux/guest/` |
| Valve's Linux steamclient | `steamclient.so`, loaded by lsteamclient | `<voile>/linux/steam/linux64/` |

Obelisk runs the development runtime `Voile/current` when it holds the engine, and otherwise the newest release in
`Voile/` (`voile.rs:106-117`, `linux_runtime` at `voile.rs:131`). `runtime.json` names the version and the engine's
commits. The contract between the two is in Obelisk's `docs/CONTRACT.md`.

## The engine command line

Obelisk starts the engine from a bash script built into its binary (`wine/linux_engine/launch.sh`, run as
`/bin/bash -c <script> obelisk-linux-engine <runtime> <home> <install> <cwd> ...`, `linux_engine.rs:198-273`). The
recipe is the same for every program, with these facts.

The engine's own environment (`launch.sh:202-203`, `linux_engine.rs:414-444`):

| Variable | Value |
|---|---|
| `FEXDARWIN_LKD` | `1`, the Linux kernel layer |
| `FEXDARWIN_ROOT` | `<voile>/linux/root` |
| `FEXDARWIN_ROOT_RO` | `1` |
| `FEXDARWIN_SUPERVISOR_PID` | The launcher's pid. Every guest process ends within half a second after it is gone |
| `FEXDARWIN_BIND` | `;`-separated `GUEST=HOST[:ro]` |

`FEXDARWIN_BIND` holds `/opt/wine=<voile>/linux/wine:ro`, `/home/user=<home>`, `/opt/game=<install>` and
`/run/obelisk=<sockets>`, plus `/opt/steam=<voile>/linux/steam:ro` and `/opt/obelisk=<voile>/linux/guest:ro` for a Steam
game (`launch.sh:203`, `linux_engine.rs:446-455`, `549-563`). A mount's parent folders must exist in the root (`linux_engine.rs:54-58`).

The command is `fexdarwin-run --cwd <guest dir> --env NAME=VALUE ... /bin/sh -c '<script>' sh <program> <args>`
(`launch.sh:206-208`, option parsing at `main.cpp:344-354`). The script is
`wineserver -p0; wine "$@"; status=$?; wineserver -w; exit $status`: `-p0` ends the server with its last client, and
`-w` waits so the registry is written.

The guest's variables (`linux_engine.rs:371-409`):

| Variable | Value |
|---|---|
| `HOME`, `USER`, `LOGNAME` | `/home/user`, `user`, `user` |
| `PATH` | `/opt/wine/bin:/usr/bin:/bin` |
| `WINEPREFIX`, `WINEARCH` | `/home/user/prefix` (Obelisk), `win64` |
| `WINEDLLOVERRIDES` | `mscoree,mshtml=;winemenubuilder.exe=d;d3d11,dxgi,d3d12=n` |
| `VTEST_SOCKET_NAME`, `NPT_DEBUG` | `/run/obelisk/vtest.sock`, `force_vtest` |
| `LC_ALL`, `TZ` | The player's locale; the Mac's time zone (`launch.sh:45-54`) |

## The prefix

Obelisk's home folder is `Prefixes/<installation>-linux`, and the prefix is its `prefix` folder (`linux_engine.rs:347-355`). The
first launch creates it with `wine wineboot --init; wineserver -w` under a 10 minute `run-with-timeout.sh`
(`linux_engine.rs:414-444`). Here it took 12 seconds in a scratch prefix.

HellForge's prefix root is the guest's home and the prefix is `<root>/pfx`, so `drive_c` is
`/home/user/pfx/drive_c`. A host path inside the prefix maps to `/home/user/...` by replacing the root, which is what
`macos/hellforge-macos.sh` does.

Before each launch Obelisk copies Neptune's three DLLs into `drive_c/windows/system32` and `nptunix.dll` there when it
is missing (`linux_engine.rs:157-196`). A game without them ends once its Direct3D fails to load, with nothing said.

## The helpers

`launch.sh` starts three helpers before the game and stops them with it (`launch.sh:75-93`, `167-200`):

1. `wsd --dir <sockets>`, copied into an application bundle first so macOS names the game in the menu bar. It creates
   `wsd.sock`.
2. `virgl_test_server --no-virgl --no-fork --socket-path <sockets>/vtest.sock`, with `RENDER_SERVER_EXEC_PATH` naming
   the render server copied into a helper bundle inside wsd's. DXMT is arm64. D3DMetal is an Intel binary that needs
   Rosetta, and takes `NPT_BACKEND=d3dmetal` and the library paths (`launch.sh:168-190`).
3. `obelisk-input --dir <sockets>`, which creates `input.sock`, when the runtime carries it.

The sockets folder is `$TMPDIR/obelisk-engine-<pid>`, mode 700, entered with `cd` so the socket paths stay inside
`sun_path` (`launch.sh:67-71`). The script waits up to 5 seconds for the three sockets. Nothing is reused: every
launch starts its own. The helpers end within a second of `SIGTERM`.

Obelisk gives HELLDIVERS 2 the D3DMetal backend (`profiles.json`, HELLDIVERS 2). Its note says DXMT has no Direct3D 12.

## How the game reaches Steam

The game does not talk to Steam's client. It talks to Obelisk's Steam host over loopback TCP, and the host holds the
account's Steam session.

1. Obelisk starts `obelisk-steam-host supervise`, the supervisor (`obelisk-steam-host.rs:17,84`). The supervisor reads
   a request with the account's credentials (`steam/launch.rs:104-106`) and starts the host.
2. The host is `obelisk-steam-host engine <steamclient.dylib> <appid> <service> -nofriendsui`, run under
   `/usr/bin/sandbox-exec` with a generated profile, an empty environment, and a private home
   (`steam/host/process.rs:49-67`, `steam/host/files.rs:145-175`).
3. Two ports are chosen first: Obelisk binds two `127.0.0.1:0` listeners, reads their ports and drops them
   (`steam/host/files.rs:107-131`). They become `Steam3Master` and `SteamClientService`, as `127.0.0.1:<port>`.
4. The credentials go to the host's stdin: the 64-bit Steam id, two lengths, the refresh token and the account name
   (`protocol.rs:32-41`). The host answers with `Authenticated`, then `Ready` once it owns the app and holds a ticket,
   within 190 seconds (`steam/host.rs:167-179`, `209-240`; `protocol.rs:9-14`).
5. The game gets `SteamAppId`, `SteamGameId`, `SteamOS=1`, `Steam3Master` and `SteamClientService`
   (`steam/launch.rs:242-262`; `steam/windows.rs:16-22`). The Linux engine's launcher hands exactly these five to the
   guest with `--pass` (`linux_engine.rs:257-260`).
6. A Windows game starts behind `C:\windows\system32\steam.exe` (`steam/windows.rs:9`). Its steam_api loads Valve's
   `steamclient64.dll` from the prefix. Voile's ntdll sends the DLL's exports to lsteamclient, which loads the Linux
   `steamclient.so` through `~/.steam/sdk64` (`linux_engine.rs:519-540`; `CONTRACT.md`, "The Steam bridge").
7. Valve's steamclient drops a client whose pid is not a live macOS process. `steam-hostpid.so` is preloaded in every
   guest process, and gives the macOS pid back for `getpid()` to steamclient alone (`linux_engine.rs:549-563`).

The discovery adapter (`libobelisk_steam_discovery_adapter.dylib`, `OBELISK_PRIVATE_STEAM_DISCOVERY`,
`DYLD_INSERT_LIBRARIES`) serves Mac-native games. The Linux engine's launcher unsets `DYLD_INSERT_LIBRARIES`
(`launch.sh:25`) and passes none of them to the guest, so it takes no part.

The host keeps files in its own run folder under `~/Library/Caches/com.zagrios.obelisk/SteamRuntime`, from a pinned Valve
payload that Obelisk downloads (`package.rs`). The host and the Obelisk binary live in
`/Applications/Obelisk.app/Contents/Helpers/SteamNative`.

### Can a program outside Obelisk start the host?

Not by itself, with what is known. The host needs the account's refresh token on its stdin. Obelisk keeps it in the
macOS Keychain (`obelisk-bridge/src/steam.rs`), and HellForge must not read it. Obelisk also records the game's pid with
the host through its own session protocol (`steam/host.rs:531-541`).

Two things remain possible and neither is verified. Obelisk, or a person using Obelisk, starts a Steam launch whose
game is HELLDIVERS 2's own, and HellForge connects to the ports it publishes. Or Zagrios adds a launch interface.
[The port plan](../../../docs/hellforge-macos-port.md) names both.

## The network block

The policy is the engine's, read from `FEXDARWIN_NET_POLICY=loopback-only` and, for co-op,
`FEXDARWIN_NET_ALLOW_UDP=<file>` (`lkd/src/net/netpolicy.h`). It sits in host memory, so every guest process inherits it,
and the guest cannot clear it. `connect` and unconnected sends to a non-loopback address then fail with `EACCES`,
which Wine reports as `WSAEACCES` (10013).

`fexdarwin-run` also reads `fexdarwin.env` next to itself, which sets host variables only when they are not set already
(`main.cpp:101-125`). A policy the wrapper sets cannot be undone from that file.

An engine that does not know the variable ignores it. The installed `v26.3.0-26` engine is one: its binary does not
hold the string, and a guest `connect` to `192.0.2.1:443` times out instead of failing. The wrapper therefore checks the
binary and then connects from inside the guest, before it starts anything else.

## What `macos/hellforge-macos.sh` does

| Step | Source of the recipe |
|---|---|
| Resolves the runtime, refuses an incomplete one | `voile.rs:106-141`, `linux_engine.rs:157-170` |
| Sets the policy, checks the engine, probes from inside the guest, and refuses if any outside target is not denied | The network block above |
| Maps `<root>` to `/home/user` and the program to its guest path | `linux_engine.rs:446-455` |
| Binds the installation's `app/` folder read-only, because the host runs the wrapper and the CLI from it | HellForge's own |
| Refuses when a wineserver of the prefix already runs: it may have no policy | HellForge's own |
| Builds the source mods natively (`app/cli-macos/HellForge.Cli build-source-mods`) before a session starts | `linux/hellforge-linux.sh` |
| Creates the prefix when missing | `linux_engine.rs:414-444` |
| Copies Neptune's DLLs into `system32` | `linux_engine.rs:157-196` |
| Starts and stops `wsd`, the render server and `obelisk-input` | `launch.sh:128-200` |
| Runs `fexdarwin-run` with the supervisor pid and the program's exit code | `launch.sh:202-212` |
| Binds Valve's steamclient and passes the Steam variables, when `HELLFORGE_MAC_STEAM=1` | `linux_engine.rs:519-540`, `549-563` |

The helpers start only for the session runner, the launcher and the game, so a probe or the backend alone shows no
Dock icon. `HELLFORGE_MAC_HELPERS=1` or `0` overrides it. `macos/hf-voile-selftest.sh` checks `wine cmd.exe /c ver` and the
guest's network in a scratch prefix.

## Account sync

Sync Inventory runs the same unprivileged proxy as on [Linux](linux-account-sync.md), built as `app/capture-macos`. The
live game runs in Obelisk, so the two system changes go into Obelisk's files (`MacCapture`):

| Change | Where | Why there |
|---|---|---|
| The two marked hosts lines | `<voile>/linux/root/etc/hosts`, for the runtime `MacPlatform.VoileRoot()` names | The guest's resolver reads the engine's Debian root, not macOS's `/etc/hosts`. |
| The proxy's one-day CA | `system.reg` of `Prefixes/steam-553850-windows-linux/prefix` in Obelisk's data folder | Wine loads the Root store from it. |

- Both files belong to the player, so no helper or password is needed. Each write goes to a temporary file in the same
  folder and is renamed over the original, with its mode kept.
- Wine reads `system.reg` when its wineserver starts and rewrites it when that exits. HellForge changes it only when no
  `fexdarwin-run` or Wine process names the prefix, and backs it up first.
- A normal user cannot bind `127.0.0.1:443` on macOS but can bind `0.0.0.0:443`. The proxy listens there with no relay,
  and closes before any TLS every connection that is not from `127.0.0.0/8` or `::1`.
- The snapshot seal uses the Linux scheme with the Mac's hardware UUID as machine id. The launcher passes it to the
  guest in `HELLFORGE_MACHINE_ID`, because the Voile root has no `/etc/machine-id`.
- HellForge does not start Obelisk's game. It brings Obelisk forward with `open -b com.zagrios.obelisk`.

## What is known to work, and what is not

Checked on `v26.3.0-26` with an engine built from voile-lkd's current source:

- `wine cmd.exe /c ver` runs from a prefix HellForge owns, and prints the Windows version.
- With the policy, `connect` to `192.0.2.1:443`, `1.1.1.1:443`, `8.8.8.8:443` and `[2606:4700:4700::1111]:443` is denied,
  and `127.0.0.1:9` is refused as usual.
- The wrapper passes `HELLFORGE_MAC=1` and other `HELLFORGE_*` variables to the program and returns its exit code.
- The dxmt helpers start, show their three sockets in the guest at `/run/obelisk`, and end with the wrapper.

## Unknown

- Whether a program outside Obelisk can get a Steam host: see above. Nothing here started the host, Steam or Obelisk.
- Where the prefix's `ActiveProcess` registry keys for steam_api come from (Obelisk's furnish step,
  `steam/windows.rs:76-88`, only copies the DLLs).
- Whether `HellForge.Session.exe` reaches the game's memory through `ReadProcessMemory` and `WriteProcessMemory` on LKD.
- Whether the in-game overlay's own Direct3D 12 device works on Neptune.
- Whether D3DMetal's Rosetta warm-up, which Obelisk does through its Intel helper (`linux_engine.rs:464-510`), is needed
  for HellForge. The wrapper only runs the render server's `--obelisk-translate`.
- Whether the render server and `wsd` start with no screen, for a session started over SSH.
- How the launcher stops a session: killing the wrapper ends the guest within half a second, but a killed wrapper
  leaves the helpers.
- Whether the wrapper's guest probe, which runs in an engine process of its own, proves the policy for the session's
  processes. They share the binary and the environment.
