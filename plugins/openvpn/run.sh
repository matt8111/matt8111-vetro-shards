#!/bin/sh
# run.sh is fed to the shell on standard input (sh -s), never run as a file, because the TV refuses an unsigned script by
# path. A marker (VETRO_OVPN_RUN) is passed first so this process can be recognised, then shifted off; after it the
# arguments are NAME KILLSWITCH POPUPS AUTO HOMEDNS. It runs the VPN program for one profile, and clears up and tells the TV when it ends by
# itself. AUTO is 1 when nobody pressed the button (a restart, a crash): only then is a failed start announced on the TV.
PATH=/usr/local/sbin:/usr/sbin:/sbin:${PATH:-/usr/local/bin:/usr/bin:/bin}; export PATH
DIR=${DIR:-/opt/vetro-openvpn}; RUN=${RUN:-/dev/shm/vetro-openvpn.d}; export DIR RUN
DOTNET=${DOTNET:-/usr/bin/dotnet}
umask 077; cd /
shift                    # drop the VETRO_OVPN_RUN marker
echo $$ > "$RUN/pid"
o=""; [ "$2" = 1 ] && o="$o --killswitch"; [ "$3" = 1 ] || o="$o --no-popups"; [ "$5" = 1 ] && o="$o --home-dns"
HOME=/tmp DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 "$DOTNET" "$DIR/vetro-ovpn.dll" up --dir "$DIR" --run "$RUN" --name "$1" --profile "$DIR/profiles/$1" --deadline 40 $o < /dev/null
rc=$?
mine() { [ "$(cat "$RUN/pid" 2>/dev/null)" = $$ ]; }
if [ -e "$RUN/stop" ] || ! mine; then mine && rm -f "${RUN:?}/pid"; exit 0; fi
again=1; grep -q '^AUTOSTART=0$' "$DIR/config" 2>/dev/null && again=0          # "Keep connected" is on unless switched off
echo "the VPN program ended by itself (code $rc)"
# Killed or crashed (128 and up): with the kill switch the TV stays blocked for the minute until it is started again.
if [ $rc -lt 128 ] || [ "$2" != 1 ] || [ "$again" != 1 ]; then sh -s down < "$DIR/net.sh"; fi
if [ $rc -ge 128 ] || ! [ -s "$RUN/status" ]; then printf '{"state":"failed","profile":"%s","error":"The VPN program stopped unexpectedly (code %s)"}\n' "$1" $rc > "$RUN/status"; fi
case $rc in
  4) echo login > "$RUN/refused"; t="The server refused the login. Check it in the OpenVPN tab." ;;
  5) echo server > "$RUN/refused"; t="The server could not be trusted or used. See the OpenVPN tab." ;;
  *) if [ "$again" = 1 ]; then t="Trying again every 2 minutes."; else t="The TV is on its normal connection."; fi ;;
esac
if [ "$3" = 1 ] && { [ -e "$RUN/was-up" ] || [ "$4" = 1 ]; }; then
  h="VPN not connected"; [ -e "$RUN/was-up" ] && h="VPN disconnected"
  while mine; do sh -s off "$h" "$t" < "$DIR/popup.sh"; [ $? = 10 ] || break; sleep 15; done
fi
mine && rm -f "${RUN:?}/pid"
exit $rc
