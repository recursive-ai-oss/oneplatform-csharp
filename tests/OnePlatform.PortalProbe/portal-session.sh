# Runs inside a node job from the repository root: a nested KWin on its own bus and runtime directory, a portal frontend with whatever
# backend is installed, then
#   open    FileOpener.OpenAsync on a file with no default program: how the call ends
#   parent  a file chooser parented on a window: the Wayland traffic shows the export and whether the backend imports it
# Usage: portal-session.sh <outdir>
set -u
R=$PWD; OUT=$1; mkdir -p "$OUT"
export PATH=~/dotnet10:$PATH DOTNET_ROOT=~/dotnet10 DOTNET_CLI_TELEMETRY_OPTOUT=1 NUGET_PACKAGES=$R/.cache/nuget ONEPLATFORM_ARTIFACTS=$R/.cache/art
. "$R/tests/safe-session.sh"
N=$(mktemp -d /tmp/op-portal.XXXXXX) || exit 1; mkdir -p $N/run $N/home $N/config $N/data/applications $N/state $N/cache; chmod 700 $N/run
PROBE="dotnet $ONEPLATFORM_ARTIFACTS/bin/OnePlatform.PortalProbe/debug/OnePlatform.PortalProbe.dll"
cat > $N/inner.sh <<'IN'
set -u
kwin_wayland --virtual --socket opk --width 1280 --height 800 --no-lockscreen > $OUT/kwin.log 2>&1 &
KW=$!
for i in $(seq 1 100); do [ -S $XDG_RUNTIME_DIR/opk ] && break; sleep 0.1; done
unset DISPLAY
for pt in /usr/libexec/xdg-desktop-portal /usr/lib/xdg-desktop-portal; do [ -x $pt ] && { $pt -r -v > $OUT/portal.log 2>&1 & PT=$!; break; }; done
sleep 2
echo "kwin: $(kwin_wayland --version 2>&1)" > $OUT/summary.log
echo "== open (no default program for this type)" >> $OUT/summary.log
echo hi > $N/home/note.zzunknown
timeout 40 $PROBE open $N/home/note.zzunknown 12 >> $OUT/summary.log 2>&1
echo "== open /etc/hostname" >> $OUT/summary.log
timeout 40 $PROBE open /etc/hostname 12 >> $OUT/summary.log 2>&1
echo "== parent (v2 export)" >> $OUT/summary.log
timeout 40 $PROBE parent opk 8 > $OUT/parent2.log 2>&1
grep -E 'parent=|dialog|after cancel' $OUT/parent2.log >> $OUT/summary.log
echo "== parent (v1 export)" >> $OUT/summary.log
ONEPLATFORM_XDG_FOREIGN=1 timeout 40 $PROBE parent opk 8 > $OUT/parent1.log 2>&1
grep -E 'parent=|dialog|after cancel' $OUT/parent1.log >> $OUT/summary.log
echo "== globals offered" >> $OUT/summary.log
grep -oE 'wl_registry@[0-9]+\.global\([0-9]+, "[a-z_0-9]*(foreign|exporter|importer)[a-z_0-9]*", [0-9]+' $OUT/parent2.log | sort -u >> $OUT/summary.log
echo "== portal log (foreign)" >> $OUT/summary.log
grep -i 'foreign\|transient\|unhandled' $OUT/portal.log $OUT/session.log | head -10 | cut -c1-240 >> $OUT/summary.log
echo "== backend wayland traffic (import)" >> $OUT/summary.log
grep -E 'importer|import_toplevel|set_parent_of' $OUT/session.log | sort | uniq -c | head -10 | cut -c1-240 >> $OUT/summary.log
kill $PT $KW 2>/dev/null; wait 2>/dev/null; echo done
IN
env -i PATH=/usr/local/bin:/usr/bin:/bin:$HOME/dotnet10 LANG=C.UTF-8 HOME=$N/home TMPDIR=$N/run XDG_DATA_DIRS=/usr/local/share:/usr/share XDG_CONFIG_DIRS=/etc/xdg \
  XDG_RUNTIME_DIR=$N/run XDG_CONFIG_HOME=$N/config XDG_DATA_HOME=$N/data XDG_STATE_HOME=$N/state XDG_CACHE_HOME=$N/cache \
  XDG_CURRENT_DESKTOP=KDE XDG_SESSION_TYPE=wayland WAYLAND_DISPLAY=opk KDE_FULL_SESSION=true DOTNET_ROOT=$HOME/dotnet10 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 KWIN_WAYLAND_NO_PERMISSION_CHECKS=1 WAYLAND_DEBUG=1 \
  OUT=$OUT N=$N PROBE="$PROBE" \
  dbus-run-session -- bash $N/inner.sh > $OUT/session.log 2>&1
session_dir_remove "$N"
