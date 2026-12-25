#!/bin/sh
# Startup Wallpaper watcher: opens the wallpaper app when the TV is powered on. Runs as root in its own systemd unit, started
# by index.js, because Vetro's root helper is stopped at standby and only comes back some seconds after the picture does.
#
# It reads (as Vetro does):  memory/pm/state  1 on, 2 dimmed, 3 picture off, 4 standby, 5 sleep
#                            memory/system/source_type  0 TV, 13-16 HDMI, below 0 an app
#                            memory/appfw/current_fullscreen_appid  the app in front
#                            memory/window_system/screensaver_on_off
# It does two things:  app_launcher -s <the chosen app>
#                      "show" / "hide" into the Vetro launcher's own command pipe, for the bar over the wallpaper
#
# args: $1 = run file (holds the token; gone or different = leave)  $2 = settings  $3 = "closed with the remote" file
#       $4 = folder for the log and status  $5 = token  $6 = 1 when Vetro itself started with the TV
set -u
RUN="$1"; CONF="$2"; CLOSED="$3"; DIR="$4"; TOKEN="$5"; BOOT="${6:-0}"
PATH="$PATH:/usr/bin:/bin:/usr/sbin:/sbin"
LOG="$DIR/log"; ST="$DIR/status"
SHOWNOW="${RUN%/*}/show-now"                 # put down by the page's "Show it on the TV"
DOCK_DIR="${DOCK_DIR:-/home/owner}"          # the Vetro launcher's pid file and command pipe (app/service/dock.js)
DOCK_OPEN="${DOCK_OPEN:-/tmp/vetro-dock.open}"   # there while the launcher is on screen, touched when a key is pressed in it
UPTIME_FILE="${UPTIME_FILE:-/proc/uptime}"   # another file only in the tests
ON_POLL="${ON_POLL:-2}"; OFF_POLL="${OFF_POLL:-1}"; STEP="${STEP:-0.5}"
BOOT_WINDOW=420      # seconds after a cold boot in which the first start still counts as the power-on
SLEPT_GAP=20         # two checks this far apart: the TV was suspended in between
MAX_TRIES=3

log() {
    echo "$(date '+%d %b %H:%M:%S') $*" >> "$LOG"
    [ "$(wc -c < "$LOG")" -gt 32768 ] && { tail -n 150 "$LOG" > "$LOG.t" && mv "$LOG.t" "$LOG"; }
    return 0
}
mine() { t=; [ -f "$RUN" ] && read -r t < "$RUN"; [ "$t" = "$TOKEN" ]; }
upsec() { u=0; read -r u _ < "$UPTIME_FILE"; U=${u%%.*}; }
cs() { u=0; read -r u _ < "$UPTIME_FILE"; f=${u#*.}00; CS=$(( ${u%%.*} * 100 + 1${f%"${f#??}"} - 100 )); }
getint() {   # an integer setting into G, empty when unreadable. buxton2ctl is several times quicker than vconftool.
    G=$(buxton2ctl get memory "$1" 2>/dev/null); G=${G##*: }
    case "$G" in
        ''|*[!0-9-]*) G=$(vconftool get "$1" 2>/dev/null | sed -n 's/.*value = \(-\{0,1\}[0-9][0-9]*\).*/\1/p' | tail -n 1) ;;
    esac
}
front() { F=$(vconftool get memory/appfw/current_fullscreen_appid 2>/dev/null | sed -n 's/.*value = \([^ (]*\).*/\1/p' | tail -n 1); }

load_conf() {
    APP=; ARMED=1; OVERAPPS=1; KEEPINPUT=1; BAR=off; SKIP=" "
    [ -r "$CONF" ] || return 0
    while read -r k v; do
        case "$k" in
            app) APP=$v ;;
            armed) ARMED=$v ;;
            overapps) OVERAPPS=$v ;;
            keepinput) KEEPINPUT=$v ;;
            bar) BAR=$v ;;
            skip) SKIP="$SKIP$v " ;;
        esac
    done < "$CONF"
}

