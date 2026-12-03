# Shared by hellforge-macos.sh and hf-voile-selftest.sh (sourced, never run): how HellForge drives Obelisk's Linux
# engine (voile-lkd) from a Mac, the way Obelisk's own launch.sh does (docs/macos-engine.md). Written for macOS's
# bash 3.2: no associative arrays, and an empty array is expanded as ${a[@]+"${a[@]}"}.

HF_GUEST_HOME=/home/user
HF_GUEST_PREFIX=$HF_GUEST_HOME/pfx
HF_GUEST_SOCKETS=/run/obelisk

hf_die() { echo "hellforge-macos: $*" >&2; exit 1; }

# The Voile runtime folder: HELLFORGE_VOILE, else Obelisk's development runtime (Voile/current), else its newest release
# that holds the Linux engine. Prints nothing when there is none.
hf_voile_root() {
  local chosen=${HELLFORGE_VOILE:-} library candidate
  if [ -n "$chosen" ]; then
    [ -d "$chosen" ] && printf '%s\n' "$chosen"
    return 0
  fi
  library="$HOME/Library/Application Support/com.zagrios.obelisk/Voile"
  [ -f "$library/current/linux/engine/fexdarwin-run" ] && { printf '%s\n' "$library/current"; return 0; }
  candidate=$(/bin/ls -d "$library"/v* 2>/dev/null | sort -V | while IFS= read -r each; do
    [ -f "$each/linux/engine/fexdarwin-run" ] && printf '%s\n' "$each"
  done | tail -n 1)
  [ -n "$candidate" ] && printf '%s\n' "$candidate"
  return 0
}

# Fails, saying what is missing, unless $1 (a Voile runtime) holds what a launch takes from it.
hf_runtime_check() {
  local voile=$1 linux missing= file
  linux=$voile/linux
  for file in engine/fexdarwin-run engine/run-with-timeout.sh wine/bin/wine wine/bin/wineserver \
      windows/d3d11.dll windows/dxgi.dll windows/d3d12.dll wine/lib/wine/x86_64-windows/nptunix.dll; do
    [ -f "$linux/$file" ] || missing="$missing $file"
  done
  [ -d "$linux/root" ] || missing="$missing root"
  [ -z "$missing" ] || { echo "The Voile runtime $voile lacks:$missing" >&2; return 1; }
}

# 0 when this engine reads FEXDARWIN_NET_POLICY. An engine that does not ignores the variable and the guest keeps
# its network, so a launch must not rely on the variable alone (hf_policy_probe is the proof).
hf_engine_has_policy() { LC_ALL=C grep -aq FEXDARWIN_NET_POLICY "$1/linux/engine/fexdarwin-run"; }

# Valve's relay list for co-op over Steam relays, in the engine's allow-list format ("a.b.c.d/32 low-high"), as
# linux/hf-relays.sh fetches it: from ISteamApps/GetSDRConfig before the engine starts, keeping the last good copy for a
# launch without a network. It lives in the user's caches, outside the prefix, so the guest cannot widen the next
# session's list. Prints the file's path; returns 1 with the reason on stderr when there is none.
hf_relay_file() {
  local cache="$HOME/Library/Caches/HellForge" raw allow
  raw="$cache/sdr-relays.txt"
  allow="$cache/sdr-relays.lkd"
  mkdir -p "$cache" && chmod 700 "$cache" || return 1
  if /usr/bin/curl -fsS --max-time 20 'https://api.steampowered.com/ISteamApps/GetSDRConfig/v1/?appid=553850' 2>/dev/null |
    python3 -I -c '
import ipaddress, json, sys
for pop in json.load(sys.stdin).get("pops", {}).values():
    for relay in pop.get("relays", []):
        if "ipv4" in relay and "port_range" in relay:
            ipaddress.IPv4Address(relay["ipv4"])
            low, high = (int(p) for p in relay["port_range"])
            if 0 < low <= high < 65536: print(relay["ipv4"], low, high)' > "$raw.new" 2>/dev/null && [ -s "$raw.new" ]; then
    mv "$raw.new" "$raw"
  else
    rm -f "$raw.new"
    [ -s "$raw" ] && echo "hellforge-macos: could not fetch Valve's relay list, using the last one ($raw)" >&2
  fi
  [ -s "$raw" ] || { echo "no relay list: Valve's could not be fetched and none was saved before" >&2; return 1; }
  awk 'NF == 3 { printf "%s/32 %d-%d\n", $1, $2, $3 }' "$raw" > "$allow.new" && mv "$allow.new" "$allow" && chmod 600 "$allow" &&
    echo "$allow"
}

