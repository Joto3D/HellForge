#!/bin/bash
# Runs a Windows program of HellForge's installation on Obelisk's Linux engine (Voile's voile-lkd: voile-wine under FEX,
# Linux system calls served on macOS), with no way out to the internet: docs/macos-engine.md. Started by the native
# launcher (SessionRunner), never by hand: the contract is MacPlatform.cs in HellForge.Core.
#   hellforge-macos.sh <Windows program, as a host path inside the prefix> [program arguments...]
# Environment:
#   HELLFORGE_MAC_PREFIX    the prefix root; the Wine prefix is <root>/pfx and the guest's home is <root>
#   HELLFORGE_MAC_INSTALL   the installation root, inside the prefix's drive_c (logs go to its logs folder)
#   HELLFORGE_VOILE         the Voile runtime folder (default: Obelisk's Voile/current, else its newest release)
#   HELLFORGE_NET_POLICY    offline (default) or coop (UDP to the relays in HELLFORGE_RELAY_FILE only)
#   HELLFORGE_WRAPPER_LOG   1: everything goes to <install>/logs/wrapper-macos.log
#   HELLFORGE_MAC_GRAPHICS  d3dmetal (default, what Obelisk uses for HELLDIVERS 2) or dxmt
#   HELLFORGE_MAC_HELPERS   1 or 0: the window server, render server and input service (default: 1 for the session
#                           runner, the launcher and the game, 0 for anything else)
#   HELLFORGE_MAC_STEAM     1: binds Valve's Linux steamclient, and passes the Steam variables of Obelisk's host
#                           (the session runner and the ownership probe set it; the host comes from `HellForge.Cli steam-host`)
#   HELLFORGE_MAC_PASS      more variable names to hand to the program (every HELLFORGE_* variable goes already)
# It refuses to start unless the engine proves, from inside the guest, that every connection outside this Mac's
# loopback fails with EACCES, and unless no wineserver of the prefix is running already; the program's exit code is this
# script's. The installation's app/ folder (this script, the launcher) is bound read-only into the guest, because the
# host runs it natively on the next start.
set -u
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$here/hf-voile.sh"

# The native launcher has no terminal to show this script's output; an external launcher needs it on its own.
install=${HELLFORGE_MAC_INSTALL:-}
if [ "${HELLFORGE_WRAPPER_LOG:-}" = 1 ] && [ -n "$install" ] && [ -d "$install" ]; then
  mkdir -p "$install/logs" && : > "$install/logs/wrapper-macos.log" && exec >> "$install/logs/wrapper-macos.log" 2>&1
fi

# A refusal is also written where the launcher can read it; a stale one is removed first.
refusal=
[ -n "$install" ] && [ -d "$install" ] && refusal="$install/logs/macos-refusal.txt" && rm -f "$refusal"
refuse() {
  echo "hellforge-macos: $*" >&2
  [ -n "$refusal" ] && mkdir -p "$(dirname "$refusal")" && printf '%s\n' "$*" > "$refusal"
  exit 1
}

[ "$(uname -s)" = Darwin ] && [ "$(uname -m)" = arm64 ] || refuse "HellForge on macOS needs an Apple silicon Mac."
[ $# -ge 1 ] || refuse "Usage: hellforge-macos.sh <Windows program> [arguments...]"
root=${HELLFORGE_MAC_PREFIX:-}
[ -n "$root" ] && [ -d "$root" ] || refuse "HELLFORGE_MAC_PREFIX is not a folder: '$root'."
root="$(cd "$root" && pwd -P)"
HF_VOILE=$(hf_voile_root)
[ -n "$HF_VOILE" ] || refuse "No Voile runtime with the Linux engine was found. Install Obelisk and start it once."
hf_runtime_check "$HF_VOILE" || refuse "The Voile runtime $HF_VOILE is incomplete."
case "$root$HF_VOILE" in *';'*) refuse "A folder name holds ';', which the engine's bind list cannot carry." ;; esac

