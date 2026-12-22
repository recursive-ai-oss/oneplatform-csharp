#!/bin/sh
# Opens documents through the desktop's own launcher in a nested compositor with its own session bus and home, and prints what the proof app saw:
#   1. register a file type (desktop entry + mimeapps.list + MIME definition)
#   2. `gio open` a file: no copy runs, so the system starts one with the file (cold start)
#   3. `gio open` another file: the new launch is handed to the running copy (single instance), which gets it as a document
#   4. add a recent document and read it back through gio's recent:/// view; clear it
#   5. unregister and show nothing of ours is left
# Usage: documents-linux.sh <path of the built OnePlatform.ShellProof executable>
set -u
. "$(cd "$(dirname "$0")/.." && pwd)/safe-session.sh"
PROOF=$1
# Short path: a Wayland socket path must fit in 107 bytes.
S=$(mktemp -d /tmp/dp.XXXXXX)
mkdir -p "$S/run" "$S/home/.local/share" "$S/home/.config" "$S/files"
chmod 700 "$S/run"
export XDG_RUNTIME_DIR=$S/run HOME=$S/home XDG_DATA_HOME=$S/home/.local/share XDG_CONFIG_HOME=$S/home/.config XDG_CACHE_HOME=$S/home/.cache XDG_STATE_HOME=$S/home/.state
export __GLX_VENDOR_LIBRARY_NAME=mesa
unset WAYLAND_DISPLAY DISPLAY DBUS_SESSION_BUS_ADDRESS XDG_SESSION_TYPE XDG_CURRENT_DESKTOP
export ONEPLATFORM_PROOF_LOG=$S/proof.log
export S PROOF
printf 'first document\n' > "$S/files/one.opdoc"
printf 'second document\n' > "$S/files/two.opdoc"
printf 'third document\n' > "$S/files/three.opdoc"
dbus-run-session -- sh -c '
  SOCK=docs-proof-$$
  kwin_wayland --virtual --socket $SOCK --width 800 --height 600 --no-lockscreen > $S/kwin.log 2>&1 & K=$!
  for i in $(seq 40); do [ -S $XDG_RUNTIME_DIR/$SOCK ] && break; sleep 0.25; done
  export WAYLAND_DISPLAY=$SOCK
  APP=dev.oneplatform.docproof
  echo "== register"
  "$PROOF" documents $APP 5 register .opdoc application/x-oneplatform-proof
  cat $XDG_DATA_HOME/applications/$APP.documents.desktop
  grep -n opdoc $XDG_CONFIG_HOME/mimeapps.list $XDG_DATA_HOME/mime/packages/*.xml | head -5
  echo "mime of file: $(gio info -a standard::content-type $S/files/one.opdoc | grep content-type)"
  echo "default handler: $(gio mime application/x-oneplatform-proof | head -2 | tr "\n" " ")"
  echo "== cold start through gio open"
  gio open $S/files/one.opdoc
  for i in $(seq 40); do grep -q "DOC .*one.opdoc" $S/proof.log 2>/dev/null && break; sleep 0.5; done
  echo "== second launch while running"
  gio open $S/files/two.opdoc
  for i in $(seq 40); do grep -q "DOC .*two.opdoc" $S/proof.log 2>/dev/null && break; sleep 0.5; done
  echo "== two files in one launch"
  gio open $S/files/three.opdoc $S/files/one.opdoc
  sleep 3
  echo "== proof log"
  cat $S/proof.log
  echo "== recent documents"
  "$PROOF" documents $APP 1 recent-add $S/files/one.opdoc application/x-oneplatform-proof
  gio list recent:/// 2>/dev/null | head -5
  grep -c "<bookmark " $XDG_DATA_HOME/recently-used.xbel
  "$PROOF" documents $APP 1 recent-clear
  sleep 1
  echo "after clear: $(gio list recent:/// 2>/dev/null | wc -l) entries listed, $(grep -c "<bookmark " $XDG_DATA_HOME/recently-used.xbel) in the file"
  echo "== stop the copies this proof started"
  for p in $(sed -n "s/^\[\([0-9]*\)\].*/\1/p" $S/proof.log | sort -u); do kill $p 2>/dev/null; done
  echo "== unregister"
  "$PROOF" documents $APP 1 unregister
  ls $XDG_DATA_HOME/applications $XDG_DATA_HOME/mime/packages 2>&1
  grep -c . $XDG_CONFIG_HOME/mimeapps.list
  kill $K; wait $K 2>/dev/null
'
session_dir_remove "$S"