# Sets the offline policy for every engine process started from here on: $1 is "offline" or "coop" (the relay file is
# $2). The environment is the only way in, and the guest cannot change its host's environment.
hf_policy_export() {
  local policy=$1 relays=${2:-}
  unset FEXDARWIN_NET_POLICY FEXDARWIN_NET_ALLOW_UDP
  case "$policy" in
    offline) ;;
    coop)
      [ -n "$relays" ] && [ -r "$relays" ] ||
        hf_die "HELLFORGE_NET_POLICY=coop needs the relay list in HELLFORGE_RELAY_FILE (not readable: ${relays:-unset})."
      relays="$(cd "$(dirname "$relays")" && pwd -P)/$(basename "$relays")"
      export FEXDARWIN_NET_ALLOW_UDP="$relays"
      ;;
    *) hf_die "HELLFORGE_NET_POLICY must be offline or coop, not '$policy'." ;;
  esac
  export FEXDARWIN_NET_POLICY=loopback-only
}

# The engine's own environment (the contract in Obelisk's docs/CONTRACT.md): $1 the runtime, $2 the guest's home,
# then the folders to bind in too, as "GUEST=HOST[:ro]" arguments. Guest paths above a mount must exist in the root.
hf_engine_export() {
  local voile=$1 home=$2 binds extra
  shift 2
  binds="/opt/wine=$voile/linux/wine:ro;$HF_GUEST_HOME=$home"
  # The root's /etc/ld.so.preload names this library, so a guest without it prints an error from every process.
  [ -f "$voile/linux/guest/steam-hostpid.so" ] && binds="$binds;/opt/obelisk=$voile/linux/guest:ro"
  for extra in "$@"; do binds="$binds;$extra"; done
  case "$binds" in *$'\n'*) hf_die "A folder name holds a newline." ;; esac
  export FEXDARWIN_LKD=1 FEXDARWIN_ROOT="$voile/linux/root" FEXDARWIN_ROOT_RO=1 FEXDARWIN_BIND="$binds"
}

# HF_GUEST_ENV: the variables of every Wine command in the guest, as --env arguments (Obelisk's guest_environment).
# Wine takes its Windows locale from LC_ALL alone. $1: extra "NAME=VALUE" strings, appended.
hf_guest_env_build() {
  local tz entry
  HF_GUEST_ENV=(
    --env "HOME=$HF_GUEST_HOME" --env USER=user --env LOGNAME=user
    --env PATH=/opt/wine/bin:/usr/bin:/bin --env LANG=en_US.UTF-8
    --env "WINEPREFIX=$HF_GUEST_PREFIX" --env WINEARCH=win64 --env "WINEDEBUG=${WINEDEBUG:-fixme-all}"
    # mscoree is HellForge's stand-in (hf_prefix_mscoree), not Mono: Obelisk turns mscoree off, which makes Wine refuse
    # every IL-only DLL of HellForge's self-contained .NET programs. mshtml stays off, so no Gecko or Mono prompt appears.
    --env "WINEDLLOVERRIDES=mscoree=n;mshtml=;winemenubuilder.exe=d;d3d11,dxgi,d3d12=n"
    --env "VTEST_SOCKET_NAME=$HF_GUEST_SOCKETS/vtest.sock" --env NPT_DEBUG=force_vtest
  )
  # The root has no time zone file: without TZ every program runs in UTC and glibc rereads /etc/localtime constantly.
  tz=$(tail -n 1 /etc/localtime 2>/dev/null | LC_ALL=C tr -cd '[:print:]')
  [ -n "$tz" ] && HF_GUEST_ENV+=(--env "TZ=$tz")
  for entry in "$@"; do HF_GUEST_ENV+=(--env "$entry"); done
}

# Raises the soft limit on open files as far as macOS allows: Wine, the render server and D3DMetal keep one open per
# mapped resource, and an app started from the Finder gets 256.
hf_raise_file_limit() {
  local files most
  files=$(ulimit -H -n)
  { [ "$files" = unlimited ] || [ "$files" -gt 65536 ]; } && files=65536
  most=$(sysctl -n kern.maxfilesperproc 2>/dev/null)
  [[ $most =~ ^[0-9]+$ ]] && [ "$most" -lt "$files" ] && files=$most
  ulimit -S -n "$files" 2>/dev/null || ulimit -S -n 10240 2>/dev/null
  return 0
}

