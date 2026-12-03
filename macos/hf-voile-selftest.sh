#!/bin/bash
# Checks, in a scratch prefix, what HellForge on macOS stands on: that Wine runs on Obelisk's Linux engine from a
# prefix HellForge owns, and what the guest's network does with and without the offline policy. Changes nothing of
# Obelisk's and starts no game, Steam or Obelisk.
#   hf-voile-selftest.sh [--helpers]
#   --helpers   also starts the window server, render server and input service (a short Dock icon), runs
#               'wine cmd.exe /c ver' with them, and stops them again
# Environment: HELLFORGE_VOILE (the runtime, as for hellforge-macos.sh), HF_SELFTEST_DIR (default
# /private/tmp/claude-501/hf-selftest). Exit code: 0 when Wine ran and the policy (if the engine has it) denied.
set -u
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
. "$here/hf-voile.sh"

scratch=${HF_SELFTEST_DIR:-/private/tmp/claude-501/hf-selftest}
HF_VOILE=$(hf_voile_root)
[ -n "$HF_VOILE" ] || hf_die "No Voile runtime found (HELLFORGE_VOILE, or Obelisk's Voile folder)."
hf_runtime_check "$HF_VOILE" || exit 1
# hf_policy_off below runs a wineserver with no policy, which must never be one of a real prefix: only a folder that is
# empty or that this script made (it leaves a marker) is used.
mkdir -p "$scratch" || exit 1
[ -e "$scratch/.hf-selftest" ] || [ -z "$(/bin/ls -A "$scratch")" ] ||
  hf_die "HF_SELFTEST_DIR $scratch is not empty and was not made by this script; use a new folder."
: > "$scratch/.hf-selftest" || exit 1
mkdir -p "$scratch/home" || exit 1
home="$(cd "$scratch/home" && pwd -P)"
failed=0
say() { printf '%-34s %s\n' "$1" "$2"; }

say "runtime" "$HF_VOILE ($(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' "$HF_VOILE/runtime.json" 2>/dev/null | head -n 1))"
say "scratch prefix" "$home/pfx"
if hf_engine_has_policy "$HF_VOILE"; then policy_engine=yes; else policy_engine=no; fi
say "engine reads FEXDARWIN_NET_POLICY" "$policy_engine"
hf_engine_export "$HF_VOILE" "$home"
hf_guest_env_build HELLFORGE_MAC=1
hf_raise_file_limit

# Each step runs under the policy the caller of hf_policy_off/on chose; both are in this process's environment only.
hf_policy_off() { unset FEXDARWIN_NET_POLICY FEXDARWIN_NET_ALLOW_UDP; }

hf_policy_off
start=$SECONDS
if hf_prefix_boot "$home"; then say "prefix created or present" "yes ($((SECONDS - start)) s)"; else say "prefix created or present" "NO"; failed=1; fi

ver() {
  local text status
  text=$(hf_engine_run 120 "$HF_GUEST_HOME" /bin/sh -c '/opt/wine/bin/wineserver -p0; /opt/wine/bin/wine cmd.exe /c ver; status=$?; /opt/wine/bin/wineserver -w; exit $status' 2>"$scratch/ver.err")
  status=$?
  say "wine cmd.exe /c ver ($1)" "exit $status: $(printf '%s' "$text" | tr -s '\r\n' ' ' | cut -c1-100) [stderr: $(wc -l < "$scratch/ver.err" | tr -d ' ') lines, $scratch/ver.err]"
  [ "$status" = 0 ] || failed=1
}
# Without the policy only the unrouted address is tried: the real hosts would be reached.
network() {
  local target
  for target in 192.0.2.1:443 127.0.0.1:9; do say "connect $target ($1)" "$(hf_probe_connect "$target")"; done
  [ "$2" = on ] || return 0
  for target in ${HF_PROBE_TARGETS#192.0.2.1:443 }; do say "connect $target ($1)" "$(hf_probe_connect "$target")"; done
}

ver "no policy"
network "no policy" off
if [ "$policy_engine" = yes ]; then
  hf_policy_export offline
  ver "policy offline"
  network "policy offline" on
  if hf_policy_probe >/dev/null 2>&1; then say "wrapper proof (hf_policy_probe)" "passes"; else say "wrapper proof (hf_policy_probe)" "FAILS"; failed=1; fi
else
  say "policy" "skipped: this engine does not read FEXDARWIN_NET_POLICY yet (variable set anyway:)"
  hf_policy_export offline
  network "variable set, engine without policy" off
  if hf_policy_probe >/dev/null 2>&1; then say "wrapper proof (hf_policy_probe)" "passes"; else say "wrapper proof (hf_policy_probe)" "fails, so the wrapper refuses this engine"; fi
fi

if [ "${1:-}" = --helpers ]; then
  hf_policy_off
  trap hf_helpers_stop EXIT
  if hf_prefix_neptune "$HF_VOILE" "$home" && hf_helpers_start "$HF_VOILE" dxmt "" off; then
    say "helpers (dxmt)" "up: $(/bin/ls "$HF_SOCKETS_ROOT/$HF_SOCKETS" | tr '\n' ' ')"
    hf_engine_export "$HF_VOILE" "$home" "$HF_GUEST_SOCKETS=$HF_SOCKETS_ROOT/$HF_SOCKETS"
    ver "helpers up"
    hf_helpers_stop
    say "helpers after stop" "$(pgrep -f "hellforge-engine-$$" >/dev/null && echo STILL RUNNING || echo gone)"
  else
    say "helpers (dxmt)" "did not start"
    failed=1
  fi
fi
exit "$failed"
