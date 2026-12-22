#!/bin/sh
# Runs the probe against a private Speech Dispatcher: its own socket, configuration, runtime folder and log, eSpeak NG as the
# synthesizer, and ALSA's "null" device as the output, so nothing is played and nothing touches the user's session.
#   speechd-probe.sh [probe arguments]
# Needs the speech-dispatcher and espeak-ng packages (the daemon and sd_espeak-ng) and the .NET SDK on PATH.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
. "$here/../safe-session.sh"
work=$(mktemp -d "${TMPDIR:-/tmp}/speechd-probe.XXXXXX")
conf=$work/conf
mkdir -p "$work/run" "$work/log" "$work/home" "$conf"
cp -R /etc/speech-dispatcher/. "$conf/"

# The system configuration with the audio output replaced: drop its own AudioOutputMethod lines, add ours.
grep -v -E '^[[:space:]]*(AudioOutputMethod|AudioALSADevice|LogDir)' /etc/speech-dispatcher/speechd.conf > "$conf/speechd.conf"
{
    echo 'AudioOutputMethod "alsa"'
    echo 'AudioALSADevice "null"'
    echo "LogDir \"$work/log\""
    echo 'DefaultModule espeak-ng'
} >> "$conf/speechd.conf"

moddir=/usr/lib/speech-dispatcher-modules
[ -d "$moddir" ] || moddir=$(ls -d /usr/lib/*/speech-dispatcher-modules 2>/dev/null | head -1)
sock=$work/run/speechd.sock

HOME=$work/home XDG_RUNTIME_DIR=$work/run XDG_CONFIG_HOME=$work/home/.config XDG_CACHE_HOME=$work/home/.cache \
    XDG_DATA_HOME=$work/home/.local/share XDG_STATE_HOME=$work/home/.state \
    env -u DBUS_SESSION_BUS_ADDRESS -u DISPLAY -u WAYLAND_DISPLAY -u PULSE_SERVER \
    speech-dispatcher -s -l 4 -c unix_socket -S "$sock" -C "$conf" -m "$moddir" -t 0 -P "$work/run/pid" -L "$work/log" \
    > "$work/log/daemon.out" 2>&1 &
daemon=$!
trap 'kill "$daemon" 2>/dev/null || true; sleep 0.3; session_dir_remove "$work" || exit 1' EXIT

i=0
while [ ! -S "$sock" ] && [ "$i" -lt 50 ]; do
    sleep 0.1
    i=$((i + 1))
done
[ -S "$sock" ] || { echo "the daemon did not open $sock"; cat "$work/log/daemon.out" || true; exit 3; }

SPEECHD_ADDRESS=unix_socket:$sock ONEPLATFORM_SPEECH_TRACE=1 dotnet run --project "$here" -- "$@" || status=$?
echo "--- daemon log tail"
tail -n 25 "$work/log/speech-dispatcher.log" 2>/dev/null || ls "$work/log"
exit "${status:-0}"