# Runs one guest command through the engine under the runtime's timeout wrapper, which also makes it the supervisor:
# every guest process ends within half a second after it is gone. $1 timeout in seconds, $2 guest working directory,
# then the command. Needs hf_engine_export, hf_policy_export and hf_guest_env_build first.
hf_engine_run() {
  local voile=$HF_VOILE timeout=$1 cwd=$2
  shift 2
  "$voile/linux/engine/run-with-timeout.sh" "$timeout" "$voile/linux/engine/fexdarwin-run" --cwd "$cwd" \
    ${HF_GUEST_ENV[@]+"${HF_GUEST_ENV[@]}"} "$@"
}

# 0 when a wineserver of the prefix in home $1 answers, whichever engine run started it. Guest /tmp is a Mac folder shared
# by every run, and a server's folder there is named after the device and inode of the prefix folder: the inode of $1/pfx
# in hex identifies it. (wineserver -k0 inside the guest would not do: a signal to another run's guest pid finds nothing.)
hf_prefix_wineserver_running() {
  local inode temp socket
  inode=$(stat -f %i "$1/pfx" 2>/dev/null) || return 1
  inode=$(printf '%x' "$inode")
  temp=$(getconf DARWIN_USER_TEMP_DIR 2>/dev/null) || return 1
  for socket in "$temp"lkd-*/tmp/.wine-*/server-*-"$inode"/socket; do
    [ -S "$socket" ] || continue
    # Connected from inside its folder: a socket path is limited to 104 bytes.
    (cd "$(dirname "$socket")" && perl -MSocket -e 'socket(S, PF_UNIX, SOCK_STREAM, 0) or exit 1; exit(connect(S, sockaddr_un("socket")) ? 0 : 1)') &&
      return 0
  done
  return 1
}

# Creates the Wine prefix $HF_GUEST_PREFIX (the folder pfx of the home bound in) when it does not exist yet; it takes
# about a minute. wineserver writes the registry only when it exits, so wineboot is followed by waiting for it.
hf_prefix_boot() {
  local home=$1
  [ -f "$home/pfx/system.reg" ] && return 0
  mkdir -p "$home" || return 1
  hf_engine_run 600 "$HF_GUEST_HOME" /bin/sh -c '/opt/wine/bin/wine wineboot --init; /opt/wine/bin/wineserver -w' \
    >/dev/null 2>&1
  [ -f "$home/pfx/system.reg" ]
}

# Puts Neptune's Direct3D into the prefix (Wine's own would be used otherwise) and the DLL that hands it to the render
# server; a game without them ends when its Direct3D fails to load, with nothing said.
# HellForge's stand-in mscoree.dll (mscoree-stub.c) in the prefix's system32, replaced when the shipped one differs.
hf_prefix_mscoree() {
  local stub=$1 home=$2 system32
  system32=$home/pfx/drive_c/windows/system32
  [ -f "$stub" ] && [ -d "$system32" ] || return 1
  cmp -s "$stub" "$system32/mscoree.dll" || cp -f "$stub" "$system32/mscoree.dll"
}

hf_prefix_neptune() {
  local voile=$1 home=$2 system32 name
  system32=$home/pfx/drive_c/windows/system32
  [ -d "$system32" ] || return 1
  for name in d3d11.dll dxgi.dll d3d12.dll; do
    cmp -s "$voile/linux/windows/$name" "$system32/$name" || cp -f "$voile/linux/windows/$name" "$system32/$name" || return 1
  done
  [ -f "$system32/nptunix.dll" ] || cp "$voile/linux/wine/lib/wine/x86_64-windows/nptunix.dll" "$system32/" || return 1
}

# Probes the guest's network. One line per target: "<address> <outcome>", the outcome being denied (EACCES, what the
# policy answers), refused, timeout, unreachable or other. curl is in the guest's root; the exit text carries errno.
HF_PROBE_TARGETS="192.0.2.1:443 1.1.1.1:443 8.8.8.8:443 [2606:4700:4700::1111]:443"
hf_probe_connect() {
  local target=$1 text
  text=$(hf_engine_run 30 "$HF_GUEST_HOME" /usr/bin/curl -gsv --connect-timeout 3 -o /dev/null "http://$target/" 2>&1)
  case "$text" in
    *"Permission denied"*) echo denied ;;
    *"Connection refused"*) echo refused ;;
    *"timed out"*) echo timeout ;;
    *"unreachable"*) echo unreachable ;;
    *) echo "other: $(printf '%s' "$text" | tail -n 2 | tr '\n' ' ')" ;;
  esac
}

