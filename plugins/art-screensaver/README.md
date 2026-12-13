# Art Screensaver

When the TV's screensaver starts, this Shard opens another app in its place. It is built for the
**Art Mode** shortcut (package `ArtLnch001`), but you can choose any installed app.

## What it does

Every few seconds (3 by default) it reads four signals, the same ones Vetro itself reads:

| Signal | Read with | Default |
|---|---|---|
| Screensaver flag | `vconftool get memory/window_system/screensaver_on_off` | counts |
| Screensaver process | `pgrep -f 'glscreensaver\|spotlight-ss\|scm-screensaver'` | counts |
| Screensaver app on screen | `vconftool get memory/appfw/current_fullscreen_appid` is in *Screensaver apps* | counts |
| Screensaver app running | `app_launcher -S` lists one of *Screensaver apps* | off: Samsung may keep it running in the background |

When the counted signals go from "no screensaver" to "screensaver", it does this once:

1. Dismisses the screensaver: presses `Shift_L` (a key that does nothing on its own) with
   `/usr/bin/input_keyevent`, closes the screensaver apps, or does nothing, as you choose.
2. Waits 0.8 s.
3. Opens your app with `app_launcher -s <app id>`.

It does not act again until the screensaver has gone and come back, and never within the cooldown (90 s).
It does not act on the first check after it is switched on, when the app is already on screen, or when the
app that was on screen before the screensaver is in *Leave alone*.

On its first start it picks the Art Mode shortcut by itself if it is installed.

## Setting it up

1. Switch the Shard on and open its tab.
2. Check that **Opens** shows *Art Mode* (or choose the app).
3. Leave the TV alone until the screensaver starts, and watch **Right now** from your phone. The signals
   that switched on are the ones to keep ticked. If none did, look at **Recently on screen**: an app id
   that appeared with the screensaver can be added as a screensaver app with one click.
4. If Art Mode opens behind the screensaver, or the screensaver comes straight back, try the other
   *Before opening the app* choices.

**Open it now** runs the dismiss-and-open steps at once, without waiting for the screensaver.

## Permissions

`exec`: it runs the read commands above, `input_keyevent`, `app_launcher -t` and `app_launcher -s` as root.
It contacts no host. Settings and the last 30 log lines live in its own `config.json`.
