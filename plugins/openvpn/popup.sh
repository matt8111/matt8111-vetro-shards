#!/bin/sh
# popup.sh off|ok|test TITLE TEXT: a message on the TV, over whatever is on screen.
#   off   the VPN is gone. Stays until it is dismissed with OK. Once per disconnection: when it was dismissed, a later "off"
#         shows nothing; when it is still there, the new text replaces it
#   ok    it is back; only after an "off". A message still on screen is brought up to date and stays; otherwise 12 seconds
#   test  like "off", without counting as one
#   hush  takes a message off the screen
# Exit 10: the picture is off, so nobody would see it; the caller tries again later.
PATH=/usr/local/sbin:/usr/sbin:/sbin:${PATH:-/usr/local/bin:/usr/bin:/bin}; export PATH
DIR=${DIR:-/opt/vetro-openvpn}; RUN=${RUN:-/dev/shm/vetro-openvpn.d}; DOTNET=${DOTNET:-/usr/bin/dotnet}
# there FILE: the process id in FILE, while that message is on screen
there() { p=$(cat "$RUN/$1" 2>/dev/null); case "$p" in ""|*[!0-9]*) return 1 ;; esac; case "$(tr '\000' ' ' < "/proc/$p/cmdline" 2>/dev/null)" in *"vetro-ovpn.dll toast "*) echo "$p" ;; *) return 1 ;; esac; }
gone() { for f in stays passes; do x=$(there $f) && kill -9 "$x" 2>/dev/null; rm -f "${RUN:?}/${f:?}"; done; }
kind=$1; text=$3; look=off; time=0; file=stays
case "$kind" in
  hush) gone; exit 0 ;;
  off) [ -e "$RUN/told" ] && ! there stays >/dev/null && exit 0 ;;
  ok) [ -s "$RUN/told" ] || exit 0
    look=ok
    s=$(( $(date +%s) - $(cat "$RUN/told") )); m=$((s / 60))
    if [ $s -lt 0 ]; then d=""; elif [ $m -lt 1 ]; then d="It was off for less than a minute."; elif [ $m -lt 60 ]; then d="It was off for $m min."; else d="It was off for $((m / 60)) h $((m % 60)) min."; fi
    text="$text${d:+. $d}"
    there stays >/dev/null || { time=12; file=passes; } ;;
esac
# The power state as Vetro reads it: 1 on, 2 dimmed, 3 to 5 picture off or standby; anything else is taken as on.
s=""
[ -x /usr/bin/buxton2ctl ] && s=$(/usr/bin/buxton2ctl get memory memory/pm/state 2>/dev/null | sed -n 's/.*= Int32: \(-\{0,1\}[0-9]*\).*/\1/p')
[ -z "$s" ] && command -v vconftool >/dev/null 2>&1 && s=$(vconftool get memory/pm/state 2>/dev/null | sed -n 's/.*value = \(-\{0,1\}[0-9]*\).*/\1/p')
case "$s" in 3|4|5) exit 10 ;; esac
case "$kind" in off) [ -s "$RUN/told" ] || date +%s > "$RUN/told" ;; ok) rm -f "${RUN:?}/told" ;; esac
gone
E="HOME=/home/owner XDG_RUNTIME_DIR=/run WAYLAND_DISPLAY=wayland-0 DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0"
if command -v systemd-run >/dev/null 2>&1 && systemd-run --unit="vetro-openvpn-popup-$$" --collect -p StandardOutput=null -p StandardError=null /usr/bin/env $E "$DOTNET" "$DIR/vetro-ovpn.dll" toast $look "$2" "$text" $time "$RUN/$file" >/dev/null 2>&1; then exit 0; fi
env $E setsid "$DOTNET" "$DIR/vetro-ovpn.dll" toast $look "$2" "$text" $time "$RUN/$file" </dev/null >/dev/null 2>&1 &
exit 0
