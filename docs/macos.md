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
- The macOS package: `HellForge.app` and the `app` folder beside it, built by `scripts/publish-macos.sh` together with
  the engine package from the Windows build. The Windows parts of the package are the same files as on Windows and
  Linux.

## Install

1. Open Obelisk once and let it finish downloading its Voile runtime. Sign in to Steam there.
2. Put `HellForge.app` and the `app` folder where you want HellForge, for example `~/Applications/HellForge`.
3. Open `HellForge.app`. It is signed ad hoc, not by a developer, so the first time use right-click > **Open**, then
   confirm in **System Settings > Privacy & Security**.
4. Follow the setup wizard. It finds Obelisk and its Voile runtime, then prepares HellForge's copy of the game under
   `~/Library/Application Support/HellForge`.

HellForge's own data stays in `~/Library/Application Support/HellForge`. It does not write to Obelisk's folders.

## Play

1. Make sure Obelisk is installed and signed in. You do not need to start the game from Obelisk.
2. Open `HellForge.app` and press **Play**.
3. The first start is slow: Voile sets up its Wine prefix and the game compiles its shaders. Later starts are quicker.
4. To stop, use the launcher's stop button. It ends the whole engine process tree.

Mods work as on [Windows](mods.md). Code mods are built by a native macOS Zig, which the Mods page's **Install mod
tools** fetches once (about 55 MB from ziglang.org, checked against a pinned checksum). Zig cross-compiles them to
Windows.

## What is not supported yet

| Feature | State on macOS |
|---|---|
| Inventory sync from the live game | Not available. Use a fresh or template profile. |
| The filesystem sandbox | Not available. Sessions start with a notice. |
| Intel Macs | Not supported. |
| The in-game editor (F8) overlay | Untested on Obelisk's graphics layer. |
| Co-op over Steam relays | Untested. |

## If something fails

- Setup says Obelisk is missing: install it in `/Applications` and open it once so the Voile runtime downloads.
- The session stops at the network check: Voile's offline policy did not apply. Update Obelisk, then try again, and
  report it with the launcher's log.
- Collect the logs as described in [Troubleshooting](troubleshooting.md) and say that you are on macOS.
