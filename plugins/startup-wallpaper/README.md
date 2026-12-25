# Startup Wallpaper

Shows a picture of yours, full screen, each time the TV is powered on, with the Vetro launcher's bar over it at the bottom centre.
It can open any other installed app instead.

It has two parts: this Shard, and a small app, `StartupWallpaper.wgt` (source in `wallpaper-app/`), which is installed once like
any sideloaded app and draws the picture. A Shard alone cannot put a normal full-screen app on the TV, and a normal app is what
stops Live TV's picture and sound and keeps Home and Return working as usual.

## The launcher bar

*Vetro launcher over it* in the tab: keep it open (default), show it for 20 seconds (the launcher's own idle time), or not at all.
The launcher must be on in Vetro UI. Choosing an app or an input in the bar leaves the wallpaper; Return closes the bar, and Return
again closes the wallpaper. When the screensaver starts, the bar closes.

**Private integration:** the Shard writes `show` and `hide` to `/home/owner/tvlauncher.fifo`, and reads `/tmp/vetro-dock.open` to see
whether the launcher is on screen. These are Vetro's own details, not Shard API, so a Vetro update can break the bar; the wallpaper
does not depend on them. The bar is asked for about a second after the wallpaper is up, because Vetro closes a launcher that it
opened at a wake when an app comes in front.

## Setting it up

1. Sign and install `StartupWallpaper.wgt` (Apps2Samsung does both).
2. Install the Shard from its `.vplugin` file and switch it on.
3. In its tab, choose a picture, then press **Show it on the TV**.
4. Turn the TV off and on. **What happened** shows what the Shard saw and how long the picture took.

OK or Return closes the wallpaper and leaves the channel or input that was under it. Home opens the launcher as usual.

## How it works

`watch.sh` runs as root in its own systemd unit (`vetro-startup-wallpaper`), because Vetro's root helper stops at standby and comes
back some seconds after the picture. It reads `memory/pm/state` every second or two. Standby (4 or 5) followed by on (1 or 2) is a
power-on; Picture Off (3) is not. It then runs `app_launcher -s <app>`, and again, at most 3 times in the first seconds, if the TV
puts Live TV or the last app back in front. After a cold boot it does this once, when Vetro's root helper has connected.

It leaves the screen alone when the TV comes back on another HDMI input than before (a player turned it on), when an app that was
not there before opened with the TV (a cast), when Art Mode or Ambient is on screen, and when you open something yourself.

Pictures are scaled to 1920x1080 in the browser before they are sent: the TV draws apps at that size and enlarges them.

## Permissions and data

`exec`: starts and stops `watch.sh`, reads its log, `app_launcher -l` and `app_launcher -s`. It contacts no host. The app reads the
picture and settings from `http://127.0.0.1:8197`, which only programs on the TV can reach. The picture is kept in
`/opt/usr/home/owner/share/vetro-startup-wallpaper/`, outside the Shard's folder, so an update keeps it; press **Remove** in the
page before removing the Shard to delete it.

## Tested

On a simulated TV and in a browser (`tests/startup-wallpaper.test.cjs`). Not yet on a real TV.
