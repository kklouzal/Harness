#!/bin/bash
# Runs `tests/wayland_portal.rs` inside an isolated virtual Plasma Wayland session: its own runtime
# directory, HOME, session bus, compositor, PipeWire and portals, so nothing reaches a real session.
# Usage: wayland_session.sh TEST_BINARY [ARGS...]
# KWin composites with OpenGL only when this user can open a /dev/dri render node; otherwise in software,
# and it then refuses to stream. The test checks which case it is in. HARNESS_TEST_KWIN_ARGS adds KWin
# options, such as "--scale 2 --output-count 2"; HARNESS_TEST_KEEP_LOGS names a directory for its logs.
set -u
base=$(mktemp -d /tmp/hcw-XXXXXX)
chmod 700 "$base"
trap 'rm -rf "$base"' EXIT
export XDG_RUNTIME_DIR="$base/run" HOME="$base/home"
mkdir -p "$XDG_RUNTIME_DIR" "$HOME" -m 700
export XDG_CONFIG_HOME="$HOME/.config" XDG_DATA_HOME="$HOME/.local/share" XDG_CACHE_HOME="$HOME/.cache" XDG_STATE_HOME="$HOME/.local/state"
unset DISPLAY WAYLAND_DISPLAY XAUTHORITY SESSION_MANAGER DBUS_SESSION_BUS_ADDRESS
export XDG_SESSION_TYPE=wayland XDG_CURRENT_DESKTOP=KDE KDE_FULL_SESSION=true KDE_SESSION_VERSION=6 QT_QPA_PLATFORM=wayland GDK_BACKEND=wayland
export WAYLAND_DISPLAY=wl-test HARNESS_TEST_WAYLAND=1 HARNESS_TEST_LOGS="$base/logs"
mkdir -p "$HARNESS_TEST_LOGS"
dbus-run-session -- bash -c '
  logs=$HARNESS_TEST_LOGS
  # Where Ubuntu and Arch install the same program.
  installed() { for path; do [ -x "$path" ] && echo "$path" && return; done; echo "none of $* is installed" >&2; }
  # Without this the compositor refuses the screencast and fake-input interfaces to the portal, because
  # a fresh HOME has no service cache that names them.
  KWIN_WAYLAND_NO_PERMISSION_CHECKS=1 kwin_wayland --virtual --no-lockscreen --no-global-shortcuts --socket wl-test --width ${HARNESS_TEST_KWIN_WIDTH:-1280} --height ${HARNESS_TEST_KWIN_HEIGHT:-720} ${HARNESS_TEST_KWIN_ARGS:-} >"$logs/kwin.log" 2>&1 &
  kwin=$!
  for _ in $(seq 100); do [ -S "$XDG_RUNTIME_DIR/wl-test" ] && break; sleep 0.1; done
  pipewire >"$logs/pipewire.log" 2>&1 &
  pw=$!
  sleep 0.5
  "$(installed /usr/lib/x86_64-linux-gnu/libexec/xdg-desktop-portal-kde /usr/lib/xdg-desktop-portal-kde)" >"$logs/xdp-kde.log" 2>&1 &
  kde=$!
  sleep 0.5
  "$(installed /usr/libexec/xdg-desktop-portal /usr/lib/xdg-desktop-portal)" -r >"$logs/xdp.log" 2>&1 &
  xdp=$!
  sleep 1
  "$@"
  status=$?
  [ -n "${HARNESS_TEST_KEEP_LOGS:-}" ] && cp "$logs"/* "$HARNESS_TEST_KEEP_LOGS"/
  kill $xdp $kde $pw $kwin 2>/dev/null
  # Services the bus activated have no parent here; they are found by name and this runtime directory.
  for process in /proc/[0-9]*; do
    case "$(cat "$process/comm" 2>/dev/null)" in
      xdg-permission-*|xdg-document-po|ksecretd|at-spi*|dconf-service|xdg-desktop-por)
        tr "\\0" "\\n" 2>/dev/null <"$process/environ" | grep -qx "XDG_RUNTIME_DIR=$XDG_RUNTIME_DIR" && kill "${process#/proc/}" 2>/dev/null
        ;;
    esac
  done
  exit $status
' session "$@"
status=$?
fusermount3 -u "$XDG_RUNTIME_DIR/doc" 2>/dev/null
exit $status