# Fails unless every outside target is denied and loopback is not (the wrapper's proof that the policy is in force).
# The first target is a documentation address that no router carries, so an engine without the policy sends nothing
# anywhere; the others (real hosts) are tried only once it is denied.
hf_policy_probe() {
  local target outcome
  for target in $HF_PROBE_TARGETS; do
    outcome=$(hf_probe_connect "$target")
    [ "$outcome" = denied ] || { echo "connect to $target: $outcome, not denied" >&2; return 1; }
  done
  outcome=$(hf_probe_connect 127.0.0.1:9)
  [ "$outcome" = refused ] || { echo "connect to 127.0.0.1:9: $outcome, not an ordinary refusal" >&2; return 1; }
}

# The window server, Neptune's render server and the input service, as Obelisk's launch.sh starts them: one set per
# session, in a private folder, ended with it. Nothing running is reused, because Obelisk's own are bound to its game.
# $1 runtime, $2 graphics (d3dmetal or dxmt), $3 render percent or "", $4 game mode on|off.
# Sets HF_SOCKETS (the folder name inside $HF_SOCKETS_ROOT) and HF_HELPERS (pids). Stop them with hf_helpers_stop.
HF_HELPERS=()
HF_SOCKETS_ROOT=
HF_SOCKETS=
hf_bundle_plist() { # identifier, name (XML-escaped), extra keys
  cat <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key><string>$4</string>
  <key>CFBundleIdentifier</key><string>$1</string>
  <key>CFBundleName</key><string>$2</string>
  <key>CFBundlePackageType</key><string>APPL</string>$3
</dict>
</plist>
PLIST
}

# The render server runs from a helper bundle inside wsd's: Metal keeps its compiled shaders per bundle identifier, so
# one bundle per backend keeps D3DMetal's cache from being emptied by DXMT's server. Prints the path to run.
hf_render_server() { # source, backend, app
  local app=$3 helper server
  helper="$app/Contents/Helpers/$2.app"
  server="$helper/Contents/MacOS/virgl_render_server"
  mkdir -p "$helper/Contents/MacOS" || return 1
  if ! cmp -s "$1" "$server"; then
    rm -f "$server"
    cp -c "$1" "$server" 2>/dev/null || cp "$1" "$server" || return 1
  fi
  hf_bundle_plist "com.hellforge.macos.engine.$2" HellForge '
  <key>LSBackgroundOnly</key><true/>' virgl_render_server > "$helper/Contents/Info.plist"
  # Rosetta translates a new copy of the Intel server at its first start, which must not fall inside the game's
  # first Direct3D call; it stops at the unknown option.
  [ "$2" = d3dmetal ] && "$server" --obelisk-translate </dev/null >/dev/null 2>&1
  printf '%s\n' "$server"
}

