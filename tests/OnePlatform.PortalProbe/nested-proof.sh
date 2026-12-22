# Runs inside a node job from the repository root: a nested KWin on its own bus and runtime directory, then
#   parent  the probe opens a file chooser parented on its window (the portal backend's log and KWin's window list are the witnesses),
#   idle    idle detection through the compositor,
#   clip    an image written by one client and read by another through the compositor.
# Usage: [ONLY=parent] [WLDEBUG=1] nested-proof.sh <outdir>
# ONLY=parent stops after the parent check. WLDEBUG=1 logs every Wayland request of each client (the portal backend included) into
# session.log and parent.log, which shows the export of the parent handle and the backend importing it for its dialog (KWin 6 gives a
# script no sink for windowList output, so the protocol traffic is the witness there).
set -u
R=$PWD; OUT=$1; mkdir -p "$OUT"
export PATH=~/dotnet10:$PATH DOTNET_ROOT=~/dotnet10 DOTNET_CLI_TELEMETRY_OPTOUT=1 NUGET_PACKAGES=$R/.cache/nuget ONEPLATFORM_ARTIFACTS=$R/.cache/art
. "$R/tests/safe-session.sh"
N=$(mktemp -d /tmp/op-nested.XXXXXX) || exit 1; mkdir -p $N/run $N/home $N/config $N/data $N/state $N/cache; chmod 700 $N/run
PROBE="dotnet $ONEPLATFORM_ARTIFACTS/bin/OnePlatform.PortalProbe/debug/OnePlatform.PortalProbe.dll"
cat > $N/witness.js <<'JS'
var list = (typeof workspace.windowList === "function") ? workspace.windowList() : workspace.clientList();
callDBus("org.oneplatform.Witness", "/", "org.oneplatform.Witness", "report", "WITNESS windows=" + list.length);
for (var i = 0; i < list.length; i++) {
  var w = list[i];
  var line = "WITNESS caption=[" + w.caption + "] class=[" + w.resourceClass + "] dialog=" + w.dialog + " transient=" + w.transient + " transientFor=[" + (w.transientFor ? w.transientFor.caption : "none") + "] modal=" + w.modal;
  print(line);
  // print() has no sink in every KWin; a call to a name nobody owns is still visible to dbus-monitor.
  callDBus("org.oneplatform.Witness", "/", "org.oneplatform.Witness", "report", line);
}
JS
cat > $N/inner.sh <<'IN'
set -u
kwin_wayland --virtual --socket opk --width 1280 --height 800 --no-lockscreen > $OUT/kwin.log 2>&1 &
KW=$!
for i in $(seq 1 100); do [ -S $XDG_RUNTIME_DIR/opk ] && break; sleep 0.1; done
unset DISPLAY

dbus-monitor --session "interface='org.oneplatform.Witness'" > $OUT/witness.log 2>&1 &
MON=$!
echo "== parent" > $OUT/parent.log
$PROBE parent opk 10 >> $OUT/parent.log 2>&1 &
PP=$!
sleep 6
ID=$(dbus-send --session --print-reply --dest=org.kde.KWin /Scripting org.kde.kwin.Scripting.loadScript string:$N/witness.js string:opw | awk '/int32/{print $2}')
echo "script id=$ID" >> $OUT/parent.log
dbus-send --session --dest=org.kde.KWin /Scripting/Script$ID org.kde.kwin.Script.run >> $OUT/parent.log 2>&1 || dbus-send --session --dest=org.kde.KWin /$ID org.kde.kwin.Script.run >> $OUT/parent.log 2>&1
sleep 1
dbus-send --session --dest=org.kde.KWin /Scripting org.kde.kwin.Scripting.unloadScript string:opw >> $OUT/parent.log 2>&1
wait $PP
kill $MON 2>/dev/null
[ -n "${ONLY:-}" ] && { kill $KW 2>/dev/null; exit 0; }

echo "== idle" > $OUT/idle.log
timeout 40 $PROBE idle opk >> $OUT/idle.log 2>&1

echo "== clip" > $OUT/clip.log
rm -f $OUT/img.png $OUT/img.png.expected $OUT/img.png.done
timeout 30 $PROBE clip opk $OUT/img.png >> $OUT/clip.log 2>&1 &
CP=$!
for i in $(seq 1 50); do [ -f $OUT/img.png.expected ] && break; sleep 0.2; done
sleep 1
timeout 20 $PROBE clipget opk $OUT/img.got.png >> $OUT/clip.log 2>&1
touch $OUT/img.png.done
wait $CP
cmp $OUT/img.png.expected $OUT/img.got.png && echo "CLIP-IDENTICAL" >> $OUT/clip.log
kill $KW 2>/dev/null; wait $KW 2>/dev/null; echo done
IN
env -i PATH=/usr/local/bin:/usr/bin:/bin:$HOME/dotnet10 LANG=C.UTF-8 HOME=$N/home TMPDIR=$N/run XDG_DATA_DIRS=/usr/local/share:/usr/share XDG_CONFIG_DIRS=/etc/xdg \
  XDG_RUNTIME_DIR=$N/run XDG_CONFIG_HOME=$N/config XDG_DATA_HOME=$N/data XDG_STATE_HOME=$N/state XDG_CACHE_HOME=$N/cache \
  XDG_CURRENT_DESKTOP=KDE XDG_SESSION_TYPE=wayland WAYLAND_DISPLAY=opk KDE_FULL_SESSION=true DOTNET_ROOT=$HOME/dotnet10 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 KWIN_WAYLAND_NO_PERMISSION_CHECKS=1 WAYLAND_DEBUG=${WLDEBUG:-} \
  OUT=$OUT N=$N ONLY=${ONLY:-} WLDEBUG=${WLDEBUG:-} PROBE="$PROBE" \
  dbus-run-session -- bash $N/inner.sh > $OUT/session.log 2>&1
session_dir_remove "$N"