# The traps come before the first engine process: the prefix is created and the policy proved under them, and a signal
# there must not leave a wineserver behind. A trap only runs once the foreground command ends, so those steps are run
# in the background and waited for (hf_interruptible); every engine process also ends with this script (supervisor).
export FEXDARWIN_SUPERVISOR_PID=$$
game=
pending=
probe_out=
finish() {
  trap '' TERM INT HUP
  [ -n "$probe_out" ] && rm -f "$probe_out"
  [ -n "$game" ] && kill -TERM "$game" 2>/dev/null
  if [ -n "$pending" ]; then pkill -TERM -P "$pending" 2>/dev/null; kill -TERM "$pending" 2>/dev/null; fi
  hf_helpers_stop
}
trap 'finish; trap - EXIT; exit 143' TERM INT HUP
trap finish EXIT
hf_interruptible() {
  local status
  "$@" &
  pending=$!
  wait "$pending"
  status=$?
  pending=
  return $status
}

# The program, as the guest sees it: the prefix root is its home. Anything outside the prefix is not visible there. A bare
# name (wineboot, which setup uses to make the prefix) is run through Wine as it is.
program=$1
shift
if [ -f "$program" ]; then
  program="$(cd "$(dirname "$program")" && pwd -P)/$(basename "$program")"
  case "$program" in
    "$root"/*) guest_program="$HF_GUEST_HOME/${program#"$root"/}" ;;
    *) refuse "The program is not inside the prefix root $root: $program" ;;
  esac
  guest_cwd=$(dirname "$guest_program")
else
  case "$program" in
    */*) refuse "The program does not exist: $program" ;;
    *) guest_program=$program guest_cwd=$HF_GUEST_HOME ;;
  esac
