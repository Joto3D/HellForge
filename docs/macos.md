# HellForge on macOS

<!-- diataxis: how-to -->

For players on a Mac with Apple silicon: installing HellForge, playing and what does not work yet. macOS support is
experimental, and the Windows game runs on Obelisk's Linux engine, so expect rough edges. How it works is in
[How HellForge runs on macOS](macos-engine.md).

The launcher, the command-line tool and setup run natively on macOS. The session runner, the local backend and the game
run in Obelisk's Voile runtime. The network block is Voile's offline policy, which refuses every outside connection
of the game and its helpers.

## What you need

- A Mac with Apple silicon (M1 or later). Intel Macs are not supported.
- [Obelisk](https://obelisk.club) installed in `/Applications`, with its Voile runtime downloaded and Steam signed in
  to an account that owns HELLDIVERS 2. HellForge uses Obelisk's Steam host and its Voile runtime; it does not start
  Obelisk itself.
- The supported game build, which is the one on the front page. Setup copies it from Obelisk's Steam library when that
  holds it, or downloads it.
- About 24 GB of free space for HellForge's copy of the game.
- Obelisk's Linux engine with the offline network policy, which HellForge's network block needs. Voile's own engine
  lacks it, so HellForge refuses to start the game on it.
- The macOS package: `HellForge.app` and the `app` folder beside it, from `HellForge-macOS.zip` on the
  [macOS releases](https://github.com/Joto3D/HellForge/releases). `scripts/publish-macos.sh` builds it, together with
  the engine package from the Windows build.

## Install

The quickest way installs the engine and the package, then opens setup:

```bash
git clone https://github.com/Joto3D/hd2-dlss-metalfx && cd hd2-dlss-metalfx
./install.sh
```

It checks every download's SHA-256 and backs up each file it replaces. `./install.sh uninstall` undoes it. Then follow
step 4 below. By hand:

1. Open Obelisk once and let it finish downloading its Voile runtime. Sign in to Steam there.
2. Put `HellForge.app` and the `app` folder where you want HellForge, for example `~/Applications/HellForge`.
3. Open `HellForge.app`. It is signed ad hoc, not by a developer, so the first time use right-click > **Open**, then
   confirm in **System Settings > Privacy & Security**.
4. Follow the setup wizard. It finds Obelisk and its Voile runtime, then prepares HellForge's copy of the game under
   `~/Library/Application Support/HellForge`.

HellForge's own data stays in `~/Library/Application Support/HellForge`. Only [Account sync](#account-sync) writes to Obelisk's folders.

## Play

1. Make sure Obelisk is installed and signed in. You do not need to start the game from Obelisk.
2. Open `HellForge.app` and press **Play**.
3. The first start is slow: Voile sets up its Wine prefix and the game compiles its shaders. Later starts are quicker.
4. To stop, use the launcher's stop button. It ends the whole engine process tree.

Mods work as on [Windows](mods.md). Code mods are built by a native macOS Zig, which the Mods page's **Install mod
tools** fetches once (about 55 MB from ziglang.org, checked against a pinned checksum). Zig cross-compiles them to
Windows.

## Account sync

**Sync Inventory** copies your own HELLDIVERS 2 account into a profile. It needs Obelisk's HELLDIVERS 2 prefix, so start
the game once in Obelisk first.

1. Quit HELLDIVERS 2 in Obelisk, then press **Sync Inventory** in HellForge.
2. When HellForge says so, start HELLDIVERS 2 in Obelisk, sign in and wait for your ship.
3. Quit the game. HellForge then removes what it changed.

While the sync runs, HellForge changes two of Obelisk's files and no others:

- The `etc/hosts` file of Obelisk's Voile runtime gets two marked lines that send `api.live.prod.thehelldiversgame.com`
  to this Mac.
- Obelisk's HELLDIVERS 2 prefix trusts a one-day certificate, in `system.reg`. A backup of that file sits beside it
  until the certificate is removed.

HellForge listens on port 443 of every network interface, because a normal user cannot listen on `127.0.0.1:443` on
macOS. It closes every connection that does not come from this Mac. macOS may ask whether `HellForge.CaptureProxy` may
accept incoming connections; allow it.

Only one sync runs at a time. The marked lines carry the sync's id, so cleaning up one sync never removes another's.
**Cancel sync** stops the capture and removes the lines at once; the certificate leaves once nothing runs in the prefix.
Closing HellForge stops the capture too, and a capture whose HellForge is gone ends itself.

HellForge changes the prefix only while nothing runs in it, and refuses to start while HELLDIVERS 2 runs in Obelisk. If
HellForge is killed mid-sync, its next start removes the lines and the certificate.

This sends the live game's traffic through HellForge, as on Windows and Linux, so Easy Anti-Cheat may object. Super
Credits never come over. [Account sync on Linux](linux-account-sync.md) describes the same method in detail.

## What is not supported yet

| Feature | State on macOS |
|---|---|
| The filesystem sandbox | Not available. Sessions start with a notice. |
| Intel Macs | Not supported. |
| The in-game editor (F8) overlay | Untested on Obelisk's graphics layer. |
| Co-op over Steam relays | Untested. |

## If something fails

- Setup says Obelisk is missing: install it in `/Applications` and open it once so the Voile runtime downloads.
- The session stops at the network check: Voile's offline policy did not apply. Update Obelisk, then try again, and
  report it with the launcher's log.
- Collect the logs as described in [Troubleshooting](troubleshooting.md) and say that you are on macOS.
