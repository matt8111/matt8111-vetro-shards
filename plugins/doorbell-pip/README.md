# Doorbell Popup

When someone rings the doorbell, the doorbell camera's live picture appears in a corner of the TV. By default it sits in
the top right, is 8 inches across, and stays for 80 seconds. It shows over whatever is on screen, including the HDMI
inputs, and only while the TV picture is on. The TV plays a ding-dong when it appears. Two quick replies sit under the
picture: **Up/Down** chooses one and **OK** has the doorbell play it. **Return** on the remote closes the popup.

Home Assistant tells the Shard about the ring. The Shard then starts a small program on the TV, which draws the window
the same way Vetro draws its volume bar: an EFL window at the top notification level, which never takes the focus away
from the app underneath.

## Quick start

**Now, before the doorbell arrives**

1. Download [`dist/doorbell-pip-1.2.0.vplugin`](../../dist/doorbell-pip-1.2.0.vplugin) (choose **Download raw file**).
2. In Vetro, open **Vetro Shards**, turn on **Developer mode**, choose **Install from a file** and pick the `.vplugin`.
   Then switch the Shard on.
3. In the new **Doorbell** tab, enter the address of one of your current cameras, from go2rtc or Frigate. The tab lists
   example addresses. Then press **Show test popup**: the camera should appear in the top right of the TV, with a
   ding-dong. Press Return on the remote to close it.

**When the doorbell arrives**

1. Add it to Home Assistant with the Reolink integration.
2. In the Doorbell tab, enter the doorbell's camera address. It can come from go2rtc, from Frigate, or straight from the
   doorbell. Save, then try **Show test popup** again.
3. Copy the two YAML blocks from the tab. Both already contain the TV's address and the token.
   - The first is a `rest_command`: add it to `configuration.yaml` and restart Home Assistant.
   - The second is the automation: create a new automation, choose ⋮ → **Edit in YAML**, paste it, and set `entity_id`
     to the doorbell's **Visitor** sensor (`binary_sensor.<name>_visitor`).
4. Record two quick replies in the Reolink app. In the Doorbell tab's **Quick replies** card, type the two labels to show
   on the TV and the Home Assistant address (`http://192.168.1.137:8123`), and save. Copy that card's YAML into a new
   automation, then set the doorbell's **Play quick reply message** entity and the two replies' exact names.
5. Ring the doorbell with the TV on. Press Down and OK to try a reply.

If Vetro's pairing is on, Home Assistant can't reach the Shard through Vetro's own address (port 8099). In that case,
set **Also listen on port** in the tab and copy the YAML again, since it changes to use that port.

8" on a 55" TV is small: about 6.4 × 4.8 inches, or 14% of the screen's width. The size, time and corner are settings
in the tab.

## What happens on a ring

1. Home Assistant calls `POST http://<tv>:8099/plugins/doorbell-pip/api/ring` with the header `X-Doorbell-Token`.
2. The Shard reads the TV's power state, the same reading Vetro uses for its Home Assistant sensor (`memory/pm/state`).
   If the TV is in standby or Picture Off, nothing is shown.
3. If a popup is already on screen, another ring just restarts its 80 seconds.
4. Otherwise the Shard starts `vetro-doorbell.dll` with the TV's own `/usr/bin/dotnet`, through `systemd-run`, as Vetro
   starts its launcher. If that fails it uses `setsid nohup`. The program connects to the camera address, shows the
   picture, and closes when the time is up, when Return is pressed, or when Home Assistant calls `/dismiss`.

## Setting it up

1. **Install.** Download `dist/doorbell-pip-1.2.0.vplugin` (choose **Download raw file**). In Vetro, open Vetro Shards,
   turn on Developer mode, choose **Install from a file**, then switch the Shard on. A **Doorbell** tab appears.
2. **Camera address.** In the Doorbell tab, enter an `http://` address that gives an MJPEG stream or a single JPEG:
   - **go2rtc** (built into Frigate, or the go2rtc add-on): `http://HOST:1984/api/stream.mjpeg?src=doorbell`
   - **Frigate**, with port 5000 opened in its add-on settings: `http://HOST:5000/api/doorbell?h=480&fps=10`
   - **The Reolink doorbell itself**, with no server in between. Reolink's snapshot address is polled a few times a
     second:
     `http://DOORBELL/cgi-bin/api.cgi?cmd=Snap&channel=0&rs=tv&user=USER&password=PASS&width=640&height=480`

   RTSP and https are not supported. Keep the picture small (around 480 lines): the popup is small anyway, and this
   keeps the work light for the TV.
3. **Try it.** Press **Show test popup**. The test ignores "paused" and "only while the picture is on". Before the
   doorbell arrives, you can try it with any camera that is already in go2rtc or Frigate.
4. **Home Assistant.** The tab shows two blocks of YAML, already filled in with the TV's address and the token:
   - the first is a `rest_command` for `configuration.yaml`;
   - the second is an automation to paste in the automation editor. It triggers on the doorbell's **Visitor** sensor,
     which the Reolink integration names `binary_sensor.<name>_visitor`.

   To show the popup for a different time on one ring, send the body `{"seconds": 30}`.