# What the TV puts in front by itself at power-on: Live TV or an input, Samsung's Home, nothing yet.
is_tv() { case "$1" in ''|org.tizen.tv-viewer|com.samsung.tv.csfs|com.samsung.tv.home.*) return 0 ;; esac; return 1; }
is_skipped() { case "$SKIP" in *" $1 "*) return 0 ;; esac; return 1; }
# Another HDMI input than before the TV went off: a player turned the TV on and switched it to itself (HDMI-CEC).
switched() {
    [ "$KEEPINPUT" = 1 ] || return 1
    getint memory/system/source_type
    case "$G" in ''|*[!0-9]*|0) return 1 ;; esac
    [ -n "$SRC" ] && [ "$G" != "$SRC" ]
}
launch() { tries=$((tries + 1)); since=0; app_launcher -s "$APP" >/dev/null 2>&1 || log "app_launcher refused $APP"; }

# ---- the Vetro launcher's bar over the wallpaper
# Vetro opens its launcher at a wake too, but closes it when an app (the wallpaper) comes in front, so it is asked for after that.
# "show" on an open launcher only restarts its 20 s idle time, which is how it is kept open.
dock() {   # $1 = show or hide; fails when the launcher is not running
    p=$(cat "$DOCK_DIR/tvlauncher.pid" 2>/dev/null)
    [ -n "$p" ] && [ -d "/proc/$p" ] && [ -p "$DOCK_DIR/tvlauncher.fifo" ] || return 1
    ( exec 3<>"$DOCK_DIR/tvlauncher.fifo" && echo "$1" >&3 ) 2>/dev/null
}
dock_open() { [ -f "$DOCK_OPEN" ]; }
bar_start() { [ "$BAR" = off ] && return; BARSTATE=want; BARTRIES=30; dock show; }
screensaver() { case "$(vconftool get memory/window_system/screensaver_on_off 2>/dev/null)" in *"value = True"*|*"value = TRUE"*|*"value = 1 "*) return 0 ;; esac; return 1; }
bar_tick() {   # one step per check of the main loop while the picture is on
    case "$BARSTATE" in
        want)
            if dock_open; then
                log "launcher bar open"
                BARSTATE=none; [ "$BAR" = keep ] && BARSTATE=keep
                return
            fi
            [ $BARSEEN = 1 ] && { log "launcher bar closed"; BARSTATE=none; return; }   # with Return, before this check came round
            front
            if [ "$F" != "$APP" ] || [ -f "$CLOSED" ]; then BARSTATE=none; return; fi
            BARTRIES=$((BARTRIES - 1))       # after a cold boot the launcher can take a while to start
            if [ $BARTRIES -le 0 ]; then log "launcher bar did not open (is the launcher on in Vetro UI?)"; BARSTATE=none; return; fi
            dock show ;;
        keep)
            if ! dock_open; then log "launcher bar closed"; BARSTATE=none; return; fi
            front; ss=0; screensaver && ss=1
            age=$(( $(date +%s) - $(date -r "$DOCK_OPEN" +%s 2>/dev/null || echo 0) ))
            [ $age -lt "$BAR_IDLE" ] && return           # a key was pressed in it a moment ago
            if [ "$F" = "$APP" ] && [ $ss = 0 ]; then dock show; else dock hide; BARSTATE=none; fi ;;
    esac
}