# D3DMetal's own settings for the render server (D3DM_ENABLE_METALFX, D3DM_VENDOR_ID ...), one NAME=value a line in
# ~/Library/Application Support/HellForge/graphics.env. That folder is outside the prefix, so the game cannot change
# them; only D3DM_* names with plain values are taken, and the file is never run.
hf_d3dm_settings() {
  local file="$HOME/Library/Application Support/HellForge/graphics.env" line
  HF_D3DM_SETTINGS=()
  [ -f "$file" ] || return 0
  while IFS= read -r line || [ -n "$line" ]; do
    [[ $line =~ ^D3DM_[A-Z0-9_]+=[A-Za-z0-9_.:/\ -]*$ ]] && HF_D3DM_SETTINGS+=("$line")
  done < "$file"
  [ ${#HF_D3DM_SETTINGS[@]} -eq 0 ] || echo "hellforge-macos: D3DMetal settings: ${HF_D3DM_SETTINGS[*]}" >&2
}

hf_helpers_start() {
  local voile=$1 graphics=$2 render_percent=$3 game_mode=$4 app render server library n key=
  local linux=$voile/linux
  hf_d3dm_settings
  HF_SOCKETS_ROOT=${TMPDIR:-/tmp}
  HF_SOCKETS=hellforge-engine-$$
  HF_SOCKETS_ROOT=${HF_SOCKETS_ROOT%/}
  mkdir -m 700 "$HF_SOCKETS_ROOT/$HF_SOCKETS" || return 1
  app="$HF_SOCKETS_ROOT/hellforge-apps/HellForge.app"
  mkdir -p "$app/Contents/MacOS" || return 1
  rm -f "$app/Contents/MacOS/wsd"
  cp -c "$linux/engine/wsd" "$app/Contents/MacOS/wsd" 2>/dev/null || cp "$linux/engine/wsd" "$app/Contents/MacOS/wsd" || return 1
  [ "$game_mode" = off ] && key='
  <key>LSSupportsGameMode</key><false/>'
  hf_bundle_plist com.hellforge.macos.engine HellForge "
  <key>LSApplicationCategoryType</key><string>public.app-category.games</string>$key
  <key>NSHighResolutionCapable</key><true/>" wsd > "$app/Contents/Info.plist"
  # macOS reads a bundle again only once its folder has a newer date.
  touch "$app"
  case "$graphics" in
    d3dmetal) render=$(hf_render_server "$linux/graphics/x86_64/libexec/virgl_render_server" d3dmetal "$app") || return 1 ;;
    dxmt) render=$(hf_render_server "$linux/graphics/libexec/virgl_render_server" dxmt "$app") || return 1 ;;
    *) hf_die "HELLFORGE_MAC_GRAPHICS must be d3dmetal or dxmt, not '$graphics'." ;;
  esac
  (cd "$HF_SOCKETS_ROOT" && exec "$app/Contents/MacOS/wsd" --dir "$HF_SOCKETS" ${render_percent:+--render-percent "$render_percent"}) &
  HF_HELPERS+=($!)
  if [ "$graphics" = d3dmetal ]; then
    # D3DMetal is an Intel library: the Intel render server runs it under Rosetta. DMN_RESIDENCY_SET=0 stops its
    # buffers being pinned in a residency set for good.
    server=$linux/graphics/x86_64
    library=$server/lib/libd3dmetal-native.dylib
    (cd "$HF_SOCKETS_ROOT" && RENDER_SERVER_EXEC_PATH="$render" NPT_BACKEND=d3dmetal DMN_RESIDENCY_SET=0 \
      NPT_D3D11_LIBRARY_PATH="$library" NPT_DXGI_LIBRARY_PATH="$library" NPT_D3D12_LIBRARY_PATH="$library" \
      D3DMETAL_FRAMEWORK_PATH="$linux/../lib/external/D3DMetal.framework" \
      exec env ${HF_D3DM_SETTINGS[@]+"${HF_D3DM_SETTINGS[@]}"} \
      "$server/bin/virgl_test_server" --no-virgl --no-fork --socket-path "$HF_SOCKETS/vtest.sock") &
  else
    library=$linux/graphics/dxmt-native.framework/Versions/A/dxmt-native
    (cd "$HF_SOCKETS_ROOT" && RENDER_SERVER_EXEC_PATH="$render" NPT_BACKEND=dxmt \
      NPT_D3D11_LIBRARY_PATH="$library" NPT_DXGI_LIBRARY_PATH="$library" NPT_D3D12_LIBRARY_PATH="$library" \
      exec "$linux/graphics/bin/virgl_test_server" --no-virgl --no-fork --socket-path "$HF_SOCKETS/vtest.sock") &
  fi
  HF_HELPERS+=($!)
  HF_INPUT=
  if [ -x "$linux/engine/obelisk-input" ]; then
    (cd "$HF_SOCKETS_ROOT" && exec "$linux/engine/obelisk-input" --dir "$HF_SOCKETS") &
    HF_HELPERS+=($!)
    HF_INPUT=1
  fi
  for n in $(seq 1 100); do
    [ -S "$HF_SOCKETS_ROOT/$HF_SOCKETS/wsd.sock" ] && [ -S "$HF_SOCKETS_ROOT/$HF_SOCKETS/vtest.sock" ] &&
      { [ -z "$HF_INPUT" ] || [ -S "$HF_SOCKETS_ROOT/$HF_SOCKETS/input.sock" ]; } && return 0
    sleep 0.05
  done
  echo "The window server and the render server did not come up in $HF_SOCKETS_ROOT/$HF_SOCKETS." >&2
  return 1
}

# Ends the helpers: they stop within milliseconds of SIGTERM, and one still there after a second is killed.
hf_helpers_stop() {
  local helper n alive
  for helper in ${HF_HELPERS[@]+"${HF_HELPERS[@]}"}; do kill -TERM "$helper" 2>/dev/null; done
  for n in $(seq 1 20); do
    alive=
    for helper in ${HF_HELPERS[@]+"${HF_HELPERS[@]}"}; do kill -0 "$helper" 2>/dev/null && alive=1; done
    [ -z "$alive" ] && break
    sleep 0.05
  done
  for helper in ${HF_HELPERS[@]+"${HF_HELPERS[@]}"}; do kill -KILL "$helper" 2>/dev/null; done
  HF_HELPERS=()
  [ -n "$HF_SOCKETS" ] && rm -rf "${HF_SOCKETS_ROOT:?}/$HF_SOCKETS"
  return 0
}