fi
# The probes of setup run in their own folder (it holds steam_appid.txt), given as a host path inside the prefix.
if [ -n "${HELLFORGE_WORKING_DIRECTORY:-}" ]; then
  work="$(cd "$HELLFORGE_WORKING_DIRECTORY" 2>/dev/null && pwd -P)" || refuse "The working folder does not exist: $HELLFORGE_WORKING_DIRECTORY"
  case "$work" in
    "$root"/*) guest_cwd="$HF_GUEST_HOME/${work#"$root"/}" ;;
    *) refuse "The working folder is not inside the prefix root $root: $work" ;;
  esac
fi

# The installation's app/ folder holds what the host runs natively (this script, hf-voile.sh, the launcher and CLI); the
# prefix is the guest's home and writable, so the guest sees app/ read-only, or a program could rewrite the policy.
app_bind=()
if [ -n "$install" ] && [ -d "$install/app" ]; then
  appdir="$(cd "$install/app" && pwd -P)"
  case "$appdir" in "$root"/*) app_bind=("$HF_GUEST_HOME/${appdir#"$root"/}=$appdir:ro") ;; esac
fi

# The network block comes first, before anything else starts: the policy is set in this script's environment, every
# engine process inherits it, and the guest cannot clear it. An engine without it ignores the variable, so the engine
# is checked, and then asked from inside the guest.
relay_file=${HELLFORGE_RELAY_FILE:-}
if [ "${HELLFORGE_NET_POLICY:-offline}" = coop ] && [ -z "$relay_file" ]; then
  relay_file="$(hf_relay_file)" || refuse "Co-op over Steam relays needs Valve's relay list, which could not be fetched; turn co-op relays off in Settings to play offline."
fi
hf_policy_export "${HELLFORGE_NET_POLICY:-offline}" "$relay_file"
hf_engine_has_policy "$HF_VOILE" ||
  refuse "This Voile runtime's engine has no offline network policy (FEXDARWIN_NET_POLICY). Use a runtime that has it."
hf_engine_export "$HF_VOILE" "$root" ${app_bind[@]+"${app_bind[@]}"}
hf_guest_env_build
hf_raise_file_limit
probe_out=$(mktemp "${TMPDIR:-/tmp}/hellforge-probe.XXXXXX") || refuse "Could not make a temporary file."
if ! hf_interruptible hf_policy_probe >"$probe_out" 2>&1; then
  problem=$(cat "$probe_out")
  rm -f "$probe_out"
  refuse "The engine does not keep the guest off the network: $problem"
fi
rm -f "$probe_out"

# What the program is told besides Wine's own variables: HELLFORGE_*, the Steam host's, and HELLFORGE_MAC_PASS's.
passed=
for name in $(compgen -v HELLFORGE_); do
  case "$name" in HELLFORGE_MAC_*|HELLFORGE_VOILE|HELLFORGE_WRAPPER_LOG|HELLFORGE_RELAY_FILE) ;; *) passed="$passed $name" ;; esac
done
steam=${HELLFORGE_MAC_STEAM:-0}
[ "$steam" = 1 ] && passed="$passed SteamAppId SteamGameId SteamOS Steam3Master SteamClientService"
passed="$passed ${HELLFORGE_MAC_PASS:-}"
extra=(HELLFORGE_MAC=1)
for name in $passed; do
  [[ $name =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]] || refuse "Not a variable name: $name"
  [ -n "${!name+set}" ] && extra+=("$name=${!name}")
done
# Co-op: the session runner checks the same relay list the engine enforces, read-only through Wine's Z: drive.
relay_guest=/opt/hellforge-relays
[ -n "$relay_file" ] && extra+=("HELLFORGE_RELAY_FILE=Z:${relay_guest//\//\\}\\$(basename "$relay_file")")
hf_guest_env_build ${extra[@]+"${extra[@]}"}

binds=()
[ -n "$relay_file" ] && binds+=("$relay_guest=$(cd "$(dirname "$relay_file")" && pwd -P):ro")
if [ "$steam" = 1 ]; then
  # lsteamclient loads the library the guest home's .steam/sdk64 leads to, here the runtime's (Obelisk's link_steam_client).
  mkdir -p "$root/.steam" && ln -sfn /opt/steam/linux64 "$root/.steam/sdk64" || refuse "Could not link .steam/sdk64."
  binds+=("/opt/steam=$HF_VOILE/linux/steam:ro")
  # steam_api loads Valve's Windows steamclient from where the prefix's ActiveProcess keys point, and the runtime's
  # ntdll sends its exports to lsteamclient: Obelisk's furnish step (steam/windows.rs) copies these two the same way.
  steam_dir="$root/pfx/drive_c/Program Files (x86)/Steam"
  mkdir -p "$steam_dir" || refuse "Could not make the prefix's Steam folder."
  for client in steamclient.dll steamclient64.dll; do
    [ -f "$HF_VOILE/steam/$client" ] || refuse "The Voile runtime has no $client (steam/$client)."
    cmp -s "$HF_VOILE/steam/$client" "$steam_dir/$client" || cp -f "$HF_VOILE/steam/$client" "$steam_dir/$client" ||
      refuse "Could not put $client into the prefix."
  done
fi

[ -f "$root/pfx/system.reg" ] || {
  hf_interruptible hf_prefix_boot "$root" || refuse "Wine could not create the prefix in $root/pfx."
}

# Which commands start a session runner: HellForge.Session.exe play, and HellForge.Cli.exe play unless --dry-run yes.
session_command() {
  local name next
  name=$(basename "$1" | tr '[:upper:]' '[:lower:]')
  shift
  [ "${1:-}" = play ] || return 1
  case "$name" in
    hellforge.session.exe) return 0 ;;
    hellforge.cli.exe)
      while [ $# -gt 1 ]; do
        [ "$1" = --dry-run ] && [ "$2" = yes ] && return 1
        shift
      done
      return 0 ;;
  esac
  return 1
}

# Source mods are compiled here, natively, before the guest starts: inside it Wine cannot run the pinned Windows Zig.
# The session then finds the builds in temp/mod-builds; ModBuilds only reports a mod without one, so
# HELLFORGE_NATIVE_MOD_BUILDS is set once the build ran or was skipped on purpose, never when it could not start.
if session_command "$program" "$@"; then
  cli="$install/app/cli-macos/HellForge.Cli"
  built=
  if [ "${HELLFORGE_SKIP_MOD_BUILDS:-}" = 1 ]; then
    echo "Skipping the source-mod build." >&2
    built=1
  elif [ -n "$install" ] && [ -x "$cli" ]; then
    build_sync=no
    build_sandbox=no
    for argument in "$@"; do
      case "$argument" in --mod-sync) build_sync=yes ;; --sandbox) build_sandbox=yes ;; esac
    done
    echo "Building the enabled source mods natively..." >&2
    hf_interruptible "$HF_VOILE/linux/engine/run-with-timeout.sh" 1800 "$cli" build-source-mods --install "$install" \
      --sync "$build_sync" --sandbox "$build_sandbox" >&2 ||
      echo "The source-mod build did not finish; the session reports any mod it could not build." >&2
    built=1
  else
    echo "The native build agent is missing (app/cli-macos/HellForge.Cli); reinstall HellForge. Source mods stay off." >&2
  fi
  [ -n "$built" ] && extra+=(HELLFORGE_NATIVE_MOD_BUILDS=1)
  hf_guest_env_build ${extra[@]+"${extra[@]}"}
fi

# Every program here is .NET or may load .NET DLLs (the ownership probe runs without helpers), so the stand-in goes in first.
hf_prefix_mscoree "$here/mscoree.dll" "$root" || refuse "Could not put HellForge's mscoree.dll into the prefix (app/macos/mscoree.dll)."

helpers=${HELLFORGE_MAC_HELPERS:-}
if [ -z "$helpers" ]; then
  case "$(basename "$program")" in HellForge.Session.exe|HellForge.exe|helldivers2.exe) helpers=1 ;; *) helpers=0 ;; esac
fi
graphics=${HELLFORGE_MAC_GRAPHICS:-d3dmetal}

if [ "$helpers" = 1 ]; then
  # Intel render server of D3DMetal runs under Rosetta.
  if [ "$graphics" = d3dmetal ] && ! /usr/bin/arch -x86_64 /usr/bin/true 2>/dev/null; then
    refuse "Rosetta 2 is not installed, and D3DMetal needs it (HELLFORGE_MAC_GRAPHICS=dxmt does not, but has no Direct3D 12)."
  fi
  hf_prefix_neptune "$HF_VOILE" "$root" || refuse "Could not put Neptune's Direct3D into the prefix."
  hf_helpers_start "$HF_VOILE" "$graphics" "${HELLFORGE_MAC_RENDER_PERCENT:-}" off || refuse "The helpers did not start."
  binds+=("$HF_GUEST_SOCKETS=$HF_SOCKETS_ROOT/$HF_SOCKETS")
fi
hf_engine_export "$HF_VOILE" "$root" ${app_bind[@]+"${app_bind[@]}"} ${binds[@]+"${binds[@]}"}

# wineserver -p0 below would join a wineserver of this prefix that is already running. Guest /tmp is a Mac folder every
# engine run shares, so one started without the policy (or with another) is reachable, and Wine opens a program's sockets
# in it.
if hf_prefix_wineserver_running "$root"; then
  refuse "A wineserver of this prefix is already running, outside this session's network policy. Close the Windows programs of the prefix and try again."
fi

# wineserver is started with -p0 so it stops with the last Wine process, and waited for so the registry is written
# before this script ends.
# With Steam, the program starts behind Wine's steam.exe, as Proton and Obelisk start games: it keeps the prefix's
# ActiveProcess PID a live process, without which HELLDIVERS 2 initializes Steam and still says STEAM NOT DETECTED.
run_program=("$guest_program")
if [ "$steam" = 1 ]; then
  case "$guest_program" in
    "$HF_GUEST_PREFIX"/drive_c/*) windows_program="C:/${guest_program#"$HF_GUEST_PREFIX"/drive_c/}" ;;
    *) windows_program="Z:$guest_program" ;;
  esac
  run_program=('C:\windows\system32\steam.exe' "${windows_program//\//\\}")
fi
exec 3<&0
"$HF_VOILE/linux/engine/fexdarwin-run" --cwd "$guest_cwd" ${HF_GUEST_ENV[@]+"${HF_GUEST_ENV[@]}"} \
  /bin/sh -c '/opt/wine/bin/wineserver -p0; /opt/wine/bin/wine "$@"; status=$?; /opt/wine/bin/wineserver -w; exit $status' \
  sh "${run_program[@]}" "$@" <&3 &
game=$!
wait "$game"
status=$?
game=
exit "$status"