If **Vetro's pairing** is on, Vetro's own address (port 8099) only answers browsers that have been paired. In that case,
set **Also listen on port** (8097, for example) and Home Assistant will call `http://<tv>:8097/ring` instead. The YAML
on the page follows that setting.

## Settings

| Setting | Default | |
|---|---|---|
| Seconds on screen | 80 | Each ring restarts the count |
| Size | 8 in | The picture's diagonal. On a 55" TV that is 256 × 192 px of the 1920 × 1080 layout, about 14% of the screen's width |
| TV size | 55 in | Used to turn inches into pixels |
| Corner, gap, nudge | top right, 48 px | |
| Shape | 4:3 | The camera's shape. Most Reolink doorbells are 4:3 |
| Fit | Fill | Fill crops the edges to fill the frame. Whole picture shows all of it |
| Screen layout | 1920 × 1080 | Vetro's launcher assumes this layout because the compositor uses it on a 4K panel. If the popup lands in the wrong place or at the wrong size, check "screen reported" in the popup's log and try the other choices |
| Only while the picture is on | on | |
| Return closes the popup | on | |
| Ding-dong volume | 70 | 0 turns it off. The TV's own volume applies too |
| Reply 1, Reply 2 | empty | Labels shown on the TV, up to 40 characters. Both empty: no menu |
| Home Assistant address | empty | Where the replies go, such as `http://192.168.1.137:8123`. Empty: no menu |

## Return on the remote

While the popup is on screen it takes the Return key (`XF86Back`) with a keygrab at the top position, as Vetro's
number pad does. The popup closes when the key comes **up**, so the app underneath does not get that press. (Vetro
found that closing on the press let YouTube receive the rest of the key and leave the video.) Every other key goes to
the app as usual. Once the popup closes, Return works normally again.

If Vetro's Remapper has a shortcut on Return and the remote interception is on, that shortcut gets the key first.

## Quick replies

With two replies set, a menu sits under the picture. **Up** and **Down** move between the replies and **OK** sends the
one in focus. Holding OK, or pressing it again within 2 seconds, sends nothing more. The hint line under the menu then
says "Sent: …" or why not.

Sending posts `{"reply": "<label>", "index": <0 or 1>}` to Home Assistant's webhook
`http://<Home Assistant>/api/webhook/tv-doorbell-reply-<12 hex>` (the id is made once, at the Shard's first start). The
automation in the Quick replies card turns the index into one of the doorbell's own quick replies and selects it on the
Reolink integration's **Play quick reply message** entity, which makes the doorbell play it. The labels on the TV and
the reply names on the doorbell can differ: the automation's list maps one to the other, in order.

While the popup is on screen it takes **Up**, **Down** and **OK** (and Return), the way Vetro's number pad takes its
keys: the app underneath gets them again when the popup closes. Without replies, the popup takes only Return.

## The ding-dong

When the popup appears, the TV plays a short two-note chime (E then C, like a classic door chime). If someone rings
again while the popup is still up, it plays again. The chime is made in code by the popup program, so no sound file
ships with the Shard.

The program first plays it through Tizen's raw audio output (`libcapi-media-audio-io`). If that doesn't work, it tries
`paplay`, `aplay` and `gst-launch-1.0`, in that order. The popup's log says which one worked, or that none did.

The sound goes wherever the TV sends its own sound. If your sources' audio reaches the soundbar without passing through
the TV (for example straight from an HDMI switch), the chime may come out of the TV's speakers, or not be heard at all.
While the TV passes Dolby Atmos or other bitstream audio through untouched, it usually can't mix in a sound of its own.

## The program

The program is `overlay/` in this repository: about 40 KB of C#, built for the TV's .NET runtime. A Shard bundle can only
hold text, so the program is shipped as `overlay.b64` together with its SHA-256 in `overlay.sha256`. When the Shard
starts, it checks the hash before writing `overlay/vetro-doorbell.dll` next to itself. If the hash does not match, it
refuses to run. `scripts/build-overlay.sh` rebuilds the three files from the source.

## What runs as root

The Shard runs these commands through Vetro, as root:

- the power read (`buxton2ctl` or `vconftool`);
- writes to `/tmp/vetro-doorbell`: the closing time and the program's pid file, log and picture files;
- the start of the program.

The program runs as root too. It plays the ding-dong itself, or starts one of the players above to play it.
It connects only to the camera address you enter and, when you send a reply, to Home Assistant's webhook. The Shard listens only on Vetro's address, plus the
optional port. Settings, the token and the last 30 rings are kept in the Shard's own `config.json`.

## Tested so far

This has been tested on a desktop, with EFL (the graphics library the TV draws with) and a stand-in camera. The popup
itself and the ding-dong have run on an S99H; the quick-reply menu has not yet. The
window, the keygrab and the way the program is started are all copied from what Vetro's launcher does on Samsung TVs.
On the first test, keep the Doorbell tab open: the popup's log shows where the window went, whether Return was grabbed,
and why there is no picture if there isn't one.