power_on() {   # $1 = wake, boot or test
    load_conf
    BARSTATE=none; BARSEEN=0
    [ "$ARMED" = 1 ] || [ "$1" = test ] || { log "$1: paused, nothing opened"; return; }
    [ -n "$APP" ] || { log "$1: no app chosen"; return; }
    cs; t0=$CS
    front; START=$F
    if [ "$1" != test ]; then
        if [ -n "$F" ] && is_skipped "$F"; then log "$1: left alone, $F is on screen"; return; fi
        if switched; then log "$1: left alone, a device switched the TV to input $G"; return; fi
        if ! is_tv "$F" && [ "$F" != "$APP" ]; then
            if [ "$1" = boot ]; then log "boot: left alone, $F is already open"; return; fi
            if [ -n "$BEFORE" ] && [ "$F" != "$BEFORE" ]; then log "wake: left alone, $F opened with the TV"; return; fi
            if [ "$OVERAPPS" != 1 ]; then log "wake: left alone, Samsung reopened $F"; return; fi
        fi
    fi
    rm -f "$CLOSED"
    tries=0; good=0; n=0; seen=0; since=0
    if [ "$F" = "$APP" ]; then log "$1: already on screen"; seen=1; else launch; fi
    # For a few seconds the TV may still put Live TV or the last app in front: open it again then, never over the user's choice.
    while [ $n -lt 24 ]; do
        sleep "$STEP"
        n=$((n + 1)); since=$((since + 1))
        mine || return
        if [ -f "$CLOSED" ]; then log "$1: closed with the remote"; BARSTATE=none; return; fi
        getint memory/pm/state
        case "$G" in 3|4|5) BARSTATE=none; return ;; esac
        [ $BARSTATE = want ] && dock_open && BARSEEN=1
        front
        if [ "$F" = "$APP" ]; then
            if [ $seen = 0 ]; then seen=1; cs; d=$((CS - t0)); log "$1: on screen after $((d / 100)).$(((d % 100) / 10)) s"; fi
            good=$((good + 1))
            [ $good = 2 ] && [ $BARSTATE = none ] && bar_start
            [ $good -ge 6 ] && return
            continue
        fi
        good=0
        if [ "$F" != "$START" ] && [ -n "$F" ] && is_skipped "$F"; then log "$1: $F is on screen"; return; fi
        if switched; then log "$1: a device switched the TV to input $G, left alone"; return; fi
        if ! is_tv "$F" && [ "$F" != "$START" ] && { [ "$F" != "$BEFORE" ] || [ "$OVERAPPS" != 1 ]; }; then log "$1: $F was opened, left alone"; return; fi
        # The bar was opened and is gone again: the user chose Live TV or an input in it.
        if [ $BARSEEN = 1 ] && ! dock_open; then log "$1: ${F:-something} was chosen in the launcher"; BARSTATE=none; return; fi
        if [ $since -ge 6 ]; then
            [ $tries -ge $MAX_TRIES ] && break
            log "$1: ${F:-nothing} in front, opening again"
            launch
        fi
    done
    [ $seen = 1 ] || log "$1: did not come on screen after $tries tries (is $APP installed?)"
}

mkdir -p "$DIR" && echo $$ > "$DIR/pid"
log "watching (pid $$)"
ASLEEP=0; LASTUP=; SRC=; BEFORE=; LASTPM=; BARSTATE=none; BARSEEN=0; BAR_IDLE="${BAR_IDLE:-10}"
rm -f "$SHOWNOW"
upsec
if [ ! -f "$DIR/booted" ]; then
    : > "$DIR/booted"                        # /tmp is emptied by a reboot: once per boot
    getint memory/pm/state
    case "$G" in 1|2) [ "$BOOT" = 1 ] && [ "$U" -le $BOOT_WINDOW ] && power_on boot ;; esac
    upsec
fi
LASTUP=$U
while mine; do
    upsec
    if [ $((U - LASTUP)) -ge $SLEPT_GAP ] && [ $ASLEEP = 0 ]; then log "the TV slept for $((U - LASTUP)) s"; ASLEEP=1; BEFORE=; fi
    LASTUP=$U
    getint memory/pm/state; pm=$G
    case "$pm" in
        1|2)
            if [ $ASLEEP = 1 ]; then ASLEEP=0; power_on wake; upsec; LASTUP=$U
            elif [ -f "$SHOWNOW" ]; then rm -f "$SHOWNOW"; power_on test; upsec; LASTUP=$U
            elif [ $BARSTATE != none ]; then bar_tick; fi
            getint memory/system/source_type
            case "$G" in ''|-*) ;; *) SRC=$G ;; esac
            wait=$ON_POLL ;;
        4|5)
            BARSTATE=none
            if [ $ASLEEP = 0 ]; then ASLEEP=1; front; BEFORE=$F; log "standby (${BEFORE:-no app} in front)"; fi
            wait=$OFF_POLL ;;
        *) wait=$ON_POLL ;;
    esac
    [ "$pm" != "$LASTPM" ] && { echo "pm=${pm:-?}" > "$ST"; LASTPM=$pm; }
    sleep "$wait"
done
log "stopped"
