#!/usr/bin/env bash
# Runs the portal probe on private session buses, one per scenario, and prints one table row per call.
#   scenarios.sh <dir with OnePlatform.PortalProbe.dll> [scenario...]
# Scenarios: none (no portal on the bus), silent (a frontend with no backend that accepts requests and never answers), dialog (the same
# with a backend, so the request is a dialog nobody has closed; only openfile is run, and it is expected to wait), answer (a frontend that answers),
# real-nobackend (the real xdg-desktop-portal with no backend installed), real-deadbackend (the real frontend, a backend that is
# listed and activatable but never takes its name).
# Needs dbus-daemon and dotnet; the real-* scenarios need /usr/libexec/xdg-desktop-portal. Never touches the user's session bus.
set -eu
. "$(cd "$(dirname "$0")/.." && pwd)/safe-session.sh"
PROBE_DIR=$1; shift
SCENARIOS=${*:-none silent dialog answer real-nobackend real-deadbackend}
WORK=$(mktemp -d "${TMPDIR:-/tmp}/portalprobe.XXXXXX")
PIDS=""
cleanup() { for p in $PIDS; do kill "$p" 2>/dev/null || true; done; wait 2>/dev/null || true; session_dir_remove "$WORK" || exit 1; }
trap cleanup EXIT
unset DBUS_SESSION_BUS_ADDRESS DISPLAY WAYLAND_DISPLAY
export XDG_RUNTIME_DIR="$WORK/run"; mkdir -p "$XDG_RUNTIME_DIR"; chmod 700 "$XDG_RUNTIME_DIR"
export HOME="$WORK/home"; mkdir -p "$HOME"
export XDG_CURRENT_DESKTOP=KDE XDG_DATA_DIRS="$WORK/share" XDG_CONFIG_HOME="$WORK/config" XDG_DATA_HOME="$WORK/data" XDG_CACHE_HOME="$WORK/cache" XDG_STATE_HOME="$WORK/state"
# The frontend aborts without the installed GSettings schemas, which it would otherwise look for under XDG_DATA_DIRS.
export GSETTINGS_SCHEMA_DIR=/usr/share/glib-2.0/schemas
mkdir -p "$WORK/share/xdg-desktop-portal/portals" "$WORK/config" "$WORK/data" "$WORK/cache"

for sc in $SCENARIOS; do
  SVC="$WORK/services-$sc"; mkdir -p "$SVC"
  case $sc in
    real-*)
      printf '[D-BUS Service]\nName=org.freedesktop.portal.Desktop\nExec=/usr/libexec/xdg-desktop-portal\n' > "$SVC/portal.service"
      rm -f "$WORK"/share/xdg-desktop-portal/portals/*.portal
      if [ "$sc" = real-deadbackend ]; then
        printf '[portal]\nDBusName=org.freedesktop.impl.portal.desktop.gtk\nInterfaces=org.freedesktop.impl.portal.FileChooser;org.freedesktop.impl.portal.Screenshot;org.freedesktop.impl.portal.Notification;\nUseIn=KDE;\n' > "$WORK/share/xdg-desktop-portal/portals/gtk.portal"
        printf '[D-BUS Service]\nName=org.freedesktop.impl.portal.desktop.gtk\nExec=/bin/sleep 40\n' > "$SVC/gtk.service"
        # A machine's own portal files may name the KDE backend instead; make that one activatable and dead too.
        printf '[D-BUS Service]\nName=org.freedesktop.impl.portal.desktop.kde\nExec=/bin/sleep 40\n' > "$SVC/kde.service"
      fi ;;
  esac
  cat > "$WORK/bus-$sc.conf" <<CONF
<busconfig>
  <type>session</type>
  <listen>unix:tmpdir=$WORK</listen>
  <auth>EXTERNAL</auth>
  <servicedir>$SVC</servicedir>
  <policy context="default"><allow send_destination="*" eavesdrop="true"/><allow eavesdrop="true"/><allow own="*"/></policy>
</busconfig>
CONF
  dbus-daemon --config-file="$WORK/bus-$sc.conf" --nofork --print-address=1 > "$WORK/addr-$sc" 2> "$WORK/bus-$sc.log" &
  BUS=$!; PIDS="$PIDS $BUS"
  for _ in $(seq 50); do [ -s "$WORK/addr-$sc" ] && break; sleep 0.1; done
  export DBUS_SESSION_BUS_ADDRESS=$(head -1 "$WORK/addr-$sc")
  SERVER=""
  case $sc in
    silent|dialog|answer) dotnet "$PROBE_DIR/OnePlatform.PortalProbe.dll" serve "$sc" > "$WORK/serve-$sc.log" & SERVER=$!; PIDS="$PIDS $SERVER"; sleep 2 ;;
  esac
  echo "--- scenario $sc"
  if [ "$sc" = dialog ]; then CALLS=openfile; else CALLS=""; fi
  dotnet "$PROBE_DIR/OnePlatform.PortalProbe.dll" call $CALLS
  [ -n "$SERVER" ] && { kill "$SERVER" 2>/dev/null || true; }
  kill "$BUS" 2>/dev/null || true
  unset DBUS_SESSION_BUS_ADDRESS
  [ -n "${KEEP_LOGS:-}" ] && cp "$WORK/bus-$sc.log" "$KEEP_LOGS/bus-$sc.log"
done
