# Removes the folder a test session lived in, never through something mounted inside it. Source it (sh or bash); Linux only.
#
# A session's xdg-document-portal mounts a folder at $XDG_RUNTIME_DIR/doc through which files outside the session can be reached,
# and gvfs mounts one at $XDG_RUNTIME_DIR/gvfs. A plain recursive delete goes through such a mount and removes the files behind it.
#
#   session_dir_remove <folder> [name...]
# The folder's runtime directory is <folder>/run. Stops the processes whose HOME, XDG_*_HOME or XDG_RUNTIME_DIR is inside the folder,
# unmounts run/doc and run/gvfs, then deletes the folder, or only the named entries of it. When anything is still mounted inside,
# it prints the path, deletes nothing and returns 1. A folder that does not exist is not an error.
SESSION_MOUNTINFO=/proc/self/mountinfo

session_dir_remove() (
  # Every failure is handled here, whatever the caller set.
  set +e
  # This runs in a subshell without these, so the commands it starts are never taken for the session's processes.
  unset HOME XDG_RUNTIME_DIR XDG_CONFIG_HOME XDG_DATA_HOME XDG_STATE_HOME XDG_CACHE_HOME DOTNET_CLI_HOME
  dir=${1:-}
  [ $# -gt 0 ] && shift
  refuse() { echo "not deleting $dir: $*" >&2; exit 1; }
  case $dir in
    /*) ;;
    *) refuse "not an absolute path" ;;
  esac
  case $dir in *'
'*) refuse "the path holds a newline" ;; esac
  dir=${dir%/}
  [ -n "$dir" ] || refuse "it is the root"
  [ ! -L "$dir" ] || refuse "it is a symbolic link"
  [ -e "$dir" ] || exit 0
  [ -d "$dir" ] || refuse "not a directory"
  real=$(readlink -f -- "$dir") || refuse "cannot resolve it"
  [ -n "$real" ] && [ "$real" != / ] || refuse "it is the root"
  owner=$(getent passwd "$(id -u)" | cut -d: -f6)
  if [ -n "$owner" ]; then
    case $(readlink -f -- "$owner")/ in "$real"/*) refuse "it holds the user's home directory" ;; esac
  fi
  for name in "$@"; do
    case $name in ''|.|..|*/*) refuse "'$name' is not an entry of it" ;; esac
  done

  session_pids() {
    {
      grep -lszF -e "HOME=$dir/" -e "HOME=$real/" -e "XDG_RUNTIME_DIR=$dir/" -e "XDG_RUNTIME_DIR=$real/" /proc/[0-9]*/environ
      grep -lszFx -e "HOME=$real" -e "XDG_RUNTIME_DIR=$real" /proc/[0-9]*/environ
    } 2>/dev/null | cut -d/ -f3 | sort -u
  }
  pids=$(session_pids)
  p=$$
  while [ "${p:-0}" -gt 1 ]; do
    for q in $pids; do
      [ "$p" != "$q" ] || refuse "called from inside the session"
    done
    p=$(awk '/^PPid:/ { print $2 }' "/proc/$p/status" 2>/dev/null)
  done
  if [ -n "$pids" ]; then
    kill $pids 2>/dev/null
    i=0
    while pids=$(session_pids) && [ -n "$pids" ] && [ $i -lt 50 ]; do sleep 0.1; i=$((i + 1)); done
    if [ -n "$pids" ]; then
      kill -KILL $pids 2>/dev/null
      sleep 1
      pids=$(session_pids)
      [ -z "$pids" ] || refuse "processes of the session are still running:" $pids
    fi
  fi

  [ -r "$SESSION_MOUNTINFO" ] || refuse "cannot read $SESSION_MOUNTINFO"
  run=$(readlink -f -- "$real/run") || run=$real/run
  # Mount points at or under any of the paths given, written the way mountinfo writes them (space, tab and backslash in octal).
  mounts_at() {
    for path in "$@"; do
      want=$(printf '%s' "$path" | sed 's/\\/\\134/g; s/ /\\040/g; s/	/\\011/g')
      WANT=$want awk 'BEGIN { w = ENVIRON["WANT"] } $5 == w || index($5, w "/") == 1 { print $5 }' "$SESSION_MOUNTINFO" || return 1
    done
  }
  for sub in doc gvfs; do
    found=$(mounts_at "$run/$sub") || refuse "cannot read the mount table"
    if [ -n "$found" ]; then
      fusermount3 -u "$run/$sub" || fusermount -u "$run/$sub"
    fi
  done
  found=$(mounts_at "$real" "$run") || refuse "cannot read the mount table"
  [ -z "$found" ] || refuse "still mounted: $found"

  if [ $# -eq 0 ]; then
    rm -rf --one-file-system -- "$real"
  else
    for name in "$@"; do
      rm -rf --one-file-system -- "$real/$name" || exit 1
    done
  fi
)
